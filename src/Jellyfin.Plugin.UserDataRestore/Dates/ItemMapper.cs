using Jellyfin.Plugin.UserDataRestore.Core.Dates;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Model.Entities;

namespace Jellyfin.Plugin.UserDataRestore.Dates;

/// <summary>Copies what the matching rules need out of a Jellyfin item.</summary>
internal static class ItemMapper
{
    /// <summary>
    /// Maps a movie or an episode that has a file of its own.
    /// </summary>
    /// <remarks>
    /// The placeholder Jellyfin keeps for an episode that is missing has no file,
    /// and its date says when the episode was listed. Taking that for the date of
    /// the file that fills the gap would make a new episode look old.
    /// </remarks>
    /// <param name="item">The item.</param>
    /// <param name="series">The series of an episode, when the item can no longer look it up.</param>
    /// <returns>The copy, or null for anything whose date is not kept.</returns>
    public static TrackedItem? ToTracked(BaseItem item, Series? series = null)
    {
        if (item is not (Movie or Episode)
            || item is not Video video
            || string.IsNullOrEmpty(item.Path)
            || item.IsVirtualItem
            || item.ExtraType.HasValue)
        {
            return null;
        }

        var episode = item as Episode;
        series ??= episode?.Series;
        return new TrackedItem
        {
            Id = item.Id,
            Kind = episode is null ? TrackedKind.Movie : TrackedKind.Episode,
            Path = item.Path,
            IsFolder = video.VideoType is VideoType.Dvd or VideoType.BluRay,
            DateCreated = AsUtc(item.DateCreated),
            ProviderIds = IdsOf(episode is null ? item : series),
            SeriesPath = series?.Path,
            Season = episode?.ParentIndexNumber,
            Episode = episode?.IndexNumber,
            VersionOf = video.PrimaryVersionId,
        };
    }

    /// <summary>Copies the provider IDs of an item that may not be there.</summary>
    /// <param name="item">The item.</param>
    /// <returns>Its provider IDs.</returns>
    public static Dictionary<string, string> IdsOf(BaseItem? item)
        => item is null ? [] : new(item.ProviderIds, StringComparer.OrdinalIgnoreCase);

    /// <summary>Jellyfin stores every date in UTC, whatever a value read back says about itself.</summary>
    /// <param name="date">The date.</param>
    /// <returns>The same moment, marked as UTC.</returns>
    public static DateTime AsUtc(DateTime date)
        => date.Kind == DateTimeKind.Local ? date.ToUniversalTime() : DateTime.SpecifyKind(date, DateTimeKind.Utc);
}
