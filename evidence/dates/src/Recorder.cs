using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Tasks;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.DateProbe;

/// <summary>
/// Subscribes in its constructor, as the design has it, and writes one JSON line
/// per hook. Files come from the environment so that the driver owns them.
/// </summary>
public class Recorder
{
    private readonly string _log = Environment.GetEnvironmentVariable("DATEPROBE_LOG")!;
    private readonly string _control = Environment.GetEnvironmentVariable("DATEPROBE_CONTROL")!;
    private readonly Lock _gate = new();
    private int _sequence;

    public Recorder(ILibraryManager libraryManager)
    {
        libraryManager.ItemAdded += (_, e) => Write("ItemAdded", e.Item, e.Parent, null);
        libraryManager.ItemRemoved += (_, e) => Write("ItemRemoved", e.Item, e.Parent, null);
        libraryManager.ItemUpdated += (_, e) => Write("ItemUpdated", e.Item, e.Parent, n => n["reason"] = e.UpdateReason.ToString());
        Write("Subscribed", null, null, null);
    }

    /// <summary>The date the control file asks to be set on this path, if any.</summary>
    public DateTime? RequestedDate(BaseItem item)
    {
        if (!File.Exists(_control) || item.Path is null)
        {
            return null;
        }

        foreach (var line in File.ReadAllLines(_control))
        {
            var parts = line.Split('|');
            if (parts.Length == 2 && item.Path.EndsWith(parts[0], StringComparison.Ordinal))
            {
                return DateTime.Parse(parts[1], null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime();
            }
        }

        return null;
    }

    public void Write(string hook, BaseItem? item, BaseItem? parent, Action<JsonObject>? more)
    {
        if (item is not null and not Video and not Series and not Season)
        {
            return;
        }

        var node = new JsonObject { ["hook"] = hook, ["thread"] = Environment.CurrentManagedThreadId };
        if (item is not null)
        {
            node["type"] = item.GetType().Name;
            node["id"] = item.Id.ToString("N");
            node["path"] = item.Path;
            node["date"] = item.DateCreated.ToString("O");
            node["dateKind"] = item.DateCreated.Kind.ToString();
            node["firstRefresh"] = item.DateLastRefreshed == DateTime.MinValue;
            node["ids"] = Ids(item);
            node["locked"] = item.IsLocked;
        }

        if (item is Video video)
        {
            node["primaryVersionId"] = video.PrimaryVersionId?.ToString("N");
            node["ownerId"] = video.OwnerId.ToString("N");
        }

        if (item is Episode episode)
        {
            node["season"] = episode.ParentIndexNumber;
            node["episode"] = episode.IndexNumber;
            node["seriesId"] = episode.SeriesId.ToString("N");
            node["series"] = episode.Series is { } series ? Ids(series) : null;
        }

        if (parent is not null)
        {
            node["parentType"] = parent.GetType().Name;
            node["parentPath"] = parent.Path;
            node["parentIds"] = Ids(parent);
        }

        more?.Invoke(node);

        lock (_gate)
        {
            node["seq"] = ++_sequence;
            node["at"] = DateTime.UtcNow.ToString("O");
            File.AppendAllText(_log, node.ToJsonString() + "\n");
        }
    }

    private static JsonNode Ids(BaseItem item) => JsonSerializer.SerializeToNode(item.ProviderIds)!;
}

/// <summary>
/// Reads the dates back through the server's own context. Opening the database
/// file from outside would truncate the WAL under a running server.
/// </summary>
public class DumpTask(IDbContextFactory<JellyfinDbContext> dbFactory, Recorder recorder) : IScheduledTask
{
    public string Name => "Date probe dump";

    public string Key => "DateProbeDump";

    public string Description => "Writes every stored date to the probe's dump file.";

    public string Category => "Diagnostics";

    public IEnumerable<TaskTriggerInfo> GetDefaultTriggers() => [];

    public async Task ExecuteAsync(IProgress<double> progress, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(recorder);
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var rows = await db.BaseItems.AsNoTracking()
            .Where(i => i.Path != null)
            .Select(i => new { i.Id, i.Type, i.Path, i.DateCreated, i.PrimaryVersionId, i.OwnerId })
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var target = Environment.GetEnvironmentVariable("DATEPROBE_DUMP")!;
        await File.WriteAllTextAsync(target, JsonSerializer.Serialize(rows), cancellationToken).ConfigureAwait(false);
    }
}
