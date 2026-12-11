using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Trailhead.Configuration;

/// <summary>
/// Marks a setting that only Trailhead's own routes may change. Jellyfin's generic save
/// (<c>POST /Plugins/{id}/Configuration</c>) leaves these as they are, so there is one way to set each.
/// </summary>
[AttributeUsage(AttributeTargets.Property)]
internal sealed class TrailheadOwnedAttribute : Attribute
{
}

/// <summary>Trailhead's saved settings. Empty until the setup flow has run.</summary>
public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>The web address the certificate is for (a Dynu name). Empty until setup has claimed one.</summary>
    [TrailheadOwned]
    public string Hostname { get; set; } = string.Empty;

    /// <summary>The Dynu API key, sealed (a <c>cg1:</c> string). Never plain text; see Dns/DynuKey.cs.</summary>
    [TrailheadOwned]
    public string DynuKey { get; set; } = string.Empty;

    /// <summary>
    /// A name Trailhead is about to create on Dynu, written before the create goes out. If the answer is lost, this is
    /// how a later run knows the name may be Trailhead's. Empty when nothing is in doubt.
    /// </summary>
    [TrailheadOwned]
    public string PendingName { get; set; } = string.Empty;

    /// <summary>
    /// A name Trailhead itself made on the Dynu account, so Remove deletes only that and never a name the owner made.
    /// The undo journal takes this over when it exists.
    /// </summary>
    [TrailheadOwned]
    public string NameCreatedByTrailhead { get; set; } = string.Empty;

    /// <summary>
    /// The admin chose "Keep my proxy" (T31): Edge never starts, and Trailhead changes no router forward and no Jellyfin
    /// network setting (Trust my proxy's one Known-proxies entry aside, T40). Set by setup, cleared by Remove.
    /// </summary>
    [TrailheadOwned]
    public bool KeepMyProxy { get; set; }

    /// <summary>
    /// Trailhead asks check-host.net to connect to the name from outside (T9, T17). On by default since T53; this is
    /// the opt-out. The checker keeps a public report page with the name for every check, so it is used gently: setup's
    /// outside-check step, "Run checks now", and at most once a day from the health task.
    /// </summary>
    public bool OutsideCheckAllowed { get; set; } = true;

    /// <summary>
    /// "Open ports for Campground plugins without asking" (T10, T28). Off: each plugin's request waits for the admin on
    /// Trailhead's page. Set only through Trailhead's own route, so a generic save can't turn it on.
    /// </summary>
    [TrailheadOwned]
    public bool OpenPortsWithoutAsking { get; set; }

    /// <summary>Trailhead asks GitHub once a day whether Jellyfin has a newer release (T35, T49). The opt-out.</summary>
    public bool UpdateCheckAllowed { get; set; } = true;

    /// <summary>
    /// "Needs attention" items the admin dismissed (T51), each as <c>id:fingerprint</c>. An item comes back when its
    /// fingerprint changes (a new release, another admin without a password).
    /// </summary>
    [TrailheadOwned]
    public string[] Dismissed { get; set; } = Array.Empty<string>();

    /// <summary>The admin has seen the "your name is public" note once (T52); it isn't shown again.</summary>
    [TrailheadOwned]
    public bool PublicNoteSeen { get; set; }
}
