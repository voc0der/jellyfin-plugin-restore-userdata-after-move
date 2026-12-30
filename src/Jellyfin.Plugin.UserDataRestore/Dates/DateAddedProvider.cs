using Jellyfin.Plugin.UserDataRestore.Core.Dates;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserDataRestore.Dates;

/// <summary>
/// Gives a moved or renamed item its old date added. Runs at the end of a
/// refresh, when the provider IDs are known and the save is still to come, so
/// that the date costs no write of its own.
/// </summary>
/// <param name="events">Does the reporting in log-only mode. Asking for it here is also what gets it built early enough.</param>
/// <param name="keeper">The memory and the matching rules.</param>
/// <param name="logger">The logger.</param>
public sealed class DateAddedProvider(DateAddedEvents events, DateKeeper keeper, ILogger<DateAddedProvider> logger) :
    ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, IHasItemChangeMonitor
{
    /// <inheritdoc />
    public string Name => "Original date added";

    /// <inheritdoc />
    public bool HasChanged(BaseItem item, IDirectoryService directoryService)
        => DateAddedEvents.Options.RestoreDateAdded && keeper.IsPending(item.Id);

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Apply(item));

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => Task.FromResult(Apply(item));

    private ItemUpdateType Apply(BaseItem item)
    {
        if (!DateAddedEvents.Options.RestoreDateAdded)
        {
            return ItemUpdateType.None;
        }

        try
        {
            if (ItemMapper.ToTracked(item) is { } tracked
                && keeper.FindOriginalDate(tracked, firstRefresh: item.DateLastRefreshed == DateTime.MinValue) is { } date)
            {
                if (DateAddedEvents.Options.DateAddedLogOnly)
                {
                    events.Report(new Restoration(tracked.Id, tracked.Path, tracked.DateCreated, date));
                    return ItemUpdateType.None;
                }

                logger.LogDebug("Giving {Path} back its date added, {To:u} instead of {From:u}", tracked.Path, date, tracked.DateCreated);
                item.DateCreated = date;
                return ItemUpdateType.MetadataImport;
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Jellyfin would count the refresh as failed and repeat it on every scan.
            logger.LogError(ex, "Could not restore the date added of {Path}", item.Path);
        }

        return ItemUpdateType.None;
    }
}
