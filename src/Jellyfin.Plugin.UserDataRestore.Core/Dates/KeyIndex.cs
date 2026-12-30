namespace Jellyfin.Plugin.UserDataRestore.Core.Dates;

/// <summary>
/// Finds entries by any of several keys, so that a removal never has to be
/// compared with every item a large scan has just added.
/// </summary>
internal sealed class KeyIndex<T>
    where T : class
{
    private readonly Dictionary<string, List<T>> _byKey = new(StringComparer.Ordinal);
    private readonly Dictionary<T, string[]> _keys = new(ReferenceEqualityComparer.Instance);

    public void Set(T entry, IEnumerable<string> keys)
    {
        Remove(entry);

        string[] list = [.. keys.Distinct(StringComparer.Ordinal)];
        _keys[entry] = list;
        foreach (var key in list)
        {
            if (!_byKey.TryGetValue(key, out var bucket))
            {
                _byKey[key] = bucket = [];
            }

            bucket.Add(entry);
        }
    }

    public void Remove(T entry)
    {
        if (!_keys.Remove(entry, out var list))
        {
            return;
        }

        foreach (var key in list)
        {
            var bucket = _byKey[key];
            bucket.Remove(entry);
            if (bucket.Count == 0)
            {
                _byKey.Remove(key);
            }
        }
    }

    public IReadOnlyList<T> Find(IEnumerable<string> keys)
        => [.. keys.SelectMany(key => _byKey.TryGetValue(key, out var bucket) ? bucket : []).Distinct()];

    public void Clear()
    {
        _byKey.Clear();
        _keys.Clear();
    }
}
