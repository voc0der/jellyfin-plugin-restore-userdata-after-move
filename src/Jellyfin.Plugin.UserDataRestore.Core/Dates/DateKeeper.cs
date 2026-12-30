namespace Jellyfin.Plugin.UserDataRestore.Core.Dates;

/// <summary>
/// Remembers the date added of every title that leaves the library, and says
/// which new item it belongs to.
/// </summary>
/// <remarks>
/// <para>Scans and events arrive on many threads, so everything here happens
/// under one lock. Nothing under it touches the disk or the database: callers
/// collect the journal lines with <see cref="DrainChanges"/> and write them
/// afterwards.</para>
/// <para>A date is only ever moved earlier, with one exception: the plugin may
/// replace a date it wrote itself when a better match turns up.</para>
/// </remarks>
/// <param name="clock">The time source.</param>
/// <param name="pathComparison">How the host compares paths.</param>
public sealed class DateKeeper(TimeProvider clock, StringComparison pathComparison)
{
    /// <summary>How long a removed title, and a new item, are remembered.</summary>
    public static readonly TimeSpan Memory = TimeSpan.FromDays(30);

    /// <summary>
    /// How far apart two dates can be and still be the same one. The web editor
    /// sends the date back in milliseconds, so saving a new title there changes
    /// the date by less than one.
    /// </summary>
    public static readonly TimeSpan Slack = TimeSpan.FromSeconds(1);

    // Another plugin that rewrites the date during the same refresh would
    // otherwise cost one save per scan for as long as both are installed.
    private const int MaxAttempts = 5;

    private readonly Lock _gate = new();
    private readonly ItemMatcher _matcher = new(pathComparison);

    private readonly Dictionary<Guid, Removal> _removals = [];
    private readonly Dictionary<Guid, Arrival> _arrivals = [];
    private readonly KeyIndex<Removal> _removalIndex = new();
    private readonly KeyIndex<Arrival> _arrivalIndex = new();

    // A deleted folder announces the series in it and their episodes in no
    // particular order, and by then an episode can no longer look its series up.
    private readonly Dictionary<Guid, (DateTime At, string? Path, IReadOnlyDictionary<string, string> Ids)> _removedSeries = [];
    private readonly Dictionary<Guid, List<(DateTime At, TrackedItem Item)>> _held = [];

    private readonly List<JournalLine> _changes = [];
    private DateTime _lastPrune;
    private bool _recording = true;
    private bool _expired;
    private int _waiting;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Gets a value indicating whether there is anything to write to the journal.</summary>
    public bool HasChanges
    {
        get
        {
            lock (_gate)
            {
                return _changes.Count > 0 || _expired;
            }
        }
    }

    /// <summary>Starts or stops building up journal lines. Nobody collects them while the journal is off.</summary>
    /// <param name="on">Whether to build them up.</param>
    public void RecordChanges(bool on)
    {
        lock (_gate)
        {
            _recording = on;
            _expired = false;
            _changes.Clear();
        }
    }

    /// <summary>Whether an item arrived recently enough to matter.</summary>
    /// <param name="id">The item.</param>
    /// <returns>True for an item this class remembers as new.</returns>
    public bool Tracks(Guid id)
    {
        lock (_gate)
        {
            return _arrivals.ContainsKey(id);
        }
    }

    /// <summary>Whether an item needs a refresh to have its date put right.</summary>
    /// <param name="id">The item.</param>
    /// <returns>True while its date is waiting to be written.</returns>
    public bool IsPending(Guid id)
    {
        lock (_gate)
        {
            return _arrivals.TryGetValue(id, out var arrival) && (arrival.Pending || arrival.Unseen);
        }
    }

    /// <summary>A title left the library.</summary>
    /// <param name="item">The title, with the date it had.</param>
    /// <returns>New items whose refresh is already over and that now have a date to get back.</returns>
    public IReadOnlyList<Restoration> Removed(TrackedItem item)
    {
        lock (_gate)
        {
            Prune();
            return Remember(item, null);
        }
    }

    /// <summary>An episode left the library, and its series could not be looked up any more.</summary>
    /// <param name="item">The episode, without provider IDs or the folder of its series.</param>
    /// <param name="seriesId">The series it belonged to.</param>
    /// <returns>New items whose refresh is already over and that now have a date to get back.</returns>
    public IReadOnlyList<Restoration> EpisodeRemoved(TrackedItem item, Guid seriesId)
    {
        lock (_gate)
        {
            Prune();
            if (_removedSeries.TryGetValue(seriesId, out var series))
            {
                return Remember(item with { SeriesPath = series.Path, ProviderIds = series.Ids }, null);
            }

            if (!_held.TryGetValue(seriesId, out var held))
            {
                _held[seriesId] = held = [];
            }

            held.Add((Now, item));
            return [];
        }
    }

    /// <summary>A series left the library, which names the episodes that left with it.</summary>
    /// <param name="seriesId">The series.</param>
    /// <param name="path">Its folder.</param>
    /// <param name="providerIds">Its provider IDs.</param>
    /// <returns>New items whose refresh is already over and that now have a date to get back.</returns>
    public IReadOnlyList<Restoration> SeriesRemoved(Guid seriesId, string? path, IReadOnlyDictionary<string, string> providerIds)
    {
        lock (_gate)
        {
            Prune();
            _removedSeries[seriesId] = (Now, path, providerIds);
            return _held.Remove(seriesId, out var held)
                ? [.. held.SelectMany(entry => Remember(entry.Item with { SeriesPath = path, ProviderIds = providerIds }, null))]
                : [];
        }
    }

    /// <summary>
    /// A new version of a title took over from an old one that is still there.
    /// Jellyfin deletes the old one later without announcing it, so this is the
    /// last chance to remember its date.
    /// </summary>
    /// <param name="old">The version that became an alternate.</param>
    /// <param name="replacedBy">The new primary version.</param>
    /// <returns>New items whose refresh is already over and that now have a date to get back.</returns>
    public IReadOnlyList<Restoration> Superseded(TrackedItem old, Guid replacedBy)
    {
        lock (_gate)
        {
            // Two versions that arrive together are one new title, not an upgrade.
            var oldIsNew = _arrivals.TryGetValue(old.Id, out var arrival) && arrival is { Stale: false, Correction: null };
            var takesOver = _arrivals.TryGetValue(replacedBy, out var primary) && !primary.Stale;
            return takesOver && !oldIsNew ? Remember(old, replacedBy) : [];
        }
    }

    /// <summary>An item arrived.</summary>
    /// <param name="item">The item. Its provider IDs are usually still empty.</param>
    public void Added(TrackedItem item)
    {
        lock (_gate)
        {
            Prune();
            Arrive(item);
        }
    }

    /// <summary>
    /// A full library scan ran to its end. Whatever arrived up to now and found
    /// no removed title was probably a new title, or a second copy of one that
    /// is still there, so from here on it stands behind anything newer.
    /// </summary>
    /// <returns>New items that now have a date to get back, because nothing newer claimed it.</returns>
    public IReadOnlyList<Restoration> ScanFinished()
    {
        lock (_gate)
        {
            Prune();
            foreach (var removal in _removals.Values.Where(removal => removal.Done).ToArray())
            {
                Drop(removal);
            }

            var woken = new List<Restoration>();
            foreach (var arrival in _arrivals.Values.Where(arrival => arrival is { Refreshed: true, Pending: false }))
            {
                arrival.Stale = true;
                if (arrival.Correction is not null)
                {
                    // Its date is safe. Only the date itself is still needed, for later refreshes.
                    arrival.Source = null;
                    _arrivalIndex.Remove(arrival);
                }
            }

            foreach (var removal in _removals.Values.Where(removal => removal.TakenBy is null).ToArray())
            {
                woken.AddRange(Wake(KeysFor(removal), stale: true));
            }

            return woken;
        }
    }

    /// <summary>Finds the date an item had before it was moved, renamed or replaced.</summary>
    /// <param name="item">The item, late in its refresh, with its provider IDs filled in.</param>
    /// <param name="firstRefresh">Whether Jellyfin has never refreshed it before. A second version of a title arrives this way.</param>
    /// <returns>The date to write, or null to leave the item alone.</returns>
    public DateTime? FindOriginalDate(TrackedItem item, bool firstRefresh)
    {
        lock (_gate)
        {
            if (!_arrivals.TryGetValue(item.Id, out var arrival))
            {
                if (!firstRefresh)
                {
                    return null;
                }

                arrival = Arrive(item);
            }

            arrival.Unseen = false;
            arrival.Refreshed = true;
            See(arrival, item);
            return Correct(arrival, claimAsStale: false);
        }
    }

    /// <summary>An item was saved.</summary>
    /// <param name="item">The item as it was saved.</param>
    /// <param name="edited">Whether Jellyfin called the save an edit, which it also does for some of its own.</param>
    public void Updated(TrackedItem item, bool edited)
    {
        lock (_gate)
        {
            if (!_arrivals.TryGetValue(item.Id, out var arrival))
            {
                return;
            }

            // Only a date nobody here has seen on the item was typed in by someone.
            if (edited
                && !Same(item.DateCreated, arrival.Late)
                && !Same(item.DateCreated, arrival.Item?.DateCreated)
                && !arrival.Given.Exists(given => Same(item.DateCreated, given)))
            {
                Forget(arrival, item);
            }
            else if (Same(item.DateCreated, arrival.Correction))
            {
                Finish(arrival);
            }
            else if (item.DateCreated > arrival.Correction && !arrival.Settled)
            {
                arrival.Pending = arrival.Given.Count < MaxAttempts;
            }
        }
    }

    /// <summary>Drops an item's date once it has been reported, for the log-only mode that never writes it.</summary>
    /// <param name="id">The item.</param>
    public void Settle(Guid id)
    {
        lock (_gate)
        {
            if (_arrivals.TryGetValue(id, out var arrival))
            {
                Finish(arrival);
                arrival.Settled = true;
            }
        }
    }

    /// <summary>Forgets everything.</summary>
    public void Clear()
    {
        lock (_gate)
        {
            _removals.Clear();
            _arrivals.Clear();
            _removalIndex.Clear();
            _arrivalIndex.Clear();
            _removedSeries.Clear();
            _held.Clear();
            _changes.Clear();
            _expired = false;
            _waiting = 0;
        }
    }

    /// <summary>Takes back what a journal kept across a restart.</summary>
    /// <param name="lines">The lines, oldest first.</param>
    public void Restore(IReadOnlyList<JournalLine> lines)
    {
        lock (_gate)
        {
            foreach (var line in lines)
            {
                switch (line)
                {
                    case { Op: JournalOp.Removed, Item: { } item }:
                        Keep(new Removal(item, line.At, line.ReplacedBy, line.Provisional));
                        break;
                    case { Op: JournalOp.Added, Date: { } late }:
                        _arrivals[line.Id] = new Arrival(line.Id, line.At) { Late = late, Unseen = true, OnDisk = true };
                        break;
                    case { Op: JournalOp.Done } when _removals.TryGetValue(line.Id, out var removal):
                        Drop(removal);
                        break;
                }
            }

            Prune(always: true);
            _changes.Clear();
            _expired = false;
        }
    }

    /// <summary>Takes the journal lines that have built up since the last call.</summary>
    /// <returns>What to do with the file.</returns>
    public JournalBatch DrainChanges()
    {
        lock (_gate)
        {
            var batch = new JournalBatch([.. _changes], _waiting > 0, _expired);
            _changes.Clear();
            _expired = false;
            return batch;
        }
    }

    /// <summary>Everything a restart would need, for writing the file afresh.</summary>
    /// <returns>The lines, oldest first. Empty when no date is waiting.</returns>
    public IReadOnlyList<JournalLine> Snapshot()
    {
        lock (_gate)
        {
            return _waiting == 0
                ? []
                : [
                    .. _removals.Values.Where(removal => !removal.Done).OrderBy(removal => removal.At).Select(LineFor),
                    .. _arrivals.Values.Where(arrival => arrival.OnDisk).OrderBy(arrival => arrival.At).Select(LineFor),
                ];
        }
    }

    private static bool Same(DateTime one, DateTime? other) => other is { } date && (one - date).Duration() <= Slack;

    private static JournalLine LineFor(Removal removal)
        => new() { Op = JournalOp.Removed, Id = removal.Item.Id, At = removal.At, Item = removal.Item, ReplacedBy = removal.ReplacedBy, Provisional = removal.Provisional };

    private static JournalLine LineFor(Arrival arrival)
        => new() { Op = JournalOp.Added, Id = arrival.Id, At = arrival.At, Date = arrival.Late };

    private static string GroupKey(Guid group) => $"group|{group:N}";

    private IReadOnlyList<Restoration> Remember(TrackedItem item, Guid? replacedBy)
    {
        var provisional = false;
        if (replacedBy is null && _arrivals.TryGetValue(item.Id, out var leaving))
        {
            // An item that leaves before its own refresh put the date right takes
            // the earlier date with it, or a second quick move would lose it.
            See(leaving, item);
            if ((leaving.Settled ? leaving.Correction : Correct(leaving, claimAsStale: false)) is { } owed)
            {
                item = item with { DateCreated = owed };
            }

            // A date it only had from another such stop is no better than none.
            provisional = leaving is { Stale: false, Correction: null } or { Stale: false, Source.Provisional: true };
            Finish(leaving);
            Leave(leaving);
        }

        var removal = new Removal(item, Now, replacedBy, provisional);
        Keep(removal);
        Record(LineFor(removal));
        return Wake(KeysFor(removal), stale: false);
    }

    /// <summary>Gives a waiting date to items whose refresh is over, so that somebody has to refresh them again.</summary>
    private List<Restoration> Wake(IEnumerable<string> keys, bool stale)
    {
        var woken = new List<Restoration>();
        foreach (var arrival in _arrivalIndex.Find(keys).Where(a => a is { Refreshed: true, Item: not null } && a.Stale == stale))
        {
            var correction = Correct(arrival, claimAsStale: stale);
            if (arrival.Item is { } current && correction is { } date)
            {
                Note(arrival);
                woken.Add(new Restoration(arrival.Id, current.Path, current.DateCreated, date));
            }
        }

        return woken;
    }

    private Arrival Arrive(TrackedItem item)
    {
        // Jellyfin resolves a promoted version from its file again and announces
        // it a second time, with the late date. What it was owed still stands.
        if (!_arrivals.TryGetValue(item.Id, out var arrival))
        {
            _arrivals[item.Id] = arrival = new Arrival(item.Id, Now);
        }

        arrival.Late = item.DateCreated;
        arrival.Refreshed = arrival.Unseen = arrival.Settled = arrival.Stale = false;
        See(arrival, item);

        if (_waiting > 0)
        {
            Note(arrival);
        }

        return arrival;
    }

    private void Record(JournalLine line)
    {
        if (_recording)
        {
            _changes.Add(line);
        }
    }

    private void Note(Arrival arrival)
    {
        if (!arrival.OnDisk)
        {
            arrival.OnDisk = true;
            Record(LineFor(arrival));
        }
    }

    private void See(Arrival arrival, TrackedItem item)
    {
        arrival.Item = item;
        _arrivalIndex.Set(arrival, [.. _matcher.KeysOf(item), GroupKey(item.Group)]);
    }

    /// <summary>
    /// Works out the date an item should have, and remembers it as written.
    /// Returns null when the item already has it or nothing better is known.
    /// </summary>
    private DateTime? Correct(Arrival arrival, bool claimAsStale)
    {
        if (arrival.Settled)
        {
            return null;
        }

        var item = arrival.Item!;
        if (Choose(arrival, item, claimAsStale) is [var removal, .. var others])
        {
            removal.TakenBy = item.Group;
            arrival.Source = removal;

            // The stops a title made on its way here have nothing left to give.
            foreach (var stop in others.Where(other => other.Provisional))
            {
                stop.TakenBy = item.Group;
                Complete(stop);
            }
        }

        if ((arrival.Source?.Item.DateCreated ?? arrival.Correction) is not { } date)
        {
            return null;
        }

        var ours = arrival.Given.Exists(given => Same(item.DateCreated, given));
        if (Same(item.DateCreated, date))
        {
            // Our own date still has to reach the database. Anyone else's already has.
            if (!ours)
            {
                Finish(arrival);
                arrival.Correction = date;
            }

            return null;
        }

        if (date >= arrival.Late || (item.DateCreated < date && !ours))
        {
            Finish(arrival);
            return null;
        }

        arrival.Correction = date;
        arrival.Pending = true;
        arrival.Given.Add(date);
        return date;
    }

    /// <summary>Every removed title whose date this item may have, best match first.</summary>
    private Removal[] Choose(Arrival arrival, TrackedItem item, bool claimAsStale)
    {
        Removal[] fitting = [.. _removalIndex.Find([.. _matcher.KeysOf(item), GroupKey(item.Group)])
            .Where(removal => Matches(removal, item) && IsFor(removal, arrival, item, claimAsStale))
            .OrderBy(removal => removal.Provisional)
            .ThenByDescending(removal => FitOf(removal, item))
            .ThenByDescending(removal => _matcher.Likeness(removal.Item, item))
            .ThenBy(removal => removal.Item.DateCreated)];

        return fitting is [var best, var next, ..] && IsGuess(best, next, item) ? [] : fitting;
    }

    /// <summary>
    /// Whether two removed titles have an equal claim to an item, with nothing but
    /// the names of files and folders to go by. They may well be different titles.
    /// </summary>
    private bool IsGuess(Removal best, Removal next, TrackedItem item)
        => FitOf(best, item) == Fit.Place
            && FitOf(next, item) == Fit.Place
            && best.Provisional == next.Provisional
            && _matcher.Likeness(best.Item, item).End == _matcher.Likeness(next.Item, item).End
            && !Same(best.Item.DateCreated, next.Item.DateCreated);

    private Fit FitOf(Removal removal, TrackedItem item) => removal.ReplacedBy switch
    {
        null => _matcher.Compare(removal.Item, item),
        { } by => by == item.Group ? Fit.Identity : Fit.None,
    };

    private bool Matches(Removal removal, TrackedItem item) => FitOf(removal, item) != Fit.None;

    /// <summary>
    /// One removed title goes to one new title. Versions of the same title share
    /// it; two separate new items that fit equally well are a tie, and nobody gets it.
    /// </summary>
    private bool IsFor(Removal removal, Arrival arrival, TrackedItem item, bool claimAsStale)
    {
        if (removal.TakenBy is { } taken)
        {
            return taken == item.Group;
        }

        // A copy that has been here since before the last scan has to wait for the
        // next one to end: the title may only have moved, and be about to arrive.
        if (arrival.Stale && !claimAsStale)
        {
            return false;
        }

        return !_arrivalIndex.Find(KeysFor(removal)).Any(other =>
            other is { Refreshed: true, Source: null, Correction: null, Item: { } rival }
            && other.Stale == arrival.Stale
            && rival.Group != item.Group
            && FitOf(removal, rival) >= FitOf(removal, item));
    }

    private IEnumerable<string> KeysFor(Removal removal)
        => removal.ReplacedBy is { } by ? [GroupKey(by)] : _matcher.KeysOf(removal.Item);

    private void Finish(Arrival arrival)
    {
        arrival.Pending = false;
        if (arrival.Source is { } removal)
        {
            Complete(removal);
        }
    }

    private void Complete(Removal removal)
    {
        if (!removal.Done)
        {
            removal.Done = true;
            _waiting--;
            Record(new JournalLine { Op = JournalOp.Done, Id = removal.Item.Id, At = Now });
        }
    }

    private void Forget(Arrival arrival, TrackedItem item)
    {
        Finish(arrival);
        foreach (var removal in _removalIndex.Find([.. _matcher.KeysOf(item), GroupKey(item.Group)]).Where(removal => Matches(removal, item)))
        {
            Complete(removal);
            Drop(removal);
        }

        Leave(arrival);
    }

    private void Keep(Removal removal)
    {
        if (_removals.TryGetValue(removal.Item.Id, out var previous))
        {
            Drop(previous);
        }

        _removals[removal.Item.Id] = removal;
        _removalIndex.Set(removal, KeysFor(removal));
        _waiting++;
    }

    private void Drop(Removal removal)
    {
        _removals.Remove(removal.Item.Id);
        _removalIndex.Remove(removal);
        if (!removal.Done)
        {
            _waiting--;
        }
    }

    private void Leave(Arrival arrival)
    {
        _arrivals.Remove(arrival.Id);
        _arrivalIndex.Remove(arrival);
    }

    /// <summary>Forgets what is older than <see cref="Memory"/>. Looks at most once an hour unless told to.</summary>
    private void Prune(bool always = false)
    {
        var now = Now;
        if (!always && now - _lastPrune < TimeSpan.FromHours(1))
        {
            return;
        }

        _lastPrune = now;
        var limit = now - Memory;

        foreach (var removal in _removals.Values.Where(removal => removal.At < limit).ToArray())
        {
            _expired |= !removal.Done;
            Drop(removal);
        }

        Array.ForEach([.. _arrivals.Values.Where(arrival => arrival.At < limit)], Leave);
        Array.ForEach([.. _removedSeries.Where(pair => pair.Value.At < limit).Select(pair => pair.Key)], id => _removedSeries.Remove(id));
        Array.ForEach([.. _held.Where(pair => pair.Value[^1].At < limit).Select(pair => pair.Key)], id => _held.Remove(id));
    }

    private sealed class Removal(TrackedItem item, DateTime at, Guid? replacedBy, bool provisional)
    {
        public TrackedItem Item { get; } = item;

        public DateTime At { get; } = at;

        /// <summary>Gets the version Jellyfin put in this one's place, which no rule has to work out.</summary>
        public Guid? ReplacedBy { get; } = replacedBy;

        /// <summary>
        /// Gets a value indicating whether the title was itself new and had no
        /// date back yet, so that its date counts only if there is no other.
        /// </summary>
        public bool Provisional { get; } = provisional;

        /// <summary>Gets or sets the title that got the date.</summary>
        public Guid? TakenBy { get; set; }

        /// <summary>Gets or sets a value indicating whether the date is safely in the database.</summary>
        public bool Done { get; set; }
    }

    private sealed class Arrival(Guid id, DateTime at)
    {
        public Guid Id { get; } = id;

        public DateTime At { get; } = at;

        /// <summary>Gets or sets the item as last seen in a refresh, or as it arrived.</summary>
        public TrackedItem? Item { get; set; }

        /// <summary>Gets or sets the date the item arrived with.</summary>
        public DateTime Late { get; set; }

        /// <summary>Gets or sets a value indicating whether a refresh got far enough to know the provider IDs.</summary>
        public bool Refreshed { get; set; }

        /// <summary>Gets or sets a value indicating whether all that is known comes from the journal.</summary>
        public bool Unseen { get; set; }

        /// <summary>Gets or sets a value indicating whether a full scan has ended since the item arrived.</summary>
        public bool Stale { get; set; }

        /// <summary>Gets or sets the removed title this item takes its date from.</summary>
        public Removal? Source { get; set; }

        /// <summary>Gets or sets the date given to the item, applied again on every later refresh.</summary>
        public DateTime? Correction { get; set; }

        /// <summary>Gets or sets a value indicating whether that date has still to be saved.</summary>
        public bool Pending { get; set; }

        /// <summary>Gets every date handed out for the item, which is how the plugin knows its own writes.</summary>
        public List<DateTime> Given { get; } = [];

        /// <summary>Gets or sets a value indicating whether the item was only reported on, and is finished with.</summary>
        public bool Settled { get; set; }

        /// <summary>Gets or sets a value indicating whether the journal has a line for the item.</summary>
        public bool OnDisk { get; set; }
    }
}

/// <summary>What to do with the journal.</summary>
/// <param name="Added">The lines that are new.</param>
/// <param name="Waiting">Whether any date is still waiting. If none is, the file can go.</param>
/// <param name="Expired">Whether an entry in the file has grown too old, so that it has to be written afresh.</param>
public sealed record JournalBatch(IReadOnlyList<JournalLine> Added, bool Waiting, bool Expired);
