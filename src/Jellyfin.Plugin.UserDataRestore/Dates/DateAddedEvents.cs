using Jellyfin.Plugin.UserDataRestore.Configuration;
using Jellyfin.Plugin.UserDataRestore.Core.Dates;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Plugins;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.UserDataRestore.Dates;

/// <summary>
/// Tells the <see cref="DateKeeper"/> what happens to the library, and keeps the
/// file that carries waiting dates across a restart (DESIGN §19).
/// </summary>
/// <remarks>
/// <para>The subscriptions are made in the constructor. Jellyfin builds this
/// class with the metadata providers, before its web server starts and before
/// any scan, so no event is missed.</para>
/// <para>The hosted service is this same object. A server started for a
/// migration builds the providers and never starts the host, which is why the
/// file is read here but only deleted once the host is up.</para>
/// </remarks>
public sealed class DateAddedEvents : IHostedService
{
    private readonly IProviderManager _providerManager;
    private readonly IFileSystem _fileSystem;
    private readonly DateKeeper _keeper;
    private readonly ILogger<DateAddedEvents> _logger;

    private readonly Lock _fileGate = new();
    private readonly PendingJournal _journal;
    private bool _writing;
    private bool _rewrite;
    private int _flushQueued;

    /// <summary>
    /// Initializes a new instance of the <see cref="DateAddedEvents"/> class.
    /// </summary>
    /// <param name="libraryManager">Raises the events.</param>
    /// <param name="providerManager">Refreshes an item whose old self went last.</param>
    /// <param name="fileSystem">Needed to ask for a refresh.</param>
    /// <param name="keeper">The memory and the matching rules.</param>
    /// <param name="logger">The logger.</param>
    public DateAddedEvents(
        ILibraryManager libraryManager,
        IProviderManager providerManager,
        IFileSystem fileSystem,
        DateKeeper keeper,
        ILogger<DateAddedEvents> logger)
    {
        _providerManager = providerManager;
        _fileSystem = fileSystem;
        _keeper = keeper;
        _logger = logger;
        _journal = new PendingJournal(Path.Join(Plugin.Instance?.DataFolderPath, "pending-dates.jsonl"));

        if (Options.RestoreDateAdded)
        {
            Guarded("read the waiting dates", () => _keeper.Restore(_journal.Read()));
        }

        SetWriting(Options is { RestoreDateAdded: true, KeepPendingDatesOnDisk: true });

        libraryManager.ItemAdded += (_, e) => On("a new item", e, () => Added(e));
        libraryManager.ItemRemoved += (_, e) => On("a removed item", e, () => Removed(e));
        libraryManager.ItemUpdated += (_, e) => On("a saved item", e, () => Updated(e));
        if (Plugin.Instance is { } plugin)
        {
            plugin.ConfigurationChanged += OnConfigurationChanged;
        }
    }

    /// <summary>Gets the settings in force, which are all off while there is no plugin to ask.</summary>
    internal static PluginConfiguration Options => Plugin.Instance?.Configuration ?? new PluginConfiguration();

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken)
    {
        lock (_fileGate)
        {
            Guarded("tidy up the waiting dates", () => WriteAll(_writing));
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (Options.RestoreDateAdded)
        {
            lock (_fileGate)
            {
                // A scan may still be winding down. Whatever it does from here on
                // is written as it happens, because nothing comes after this.
                SetWriting(true);
                Guarded("write down the waiting dates", () => WriteAll(true));
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>A full library scan ran to its end.</summary>
    internal void ScanFinished()
    {
        if (Options.RestoreDateAdded)
        {
            Guarded("finish a scan", () => Refresh(_keeper.ScanFinished()));
            WriteChanges();
        }
    }

    /// <summary>Reports a date that would have been written, and lets go of it.</summary>
    /// <param name="restoration">What would have changed.</param>
    internal void Report(Restoration restoration)
    {
        _logger.LogInformation(
            "Log only: {Path} would get its date added back, {To:u} instead of {From:u}",
            restoration.Path,
            restoration.To,
            restoration.From);
        _keeper.Settle(restoration.Id);
    }

    private void On(string what, ItemChangeEventArgs e, Action action)
    {
        if (Options.RestoreDateAdded && e.Item is Movie or Episode or Series)
        {
            Guarded($"handle {what}", action);
            WriteChanges();
        }
    }

    private void Added(ItemChangeEventArgs e)
    {
        if (ItemMapper.ToTracked(e.Item) is { } item)
        {
            _keeper.Added(item);
        }
    }

    private void Removed(ItemChangeEventArgs e)
    {
        if (e.Item is Series series)
        {
            Refresh(_keeper.SeriesRemoved(series.Id, series.Path, ItemMapper.IdsOf(series)));
            return;
        }

        // With a whole series gone, its episodes come with the series as their
        // parent and can no longer look it up themselves. With a folder above it
        // gone they come with that folder, and the series is announced apart.
        var parent = e.Parent as Series;
        if (ItemMapper.ToTracked(e.Item, parent) is not { } item)
        {
            return;
        }

        Refresh(e.Item is Episode episode && (parent ?? episode.Series) is null
            ? _keeper.EpisodeRemoved(item, episode.SeriesId)
            : _keeper.Removed(item));
    }

    private void Updated(ItemChangeEventArgs e)
    {
        // Jellyfin calls it an edit when one version of a title takes over from
        // another. The old version is deleted later without an event.
        var edited = e.UpdateReason.HasFlag(ItemUpdateType.MetadataEdit);
        var tracked = _keeper.Tracks(e.Item.Id);
        var primary = edited && e.Item is Video { PrimaryVersionId: { } id } && _keeper.Tracks(id) ? id : (Guid?)null;
        if ((!tracked && primary is null) || ItemMapper.ToTracked(e.Item) is not { } item)
        {
            return;
        }

        if (primary is { } replacedBy)
        {
            Refresh(_keeper.Superseded(item, replacedBy));
        }

        _keeper.Updated(item, edited);
    }

    /// <summary>Refreshes items that were already through theirs when their old selves went.</summary>
    private void Refresh(IReadOnlyList<Restoration> restorations)
    {
        foreach (var restoration in restorations)
        {
            if (Options.DateAddedLogOnly)
            {
                Report(restoration);
                continue;
            }

            _logger.LogDebug("Refreshing {Path} to give it back its date added", restoration.Path);
            _providerManager.QueueRefresh(
                restoration.Id,
                new MetadataRefreshOptions(new DirectoryService(_fileSystem)),
                RefreshPriority.Normal);
        }
    }

    private void OnConfigurationChanged(object? sender, BasePluginConfiguration configuration)
    {
        var options = (PluginConfiguration)configuration;
        lock (_fileGate)
        {
            if (!options.RestoreDateAdded)
            {
                _keeper.Clear();
            }

            var writing = options is { RestoreDateAdded: true, KeepPendingDatesOnDisk: true };
            if (writing != _writing)
            {
                SetWriting(writing);
                Guarded("write down the waiting dates", () => WriteAll(writing));
            }
        }
    }

    private void SetWriting(bool on)
    {
        _writing = on;
        _keeper.RecordChanges(on);
    }

    /// <summary>
    /// Writes the new lines before Jellyfin gets to do anything else. Handing
    /// them to the system takes microseconds and is enough to survive a crash of
    /// the server. Getting them onto the disk, for a power cut, can take as long
    /// as many titles need to be removed, so that happens on another thread, and
    /// once for everything that came up in the meantime.
    /// </summary>
    private void WriteChanges()
    {
        if (!_keeper.HasChanges)
        {
            return;
        }

        lock (_fileGate)
        {
            if (_writing)
            {
                Guarded("write down the waiting dates", WriteBatch);
            }
        }
    }

    private void WriteBatch()
    {
        var batch = _keeper.DrainChanges();
        if (_rewrite || batch.Expired || !batch.Waiting)
        {
            WriteAll(true);
            return;
        }

        // Left set by a failure, so that the next write makes up for it.
        _rewrite = true;
        _journal.Append(batch.Added);
        _rewrite = false;

        if (Interlocked.Exchange(ref _flushQueued, 1) == 0)
        {
            _ = Task.Run(() =>
            {
                Interlocked.Exchange(ref _flushQueued, 0);
                Guarded("get the waiting dates onto the disk", _journal.Flush);
            });
        }
    }

    private void WriteAll(bool keep)
    {
        _rewrite = true;
        if (keep && _keeper.Snapshot() is { Count: > 0 } lines)
        {
            _journal.Replace(lines);
        }
        else
        {
            _journal.Delete();
        }

        _rewrite = false;
    }

    /// <summary>No failure here may reach Jellyfin, short of running out of memory: a missed date is the worst it is worth.</summary>
    private void Guarded(string what, Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogError(ex, "Could not {What} while keeping dates added", what);
        }
    }
}

/// <summary>Passes on the end of every full library scan.</summary>
/// <param name="events">Who wants to know.</param>
public sealed class DateAddedScanTask(DateAddedEvents events) : ILibraryPostScanTask
{
    /// <inheritdoc />
    public Task Run(IProgress<double> progress, CancellationToken cancellationToken)
    {
        events.ScanFinished();
        return Task.CompletedTask;
    }
}
