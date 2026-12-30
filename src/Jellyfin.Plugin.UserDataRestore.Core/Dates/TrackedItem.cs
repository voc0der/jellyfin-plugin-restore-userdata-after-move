namespace Jellyfin.Plugin.UserDataRestore.Core.Dates;

/// <summary>What a tracked item is. Movies match only movies, and episodes only episodes.</summary>
public enum TrackedKind
{
    /// <summary>A movie.</summary>
    Movie,

    /// <summary>An episode.</summary>
    Episode,
}

/// <summary>
/// The values the matching rules read, copied out of a Jellyfin item so that
/// remembering one never keeps the item itself alive.
/// </summary>
public sealed record TrackedItem
{
    /// <summary>Gets the Jellyfin item ID.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets what the item is.</summary>
    public required TrackedKind Kind { get; init; }

    /// <summary>Gets the path of the media.</summary>
    public required string Path { get; init; }

    /// <summary>Gets a value indicating whether the path is a disc folder, which has no extension to ignore.</summary>
    public bool IsFolder { get; init; }

    /// <summary>Gets the date added, in UTC.</summary>
    public required DateTime DateCreated { get; init; }

    /// <summary>Gets the provider IDs: a movie's own, and for an episode those of its series.</summary>
    public IReadOnlyDictionary<string, string> ProviderIds { get; init; } = new Dictionary<string, string>();

    /// <summary>Gets the season number of an episode.</summary>
    public int? Season { get; init; }

    /// <summary>Gets the episode number of an episode.</summary>
    public int? Episode { get; init; }

    /// <summary>Gets the folder of an episode's series, or null when it is not known.</summary>
    public string? SeriesPath { get; init; }

    /// <summary>Gets the primary version this item is an alternate version of, if it is one.</summary>
    public Guid? VersionOf { get; init; }

    /// <summary>Gets the ID shared by every version of one title.</summary>
    internal Guid Group => VersionOf ?? Id;
}

/// <summary>A date the plugin wants to put back on an item.</summary>
/// <param name="Id">The item.</param>
/// <param name="Path">Its path.</param>
/// <param name="From">The date it has.</param>
/// <param name="To">The date it had before.</param>
public sealed record Restoration(Guid Id, string Path, DateTime From, DateTime To);
