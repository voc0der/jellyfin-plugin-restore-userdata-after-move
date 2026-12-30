using Jellyfin.Plugin.UserDataRestore.Configuration;
using Jellyfin.Plugin.UserDataRestore.Core.Dates;
using Jellyfin.Plugin.UserDataRestore.Dates;
using Jellyfin.Plugin.UserDataRestore.Tests.Fixtures;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;
using NSubstitute;

namespace Jellyfin.Plugin.UserDataRestore.Jellyfin.Tests;

/// <summary>
/// The date added hooks wired together as Jellyfin wires them, with real items,
/// a real database and a real file. Only the host's managers are substituted.
/// </summary>
internal sealed class DateAddedHarness : IDisposable
{
    public static readonly DateTime Original = new(2017, 3, 4, 5, 6, 7, DateTimeKind.Utc);
    public static readonly DateTime Late = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly MetadataRefreshOptions _options = new(Substitute.For<IDirectoryService>());

    private readonly string _directory = Path.Join(Path.GetTempPath(), "date-added-" + Guid.NewGuid().ToString("N"));
    private FakeLibrary _library = null!;

    public DateAddedHarness(bool restore = true, bool keepOnDisk = false, bool logOnly = false)
    {
        var paths = Substitute.For<IApplicationPaths>();
        paths.PluginConfigurationsPath.Returns(Path.Join(_directory, "configuration"));
        var serializer = Substitute.For<IXmlSerializer>();
        serializer.DeserializeFromFile(typeof(PluginConfiguration), Arg.Any<string>()).Returns(new PluginConfiguration());
        Plugin = new Plugin(paths, serializer);
        Plugin.SetAttributes(typeof(Plugin).Assembly.Location, Path.Join(_directory, "plugin"), new Version(1, 0, 0, 0));
        Plugin.Configuration.RestoreDateAdded = restore;
        Plugin.Configuration.KeepPendingDatesOnDisk = keepOnDisk;
        Plugin.Configuration.DateAddedLogOnly = logOnly;

        Start();
    }

    public Plugin Plugin { get; }
    public UserDataDatabase Database { get; } = UserDataDatabase.Create();
    public IProviderManager Refreshes { get; } = Substitute.For<IProviderManager>();
    public List<(LogLevel Level, string Message)> Messages { get; } = [];
    public string JournalPath => Path.Join(Plugin.DataFolderPath, "pending-dates.jsonl");
    public string Journal => File.ReadAllText(JournalPath);
    public DateAddedEvents Events { get; private set; } = null!;
    public DateAddedProvider Provider { get; private set; } = null!;
    public DateGuardProvider Guard { get; private set; } = null!;

    /// <summary>Starts the server over: everything held in memory is new, the disk stays as it is.</summary>
    public void Start(TimeProvider? clock = null)
    {
        _library = FakeLibrary.Create();
        var keeper = new DateKeeper(clock ?? TimeProvider.System, StringComparison.Ordinal);
        Events = new DateAddedEvents(_library.Manager, Refreshes, Substitute.For<IFileSystem>(), keeper, Logger<DateAddedEvents>());
        Provider = new DateAddedProvider(Events, keeper, Logger<DateAddedProvider>());
        Guard = new DateGuardProvider(Database.Factory, Logger<DateGuardProvider>());
    }

    public Movie Movie(string path, DateTime added, string imdb = "tt0133093")
    {
        var movie = _library.AddMovie(Path.GetFileNameWithoutExtension(path), Guid.NewGuid(), new() { ["Imdb"] = imdb }, path);
        movie.DateCreated = added;
        return movie;
    }

    public Series Series(string name, string tvdb = "81189") => _library.AddSeries(name, Guid.NewGuid(), new() { ["Tvdb"] = tvdb });

    public Episode Episode(Series series, string root, DateTime added)
    {
        var episode = _library.AddEpisode(series, Guid.NewGuid(), season: 1, episode: 2);
        episode.Path = root + "/" + series.Name + "/Season 01/S01E02.mkv";
        episode.DateCreated = added;
        return episode;
    }

    public void RaiseAdded(BaseItem item)
        => _library.Manager.ItemAdded += Raise.Event<EventHandler<ItemChangeEventArgs>>(this, new ItemChangeEventArgs { Item = item });

    public void RaiseRemoved(BaseItem item, BaseItem? parent = null)
        => _library.Manager.ItemRemoved += Raise.Event<EventHandler<ItemChangeEventArgs>>(this, new ItemChangeEventArgs { Item = item, Parent = parent });

    public void RaiseUpdated(BaseItem item, ItemUpdateType reason = ItemUpdateType.MetadataImport)
        => _library.Manager.ItemUpdated += Raise.Event<EventHandler<ItemChangeEventArgs>>(this, new ItemChangeEventArgs { Item = item, UpdateReason = reason });

    /// <summary>Runs an item through a refresh the way Jellyfin does, save included.</summary>
    public async Task<ItemUpdateType> RefreshAsync(BaseItem item)
    {
        var result = item is Movie movie
            ? await Provider.FetchAsync(movie, _options, CancellationToken.None)
            : await Provider.FetchAsync((Episode)item, _options, CancellationToken.None);
        item.DateLastRefreshed = Late;
        if (result != ItemUpdateType.None)
        {
            RaiseUpdated(item, result);
        }

        return result;
    }

    public Task<ItemUpdateType> GuardAsync(BaseItem item, CancellationToken cancellationToken)
        => item is Movie movie
            ? Guard.FetchAsync(movie, _options, cancellationToken)
            : Guard.FetchAsync((Episode)item, _options, cancellationToken);

    /// <summary>The items a refresh was asked for.</summary>
    public IReadOnlyList<Guid> Queued()
        => [.. Refreshes.ReceivedCalls()
            .Where(call => call.GetMethodInfo().Name == nameof(IProviderManager.QueueRefresh))
            .Select(call => (Guid)call.GetArguments()[0]!)];

    /// <summary>Saves the settings as the settings page does.</summary>
    public void Configure(Action<PluginConfiguration> change)
    {
        var current = Plugin.Configuration;
        var changed = new PluginConfiguration
        {
            RestoreDateAdded = current.RestoreDateAdded,
            KeepPendingDatesOnDisk = current.KeepPendingDatesOnDisk,
            DateAddedLogOnly = current.DateAddedLogOnly,
        };
        change(changed);
        Plugin.UpdateConfiguration(changed);
    }

    public void Dispose()
    {
        Database.Dispose();
        if (Directory.Exists(_directory))
        {
            Directory.Delete(_directory, recursive: true);
        }
    }

    private ILogger<T> Logger<T>()
    {
        var logger = Substitute.For<ILogger<T>>();
        logger.When(call => call.Log(
                Arg.Any<LogLevel>(), Arg.Any<EventId>(), Arg.Any<Arg.AnyType>(),
                Arg.Any<Exception?>(), Arg.Any<Func<Arg.AnyType, Exception?, string>>()))
            .Do(call =>
            {
                lock (Messages)
                {
                    Messages.Add((call.Arg<LogLevel>(), call[2].ToString()!));
                }
            });
        return logger;
    }
}
