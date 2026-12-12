using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Wizard;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Api;

/// <summary>
/// The routes behind the wizard after the name, Remove and the status page. Admin only on the class, like the
/// others. Bodies are read here rather than bound, as in <see cref="TrailheadController"/>, so a bad one lands in our
/// own 400 and nothing from it is echoed.
/// </summary>
[ApiController]
[Route("Trailhead")]
[Authorize(Policy = Policies.RequiresElevation)]
public class WizardController : ControllerBase
{
    private const int MaxBodyBytes = 4096;

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly WizardServices _wizard;
    private readonly ILogger<WizardController> _logger;

    public WizardController(WizardServices wizard, ILogger<WizardController> logger)
    {
        _wizard = wizard;
        _logger = logger;
    }

    /// <summary>Starts setup after the name, or continues it. Answers at once; the page polls GET setup.</summary>
    [HttpPost("setup/run")]
    public Task<IActionResult> Run()
        => Guard(_ =>
        {
            ForwardedHeaderWatch.Shared.Arm();
            var config = ConfigGate.Read();
            if (string.IsNullOrWhiteSpace(config.DynuKey) || string.IsNullOrWhiteSpace(config.Hostname))
            {
                return Task.FromResult(Fail(409, ApiCodes.NotSetUp));
            }

            if (!_wizard.RemoveGate.Wait(0))
            {
                return Task.FromResult(Fail(409, ApiCodes.RemoveRunning));
            }

            try
            {
                return Task.FromResult<IActionResult>(Ok(_wizard.Runner.Start()));
            }
            finally
            {
                _wizard.RemoveGate.Release();
            }
        });

    /// <summary>Answers one of setup's questions. Only the fields sent change.</summary>
    [HttpPost("setup/answer")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Answer()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<AnswerRequest>(ct).ConfigureAwait(false);
            if (body is null)
            {
                return bad!;
            }

            if (body.Proxy is not null && !ProxyChoices.IsKnown(body.Proxy))
            {
                return Fail(400, ApiCodes.BadRequest);
            }

            string? subnet = null;
            if (body.DockerSubnet is not null && !TryHomeSubnet(body.DockerSubnet, out subnet))
            {
                return Fail(400, ApiCodes.BadRequest);
            }

            var runner = _wizard.Runner;
            if (runner.IsRunning)
            {
                return Fail(409, ApiCodes.SetupRunning);
            }

            var position = runner.Progress.Read();

            // Once Jellyfin's settings are written, the choices that decided them are set: Remove is the way back.
            var settled = position.Done.Contains(SetupStep.JellyfinSettings);
            if (settled && (body.Proxy is not null || body.DockerSubnet is not null))
            {
                return Fail(409, ApiCodes.AnswerTooLate);
            }

            // Trust names the address the button showed (review: one stray X-Forwarded-For used to choose it).
            string? trusted = null;
            if (body.Proxy == ProxyChoices.Trust)
            {
                if (body.ProxyAddress is not { Length: > 0 } text || !System.Net.IPAddress.TryParse(text, out var confirmed))
                {
                    return Fail(400, ApiCodes.BadRequest);
                }

                if (position.Check?.UntrustedProxy is not { } offered || !System.Net.IPAddress.TryParse(offered, out var proxy) || !proxy.Equals(confirmed))
                {
                    return Fail(409, ApiCodes.ProxyChanged);
                }

                trusted = proxy.ToString();
            }

            runner.Progress.Answer(a =>
            {
                if (body.Proxy is not null)
                {
                    a.Proxy = body.Proxy;
                    a.ProxyAddress = trusted;
                }

                if (subnet is not null)
                {
                    a.DockerSubnet = subnet;
                }

                if (body.FinishRouterLater is { } later)
                {
                    a.FinishRouterLater = later;
                }

                if (body.AdminWarningSeen == true)
                {
                    a.AdminWarningSeen = true;
                }
            });
            return Ok(runner.Snapshot());
        });

    /// <summary>
    /// "It didn't work from my phone": the one try of port 10443, or, pressed again during that try, its release.
    /// Not the request's token: a router mapping half made because the page closed is the worse end.
    /// </summary>
    [HttpPost("setup/phone-failed")]
    public Task<IActionResult> PhoneFailed()
        => Guard(async _ =>
        {
            if (!await _wizard.RemoveGate.WaitAsync(0).ConfigureAwait(false))
            {
                return Fail(409, ApiCodes.RemoveRunning);
            }

            try
            {
                var retry = await _wizard.Runner.PhoneFailedAsync().ConfigureAwait(false);
                return retry.Outcome == PhoneRetryOutcomes.Running ? Fail(409, ApiCodes.SetupRunning) : Ok(retry);
            }
            finally
            {
                _wizard.RemoveGate.Release();
            }
        });

    /// <summary>
    /// "Use port {edge}": another server answers on Trailhead's outside port, so it moves to its own. Answers at once
    /// with "started"; the move goes on in the background and <c>GET setup/move-port</c> says how it went.
    /// </summary>
    [HttpPost("setup/move-port")]
    public Task<IActionResult> MovePort()
        => Guard(async _ =>
        {
            var outcome = await _wizard.StartPageMoveAsync().ConfigureAwait(false);
            return outcome switch
            {
                MovePortOutcomes.Running => Fail(409, ApiCodes.SetupRunning),
                MovePortOutcomes.RemoveRunning => Fail(409, ApiCodes.RemoveRunning),
                _ => Ok(new { Outcome = outcome }),
            };
        });

    /// <summary>The page's move: whether it is still going, and how the last one ended.</summary>
    [HttpGet("setup/move-port")]
    public IActionResult MovePortState()
    {
        var (running, outcome) = _wizard.PageMove;
        return Ok(new { Running = running, Outcome = outcome });
    }

    /// <summary>"Allow Trailhead on this network" on a Windows network marked Public.</summary>
    [HttpPost("firewall/allow-public")]
    public Task<IActionResult> AllowOnPublic()
        => Guard(async _ =>
        {
            if (_wizard.FirewallPrompting)
            {
                return Fail(409, ApiCodes.PromptOpen);
            }

            var result = await _wizard.AllowOnPublicAsync(CancellationToken.None).ConfigureAwait(false);
            return result is null
                ? Fail(409, string.IsNullOrWhiteSpace(ConfigGate.Read().Hostname) ? ApiCodes.NotSetUp : ApiCodes.NoListener)
                : Ok(new { Outcome = result.Outcome.ToString(), result.Command, result.Steps });
        });

    /// <summary>
    /// "Try again" for setup's firewall rule: asks through the admin prompt on the server again, or answers with the
    /// steps. Not the request's token: a prompt approved after the page closed still has its rule read back.
    /// </summary>
    [HttpPost("firewall/retry")]
    public Task<IActionResult> RetryFirewall()
        => Guard(async _ =>
        {
            if (_wizard.FirewallPrompting)
            {
                return Fail(409, ApiCodes.PromptOpen);
            }

            var result = await _wizard.RetryFirewallAsync(CancellationToken.None).ConfigureAwait(false);
            return result is null
                ? Fail(409, string.IsNullOrWhiteSpace(ConfigGate.Read().Hostname) ? ApiCodes.NotSetUp : ApiCodes.NoListener)
                : Ok(new { Outcome = result.Outcome.ToString(), result.Command, result.Steps });
        });

    /// <summary>"Windows is blocking Jellyfin": removes those block rules through the admin prompt. Remove puts them back.</summary>
    [HttpPost("firewall/remove-blocks")]
    public Task<IActionResult> RemoveBlocks()
        => Guard(async _ =>
        {
            if (_wizard.FirewallPrompting)
            {
                return Fail(409, ApiCodes.PromptOpen);
            }

            var result = await _wizard.RemoveBlocksAsync(CancellationToken.None).ConfigureAwait(false);
            return Ok(new { Outcome = result.Outcome.ToString(), result.Steps });
        });

    /// <summary>What Remove would do: the settings it puts back, the forwards and rules it deletes, the name.</summary>
    [HttpGet("remove")]
    public Task<IActionResult> GetRemove()
        => Guard(_ => Task.FromResult<IActionResult>(Ok(_wizard.Remover.Plan())));

    /// <summary>Runs Remove. <c>keep</c>: journal ids of settings to leave as they are now.</summary>
    [HttpPost("remove")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> PostRemove()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<RemoveRequest>(ct).ConfigureAwait(false);
            if (body is null)
            {
                return bad!;
            }

            if (!await _wizard.RemoveGate.WaitAsync(0, CancellationToken.None).ConfigureAwait(false))
            {
                return Fail(409, ApiCodes.RemoveRunning);
            }

            try
            {
                if (_wizard.Runner.IsRunning)
                {
                    return Fail(409, ApiCodes.SetupRunning);
                }

                // Not the request's token: Remove half done because the page closed would be worse than either end.
                var parts = await _wizard.Remover.RunAsync(body.Keep ?? Array.Empty<string>(), body.DeleteCertificate ?? true, restart: true, CancellationToken.None).ConfigureAwait(false);
                return Ok(new { Parts = parts });
            }
            finally
            {
                _wizard.RemoveGate.Release();
            }
        });

    /// <summary>"Put it back" for one drifted Jellyfin setting. The key is the journal's, e.g. network.KnownProxies.</summary>
    [HttpPost("drift/{key}/restore")]
    public Task<IActionResult> RestoreDrift(string key)
        => Guard(async ct =>
        {
            if (_wizard.Runner.IsRunning)
            {
                return Fail(409, ApiCodes.SetupRunning);
            }

            var result = await _wizard.Runner.PutBackAsync(key ?? string.Empty, ct).ConfigureAwait(false);
            if (result is null)
            {
                return Fail(404, ApiCodes.NotFound);
            }

            return result.Outcome == SettingOutcome.Failed
                ? Fail(500, ApiCodes.SaveFailed)
                : Ok(new { result.Key, Outcome = result.Outcome.ToString(), result.Problem });
        });

    /// <summary>The admin has seen that the undo journal was unreadable: new changes may be recorded again.</summary>
    [HttpPost("journal/acknowledge")]
    public Task<IActionResult> AcknowledgeJournal()
        => Guard(_ =>
        {
            _wizard.Journal.AcknowledgeDamage();
            return Task.FromResult<IActionResult>(Ok(new { Damaged = _wizard.Journal.DamagedFile is not null }));
        });

    /// <summary>
    /// The /24 of the admin's own browser address, offered for the Docker home subnet, or null. Only a
    /// private IPv4 address that didn't come through a proxy: a VPN's or CGNAT range, a forwarded request or IPv6
    /// get nothing, and the admin types the subnet instead.
    /// </summary>
    internal static string? SuggestSubnet(IPAddress? remote, bool forwarded)
    {
        if (remote is null || forwarded)
        {
            return null;
        }

        var a = remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote;
        if (a.AddressFamily != AddressFamily.InterNetwork || !IsRfc1918(a))
        {
            return null;
        }

        var b = a.GetAddressBytes();
        return $"{b[0]}.{b[1]}.{b[2]}.0/24";
    }

    /// <summary>A home subnet the admin gave: empty (none), or a private IPv4 network from /8 to /30, normalised.</summary>
    internal static bool TryHomeSubnet(string text, out string subnet)
    {
        subnet = string.Empty;
        var t = text.Trim();
        if (t.Length == 0)
        {
            return true;
        }

        if (!IPNetwork.TryParse(t, out var network) || network.BaseAddress.AddressFamily != AddressFamily.InterNetwork
            || network.PrefixLength is < 8 or > 30 || !IsRfc1918(network.BaseAddress))
        {
            return false;
        }

        subnet = network.ToString();
        return true;
    }

    private static bool IsRfc1918(IPAddress a)
    {
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168);
    }

    private IActionResult Fail(int status, string code)
        => ErrorReply.Create(Response, UiText.Table, Request.Headers.AcceptLanguage, status, code);

    private async Task<(T? Body, IActionResult? Error)> ReadBodyAsync<T>(CancellationToken ct)
        where T : class
    {
        try
        {
            var body = await JsonSerializer.DeserializeAsync<T>(Request.Body, ReadOptions, ct).ConfigureAwait(false);
            return body is null ? (null, Fail(400, ApiCodes.BadRequest)) : (body, null);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return (null, Fail(400, ApiCodes.RequestTooLarge));
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException or InvalidOperationException or NotSupportedException)
        {
            return (null, Fail(400, ApiCodes.BadRequest));
        }
    }

    private async Task<IActionResult> Guard(Func<CancellationToken, Task<IActionResult>> work, [CallerMemberName] string action = "")
    {
        var ct = HttpContext.RequestAborted;
        try
        {
            return await work(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new EmptyResult();
        }
        catch (Exception e)
        {
            // The type only: an exception's text can carry anything.
            _logger.LogWarning("Trailhead's {Action} route failed unexpectedly ({ErrorType}).", action, e.GetType().Name);
            return Fail(500, ApiCodes.Internal);
        }
    }

    private sealed record AnswerRequest(string? Proxy, string? DockerSubnet, bool? FinishRouterLater, bool? AdminWarningSeen, string? ProxyAddress = null);

    private sealed record RemoveRequest(string[]? Keep, bool? DeleteCertificate);
}
