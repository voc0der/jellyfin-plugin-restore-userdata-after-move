using Jellyfin.Database.Implementations;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.EntityFrameworkCore;

namespace Jellyfin.Plugin.DateProbe;

/// <summary>The hook the real provider would use: just before the save.</summary>
public class LateProvider(Recorder recorder) :
    ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, IHasItemChangeMonitor
{
    public string Name => "Date probe (late)";

    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
    {
        recorder.Write("HasChanged", item, null, null);
        return false;
    }

    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Apply(item, options));

    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Apply(item, options));

    private ItemUpdateType Apply(BaseItem item, MetadataRefreshOptions options)
    {
        var requested = recorder.RequestedDate(item);
        recorder.Write("Fetch", item, null, n =>
        {
            n["mode"] = options.MetadataRefreshMode.ToString();
            n["replaceAll"] = options.ReplaceAllMetadata;
            n["setting"] = requested?.ToString("O");
        });

        if (requested is { } date && item.DateCreated != date)
        {
            item.DateCreated = date;
            return ItemUpdateType.MetadataImport;
        }

        return ItemUpdateType.None;
    }
}

/// <summary>The hook for a file replaced under the same name.</summary>
public class EarlyProvider(Recorder recorder, IDbContextFactory<JellyfinDbContext> dbFactory) :
    ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, IPreRefreshProvider, IForcedProvider
{
    public string Name => "Date probe (early)";

    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Look(item, options, cancellationToken);

    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Look(item, options, cancellationToken);

    private async Task<ItemUpdateType> Look(BaseItem item, MetadataRefreshOptions options, CancellationToken cancellationToken)
    {
        await using var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        var stored = await db.BaseItems.AsNoTracking()
            .Where(i => i.Id == item.Id)
            .Select(i => i.DateCreated)
            .FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);

        recorder.Write("PreRefresh", item, null, n =>
        {
            n["stored"] = stored?.ToString("O");
            n["storedKind"] = stored?.Kind.ToString();
            n["mode"] = options.MetadataRefreshMode.ToString();
        });

        return ItemUpdateType.None;
    }
}
