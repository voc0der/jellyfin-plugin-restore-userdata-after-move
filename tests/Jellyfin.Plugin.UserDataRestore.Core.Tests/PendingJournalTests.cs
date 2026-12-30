using Jellyfin.Plugin.UserDataRestore.Core.Dates;

namespace Jellyfin.Plugin.UserDataRestore.Core.Tests;

public sealed class PendingJournalTests : IDisposable
{
    private static readonly DateTime Moment = new DateTime(2026, 12, 30, 1, 2, 3, DateTimeKind.Utc).AddTicks(1234567);

    private readonly string _folder = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());
    private readonly string _file;
    private readonly PendingJournal _journal;

    public PendingJournalTests()
    {
        _file = Path.Join(_folder, "data", "pending-dates.jsonl");
        _journal = new PendingJournal(_file);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public void EveryFieldComesBackAsItWas()
    {
        var item = new TrackedItem
        {
            Id = Guid.NewGuid(),
            Kind = TrackedKind.Episode,
            Path = "/tv/Ünïcode \"quoted\"/S01E02.mkv",
            DateCreated = Moment,
            ProviderIds = new Dictionary<string, string> { ["Tvdb"] = "81189" },
            Season = 0,
            Episode = 2,
            VersionOf = Guid.NewGuid(),
            SeriesPath = "/tv/Ünïcode \"quoted\"",
            IsFolder = true,
        };
        var removed = new JournalLine { Op = JournalOp.Removed, Id = item.Id, At = Moment, Item = item, ReplacedBy = Guid.NewGuid() };
        var added = new JournalLine { Op = JournalOp.Added, Id = Guid.NewGuid(), At = Moment, Date = Moment };

        _journal.Append([removed]);
        _journal.Append([added]);

        var lines = _journal.Read();
        Assert.Equal(2, lines.Count);
        Assert.Equal(item.ProviderIds, lines[0].Item!.ProviderIds);
        Assert.Equal(removed, lines[0] with { Item = lines[0].Item! with { ProviderIds = item.ProviderIds } });
        Assert.Equal(DateTimeKind.Utc, lines[0].Item!.DateCreated.Kind);
        Assert.Equal(added, lines[1]);
    }

    [Fact]
    public void ALineCutShortByACrashIsSkipped()
    {
        var whole = Done();
        _journal.Append([whole]);
        File.AppendAllText(_file, "null\n{\"Op\":\"Done\",\"Id\":\"3f");

        Assert.Equal([whole], _journal.Read());
    }

    [Fact]
    public void ReplacingLeavesOnlyTheNewLines()
    {
        _journal.Append([Done(), Done()]);
        var kept = Done();

        _journal.Replace([kept]);

        Assert.Equal([kept], _journal.Read());
        Assert.Equal([_file], Directory.GetFiles(Path.GetDirectoryName(_file)!));
    }

    [Fact]
    public void AMissingFileReadsAsEmptyAndDeletesQuietly()
    {
        Assert.Empty(_journal.Read());
        _journal.Delete();

        _journal.Append([Done()]);
        _journal.Delete();
        Assert.False(File.Exists(_file));
    }

    [Fact]
    public void FlushingNeverBringsTheFileBack()
    {
        _journal.Flush();
        var line = Done();
        _journal.Append([line]);
        _journal.Flush();
        Assert.Equal([line], _journal.Read());

        _journal.Delete();
        _journal.Flush();
        Assert.False(File.Exists(_file));
    }

    private static JournalLine Done() => new() { Op = JournalOp.Done, Id = Guid.NewGuid(), At = Moment };
}
