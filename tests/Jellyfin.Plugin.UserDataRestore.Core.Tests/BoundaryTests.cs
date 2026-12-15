using Jellyfin.Plugin.UserDataRestore.Core.Analysis;
using Jellyfin.Plugin.UserDataRestore.Core.Model;
using Jellyfin.Plugin.UserDataRestore.Core.Planning;

namespace Jellyfin.Plugin.UserDataRestore.Core.Tests;

/// <summary>
/// The edges of the small types the analysis and the run lean on: absent values, the
/// identity cases, and housekeeping that has to fail quietly.
/// </summary>
public class RecoveryStateComparerBoundaryTests
{
    [Fact]
    public void AStateEqualsItselfAndNeverEqualsNothing()
    {
        var state = new RecoveryState { Played = true, PlayCount = 1 };

        Assert.True(RecoveryStateComparer.Semantic.Equals(state, state));
        Assert.False(RecoveryStateComparer.Semantic.Equals(state, null));
        Assert.False(RecoveryStateComparer.Semantic.Equals(null, state));
    }

    // "Never played" and "played at some time" are different states, whatever the tolerance.
    [Fact]
    public void AnAbsentDateOrRatingOnOneSideIsADifference()
    {
        var dated = new RecoveryState { Played = true, LastPlayedDate = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc), Rating = 8 };

        Assert.False(RecoveryStateComparer.Semantic.Equals(dated, dated with { LastPlayedDate = null }));
        Assert.False(RecoveryStateComparer.Semantic.Equals(dated, dated with { Rating = null }));
        Assert.True(RecoveryStateComparer.Semantic.Equals(dated with { Rating = null }, dated with { Rating = null }));
    }
}

public class KeyEvidenceBoundaryTests
{
    [Fact]
    public void EveryEvidenceHasAWireNameAndAnUnknownValueIsRefused()
    {
        Assert.Equal("series_imdb_episode", KeyEvidenceNames.ToWire(KeyEvidence.SeriesImdbEpisode));
        Assert.Throws<ArgumentOutOfRangeException>(() => KeyEvidenceNames.ToWire((KeyEvidence)99));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a-key-nothing-about-this-item-explains")]
    public void AKeyTheItemCannotAccountForIsUnknownEvidence(string key)
    {
        var item = Scenario.Movie(Guid.NewGuid());

        var result = KeyEvidenceAnnotator.Annotate(item, key);

        Assert.Equal(KeyEvidence.Unknown, result.Evidence);
    }
}

public class SourceStateValidatorBoundaryTests
{
    // A stranded row with no user cannot be restored to anybody.
    [Fact]
    public void ARowWithoutAUserIsRefused()
    {
        var row = Scenario.Row(Guid.Empty, "tt0133093");

        Assert.False(SourceStateValidator.TryValidate(row, Scenario.Options(), out var violation));
        Assert.Equal("empty_user_id", violation);
    }
}

public class PathScopeBoundaryTests
{
    [Fact]
    public void ABlankPathNormalisesToNothing()
    {
        Assert.Equal(string.Empty, PathScope.Normalize("   "));
    }

    // A path the platform cannot resolve keeps its spelling and simply matches nothing it
    // is not literally beneath.
    [Fact]
    public void AnUnresolvablePathIsComparedAsSpelled()
    {
        Assert.False(PathScope.IsBeneath("/data/library/movies/bad\0name.mkv", "/data/library/tv", StringComparison.Ordinal));
    }
}

/// <summary>
/// Retention runs after a run has done its work, so a file that will not delete must not
/// turn a finished run into a failed one.
/// </summary>
public sealed class RetentionBoundaryTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("userdata-restore-retention-").FullName;

    public void Dispose()
    {
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        Directory.Delete(_directory, recursive: true);
    }

    [Fact]
    public void LedgersThatWillNotDeleteAreLeftAndNotCounted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs a directory this user cannot delete from.");
        var started = new DateTimeOffset(2026, 8, 14, 3, 0, 0, TimeSpan.Zero);
        string newest;
        using (var older = RunLedger.Open(_directory, started))
        {
        }

        using (var latest = RunLedger.Open(_directory, started.AddHours(1)))
        {
            newest = latest.Path;
        }

        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.Equal(0, RunLedger.PruneToLatest(_directory, 1));
        Assert.Equal(2, RunLedger.List(_directory).Count);
        Assert.Equal(newest, RunLedger.List(_directory)[0]);
    }

    [Fact]
    public void PlansThatWillNotDeleteAreLeftAndNotCounted()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows() || Environment.IsPrivilegedProcess, "Needs a directory this user cannot delete from.");
        File.WriteAllText(Path.Join(_directory, "plan-20260814T030000Z-aaaaaaaa.json"), "{}");
        File.WriteAllText(Path.Join(_directory, "plan-20260814T040000Z-bbbbbbbb.json"), "{}");
        File.SetUnixFileMode(_directory, UnixFileMode.UserRead | UnixFileMode.UserExecute);

        Assert.Equal(0, new PlanStore(_directory).PruneToLatest(1));
        Assert.Equal(2, new PlanStore(_directory).List().Count);
    }

    [Fact]
    public void AStoreWhoseDirectoryIsGoneListsNothing()
    {
        Assert.Empty(new PlanStore(Path.Join(_directory, "never-created")).List());
    }
}
