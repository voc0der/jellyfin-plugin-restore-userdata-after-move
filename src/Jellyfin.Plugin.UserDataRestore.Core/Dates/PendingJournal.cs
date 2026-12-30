using System.Text.Json;
using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.UserDataRestore.Core.Dates;

/// <summary>What one line of the journal records.</summary>
public enum JournalOp
{
    /// <summary>A title was removed, and its date is waiting for a new item.</summary>
    Removed,

    /// <summary>An item arrived while a date was waiting.</summary>
    Added,

    /// <summary>The date is back in the database, or no longer wanted.</summary>
    Done,
}

/// <summary>One line of the journal.</summary>
public sealed record JournalLine
{
    /// <summary>Gets what happened.</summary>
    public required JournalOp Op { get; init; }

    /// <summary>Gets the item it happened to.</summary>
    public required Guid Id { get; init; }

    /// <summary>Gets when it happened, in UTC.</summary>
    public required DateTime At { get; init; }

    /// <summary>Gets the removed item. Set on <see cref="JournalOp.Removed"/> only.</summary>
    public TrackedItem? Item { get; init; }

    /// <summary>Gets the date a new item arrived with. Set on <see cref="JournalOp.Added"/> only.</summary>
    public DateTime? Date { get; init; }

    /// <summary>Gets the version that took the removed item's place, when Jellyfin said which one did.</summary>
    public Guid? ReplacedBy { get; init; }

    /// <summary>Gets a value indicating whether the removed item was itself new, and still without its own date.</summary>
    public bool Provisional { get; init; }
}

/// <summary>
/// The file that carries waiting dates across a restart: one JSON object per
/// line, in the order things happened.
/// </summary>
/// <param name="path">Where the file goes. It only exists while a date is waiting.</param>
public sealed class PendingJournal(string path)
{
    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    /// <summary>Reads every whole line. A line cut short by a crash is skipped.</summary>
    /// <returns>The lines, oldest first.</returns>
    public IReadOnlyList<JournalLine> Read()
    {
        if (!File.Exists(path))
        {
            return [];
        }

        var lines = new List<JournalLine>();
        foreach (var text in File.ReadLines(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<JournalLine>(text, Json) is { } line)
                {
                    lines.Add(line);
                }
            }
            catch (JsonException)
            {
                // Half a line is what a crash in the middle of a write leaves behind.
            }
        }

        return lines;
    }

    /// <summary>
    /// Adds lines to the end, all in one write. From here on they survive the
    /// end of this process, though not yet of the machine: see <see cref="Flush"/>.
    /// </summary>
    /// <param name="lines">What happened since the last write.</param>
    public void Append(IReadOnlyList<JournalLine> lines) => Write(path, FileMode.Append, lines, toDisk: false);

    /// <summary>Waits until everything appended so far is on the disk itself.</summary>
    public void Flush()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Flush(flushToDisk: true);
        }
        catch (IOException ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Nothing is waiting any more, and the file went with it.
        }
    }

    /// <summary>Replaces the whole file, so that a crash leaves either the old one or the new one.</summary>
    /// <param name="lines">Everything still waiting.</param>
    public void Replace(IReadOnlyList<JournalLine> lines)
    {
        var next = path + ".tmp";
        Write(next, FileMode.Create, lines, toDisk: true);
        File.Move(next, path, overwrite: true);
    }

    /// <summary>Removes the file, if there is one.</summary>
    public void Delete()
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private static void Write(string target, FileMode mode, IReadOnlyList<JournalLine> lines, bool toDisk)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        using var stream = new FileStream(target, mode, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        using (var writer = new StreamWriter(stream, leaveOpen: true))
        {
            writer.Write(string.Concat(lines.Select(line => JsonSerializer.Serialize(line, Json) + "\n")));
        }

        stream.Flush(flushToDisk: toDisk);
    }
}
