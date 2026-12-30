using Jellyfin.Plugin.UserDataRestore.Dates;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using static Jellyfin.Plugin.UserDataRestore.Jellyfin.Tests.DateAddedHarness;

namespace Jellyfin.Plugin.UserDataRestore.Jellyfin.Tests;

/// <summary>
/// The hooks around the date rules. The rules themselves are the core suite's;
/// these are about reading Jellyfin's items and events correctly, and about
/// never getting in the way of a refresh.
/// </summary>
public class DateAddedTests
{
    [Fact]
    public async Task ByDefaultNothingHappens()
    {
        using var server = new DateAddedHarness(restore: false);
        var moved = server.Movie("/cold/The Matrix.mkv", Late);
        server.Database.AddItem(moved.Id, Original);

        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        server.RaiseAdded(moved);
        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(moved));
        Assert.Equal(ItemUpdateType.None, await server.GuardAsync(moved, TestContext.Current.CancellationToken));
        await new DateAddedScanTask(server.Events).Run(new Progress<double>(), TestContext.Current.CancellationToken);
        await server.Events.StopAsync(TestContext.Current.CancellationToken);

        Assert.Equal(Late, moved.DateCreated);
        Assert.False(server.Provider.HasChanged(moved, Substitute.For<IDirectoryService>()));
        Assert.Empty(server.Queued());
        Assert.Empty(server.Messages);
        Assert.False(File.Exists(server.JournalPath));
    }

    [Fact]
    public async Task AMovedMovieIsSavedWithItsOldDate()
    {
        using var server = new DateAddedHarness();
        var moved = server.Movie("/cold/The Matrix.mkv", Late);

        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        server.RaiseAdded(moved);

        Assert.Equal(ItemUpdateType.MetadataImport, await server.RefreshAsync(moved));
        Assert.Equal(Original, moved.DateCreated);
        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(moved));
        Assert.Empty(server.Queued());
        Assert.DoesNotContain(server.Messages, message => message.Level > LogLevel.Debug);
    }

    [Fact]
    public async Task AMovieFoundBeforeItsOldSelfGoesIsRefreshedAgain()
    {
        using var server = new DateAddedHarness();
        var moved = server.Movie("/cold/The Matrix.mkv", Late);
        server.RaiseAdded(moved);
        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(moved));

        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));

        Assert.Equal([moved.Id], server.Queued());
        Assert.True(server.Provider.HasChanged(moved, Substitute.For<IDirectoryService>()));
        Assert.Equal(ItemUpdateType.MetadataImport, await server.RefreshAsync(moved));
        Assert.Equal(Original, moved.DateCreated);
        Assert.False(server.Provider.HasChanged(moved, Substitute.For<IDirectoryService>()));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LogOnlyReportsAMoveOnceAndChangesNothing(bool removedFirst)
    {
        using var server = new DateAddedHarness(logOnly: true);
        var old = server.Movie("/hot/The Matrix.mkv", Original);
        var moved = server.Movie("/cold/The Matrix.mkv", Late);

        if (removedFirst)
        {
            server.RaiseRemoved(old);
        }

        server.RaiseAdded(moved);
        await server.RefreshAsync(moved);
        if (!removedFirst)
        {
            server.RaiseRemoved(old);
        }

        await server.RefreshAsync(moved);

        Assert.Equal(Late, moved.DateCreated);
        Assert.Empty(server.Queued());
        Assert.False(server.Provider.HasChanged(moved, Substitute.For<IDirectoryService>()));
        var (level, message) = Assert.Single(server.Messages);
        Assert.Equal(LogLevel.Information, level);
        Assert.Equal("Log only: /cold/The Matrix.mkv would get its date added back, 2017-03-04 05:06:07Z instead of 2026-12-01 00:00:00Z", message);
    }

    /// <summary>
    /// Jellyfin names the series of a removed episode in three ways, depending on
    /// whether the file, the series folder or a folder above that was deleted.
    /// </summary>
    [Theory]
    [InlineData("file")]
    [InlineData("series folder")]
    [InlineData("folder above")]
    public async Task AMovedEpisodeIsMatchedByItsSeries(string deleted)
    {
        using var server = new DateAddedHarness();
        var series = server.Series("Breaking Bad");
        var old = server.Episode(series, "/hot", Original);
        switch (deleted)
        {
            case "file":
                server.RaiseRemoved(old, new Season());
                break;
            case "series folder":
                old.SeriesId = Guid.NewGuid();
                server.RaiseRemoved(old, series);
                break;
            default:
                old.SeriesId = Guid.NewGuid();
                server.RaiseRemoved(old, new Folder());
                series.Id = old.SeriesId;
                server.RaiseRemoved(series);
                break;
        }

        var moved = server.Episode(server.Series("Breaking Bad (2008)"), "/cold", Late);
        server.RaiseAdded(moved);

        Assert.Equal(ItemUpdateType.MetadataImport, await server.RefreshAsync(moved));
        Assert.Equal(Original, moved.DateCreated);
    }

    /// <summary>
    /// The same three ways, for an episode that lost its number when all metadata
    /// was replaced, in a show no provider knows.
    /// </summary>
    [Theory]
    [InlineData("file")]
    [InlineData("series folder")]
    [InlineData("folder above")]
    public async Task AMovedEpisodeNobodyKnowsIsMatchedByItsPlaceInTheShow(string deleted)
    {
        using var server = new DateAddedHarness();
        var series = server.Series("Home Videos");
        series.ProviderIds.Clear();
        series.Path = "/hot/Home Videos";
        var old = server.Episode(series, "/hot", Original);
        old.IndexNumber = null;
        switch (deleted)
        {
            case "file":
                server.RaiseRemoved(old, new Season());
                break;
            case "series folder":
                old.SeriesId = Guid.NewGuid();
                server.RaiseRemoved(old, series);
                break;
            default:
                old.SeriesId = Guid.NewGuid();
                server.RaiseRemoved(old, new Folder());
                series.Id = old.SeriesId;
                server.RaiseRemoved(series);
                break;
        }

        var target = server.Series("Home Videos");
        target.ProviderIds.Clear();
        target.Path = "/cold/Home Videos";
        var moved = server.Episode(target, "/cold", Late);
        server.RaiseAdded(moved);

        Assert.Equal(ItemUpdateType.MetadataImport, await server.RefreshAsync(moved));
        Assert.Equal(Original, moved.DateCreated);
    }

    [Fact]
    public async Task ABetterVersionTakesTheDateOfTheOneItReplaces()
    {
        using var server = new DateAddedHarness();
        var old = server.Movie("/movies/The Matrix/The Matrix - 720p.mkv", Original);
        var better = server.Movie("/movies/The Matrix/The Matrix - 2160p.mkv", Late);
        server.RaiseAdded(better);
        await server.RefreshAsync(better);

        // Jellyfin demotes the old file with an edit, and deletes it later without an event.
        old.PrimaryVersionId = better.Id;
        server.RaiseUpdated(old, ItemUpdateType.MetadataEdit);

        Assert.Equal([better.Id], server.Queued());
        Assert.Equal(ItemUpdateType.MetadataImport, await server.RefreshAsync(better));
        Assert.Equal(Original, better.DateCreated);
    }

    [Fact]
    public async Task ADateSetByHandIsLeftAlone()
    {
        using var server = new DateAddedHarness();
        var moved = server.Movie("/cold/The Matrix.mkv", Late);
        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        server.RaiseAdded(moved);
        await server.RefreshAsync(moved);

        var chosen = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        moved.DateCreated = chosen;
        server.RaiseUpdated(moved, ItemUpdateType.MetadataEdit);

        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(moved));
        Assert.Equal(chosen, moved.DateCreated);
    }

    [Fact]
    public async Task ACopyFromBeforeTheLastScanWaitsForTheNextOneToEnd()
    {
        using var server = new DateAddedHarness();
        var scan = new DateAddedScanTask(server.Events);
        var copy = server.Movie("/kids/The Matrix.mkv", Late);
        server.RaiseAdded(copy);
        await server.RefreshAsync(copy);
        await scan.Run(new Progress<double>(), TestContext.Current.CancellationToken);

        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        Assert.Empty(server.Queued());

        await scan.Run(new Progress<double>(), TestContext.Current.CancellationToken);
        Assert.Equal([copy.Id], server.Queued());
    }

    [Fact]
    public void SavesOfOtherItemsAreIgnored()
    {
        using var server = new DateAddedHarness(keepOnDisk: true);
        server.RaiseUpdated(server.Movie("/movies/Heat.mkv", Late), ItemUpdateType.MetadataEdit);

        Assert.Empty(server.Queued());
        Assert.False(File.Exists(server.JournalPath));
    }

    /// <summary>None of these is a file somebody added, so none may give its date to one that is.</summary>
    [Fact]
    public async Task OnlyMoviesAndEpisodesWithAFileCount()
    {
        using var server = new DateAddedHarness();
        var missing = server.Movie("/hot/The Matrix.mkv", Original);
        missing.IsVirtualItem = true;
        var pathless = server.Movie("/hot/The Matrix.mkv", Original);
        pathless.Path = string.Empty;
        var trailer = server.Movie("/hot/The Matrix.mkv", Original);
        trailer.ExtraType = ExtraType.Trailer;
        var homeVideo = new Video { Id = Guid.NewGuid(), Path = "/hot/The Matrix.mkv", DateCreated = Original };
        homeVideo.ProviderIds["Imdb"] = "tt0133093";
        Assert.All<BaseItem>([missing, pathless, trailer, homeVideo], item => server.RaiseRemoved(item));

        var movie = server.Movie("/cold/The Matrix.mkv", Late);
        server.RaiseAdded(trailer);
        server.RaiseAdded(movie);

        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(movie));
        Assert.Equal(Late, movie.DateCreated);
    }

    [Fact]
    public async Task ALocalDateIsStillTheSameMoment()
    {
        using var server = new DateAddedHarness();
        var old = server.Movie("/hot/The Matrix.mkv", Original.ToLocalTime());
        var moved = server.Movie("/cold/The Matrix.mkv", Late);

        server.RaiseRemoved(old);
        server.RaiseAdded(moved);
        await server.RefreshAsync(moved);

        Assert.Equal(Original, moved.DateCreated);
        Assert.Equal(DateTimeKind.Utc, moved.DateCreated.Kind);
    }

    [Fact]
    public async Task AFailureIsLoggedAndTheRefreshGoesOn()
    {
        using var server = new DateAddedHarness();
        server.Start(new BrokenClock());
        var movie = server.Movie("/cold/The Matrix.mkv", Late);

        server.RaiseAdded(movie);
        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(movie));

        Assert.Equal(
            [
                (LogLevel.Error, "Could not read the waiting dates while keeping dates added"),
                (LogLevel.Error, "Could not handle a new item while keeping dates added"),
                (LogLevel.Error, "Could not restore the date added of /cold/The Matrix.mkv"),
            ],
            server.Messages);
    }

    // ---- a file replaced under the same name ----------------------------------

    [Fact]
    public async Task AReplacedFileKeepsTheStoredDate()
    {
        using var server = new DateAddedHarness();
        var movie = server.Movie("/movies/The Matrix.mkv", Late);
        var episode = server.Episode(server.Series("Breaking Bad"), "/tv", Late);
        foreach (var item in new BaseItem[] { movie, episode })
        {
            item.DateLastRefreshed = Original;
            server.Database.AddItem(item.Id, Original);

            Assert.Equal(ItemUpdateType.MetadataImport, await server.GuardAsync(item, TestContext.Current.CancellationToken));
            Assert.Equal(Original, item.DateCreated);
            Assert.Equal(DateTimeKind.Utc, item.DateCreated.Kind);
        }
    }

    [Fact]
    public async Task ADateIsNeverPutLaterOrMadeUp()
    {
        using var server = new DateAddedHarness();
        var movie = server.Movie("/movies/The Matrix.mkv", Original);
        movie.DateLastRefreshed = Original;

        Assert.Equal(ItemUpdateType.None, await server.GuardAsync(movie, TestContext.Current.CancellationToken));
        server.Database.AddItem(movie.Id, Late);
        Assert.Equal(ItemUpdateType.None, await server.GuardAsync(movie, TestContext.Current.CancellationToken));
        Assert.Equal(Original, movie.DateCreated);
    }

    [Fact]
    public async Task ANewItemIsNotLookedUp()
    {
        using var server = new DateAddedHarness();
        var movie = server.Movie("/movies/The Matrix.mkv", Late);
        server.Database.AddItem(movie.Id, Original);

        Assert.Equal(ItemUpdateType.None, await server.GuardAsync(movie, TestContext.Current.CancellationToken));
        await server.Database.Factory.DidNotReceiveWithAnyArgs().CreateDbContextAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task LogOnlyReportsAReplacedFile()
    {
        using var server = new DateAddedHarness(logOnly: true);
        var movie = server.Movie("/movies/The Matrix.mkv", Late);
        movie.DateLastRefreshed = Original;
        server.Database.AddItem(movie.Id, Original);

        Assert.Equal(ItemUpdateType.None, await server.GuardAsync(movie, TestContext.Current.CancellationToken));
        Assert.Equal(Late, movie.DateCreated);
        var (level, message) = Assert.Single(server.Messages);
        Assert.Equal(LogLevel.Information, level);
        Assert.Contains("/movies/The Matrix.mkv was replaced and would keep its date added", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ADatabaseFailureIsLoggedButACancelledRefreshIsNot()
    {
        using var server = new DateAddedHarness();
        var movie = server.Movie("/movies/The Matrix.mkv", Late);
        movie.DateLastRefreshed = Original;

        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        server.Database.Factory.CreateDbContextAsync(cancelled.Token).ThrowsAsync(new OperationCanceledException());
        await Assert.ThrowsAsync<OperationCanceledException>(() => server.GuardAsync(movie, cancelled.Token));
        Assert.Empty(server.Messages);

        server.Database.Factory.CreateDbContextAsync(CancellationToken.None).ThrowsAsync(new InvalidOperationException("locked"));
        Assert.Equal(ItemUpdateType.None, await server.GuardAsync(movie, CancellationToken.None));
        Assert.Equal([(LogLevel.Error, "Could not check the date added of /movies/The Matrix.mkv")], server.Messages);
    }

    // ---- the file -------------------------------------------------------------

    [Fact]
    public async Task ACleanShutdownCarriesAWaitingDateOver()
    {
        using var server = new DateAddedHarness();
        await server.Events.StartAsync(TestContext.Current.CancellationToken);
        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        Assert.False(File.Exists(server.JournalPath));

        await server.Events.StopAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(server.JournalPath));

        server.Start();
        Assert.True(File.Exists(server.JournalPath));
        await server.Events.StartAsync(TestContext.Current.CancellationToken);
        Assert.False(File.Exists(server.JournalPath));

        var moved = server.Movie("/cold/The Matrix.mkv", Late);
        server.RaiseAdded(moved);
        await server.RefreshAsync(moved);
        Assert.Equal(Original, moved.DateCreated);
    }

    [Fact]
    public async Task ACleanShutdownWithNothingWaitingLeavesNoFile()
    {
        using var server = new DateAddedHarness();
        await server.Events.StartAsync(TestContext.Current.CancellationToken);
        server.RaiseAdded(server.Movie("/cold/The Matrix.mkv", Late));

        await server.Events.StopAsync(TestContext.Current.CancellationToken);

        Assert.False(File.Exists(server.JournalPath));
    }

    [Fact]
    public async Task WithTheCrashOptionTheFileFollowsEveryMove()
    {
        using var server = new DateAddedHarness(keepOnDisk: true);
        await server.Events.StartAsync(TestContext.Current.CancellationToken);

        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        Assert.Contains("/hot/The Matrix.mkv", server.Journal, StringComparison.Ordinal);
        server.RaiseRemoved(server.Movie("/hot/Alien.mkv", Original, "tt0078748"));
        Assert.Contains("/hot/Alien.mkv", server.Journal, StringComparison.Ordinal);

        // Pull the plug: nothing is told to stop.
        server.Start();
        await server.Events.StartAsync(TestContext.Current.CancellationToken);
        Assert.True(File.Exists(server.JournalPath));

        foreach (var moved in new[] { server.Movie("/cold/The Matrix.mkv", Late), server.Movie("/cold/Alien.mkv", Late, "tt0078748") })
        {
            server.RaiseAdded(moved);
            await server.RefreshAsync(moved);
            Assert.Equal(Original, moved.DateCreated);
        }

        Assert.False(File.Exists(server.JournalPath));
    }

    [Fact]
    public async Task TurningAnOptionOffRemovesTheFile()
    {
        using var server = new DateAddedHarness();
        await server.Events.StartAsync(TestContext.Current.CancellationToken);
        var old = server.Movie("/hot/The Matrix.mkv", Original);
        server.RaiseRemoved(old);

        server.Configure(options => options.KeepPendingDatesOnDisk = true);
        Assert.True(File.Exists(server.JournalPath));
        server.Configure(options => options.KeepPendingDatesOnDisk = false);
        Assert.False(File.Exists(server.JournalPath));

        server.Configure(options => options.KeepPendingDatesOnDisk = true);
        server.Configure(options => options.RestoreDateAdded = false);
        Assert.False(File.Exists(server.JournalPath));

        // And what was remembered is gone with it.
        server.Configure(options => options.RestoreDateAdded = true);
        var moved = server.Movie("/cold/The Matrix.mkv", Late);
        server.RaiseAdded(moved);
        Assert.Equal(ItemUpdateType.None, await server.RefreshAsync(moved));
    }

    [Fact]
    public async Task AFailedWriteIsMadeUpForByTheNext()
    {
        using var server = new DateAddedHarness(keepOnDisk: true);
        await server.Events.StartAsync(TestContext.Current.CancellationToken);

        // A file where the folder should be is a disk that says no.
        Directory.CreateDirectory(Path.GetDirectoryName(server.Plugin.DataFolderPath)!);
        await File.WriteAllTextAsync(server.Plugin.DataFolderPath, string.Empty, TestContext.Current.CancellationToken);
        server.RaiseRemoved(server.Movie("/hot/The Matrix.mkv", Original));
        Assert.Equal([(LogLevel.Error, "Could not write down the waiting dates while keeping dates added")], server.Messages);

        File.Delete(server.Plugin.DataFolderPath);
        server.RaiseRemoved(server.Movie("/hot/Alien.mkv", Original, "tt0078748"));
        Assert.Contains("Alien", server.Journal, StringComparison.Ordinal);
        Assert.Contains("The Matrix", server.Journal, StringComparison.Ordinal);
    }

    // ---- wiring ---------------------------------------------------------------

    [Fact]
    public void TheHooksShareOneMemory()
    {
        using var server = new DateAddedHarness();
        var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(Substitute.For<ILibraryManager>())
            .AddSingleton(Substitute.For<IProviderManager>())
            .AddSingleton(Substitute.For<IFileSystem>())
            .AddSingleton(server.Database.Factory);
        new PluginServiceRegistrator().RegisterServices(services, Substitute.For<IServerApplicationHost>());
        using var provider = services.BuildServiceProvider();

        Assert.Same(provider.GetRequiredService<DateAddedEvents>(), Assert.Single(provider.GetServices<IHostedService>()));

        // Jellyfin builds these three itself, from whatever is registered.
        Assert.Equal("Original date added", ActivatorUtilities.CreateInstance<DateAddedProvider>(provider).Name);
        Assert.Equal("Original date added (replaced files)", ActivatorUtilities.CreateInstance<DateGuardProvider>(provider).Name);
        Assert.NotNull(ActivatorUtilities.CreateInstance<DateAddedScanTask>(provider));
    }

    [Fact]
    public void EveryOptionIsOffAndOnThePage()
    {
        using var server = new DateAddedHarness(restore: false);
        var options = new Configuration.PluginConfiguration();
        Assert.False(options.RestoreDateAdded || options.KeepPendingDatesOnDisk || options.DateAddedLogOnly);

        using var page = new StreamReader(typeof(Plugin).Assembly.GetManifestResourceStream(Assert.Single(server.Plugin.GetPages()).EmbeddedResourcePath)!);
        var html = page.ReadToEnd();
        Assert.All(
            [nameof(options.RestoreDateAdded), nameof(options.KeepPendingDatesOnDisk), nameof(options.DateAddedLogOnly)],
            name =>
            {
                Assert.Contains($".checked = results[0].{name};", html, StringComparison.Ordinal);
                Assert.Contains($"config.{name} = ", html, StringComparison.Ordinal);
            });
    }

    private sealed class BrokenClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => throw new InvalidOperationException("no time");
    }
}
