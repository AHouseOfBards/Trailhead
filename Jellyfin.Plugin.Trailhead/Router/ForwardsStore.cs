using Campground.Shared.Storage;

namespace Jellyfin.Plugin.Trailhead.Router;

internal static class ForwardStates
{
    /// <summary>Written before the router is asked. If Jellyfin stops mid-way, this is how the next run finds it.</summary>
    internal const string Pending = "pending";

    /// <summary>The router said yes and the read-back (or a later renewal) matched.</summary>
    internal const string Active = "active";

    /// <summary>
    /// Still to close: a release was asked for (Remove, a revoked range, an add that couldn't be confirmed) and the
    /// router didn't finish it. Only ever released, never renewed or added again; a later map of the same port on the
    /// same router takes the record back.
    /// </summary>
    internal const string Closing = "closing";
}

/// <summary>
/// One router forward Trailhead made, or is about to make. Only forwards in this list are ever renewed or deleted
/// (Remove must release every forward); a mapping on the router that isn't here is never touched.
/// </summary>
/// <param name="InternalClient">The address the forward was pointed at, written before the router is asked.</param>
/// <param name="LeaseSeconds">The lease the router granted at the last add (read back), 0 for permanent.</param>
/// <param name="AddedAt">When the router last accepted an add for it: the start of the lease it is counting down.</param>
/// <param name="ConfirmedAt">When a read-back last showed it in place and pointing here.</param>
/// <param name="Router">The router it was made on (<see cref="IgdDevice.Identity"/>). Null in records written before
/// Trailhead kept it.</param>
/// <param name="MovedFrom">The internal port the router may still send it to, while it is being moved to
/// <paramref name="InternalPort"/> (Edge had to take another port). Written before the router is asked, so a mapping
/// left on the old port is still known as ours, renewed into the new one, and released by Remove.</param>
internal sealed record ForwardRecord(
    string Id,
    string Owner,
    string Protocol,
    int ExternalPort,
    int InternalPort,
    string InternalClient,
    string State,
    int LeaseSeconds,
    DateTimeOffset RecordedAt,
    DateTimeOffset? AddedAt,
    DateTimeOffset? ConfirmedAt,
    string? Router = null,
    int? MovedFrom = null);

internal sealed class ForwardsFile
{
    public List<ForwardRecord> Forwards { get; set; } = new();
}

/// <summary>The recorded-forwards list, on disk with <see cref="AtomicJsonFile"/> so it is never half-written.</summary>
internal sealed class ForwardsStore
{
    private readonly AtomicJsonFile _file;

    internal ForwardsStore(string path) => _file = new AtomicJsonFile(path);

    internal string FilePath => _file.FilePath;

    internal IReadOnlyList<ForwardRecord> Load() => _file.Load<ForwardsFile>()?.Forwards ?? new List<ForwardRecord>();

    internal void Put(ForwardRecord record)
    {
        var all = Load().Where(r => r.Id != record.Id).ToList();
        all.Add(record);
        _file.Save(new ForwardsFile { Forwards = all });
    }

    internal void Remove(string id)
    {
        var all = Load().ToList();
        if (all.RemoveAll(r => r.Id == id) > 0)
        {
            _file.Save(new ForwardsFile { Forwards = all });
        }
    }
}
