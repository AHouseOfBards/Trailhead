using System.Globalization;
using System.Runtime.CompilerServices;
using Jellyfin.Plugin.Trailhead.Edge;
using Jellyfin.Plugin.Trailhead.Health;
using MediaBrowser.Common.Api;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.Trailhead.Api;

/// <summary>
/// The health report and the phone test, for the status page. Admin only, on the class, like the setup routes. The
/// phone test's own answer is on Edge's listener (<c>/.trailhead/phone/{token}</c>), not here: Trailhead adds no
/// anonymous Jellyfin route for it.
/// </summary>
[ApiController]
[Route("Trailhead")]
[Authorize(Policy = Policies.RequiresElevation)]
public class HealthController : ControllerBase
{
    private readonly HealthServices _health;
    private readonly PhoneTest _phone;
    private readonly ILogger<HealthController> _logger;

    public HealthController(HealthServices health, ILogger<HealthController> logger)
    {
        _health = health;
        _phone = health.Phone;
        _logger = logger;
    }

    /// <summary>The last health report, and whether it is over an hour old.</summary>
    [HttpGet("health")]
    public Task<IActionResult> GetHealth()
        => Guard(_ =>
        {
            var service = _health.Health;
            var report = service.Last;
            return Task.FromResult<IActionResult>(Ok(new { Report = report, Stale = service.IsStale(report), Running = service.IsRunning }));
        });

    /// <summary>Runs the health check now (or waits for the one already running) and answers its report.</summary>
    [HttpPost("health/run")]
    public Task<IActionResult> RunHealth()
        => Guard(async ct =>
        {
            var service = _health.Health;
            var report = await service.RunAsync(ct, askOutside: true).ConfigureAwait(false);
            return Ok(new { Report = report, Stale = false });
        });

    /// <summary>Makes a new phone-test link (the one before stops working).</summary>
    [HttpPost("phone-test")]
    public Task<IActionResult> CreatePhoneTest()
        => Guard(_ =>
        {
            var service = _health.Health;
            var host = service.Hostname();
            if (host.Length == 0)
            {
                return Task.FromResult(Fail(409, ApiCodes.NotSetUp));
            }

            // During the one 10443 try the link goes to that port, so a pass proves the port and not 443 again.
            var port = TrialPort() ?? service.ExternalPort();
            var token = _phone.CreateAt(Origin(host, port));
            Response.Headers.CacheControl = "no-store";
            return Task.FromResult<IActionResult>(Ok(new { token.Url, token.ExpiresAt }));
        });

    /// <summary>Where the phone test is.</summary>
    [HttpGet("phone-test")]
    public Task<IActionResult> GetPhoneTest()
        => Guard(_ =>
        {
            // The live link too, so a page opened later can show it again. Admin only, like POST, which returns it anyway.
            var s = _phone.State;
            return Task.FromResult<IActionResult>(Ok(new { s.Status, s.ExpiresAt, s.HitAt, s.Family, s.Port, Url = _phone.CurrentUrl }));
        });

    /// <summary>The live phone-test link as a QR code (SVG). 404 once it is used up or expired.</summary>
    [HttpGet("phone-test/qr")]
    public Task<IActionResult> GetPhoneTestQr()
        => Guard(_ => Task.FromResult(_phone.CurrentUrl is { } url ? Svg(url) : Fail(404, ApiCodes.NoTestLink)));

    /// <summary>The server's domain name as a QR code (SVG), for the status page.</summary>
    [HttpGet("address/qr")]
    public Task<IActionResult> GetAddressQr()
        => Guard(_ =>
        {
            var service = _health.Health;
            var host = service.Hostname();
            return Task.FromResult(host.Length == 0 ? Fail(409, ApiCodes.NotSetUp) : Svg(Origin(host, service.ExternalPort())));
        });

    private static string Origin(string host, int port)
        => "https://" + host + (port == 443 ? string.Empty : ":" + port.ToString(CultureInfo.InvariantCulture));

    // Only text the server made goes in, never a caller's: this isn't a QR service. The SVG is served as an image the
    // page shows through <img>, where no script in it could run anyway; the headers say so twice.
    private IActionResult Svg(string text)
    {
        Response.Headers.CacheControl = "no-store";
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'";
        return Content(Wizard.QrSvg.Render(text), "image/svg+xml");
    }

    // Looked up, not injected, as GET setup does: the phone test works on a host without the runner.
    private int? TrialPort()
    {
        try
        {
            return HttpContext.RequestServices.GetService(typeof(Wizard.WizardServices)) is Wizard.WizardServices wizard ? wizard.Runner.TrialPort : null;
        }
        catch (Exception e)
        {
            _logger.LogInformation("Trailhead's phone test couldn't read the runner ({Error}).", e.GetType().Name);
            return null;
        }
    }

    private IActionResult Fail(int status, string code)
        => ErrorReply.Create(Response, UiText.Table, Request.Headers.AcceptLanguage, status, code);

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
}
