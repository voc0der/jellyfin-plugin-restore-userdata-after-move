using System.Globalization;

namespace Jellyfin.Plugin.UserDataRestore.Core.Dates;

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
    /// pass <see cref="Fits"/>.
    /// </summary>
    public IEnumerable<string> KeysOf(TrackedItem item)
    {
        var stem = Stem(item);
        yield return $"{item.Kind}|path|{(pathComparison == StringComparison.Ordinal ? stem : stem.ToUpperInvariant())}";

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
    /// At least one provider ID agrees, or the path is the same apart from the
    /// extension. One provider ID that disagrees rules the match out.
    /// </summary>
    public bool Fits(TrackedItem removed, TrackedItem added)
    {
        if (removed.Kind != added.Kind || Contradicts(removed.Season, added.Season) || Contradicts(removed.Episode, added.Episode))
        {
            return false;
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
                    return false;
                }

                agrees = true;
            }
        }

        // A series ID says which show, and only the numbers say which episode.
        agrees &= removed.Kind == TrackedKind.Movie || (removed.Season is not null && removed.Episode is not null
            && removed.Season == added.Season && removed.Episode == added.Episode);

        return agrees || string.Equals(Stem(removed), Stem(added), pathComparison);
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

    private static string Stem(TrackedItem item)
    {
        var dot = item.Path.LastIndexOf('.');
        return item.IsFolder || dot <= item.Path.LastIndexOfAny(Separators) + 1 ? item.Path : item.Path[..dot];
    }
}
