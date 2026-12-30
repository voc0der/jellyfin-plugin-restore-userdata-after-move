using Jellyfin.Plugin.UserDataRestore.Core.Dates;

namespace Jellyfin.Plugin.UserDataRestore.Core.Tests;

/// <summary>
/// Which new item gets the date of which removed one, driven the way a server
/// drives it: events in the order Gate 0 recorded them (evidence/dates).
/// </summary>
public class DateKeeperTests
{
    private static readonly DateTime Original = new(2015, 5, 5, 5, 5, 5, DateTimeKind.Utc);
    private static readonly DateTime Late = new(2026, 12, 30, 20, 0, 0, DateTimeKind.Utc);
    private static readonly Dictionary<string, string> Matrix = new() { ["Imdb"] = "tt0133093", ["Tmdb"] = "603" };
    private static readonly Dictionary<string, string> Show = new() { ["Tvdb"] = "81189", ["Imdb"] = "tt0903747" };

    private readonly TestClock _clock = new(Late);
    private readonly DateKeeper _keeper;

    public DateKeeperTests() => _keeper = new DateKeeper(_clock, StringComparison.Ordinal);

    [Fact]
    public void LinesOnlyBuildUpWhileSomebodyCollectsThem()
    {
        _keeper.RecordChanges(false);
        _keeper.Removed(Movie("/hot/The Matrix/The Matrix.mkv", Original, Matrix));
        Assert.False(_keeper.HasChanges);
        Assert.Single(_keeper.Snapshot());

        _keeper.RecordChanges(true);
        _keeper.Removed(Movie("/hot/Heat/Heat.mkv", Original, new() { ["Imdb"] = "tt0113277" }));
        Assert.True(_keeper.HasChanges);
        Assert.Single(_keeper.DrainChanges().Added);
        Assert.False(_keeper.HasChanges);
    }

    // ---- moves ----------------------------------------------------------------

    [Fact]
    public void AMovedMovieGetsItsDateBack()
    {
        var old = Movie("/hot/The Matrix/The Matrix.mkv", Original, Matrix);
        var moved = Movie("/cold/The Matrix/The Matrix.mkv", Late, Matrix);

        Assert.Empty(_keeper.Removed(old));
        _keeper.Added(Unidentified(moved));

        Assert.Equal(Original, _keeper.FindOriginalDate(moved, firstRefresh: true));
    }

    [Fact]
    public void ANewItemScannedBeforeTheOldOneIsRemovedIsRefreshedAgain()
    {
        var old = Movie("/hot/The Matrix/The Matrix.mkv", Original, Matrix);
        var moved = Movie("/cold/The Matrix/The Matrix.mkv", Late, Matrix);

        Assert.Null(Arrive(moved));
        Assert.False(_keeper.IsPending(moved.Id));

        var restoration = Assert.Single(_keeper.Removed(old));
        Assert.Equal(new Restoration(moved.Id, moved.Path, Late, Original), restoration);
        Assert.True(_keeper.IsPending(moved.Id));

        Assert.Equal(Original, _keeper.FindOriginalDate(moved, firstRefresh: false));
        Assert.True(_keeper.IsPending(moved.Id));
        Save(moved, Original);
        Assert.False(_keeper.IsPending(moved.Id));
    }

    [Fact]
    public void ARenameWithoutProviderIdsMatchesOnThePathApartFromTheExtension()
    {
        _keeper.Removed(Movie("/m/Home Video/Home Video.avi", Original));

        Assert.Null(Arrive(Movie("/m/Home Video 2/Home Video 2.mkv", Late)));
        Assert.Equal(Original, Arrive(Movie("/m/Home Video/Home Video.mkv", Late)));
    }

    [Theory]
    [InlineData("/m/Dr. No", "/m/Dr. Strangelove", true, false)]
    [InlineData("/m/Dr. No", "/m/Dr. No", true, true)]
    [InlineData("/m/.hidden", "/m/.other", false, false)]
    [InlineData("/m/no extension", "/m/no extension.mkv", false, true)]
    [InlineData("/m.old/film", "/m.new/film", false, false)]
    public void OnlyARealExtensionIsIgnored(string before, string after, bool folder, bool same)
    {
        _keeper.Removed(Movie(before, Original) with { IsFolder = folder });

        Assert.Equal(same ? Original : null, Arrive(Movie(after, Late) with { Id = Guid.NewGuid(), IsFolder = folder }));
    }

    [Fact]
    public void PathsAreComparedTheWayTheHostComparesThem()
    {
        var windows = new DateKeeper(_clock, StringComparison.OrdinalIgnoreCase);
        windows.Removed(Movie(@"D:\Films\Heat.avi", Original));
        _keeper.Removed(Movie(@"D:\Films\Heat.avi", Original));
        var renamed = Movie(@"d:\films\heat.mkv", Late);

        Assert.Equal(Original, windows.FindOriginalDate(renamed, firstRefresh: true));
        Assert.Null(_keeper.FindOriginalDate(renamed, firstRefresh: true));
    }

    [Fact]
    public void ASecondMoveBeforeTheFirstWasHandledKeepsTheDate()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Added(Movie("/b/M/M.mkv", Late));

        // Gone again before a refresh identified it.
        _keeper.Removed(Movie("/b/M/M.mkv", Late, Matrix));

        Assert.Equal(Original, Arrive(Movie("/c/M/M.mkv", Late, Matrix)));
    }

    [Fact]
    public void AChainOfMovesCarriesTheDateAllTheWay()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        foreach (var item in new[] { "b", "c", "a", "b" }.Select(folder => Movie($"/{folder}/M/M.mkv", Late, Matrix)))
        {
            Assert.Equal(Original, Arrive(item));
            Save(item, Original);
            _keeper.ScanFinished();
            _keeper.Removed(item with { DateCreated = Original });
        }
    }

    [Fact]
    public void AStopOnTheWayDoesNotPassOffItsOwnDate()
    {
        // Moved twice before anyone noticed that the first file had gone.
        _keeper.Removed(Movie("/x/Unrelated/Unrelated.mkv", Original));
        Arrive(Movie("/cold/b/M/M.mp4", Late, Matrix));
        _keeper.Removed(Movie("/cold/b/M/M.mp4", Late, Matrix));
        _keeper.Added(Movie("/cold/a/M/M - 2160p.mkv", Late.AddHours(1)));
        _keeper.Removed(Movie("/hot/b/M/M.mkv", Original, Matrix));

        var next = Restarted(_keeper.Snapshot());

        var final = Movie("/cold/a/M/M - 2160p.mkv", Late.AddHours(1), Matrix);
        Assert.Equal(Original, _keeper.FindOriginalDate(final, firstRefresh: true));
        Assert.Equal(Original, next.FindOriginalDate(final, firstRefresh: true));
        Save(final, Original);
        Assert.Single(_keeper.Snapshot(), line => line.Op == JournalOp.Removed);
    }

    [Fact]
    public void TwoStopsOnTheWayDoNotPassOffTheirDateEither()
    {
        // Only the folder it stopped in was scanned, so the first file has not been missed yet.
        Arrive(Movie("/cold/M/M - 2160p.mkv", Late, Matrix));
        _keeper.Removed(Movie("/cold/M/M - 2160p.mkv", Late, Matrix));
        var second = Movie("/cold/M/M.mkv", Late.AddHours(1), Matrix);
        Assert.Equal(Late, Arrive(second));
        Save(second, Late);

        _keeper.Removed(second with { DateCreated = Late });
        _keeper.Removed(Movie("/hot/M/M.mkv", Original, Matrix));

        Assert.Equal(Original, Arrive(Movie("/cold/M/M.mp4", Late.AddHours(2), Matrix)));
    }

    // ---- what must not match --------------------------------------------------

    [Fact]
    public void OneProviderIdThatDisagreesRulesTheMatchOut()
    {
        _keeper.Removed(Movie("/m/M/M.avi", Original, Matrix));

        Assert.Null(Arrive(Movie("/m/M/M.mkv", Late, new() { ["Imdb"] = "tt0133093", ["Tmdb"] = "604" })));
    }

    [Fact]
    public void ABoxSetIdIsNotAnIdentity()
    {
        _keeper.Removed(Movie("/m/One/One.mkv", Original, new() { ["TmdbCollection"] = "2344", ["Tmdb"] = "603" }));

        Assert.Null(Arrive(Movie("/m/Two/Two.mkv", Late, new() { ["TmdbCollection"] = "2344", ["Imdb"] = "tt0234215" })));
    }

    [Fact]
    public void ABlankProviderIdCountsForNothing()
    {
        _keeper.Removed(Movie("/m/One/One.mkv", Original, new() { ["Imdb"] = " " }));

        Assert.Null(Arrive(Movie("/m/Two/Two.mkv", Late, new() { ["Imdb"] = " " })));
    }

    [Fact]
    public void MoviesNeverMatchEpisodes()
    {
        _keeper.Removed(Movie("/m/X/X.mkv", Original, Show));

        Assert.Null(Arrive(Episode("/m/X/X.mkv", Late, 1, 1, Show)));
        Assert.Equal(Fit.None, new ItemMatcher(StringComparison.Ordinal).Compare(Movie("/x.mkv", Original), Episode("/x.mkv", Late, 1, 1)));
    }

    [Fact]
    public void AnItemThatWasAlreadyThereIsLeftAlone()
    {
        _keeper.Removed(Movie("/hot/M/M.mkv", Original, Matrix));

        Assert.Null(_keeper.FindOriginalDate(Movie("/other/M/M.mkv", Late, Matrix), firstRefresh: false));
        Assert.False(_keeper.Tracks(Movie("/other/M/M.mkv", Late).Id));
    }

    [Fact]
    public void ADateIsOnlyEverMovedEarlier()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Late.AddDays(3), Matrix));

        Assert.Null(Arrive(Movie("/b/M/M.mkv", Late, Matrix)));
        Assert.False(_keeper.DrainChanges().Waiting);
    }

    [Fact]
    public void ADateSomethingElseAlreadyPutRightIsLeftAlone()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Added(Movie("/b/M/M.mkv", Late));

        // An NFO brought it back, to the second.
        Assert.Null(_keeper.FindOriginalDate(Movie("/b/M/M.mkv", Original.AddMilliseconds(400), Matrix), firstRefresh: true));
        Assert.False(_keeper.DrainChanges().Waiting);
    }

    [Fact]
    public void AnEarlierDateFromElsewhereWins()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Added(Movie("/b/M/M.mkv", Late));

        Assert.Null(_keeper.FindOriginalDate(Movie("/b/M/M.mkv", Original.AddYears(-1), Matrix), firstRefresh: true));
    }

    // ---- episodes -------------------------------------------------------------

    [Fact]
    public void AnEpisodeMatchesOnItsSeriesAndNumbers()
    {
        _keeper.Removed(Episode("/hot/Show/S01/one.mkv", Original, 1, 1, Show));

        Assert.Null(Arrive(Episode("/cold/Show/S01/two.mkv", Late, 1, 2, Show)));
        Assert.Null(Arrive(Episode("/cold/Show/S02/one.mkv", Late, 2, 1, Show)));
        Assert.Equal(Original, Arrive(Episode("/cold/Show/S01/one.mkv", Late, 1, 1, Show)));
    }

    [Fact]
    public void AnEpisodeWithoutNumbersNeedsThePath()
    {
        _keeper.Removed(Episode("/hot/Show/special.mkv", Original, null, null, Show));

        Assert.Null(Arrive(Episode("/cold/Show/other.mkv", Late, null, null, Show)));
        Assert.Equal(Original, Arrive(Episode("/hot/Show/special.mp4", Late, null, null, Show)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EpisodesOfADeletedFolderWaitForTheirSeries(bool seriesFirst)
    {
        var series = Guid.NewGuid();
        var one = Episode("/hot/Drama/Show/S01E01.mkv", Original, 1, 1);
        var two = Episode("/hot/Drama/Show/S01E02.mkv", Original.AddDays(7), 1, 2);

        if (seriesFirst)
        {
            Assert.Empty(_keeper.SeriesRemoved(series, "/hot/Drama/Show", Show));
        }

        Assert.Empty(_keeper.EpisodeRemoved(one, series));
        Assert.Empty(_keeper.EpisodeRemoved(two, series));

        if (!seriesFirst)
        {
            Assert.Empty(_keeper.SeriesRemoved(series, "/hot/Drama/Show", Show));
        }

        Assert.Equal(Original, Arrive(Episode("/cold/Drama/Show/S01E01.mkv", Late, 1, 1, Show)));
        Assert.Equal(Original.AddDays(7), Arrive(Episode("/cold/Drama/Show/S01E02.mkv", Late, 1, 2, Show)));
    }

    // ---- titles without provider IDs ------------------------------------------

    [Theory]
    [InlineData("/hot/movies/Home/Home.avi", "/cold/films/Home/Home.mkv", true)]
    [InlineData("/hot/movies/Home.mkv", "/cold/movies/Home.mkv", true)]
    [InlineData("/hot/movies/Home.mkv", "/cold/films/Home.mkv", false)]
    [InlineData("/hot/movies/Home/Home.mkv", "/cold/movies/Home (2001)/Home.mkv", false)]
    [InlineData("/hot/movies/Home/Home.mkv", "/cold/movies/Home/Home - 2160p.mkv", false)]
    [InlineData("/Home.mkv", "/cold/Home.mkv", false)]
    public void AMovieNoProviderKnowsMatchesOnItsFolderAndFile(string before, string after, bool same)
    {
        _keeper.Removed(Movie(before, Original));

        Assert.Equal(same ? Original : null, Arrive(Movie(after, Late)));
    }

    [Theory]
    [InlineData("/hot/Home", "/hot/Home/S01/one.avi", "/cold/Home", "/cold/Home/S01/one.mkv", true)]
    [InlineData("/hot/Home/", "/hot/Home/one.mkv", "/cold/x/Home", "/cold/x/Home/one.mkv", true)]
    [InlineData("/hot/Home", "/hot/Home/S01/one.mkv", "/cold/Away", "/cold/Away/S01/one.mkv", false)]
    [InlineData("/hot/Home", "/hot/Home/S01/one.mkv", "/cold/Home", "/cold/Home/S02/one.mkv", false)]
    [InlineData("/hot/Home", "/hot/Home 2/S01/one.mkv", "/cold/Home", "/cold/Home 2/S01/one.mkv", false)]
    [InlineData(null, "/hot/Home/S01/one.mkv", "/cold/Home", "/cold/Home/S01/one.mkv", false)]
    [InlineData("", "/hot/Home/S01/one.mkv", "", "/hot/Home/S01/one.mp4", true)]
    public void AnEpisodeNoProviderKnowsMatchesOnItsPlaceInTheShow(string? hot, string before, string? cold, string after, bool same)
    {
        _keeper.Removed(Episode(before, Original, null, null) with { SeriesPath = hot });

        Assert.Equal(same ? Original : null, Arrive(Episode(after, Late, null, null) with { SeriesPath = cold }));
    }

    [Theory]
    [InlineData(1, null, true)]
    [InlineData(null, null, true)]
    [InlineData(1, 6, false)]
    [InlineData(2, null, false)]
    public void AnEpisodeThatLostItsNumberMatchesOnItsPlaceInTheShow(int? season, int? episode, bool same)
    {
        _keeper.Removed(Episode("/hot/Show/S01/S01E05.mkv", Original, season, episode, Show) with { SeriesPath = "/hot/Show" });

        Assert.Equal(same ? Original : null, Arrive(Episode("/cold/Show/S01/S01E05.mkv", Late, 1, 5, Show) with { SeriesPath = "/cold/Show" }));
    }

    [Fact]
    public void AnIdOnOneSideOnlyDoesNotRuleOutTheSamePlace()
    {
        _keeper.Removed(Movie("/hot/Heat/Heat.mkv", Original));

        Assert.Equal(Original, Arrive(Movie("/cold/Heat/Heat.mkv", Late, Matrix)));
    }

    [Fact]
    public void DifferentIdsRuleOutTheSamePlace()
    {
        _keeper.Removed(Movie("/hot/Dune/Dune.mkv", Original, new() { ["Tmdb"] = "841" }));

        Assert.Null(Arrive(Movie("/cold/Dune/Dune.mkv", Late, new() { ["Tmdb"] = "438631" })));
    }

    [Fact]
    public void PlacesAreComparedTheWayTheHostComparesThem()
    {
        var windows = new DateKeeper(_clock, StringComparison.OrdinalIgnoreCase);
        windows.Removed(Episode(@"D:\Shows\Home\one.mkv", Original, null, null) with { SeriesPath = @"D:\Shows\Home" });

        Assert.Equal(Original, windows.FindOriginalDate(Episode(@"E:\tv\home\One.mkv", Late, null, null) with { SeriesPath = @"e:\TV\home" }, firstRefresh: true));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(100, false)]
    public void NobodyGuessesBetweenTwoTitlesFromTheSamePlace(int daysApart, bool same)
    {
        _keeper.Removed(Movie("/a/movies/Home/Home.mkv", Original));
        _keeper.Removed(Movie("/b/movies/Home/Home.mkv", Original.AddDays(daysApart)));

        Assert.Equal(same ? Original : null, Arrive(Movie("/c/movies/Home/Home.mkv", Late)));
    }

    [Fact]
    public void MoreOfThePathDecidesBetweenTwoTitlesFromTheSamePlace()
    {
        _keeper.Removed(Movie("/hot/old/Home/Home.mkv", Original));
        _keeper.Removed(Movie("/hot/movies/Home/Home.mkv", Original.AddDays(100)));

        Assert.Equal(Original.AddDays(100), Arrive(Movie("/cold/movies/Home/Home.mkv", Late)));
    }

    [Fact]
    public void TwoFilesInOneFolderAreVersionsOfOneTitle()
    {
        _keeper.Removed(Movie("/m/Home/Home.avi", Original.AddDays(100)));
        _keeper.Removed(Movie("/m/Home/Home.mp4", Original) with { Id = Guid.NewGuid() });

        Assert.Equal(Original, Arrive(Movie("/m/Home/Home.mkv", Late)));
    }

    [Fact]
    public void ADateAlreadyGivenIsKeptWhenASecondTitleFromTheSamePlaceGoes()
    {
        var moved = Movie("/c/movies/Home/Home.mkv", Late);
        _keeper.Removed(Movie("/a/movies/Home/Home.mkv", Original));
        Assert.Equal(Original, Arrive(moved));
        Save(moved, Original);

        Assert.All(_keeper.Removed(Movie("/b/movies/Home/Home.mkv", Original.AddDays(-100))), again => Assert.Equal(Original, again.To));
        Assert.Null(_keeper.FindOriginalDate(moved with { DateCreated = Original }, firstRefresh: false));
    }

    [Fact]
    public void AnIdBeatsTheSamePlace()
    {
        var identified = Movie("/cold/The Matrix (1999)/The Matrix.mkv", Late, Matrix);
        var sameName = Movie("/other/Matrix/Matrix.mkv", Late);
        Arrive(sameName);
        Arrive(identified);

        var restoration = Assert.Single(_keeper.Removed(Movie("/hot/Matrix/Matrix.mkv", Original, Matrix)));
        Assert.Equal(identified.Id, restoration.Id);
    }

    [Fact]
    public void TheSamePathBeatsTheSamePlace()
    {
        var here = Movie("/hot/movies/Home/Home.mkv", Late);
        Arrive(Movie("/cold/movies/Home/Home.mkv", Late));
        Arrive(here);

        var restoration = Assert.Single(_keeper.Removed(Movie("/hot/movies/Home/Home.avi", Original)));
        Assert.Equal(here.Id, restoration.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EpisodesOfADeletedShowNoProviderKnowsGetItsFolder(bool seriesFirst)
    {
        var series = Guid.NewGuid();
        var old = Episode("/hot/Drama/Home/one.mkv", Original, null, null);
        if (seriesFirst)
        {
            _keeper.SeriesRemoved(series, "/hot/Drama/Home", new Dictionary<string, string>());
        }

        _keeper.EpisodeRemoved(old, series);
        if (!seriesFirst)
        {
            _keeper.SeriesRemoved(series, "/hot/Drama/Home", new Dictionary<string, string>());
        }

        Assert.Equal(Original, Arrive(Episode("/cold/Home/one.mkv", Late, null, null) with { SeriesPath = "/cold/Home" }));
    }

    // ---- several copies and versions ------------------------------------------

    [Fact]
    public void TwoNewItemsThatBothFitGetNothing()
    {
        var one = Movie("/b/M/M.mkv", Late, Matrix);
        var two = Movie("/c/M/M.mkv", Late, Matrix);
        Arrive(one);
        Arrive(two);

        Assert.Empty(_keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix)));
        Assert.Empty(_keeper.ScanFinished());
        Assert.Null(_keeper.FindOriginalDate(one, firstRefresh: false));
        Assert.Null(_keeper.FindOriginalDate(two, firstRefresh: false));
    }

    [Fact]
    public void TwoCopiesThatMoveTogetherKeepTheirOwnDates()
    {
        _keeper.Removed(Movie("/hot/movies4k/M/M.mkv", Original.AddYears(5), Matrix));
        _keeper.Removed(Movie("/hot/movies/M/M.mkv", Original, Matrix));

        Assert.Equal(Original.AddYears(5), Arrive(Movie("/cold/movies4k/M/M.mkv", Late, Matrix)));
        Assert.Equal(Original, Arrive(Movie("/cold/movies/M/M.mkv", Late, Matrix)));
    }

    [Fact]
    public void MovingOneCopyLeavesARecentSecondCopyAlone()
    {
        var copy = Movie("/movies4k/M/M.mkv", Late, Matrix);
        Arrive(copy);
        Assert.Empty(_keeper.ScanFinished());

        Assert.Empty(_keeper.Removed(Movie("/hot/M/M.mkv", Original, Matrix)));
        Assert.Null(_keeper.FindOriginalDate(copy, firstRefresh: false));

        var moved = Movie("/cold/M/M.mkv", Late, Matrix);
        Assert.Equal(Original, Arrive(moved));
        Save(moved, Original);
        Assert.Empty(_keeper.ScanFinished());
        Assert.False(_keeper.IsPending(copy.Id));
    }

    [Fact]
    public void AnOldFileNoticedOnlyByALaterScanStillGivesItsDate()
    {
        // Jellyfin skips a library folder that looks empty, so the old item can
        // outlive the scan that found the new one.
        var moved = Movie("/cold/M/M.mkv", Late, Matrix);
        Arrive(moved);
        _keeper.ScanFinished();

        Assert.Empty(_keeper.Removed(Movie("/hot/M/M.mkv", Original, Matrix)));
        Assert.Equal(moved.Id, Assert.Single(_keeper.ScanFinished()).Id);
        Assert.Equal(Original, _keeper.FindOriginalDate(moved, firstRefresh: false));
    }

    [Fact]
    public void EveryVersionOfOneNewTitleSharesTheDate()
    {
        _keeper.Removed(Movie("/hot/M/M.mkv", Original, Matrix));
        var primary = Movie("/cold/M/M - 2160p.mkv", Late, Matrix);
        var alternate = Movie("/cold/M/M - 1080p.mkv", Late, Matrix) with { VersionOf = primary.Id };
        _keeper.Added(primary);

        // Jellyfin refreshes the alternate first.
        Assert.Equal(Original, _keeper.FindOriginalDate(alternate, firstRefresh: true));
        Save(alternate, Original);
        Assert.Equal(Original, _keeper.FindOriginalDate(primary, firstRefresh: true));
    }

    [Fact]
    public void VersionsThatMoveTogetherKeepTheirOwnDates()
    {
        var bigger = Movie("/hot/M/M - 2160p.mkv", Original.AddYears(5), Matrix);
        var smaller = Movie("/hot/M/M - 1080p.mkv", Original, Matrix) with { VersionOf = bigger.Id };
        var newBigger = Movie("/cold/M/M - 2160p.mkv", Late, Matrix);
        var newSmaller = Movie("/cold/M/M - 1080p.mkv", Late, Matrix) with { VersionOf = newBigger.Id };

        // The new files first, and the date that fits worse first: what the
        // plugin wrote on the strength of it has to give way.
        Arrive(newBigger);
        Assert.Null(_keeper.FindOriginalDate(newSmaller, firstRefresh: true));
        _keeper.Removed(smaller);
        Assert.Equal(Original, _keeper.FindOriginalDate(newBigger, firstRefresh: false));
        _keeper.Removed(bigger);

        Assert.Equal(Original.AddYears(5), _keeper.FindOriginalDate(newBigger with { DateCreated = Original }, firstRefresh: false));
        Assert.Equal(Original, _keeper.FindOriginalDate(newSmaller, firstRefresh: false));
    }

    [Fact]
    public void AVersionThatTakesOverInheritsTheDate()
    {
        var old = Movie("/m/Alien/Alien - 1080p.mkv", Original, Matrix);
        var better = Movie("/m/Alien/Alien - 2160p.mkv", Late, Matrix);
        _keeper.Added(Unidentified(better));

        Assert.Empty(_keeper.Superseded(old with { VersionOf = better.Id }, better.Id));

        Assert.Equal(Original, _keeper.FindOriginalDate(better, firstRefresh: true));
    }

    [Fact]
    public void ANewTitleWithTwoVersionsIsNotAnUpgrade()
    {
        var primary = Movie("/m/New/New - 2160p.mkv", Late, Matrix);
        var alternate = Movie("/m/New/New - 1080p.mkv", Late.AddYears(-3), Matrix) with { VersionOf = primary.Id };
        _keeper.Added(primary);
        Assert.Null(_keeper.FindOriginalDate(alternate, firstRefresh: true));

        Assert.Empty(_keeper.Superseded(alternate, primary.Id));
        Assert.Null(_keeper.FindOriginalDate(primary, firstRefresh: true));

        // Nor is one whose new primary was never seen to arrive.
        Assert.Empty(_keeper.Superseded(alternate, Guid.NewGuid()));
    }

    [Fact]
    public void AVersionAnnouncedAgainWhenTheOldOneGoesGetsTheDate()
    {
        var old = Movie("/m/M/M.mkv", Original, Matrix);
        var second = Movie("/m/M/M - 2160p.mkv", Late, Matrix);

        // Beside the old file it is an alternate, and nothing was removed yet.
        Assert.Null(_keeper.FindOriginalDate(second with { VersionOf = old.Id }, firstRefresh: true));
        _keeper.ScanFinished();

        _keeper.Removed(old);
        _keeper.Added(Unidentified(second));
        Assert.Equal(Original, _keeper.FindOriginalDate(second, firstRefresh: true));
    }

    // ---- after the match ------------------------------------------------------

    [Fact]
    public void AnOverlappingRefreshGetsTheSameDateAgain()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Assert.Equal(Original, Arrive(moved));
        Assert.Null(_keeper.FindOriginalDate(moved with { DateCreated = Original }, firstRefresh: false));
        Save(moved, Original);
        _keeper.ScanFinished();

        // A refresh that started earlier still holds the late date.
        Assert.Equal(Original, _keeper.FindOriginalDate(moved, firstRefresh: false));
        Save(moved, Late);
        Assert.True(_keeper.IsPending(moved.Id));
        Save(moved, Original);
        Assert.False(_keeper.IsPending(moved.Id));
    }

    [Fact]
    public void ADateThatKeepsBeingOverwrittenIsGivenUpOn()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Arrive(moved);

        var refreshes = 0;
        for (Save(moved, Late); _keeper.IsPending(moved.Id) && refreshes < 50; Save(moved, Late))
        {
            _keeper.FindOriginalDate(moved, firstRefresh: false);
            refreshes++;
        }

        Assert.InRange(refreshes, 1, 10);
    }

    [Fact]
    public void ADateSetByHandIsForgottenAbout()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Arrive(moved);
        Save(moved, Original);

        var chosen = new DateTime(2020, 2, 2, 0, 0, 0, DateTimeKind.Utc);
        _keeper.Updated(moved with { DateCreated = chosen }, edited: true);

        Assert.Null(_keeper.FindOriginalDate(moved with { DateCreated = chosen }, firstRefresh: false));

        // And the next move carries the chosen date.
        _keeper.Removed(moved with { DateCreated = chosen });
        Assert.Equal(chosen, Arrive(Movie("/c/M/M.mkv", Late, Matrix)));
    }

    [Fact]
    public void ADateSetByHandBeforeTheOldItemGoesIsKept()
    {
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Arrive(moved);
        _keeper.Updated(moved with { DateCreated = new(2020, 2, 2, 0, 0, 0, DateTimeKind.Utc) }, edited: true);

        Assert.Empty(_keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix)));
        Assert.Empty(_keeper.ScanFinished());
    }

    [Fact]
    public void EditingOnlyTheTitleIsNotEditingTheDate()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        _keeper.Added(moved);

        // The web editor sends the date back without its last digits.
        _keeper.Updated(moved with { DateCreated = Late.AddTicks(-1234) }, edited: true);

        Assert.Equal(Original, _keeper.FindOriginalDate(moved, firstRefresh: true));
    }

    [Fact]
    public void ASavedItemNobodyIsWaitingForChangesNothing()
    {
        _keeper.Updated(Movie("/b/M/M.mkv", Original, Matrix), edited: true);
        Assert.Empty(_keeper.DrainChanges().Added);
    }

    [Fact]
    public void AReportedItemIsNotReportedAgain()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Assert.Equal(Original, Arrive(moved));

        _keeper.Settle(moved.Id);
        _keeper.Settle(Guid.NewGuid());

        Assert.False(_keeper.IsPending(moved.Id));
        Assert.Null(_keeper.FindOriginalDate(moved, firstRefresh: false));
        Assert.False(_keeper.DrainChanges().Waiting);

        // Nothing was written, so a save with the late date is what to expect.
        Save(moved, Late);
        Assert.False(_keeper.IsPending(moved.Id));

        // The next move still reports the date the title should have.
        _keeper.Removed(moved);
        Assert.Equal(Original, Arrive(Movie("/c/M/M.mkv", Late, Matrix)));
    }

    // ---- time -----------------------------------------------------------------

    [Fact]
    public void EverythingIsForgottenAfterThirtyDays()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.SeriesRemoved(Guid.NewGuid(), "/a/S", Show);
        _keeper.EpisodeRemoved(Episode("/a/S/S01E01.mkv", Original, 1, 1), Guid.NewGuid());
        var bystander = Movie("/x/X.mkv", Late);
        _keeper.Added(bystander);
        _keeper.DrainChanges();

        _clock.Advance(TimeSpan.FromDays(31));

        Assert.Null(Arrive(Movie("/b/M/M.mkv", Late, Matrix)));
        Assert.False(_keeper.Tracks(bystander.Id));
        var batch = _keeper.DrainChanges();
        Assert.True(batch.Expired);
        Assert.False(batch.Waiting);
    }

    [Fact]
    public void ATitleDeletedAndAddedAgainWithinThatTimeKeepsItsDate()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _clock.Advance(TimeSpan.FromDays(29));

        Assert.Equal(Original, Arrive(Movie("/a/M/M.mkv", Late, Matrix)));
    }

    [Fact]
    public void ClearingForgetsEverything()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Clear();

        Assert.Null(Arrive(Movie("/b/M/M.mkv", Late, Matrix)));
        Assert.Empty(_keeper.Snapshot());
        Assert.False(_keeper.DrainChanges().Waiting);
    }

    // ---- restarts -------------------------------------------------------------

    [Fact]
    public void AWaitingDateSurvivesARestart()
    {
        var superseded = Movie("/m/Alien/Alien - 1080p.mkv", Original, new() { ["Tmdb"] = "348" });
        var better = Movie("/m/Alien/Alien - 2160p.mkv", Late, new() { ["Tmdb"] = "348" });
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Added(better);
        _keeper.Superseded(superseded, better.Id);

        var next = Restarted(_keeper.Snapshot());

        Assert.True(next.IsPending(better.Id));
        Assert.Equal(Original, next.FindOriginalDate(better, firstRefresh: false));
        Assert.Equal(Original, next.FindOriginalDate(Movie("/b/M/M.mkv", Late, Matrix), firstRefresh: true));
    }

    [Fact]
    public void AnItemThatArrivedBeforeTheRestartIsLookedAtAgainOnce()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var stranger = Movie("/b/Other/Other.mkv", Late, new() { ["Tmdb"] = "1" });
        _keeper.Added(stranger);

        var next = Restarted(_keeper.DrainChanges().Added);

        Assert.True(next.IsPending(stranger.Id));
        Assert.Null(next.FindOriginalDate(stranger, firstRefresh: false));
        Assert.False(next.IsPending(stranger.Id));
    }

    [Fact]
    public void ACrashBetweenTheSaveAndItsLineCostsNothing()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Arrive(moved);

        var next = Restarted(_keeper.DrainChanges().Added);

        Assert.Null(next.FindOriginalDate(moved with { DateCreated = Original }, firstRefresh: false));
        Assert.False(next.DrainChanges().Waiting);
        Assert.Empty(next.Snapshot());
    }

    [Fact]
    public void AFinishedDateIsNotTakenBack()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var moved = Movie("/b/M/M.mkv", Late, Matrix);
        Arrive(moved);
        Save(moved, Original);

        var next = Restarted(_keeper.DrainChanges().Added);

        Assert.False(next.DrainChanges().Waiting);
        Assert.Null(next.FindOriginalDate(Movie("/c/M/M.mkv", Late, Matrix), firstRefresh: true));
    }

    [Fact]
    public void AWaitingDateThatGrewTooOldIsNotTakenBack()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        var lines = _keeper.DrainChanges().Added;
        _clock.Advance(TimeSpan.FromDays(31));

        Assert.False(Restarted(lines).DrainChanges().Waiting);
    }

    [Fact]
    public void OnlyItemsThatArriveWhileADateIsWaitingAreWrittenDown()
    {
        _keeper.Added(Movie("/x/X.mkv", Late));
        Assert.Empty(_keeper.DrainChanges().Added);

        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Added(Movie("/y/Y.mkv", Late));
        _keeper.Added(Movie("/y/Y.mkv", Late));

        Assert.Equal([JournalOp.Removed, JournalOp.Added], _keeper.DrainChanges().Added.Select(line => line.Op));
    }

    [Fact]
    public void TheSamePathRemovedTwiceWaitsOnce()
    {
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));
        _keeper.Removed(Movie("/a/M/M.mkv", Original, Matrix));

        Assert.Single(_keeper.Snapshot());
    }

    // ---- helpers --------------------------------------------------------------

    private DateKeeper Restarted(IReadOnlyList<JournalLine> lines)
    {
        var next = new DateKeeper(_clock, StringComparison.Ordinal);
        next.Restore(lines);
        return next;
    }

    private DateTime? Arrive(TrackedItem item)
    {
        _keeper.Added(Unidentified(item));
        return _keeper.FindOriginalDate(item, firstRefresh: true);
    }

    private void Save(TrackedItem item, DateTime date) => _keeper.Updated(item with { DateCreated = date }, edited: false);

    /// <summary>What Jellyfin announces: the path is known, the provider IDs come later.</summary>
    private static TrackedItem Unidentified(TrackedItem item)
        => item with { ProviderIds = new Dictionary<string, string>(), Season = null, Episode = null };

    private static TrackedItem Movie(string path, DateTime date, Dictionary<string, string>? ids = null)
        => new() { Id = IdOf(path), Kind = TrackedKind.Movie, Path = path, DateCreated = date, ProviderIds = ids ?? [] };

    private static TrackedItem Episode(string path, DateTime date, int? season, int? episode, Dictionary<string, string>? series = null)
        => new() { Id = IdOf(path), Kind = TrackedKind.Episode, Path = path, DateCreated = date, Season = season, Episode = episode, ProviderIds = series ?? [] };

    /// <summary>Jellyfin's item ID is a hash of the path, which is the whole problem.</summary>
    private static Guid IdOf(string path) => new(System.Security.Cryptography.MD5.HashData(System.Text.Encoding.Unicode.GetBytes(path)));
}

internal sealed class TestClock(DateTime start) : TimeProvider
{
    private DateTimeOffset _now = new(start);

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}
