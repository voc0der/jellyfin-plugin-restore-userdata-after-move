using Jellyfin.Database.Implementations;
using Jellyfin.Plugin.UserDataRestore.Core.Dates;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserDataRestore.Dates;

/// <summary>
/// Keeps the date added of an item whose file was replaced under the same name.
/// </summary>
/// <remarks>
/// Jellyfin sets the new file's creation date on the item as a refresh begins,
/// and saves it as the refresh ends. In between, the database still has the old
/// one. Running before the other providers, and on locked items too, is what
/// the two marker interfaces are for.
/// </remarks>
/// <param name="dbFactory">Hands out the server's own database context.</param>
/// <param name="logger">The logger.</param>
public sealed class DateGuardProvider(IDbContextFactory<JellyfinDbContext> dbFactory, ILogger<DateGuardProvider> logger) :
    ICustomMetadataProvider<Movie>, ICustomMetadataProvider<Episode>, IPreRefreshProvider, IForcedProvider
{
    /// <inheritdoc />
    public string Name => "Original date added (replaced files)";

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Movie item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => KeepAsync(item, cancellationToken);

    /// <inheritdoc />
    public Task<ItemUpdateType> FetchAsync(Episode item, MetadataRefreshOptions options, CancellationToken cancellationToken)
        => KeepAsync(item, cancellationToken);

    private async Task<ItemUpdateType> KeepAsync(BaseItem item, CancellationToken cancellationToken)
    {
        // An item on its first refresh was saved a moment ago with the date it has.
        if (!DateAddedEvents.Options.RestoreDateAdded || item.DateLastRefreshed == DateTime.MinValue)
        {
            return ItemUpdateType.None;
        }

        try
        {
            if (await StoredDateAsync(item.Id, cancellationToken).ConfigureAwait(false) is not { } date
                || ItemMapper.AsUtc(item.DateCreated) - date <= DateKeeper.Slack)
            {
                return ItemUpdateType.None;
            }

            if (DateAddedEvents.Options.DateAddedLogOnly)
            {
                logger.LogInformation(
                    "Log only: {Path} was replaced and would keep its date added, {To:u} instead of {From:u}",
                    item.Path,
                    date,
                    item.DateCreated);
                return ItemUpdateType.None;
            }

            logger.LogDebug("{Path} was replaced and keeps its date added, {To:u} instead of {From:u}", item.Path, date, item.DateCreated);
            item.DateCreated = date;
            return ItemUpdateType.MetadataImport;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            // Jellyfin would count the refresh as failed and repeat it on every scan.
            logger.LogError(ex, "Could not check the date added of {Path}", item.Path);
            return ItemUpdateType.None;
        }
    }

    private async Task<DateTime?> StoredDateAsync(Guid id, CancellationToken cancellationToken)
    {
        var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        await using (db.ConfigureAwait(false))
        {
            var stored = await db.BaseItems.AsNoTracking()
                .Where(row => row.Id == id)
                .Select(row => row.DateCreated)
                .FirstOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);
            return stored is { } date ? ItemMapper.AsUtc(date) : null;
        }
    }
}
