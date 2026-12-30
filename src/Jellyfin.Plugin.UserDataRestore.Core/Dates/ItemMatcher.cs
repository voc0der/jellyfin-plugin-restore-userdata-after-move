using System.Globalization;

namespace Jellyfin.Plugin.UserDataRestore.Core.Dates;

/// <summary>What says that two items are the same title, from the weakest to the strongest.</summary>
internal enum Fit
{
    /// <summary>Nothing, or something speaks against it.</summary>
    None,

    /// <summary>The title's own folder has the same name, and the file the same place in it.</summary>
    Place,

    /// <summary>The whole path is the same apart from the extension.</summary>
    Path,

    /// <summary>A provider ID.</summary>
    Identity,
}

/// <summary>
/// Decides whether a removed item and a new one are the same title. Holds no
/// state, so every rule here can be read and tested on its own.
/// </summary>
internal sealed class ItemMatcher(StringComparison pathComparison)
{
    private static readonly char[] Separators = ['/', '\\'];

    // A collection ID names the box set, so two different movies share it.
    private static readonly HashSet<string> NotIdentity = new(StringComparer.OrdinalIgnoreCase) { "TmdbCollection" };

    /// <summary>
    /// Every key under which another item could be found to match this one. Two
    /// items that share no key cannot match; two that share one still have to
    /// pass <see cref="Compare"/>.
    /// </summary>
    public IEnumerable<string> KeysOf(TrackedItem item)
    {
        // Two movies with the same path have the same place too. An episode may
        // have come without its series, and then the path is all there is.
        var place = PlaceOf(item);
        if (place is not null)
        {
            yield return $"{item.Kind}|place|{Folded(place)}";
        }

        if (place is null || item.Kind == TrackedKind.Episode)
        {
            yield return $"{item.Kind}|path|{Folded(Stem(item))}";
        }

        if (item.Kind == TrackedKind.Episode && (item.Season is null || item.Episode is null))
        {
            yield break;
        }

        foreach (var (provider, value) in Identity(item))
        {
            yield return string.Create(
                CultureInfo.InvariantCulture,
                $"{item.Kind}|{provider}|{value}|{item.Season}|{item.Episode}").ToUpperInvariant();
        }
    }

    /// <summary>
    /// At least one provider ID agrees, or the file is in the same place. One
    /// provider ID that disagrees rules the match out.
    /// </summary>
    public Fit Compare(TrackedItem removed, TrackedItem added)
    {
        if (removed.Kind != added.Kind || Contradicts(removed.Season, added.Season) || Contradicts(removed.Episode, added.Episode))
        {
            return Fit.None;
        }

        var agrees = false;
        foreach (var (provider, value) in Identity(removed))
        {
            foreach (var (otherProvider, otherValue) in Identity(added))
            {
                if (!string.Equals(provider, otherProvider, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!string.Equals(value, otherValue, StringComparison.OrdinalIgnoreCase))
                {
                    return Fit.None;
                }

                agrees = true;
            }
        }

        // A series ID says which show, and it takes the numbers to say which episode.
        var numbered = removed.Kind == TrackedKind.Movie || (removed.Season is not null && removed.Episode is not null
            && removed.Season == added.Season && removed.Episode == added.Episode);
        if (agrees && numbered)
        {
            return Fit.Identity;
        }

        // Without them, the place in the folder of the show does. Jellyfin drops the
        // number of an episode no provider knows when all metadata is replaced.
        var fit = string.Equals(Stem(removed), Stem(added), pathComparison) ? Fit.Path
            : PlaceOf(removed) is { } place && string.Equals(place, PlaceOf(added), pathComparison) ? Fit.Place
            : Fit.None;
        return agrees && fit != Fit.None ? Fit.Identity : fit;
    }

    /// <summary>
    /// How much of two paths is the same, counted from the file name up and then
    /// from the root down. Tells apart several old copies of one title: a move
    /// keeps the end of a path, and a rename keeps its start.
    /// </summary>
    public (int End, int Start) Likeness(TrackedItem one, TrackedItem other)
    {
        var left = Stem(one).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var right = Stem(other).Split(Separators, StringSplitOptions.RemoveEmptyEntries);
        var shortest = Math.Min(left.Length, right.Length);

        var end = 0;
        while (end < shortest && string.Equals(left[^(end + 1)], right[^(end + 1)], pathComparison))
        {
            end++;
        }

        var start = 0;
        while (start < shortest && string.Equals(left[start], right[start], pathComparison))
        {
            start++;
        }

        return (end, start);
    }

    private static bool Contradicts(int? one, int? other) => one is not null && other is not null && one != other;

    private static IEnumerable<KeyValuePair<string, string>> Identity(TrackedItem item)
        => item.ProviderIds.Where(id => !string.IsNullOrWhiteSpace(id.Value) && !NotIdentity.Contains(id.Key));

    /// <summary>
    /// The title's own folder and the path inside it, which is what a move from
    /// one drive to another leaves alone. For a movie that is the last two parts
    /// of the path, and for an episode everything from the folder of its series on.
    /// </summary>
    private string? PlaceOf(TrackedItem item)
    {
        var stem = Stem(item);
        if (item.Kind == TrackedKind.Movie)
        {
            var name = stem.LastIndexOfAny(Separators);
            return name <= 0 ? null : stem[(stem.LastIndexOfAny(Separators, name - 1) + 1)..];
        }

        var series = item.SeriesPath?.TrimEnd(Separators);
        return string.IsNullOrEmpty(series) || !stem.StartsWith(series, pathComparison) || stem.IndexOfAny(Separators, series.Length) != series.Length
            ? null
            : stem[(series.LastIndexOfAny(Separators) + 1)..];
    }

    private string Folded(string path) => pathComparison == StringComparison.Ordinal ? path : path.ToUpperInvariant();

    private static string Stem(TrackedItem item)
    {
        var dot = item.Path.LastIndexOf('.');
        return item.IsFolder || dot <= item.Path.LastIndexOfAny(Separators) + 1 ? item.Path : item.Path[..dot];
    }
}
