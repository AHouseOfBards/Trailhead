using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Campground.Shared.Contracts;
using Campground.Shared.Registry;
using Jellyfin.Plugin.Trailhead.Ports;
using Jellyfin.Plugin.Trailhead.Settings;
using Jellyfin.Plugin.Trailhead.Wizard;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Api;

/// <summary>
/// The status page's extra routes: plugins' ports (ports.v1), the "Needs attention" box and its fix buttons, the router
/// guide, the opt-outs, the restart button and the diagnostics download. Admin only on the class, like the others.
/// </summary>
[ApiController]
[Route("Trailhead")]
[Authorize(Policy = Policies.RequiresElevation)]
public class ExtrasController : ControllerBase
{
    private const int MaxBodyBytes = 4096;

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly WizardServices _wizard;
    private readonly PortsServices _ports;
    private readonly ILogger<ExtrasController> _logger;

    public ExtrasController(WizardServices wizard, PortsServices ports, ILogger<ExtrasController> logger)
    {
        _wizard = wizard;
        _ports = ports;
        _logger = logger;
    }

    /// <summary>The status page's data, with Bonfire's PIN-login answer when Bonfire is installed.</summary>
    [HttpGet("status")]
    public Task<IActionResult> GetStatus()
        => Guard(async ct =>
        {
            ForwardedHeaderWatch.Shared.Arm();
            var pin = await WizardServices.BonfirePinLoginAsync(
                () => PluginRegistry.IsInstalled(PluginIds.Bonfire),
                c => HouseholdClient.GetSignInPolicyAsync(null, c),
                ct).ConfigureAwait(false);
            return Ok(_wizard.Status(pin));
        });

    /// <summary>Plugins' port requests and the toggle.</summary>
    [HttpGet("ports")]
    public Task<IActionResult> GetPorts()
        => Guard(_ => Task.FromResult<IActionResult>(Ok(PortsView())));

    [HttpPost("ports/approve")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Approve()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<KeyRequest>(ct).ConfigureAwait(false);
            if (body?.Key is not { Length: > 0 } key)
            {
                return bad ?? Fail(400, ApiCodes.BadRequest);
            }

            // Not the request's token: a range half opened because the page closed is the worse end.
            var (grant, refused) = await _ports.Broker.ApproveAsync(key, CancellationToken.None).ConfigureAwait(false);
            return grant is null ? Fail(404, ApiCodes.NotFound) : Ok(new { Refused = refused, Ports = PortsView() });
        });

    [HttpPost("ports/revoke")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Revoke()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<KeyRequest>(ct).ConfigureAwait(false);
            if (body?.Key is not { Length: > 0 } key)
            {
                return bad ?? Fail(400, ApiCodes.BadRequest);
            }

            var grant = await _ports.Broker.RevokeAsync(key, CancellationToken.None).ConfigureAwait(false);
            return grant is null ? Fail(404, ApiCodes.NotFound) : Ok(PortsView());
        });

    /// <summary>"Open ports for Campground plugins without asking".</summary>
    [HttpPost("ports/auto")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Auto()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<ToggleRequest>(ct).ConfigureAwait(false);
            if (body?.Enabled is not { } on)
            {
                return bad ?? Fail(400, ApiCodes.BadRequest);
            }

            _ports.Broker.SetAutoApprove(on);
            return Ok(PortsView());
        });

    /// <summary>"Close these": the old forwards of Jellyfin's own ports the check listed.</summary>
    [HttpPost("router/close-old")]
    public Task<IActionResult> CloseOld()
        => Guard(async _ =>
        {
            if (_wizard.Runner.IsRunning)
            {
                return Fail(409, ApiCodes.SetupRunning);
            }

            var results = await _wizard.CloseOldForwardsAsync(CancellationToken.None).ConfigureAwait(false);
            return Ok(new { Results = results });
        });

    /// <summary>Retry for "Remote access stopped: Trailhead had to move to port N".</summary>
    [HttpPost("router/follow-edge")]
    public Task<IActionResult> FollowEdge()
        => Guard(async _ =>
        {
            if (_wizard.Runner.IsRunning)
            {
                return Fail(409, ApiCodes.SetupRunning);
            }

            if (_wizard.FirewallPrompting)
            {
                return Fail(409, ApiCodes.PromptOpen);
            }

            // Not the request's token: a forward deleted and not yet added again is the worse end.
            var result = await _wizard.FollowEdgeAsync(CancellationToken.None).ConfigureAwait(false);
            var firewall = result.Firewall.FirstOrDefault(f => f.Outcome is not (Network.FirewallOutcome.Added or Network.FirewallOutcome.NothingNeeded or Network.FirewallOutcome.AlreadyOpen));
            return Ok(new
            {
                Router = result.Forwards.Where(r => r.Record.Owner == Router.RouterMapper.TrailheadOwner).Select(r => new { Port = r.Record.ExternalPort, Outcome = r.Outcome.ToString(), r.Fault }).ToList(),
                Firewall = firewall is null ? null : new { Outcome = firewall.Outcome.ToString(), firewall.Steps, firewall.Command },
                MovedTo = _wizard.EdgeMovedTo(),
            });
        });

    /// <summary>"Try again" for router forwards still to close (a Remove or a closed range the router didn't finish).</summary>
    [HttpPost("router/close-left")]
    public Task<IActionResult> CloseLeft()
        => Guard(async _ =>
        {
            if (_wizard.Runner.IsRunning)
            {
                return Fail(409, ApiCodes.SetupRunning);
            }

            // Not the request's token: a release cut off part way is the worse end.
            var reports = await _wizard.CloseLeftForwardsAsync(CancellationToken.None).ConfigureAwait(false);
            return Ok(new
            {
                Results = reports.Select(r => new { Port = r.Record.ExternalPort, r.Record.Protocol, Outcome = r.Outcome.ToString() }).ToList(),
                Left = reports.Count(r => r.Outcome is not (Router.ForwardOutcome.Released or Router.ForwardOutcome.LeftAlone)),
            });
        });

    /// <summary>Trust my proxy, from the status page.</summary>
    [HttpPost("proxy/trust")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> TrustProxy()
        => Guard(async ct =>
        {
            // The body names the address the button showed. Jellyfin trusts only that one, and only while the check
            // still offers it: a press must never trust an address the admin didn't see.
            var (body, bad) = await ReadBodyAsync<TrustRequest>(ct).ConfigureAwait(false);
            if (body?.Address is not { Length: > 0 } text || !IPAddress.TryParse(text, out var confirmed))
            {
                return bad ?? Fail(400, ApiCodes.BadRequest);
            }

            if (_wizard.Runner.IsRunning)
            {
                return Fail(409, ApiCodes.SetupRunning);
            }

            if (_wizard.Runner.OfferedProxy() is not { } offered)
            {
                return Fail(404, ApiCodes.NotFound);
            }

            if (!offered.Equals(confirmed))
            {
                return Fail(409, ApiCodes.ProxyChanged);
            }

            var result = await _wizard.Runner.TrustProxyAsync(confirmed, ct).ConfigureAwait(false);
            if (result is null)
            {
                return Fail(404, ApiCodes.NotFound);
            }

            return result.Outcome == SettingOutcome.Failed ? Fail(500, ApiCodes.SaveFailed) : Ok(new { Outcome = result.Outcome.ToString() });
        });

    /// <summary>Restarts Jellyfin for a saved setting that waits for it. Only on the admin's press.</summary>
    [HttpPost("restart")]
    public Task<IActionResult> Restart()
        => Guard(_ =>
        {
            if (_wizard.Runner.IsRunning)
            {
                return Task.FromResult(Fail(409, ApiCodes.SetupRunning));
            }

            return Task.FromResult<IActionResult>(Ok(new { Restarting = _wizard.Restart() }));
        });

    /// <summary>Dismisses one "Needs attention" item at its current fingerprint.</summary>
    [HttpPost("attention/dismiss")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Dismiss()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<DismissRequest>(ct).ConfigureAwait(false);
            if (body?.Id is not { Length: > 0 and <= 40 } id || body.Fingerprint is not { Length: > 0 and <= 40 } fingerprint
                || !id.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') || !fingerprint.All(c => char.IsAsciiLetterOrDigit(c) || c == '.'))
            {
                return bad ?? Fail(400, ApiCodes.BadRequest);
            }

            ConfigGate.Update(c => c.Dismissed = Attention.Dismiss(c.Dismissed, id, fingerprint));
            return Ok(new { Dismissed = true });
        });

    /// <summary>The "your name is public" note has been seen; it isn't shown again.</summary>
    [HttpPost("status/public-note-seen")]
    public Task<IActionResult> PublicNoteSeen()
        => Guard(_ =>
        {
            ConfigGate.Update(c => c.PublicNoteSeen = true);
            return Task.FromResult<IActionResult>(Ok(new { Seen = true }));
        });

    /// <summary>The two opt-outs: the outside checker and the Jellyfin update check.</summary>
    [HttpPost("settings/checks")]
    [RequestSizeLimit(MaxBodyBytes)]
    public Task<IActionResult> Checks()
        => Guard(async ct =>
        {
            var (body, bad) = await ReadBodyAsync<ChecksRequest>(ct).ConfigureAwait(false);
            if (body is null || (body.OutsideCheckAllowed is null && body.UpdateCheckAllowed is null))
            {
                return bad ?? Fail(400, ApiCodes.BadRequest);
            }

            var config = ConfigGate.Update(c =>
            {
                if (body.OutsideCheckAllowed is { } outside)
                {
                    c.OutsideCheckAllowed = outside;
                }

                if (body.UpdateCheckAllowed is { } update)
                {
                    c.UpdateCheckAllowed = update;
                }
            });
            return Ok(new { config.OutsideCheckAllowed, config.UpdateCheckAllowed });
        });

    /// <summary>The router guide, matched or picked.</summary>
    [HttpGet("router/guide")]
    public Task<IActionResult> Guide([FromQuery] string? key)
        => Guard(async ct =>
        {
            if (key is { Length: > 40 })
            {
                return Fail(400, ApiCodes.BadRequest);
            }

            return Ok(await _wizard.RouterGuideAsync(key, ct).ConfigureAwait(false));
        });

    /// <summary>"Download diagnostics". <c>addresses=true</c> leaves the name and public addresses in.</summary>
    [HttpGet("diagnostics")]
    public Task<IActionResult> Diagnostics([FromQuery] bool addresses = false)
        => Guard(_ =>
        {
            var zip = _wizard.Diagnostics(addresses);
            Response.Headers.CacheControl = "no-store";
            Response.Headers.XContentTypeOptions = "nosniff";
            return Task.FromResult<IActionResult>(File(zip, "application/zip", "trailhead-diagnostics.zip"));
        });

    private object PortsView()
    {
        var broker = _ports.Broker;
        return new
        {
            AutoApprove = broker.AutoApprove,
            Grants = broker.Grants().Select(g => new
            {
                g.Key,
                g.PluginId,
                g.Purpose,
                g.Protocol,
                g.FirstPort,
                g.LastPort,
                g.State,
                g.Open,
                g.Outcome,
                g.Command,
                g.Steps,
                g.NeedsRouterForward,
                g.NeedsHostFirewall,
                g.Closing,
            }).ToList(),
        };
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

    private sealed record KeyRequest(string? Key);

    private sealed record TrustRequest(string? Address);

    private sealed record ToggleRequest(bool? Enabled);

    private sealed record DismissRequest(string? Id, string? Fingerprint);

    private sealed record ChecksRequest(bool? OutsideCheckAllowed, bool? UpdateCheckAllowed);
}
