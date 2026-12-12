namespace Jellyfin.Plugin.Trailhead.Acme;

/// <summary>
/// Which Let's Encrypt a build talks to, and everything that goes with it: the directory, the profile, the root the
/// chain must end at and the data folder. One build asks one CA, chosen when it is compiled.
/// </summary>
/// <remarks>
/// Only the release workflow builds with <c>-p:TrailheadLetsEncrypt=production</c>, which defines
/// <c>TRAILHEAD_LE_PRODUCTION</c>. Everything else, the gate's Release build and every local or ts1 build included,
/// gets staging: production allows 5 failed validations per hostname per hour, and a test run can burn that. Keying
/// it to Debug vs Release was the obvious way and is wrong, because the gate and the test servers build Release.
/// </remarks>
internal sealed record LetsEncrypt(string Name, Uri Directory, string Profile, string Root, string Folder)
{
    /// <summary>
    /// Staging's stand-ins (spike T-S2, checked live): <c>classic</c> is listed by the staging directory too, and
    /// "(STAGING) Pretend Pear X1" cross-signs "(STAGING) Yonder Yam Root YR" the way ISRG Root X1 cross-signs Root YR.
    /// </summary>
    internal static LetsEncrypt Staging { get; } = new("staging", AcmeEndpoints.Staging, "classic", "(STAGING) Pretend Pear X1", "staging");

    /// <summary>
    /// <c>classic</c> is Let's Encrypt's default 90-day profile (letsencrypt.org/docs/profiles, read 2026-12-11).
    /// The RSA chain is leaf, Let's Encrypt YR1 or YR2, then Root YR cross-signed by ISRG Root X1, so the last
    /// certificate served is issued by "ISRG Root X1" (letsencrypt.org/certificates, read 2026-12-11). That is the
    /// root old TVs trust (T34), and the one the store checks for.
    /// </summary>
    internal static LetsEncrypt Production { get; } = new("production", AcmeEndpoints.Production, "classic", "ISRG Root X1", "production");

    /// <summary>The CA this build was compiled for.</summary>
    internal static LetsEncrypt ForThisBuild =>
#if TRAILHEAD_LE_PRODUCTION
        Production;
#else
        Staging;
#endif

    internal bool IsProduction => Directory == AcmeEndpoints.Production;
}
