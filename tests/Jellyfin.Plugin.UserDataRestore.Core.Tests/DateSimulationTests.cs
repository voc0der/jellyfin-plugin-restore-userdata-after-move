using System.Security.Cryptography;
using System.Text;
using Jellyfin.Plugin.UserDataRestore.Core.Dates;

namespace Jellyfin.Plugin.UserDataRestore.Core.Tests;

/// <summary>
/// Plays random moves against a small model of a server and checks every date
/// after every scan. The named cases say what each rule is for; this looks for
/// the orders nobody thought of.
/// </summary>
/// <remarks>
/// The model scans the way 12.4 does: folders in any order, so that a new file
/// may be found before its old item goes; refreshes only once the whole tree has
/// been compared; and now and then a scan of one folder, or a restart, in between.
/// </remarks>
public class DateSimulationTests
{
    private const int Runs = 400;
    private const int Steps = 60;

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void NoMoveEverLosesOrChangesADate(int seed)
    {
        for (var run = 0; run < Runs; run++)
        {
            var server = new Server(new Random((seed * 100_000) + run));
            for (var step = 0; step < Steps; step++)
            {
                server.Step();
            }

            server.Settle();
        }
    }

    private sealed class Title
    {
        public required string Name { get; init; }

        public required TrackedKind Kind { get; init; }

        public required Dictionary<string, string> Ids { get; init; }

        public int? Episode { get; init; }

        /// <summary>Gets a value indicating whether a rename leaves something to know the title by.</summary>
        public bool Renamable { get; init; } = true;

        /// <summary>Gets a value indicating whether replacing all metadata drops the episode number, as Jellyfin does with no provider to give it.</summary>
        public bool LosesNumber { get; init; }

        /// <summary>Gets or sets where the file is now.</summary>
        public required string Path { get; set; }

        /// <summary>Gets or sets the date the title should have.</summary>
        public DateTime Expected { get; set; }
    }

    private sealed class Server
    {
        private static readonly string[] Roots = ["/hot/a", "/hot/b", "/cold/a", "/cold/b"];

        private readonly Random _random;
        private readonly TestClock _clock = new(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        private readonly List<Title> _titles = [];
        private readonly Dictionary<string, TrackedItem> _library = [];
        private readonly HashSet<Guid> _unrefreshed = [];
        private readonly List<string> _history = [];
        private DateKeeper _keeper;

        public Server(Random random)
        {
            _random = random;
            _keeper = new DateKeeper(_clock, StringComparison.Ordinal);
            for (var n = 0; n < 8; n++)
            {
                var episode = n >= 4;
                _titles.Add(new Title
                {
                    Name = episode ? $"Show/Show S01E0{n}" : $"Movie {n}/Movie {n}",
                    Kind = episode ? TrackedKind.Episode : TrackedKind.Movie,
                    Ids = episode ? new() { ["Tvdb"] = "81189" } : new() { ["Tmdb"] = $"{600 + n}" },
                    Episode = episode ? n : null,
                    Path = $"{Roots[n % 4]}/{(episode ? $"Show/Show S01E0{n}" : $"Movie {n}/Movie {n}")}.mkv",
                });
            }

            // Titles no provider knows, and a known show with episodes that nobody lists.
            for (var n = 0; n < 6; n++)
            {
                var name = n < 2 ? $"Home {n}/Home {n}" : n < 4 ? $"Holiday/Season 01/Day {n}" : $"Known/Season 01/Known S01E0{n}";
                _titles.Add(new Title
                {
                    Name = name,
                    Kind = n < 2 ? TrackedKind.Movie : TrackedKind.Episode,
                    Ids = n < 4 ? [] : new() { ["Tvdb"] = "4242" },
                    Episode = n < 4 ? null : n,
                    Renamable = false,
                    LosesNumber = n >= 4,
                    Path = $"{Roots[n % 4]}/{name}.mkv",
                });
            }

            Scan(Roots);
        }

        public void Step()
        {
            _clock.Advance(TimeSpan.FromMinutes(_random.Next(1, 600)));
            var title = _titles[_random.Next(_titles.Count)];
            switch (_random.Next(10))
            {
                case < 4:
                    Move(title, $"{Roots[_random.Next(Roots.Length)]}/{title.Name}{Suffix(title)}");
                    break;
                case 4:
                    EditDate(title);
                    break;
                case 5:
                    Scan([Roots[_random.Next(Roots.Length)]]);
                    break;
                case 6:
                    Refresh(_library.Keys.Where(_ => _random.Next(3) == 0).ToArray());
                    break;
                case 7:
                    Restart();
                    break;
                default:
                    Scan(Roots);
                    Check();
                    break;
            }
        }

        public void Settle()
        {
            Scan(Roots);
            Scan(Roots);
            Check();
        }

        private string Suffix(Title title) => _random.Next(4) switch { 0 => ".mp4", 1 when title.Renamable => " - 2160p.mkv", _ => ".mkv" };

        private void Move(Title title, string path)
        {
            _history.Add($"move {title.Path} -> {path}");
            title.Path = path;
        }

        /// <summary>Sets a date by hand, the way the web editor does: on an item the library shows.</summary>
        private void EditDate(Title title)
        {
            if (!_library.TryGetValue(title.Path, out var item) || _unrefreshed.Contains(item.Id) || !Same(item.DateCreated, title.Expected))
            {
                return;
            }

            title.Expected = _clock.GetUtcNow().UtcDateTime.AddDays(-_random.Next(1, 4000));
            _history.Add($"edit {title.Path} = {title.Expected:s}");
            Save(item with { DateCreated = title.Expected }, edited: true);
        }

        private void Restart()
        {
            // Between scans nothing is half done, which is what a clean stop finds.
            Scan(Roots);
            _history.Add("restart");
            var lines = _keeper.Snapshot();
            _keeper = new DateKeeper(_clock, StringComparison.Ordinal);
            _keeper.Restore(lines);
        }

        private void Scan(string[] roots)
        {
            _history.Add($"scan {string.Join(' ', roots)}");
            foreach (var root in roots.OrderBy(_ => _random.Next()))
            {
                var present = _titles.Where(title => title.Path.StartsWith(root + "/", StringComparison.Ordinal)).ToList();
                foreach (var (path, item) in _library.Where(pair => pair.Key.StartsWith(root + "/", StringComparison.Ordinal)).ToArray())
                {
                    if (present.TrueForAll(title => title.Path != path))
                    {
                        _library.Remove(path);
                        _unrefreshed.Remove(item.Id);
                        Refresh(Wake(_keeper.Removed(item)));
                    }
                }

                foreach (var title in present.Where(title => !_library.ContainsKey(title.Path)))
                {
                    var now = _clock.GetUtcNow().UtcDateTime;
                    if (title.Expected == default)
                    {
                        title.Expected = now;
                    }

                    var item = new TrackedItem
                    {
                        Id = new Guid(MD5.HashData(Encoding.Unicode.GetBytes(title.Path))),
                        Kind = title.Kind,
                        Path = title.Path,
                        DateCreated = now,
                        SeriesPath = title.Kind == TrackedKind.Episode ? $"{root}/{title.Name.Split('/')[0]}" : null,
                    };
                    _library[title.Path] = item;
                    _unrefreshed.Add(item.Id);
                    _keeper.Added(item);
                }
            }

            Refresh(_library
                .Where(pair => roots.Any(root => pair.Key.StartsWith(root + "/", StringComparison.Ordinal)))
                .Where(pair => _unrefreshed.Contains(pair.Value.Id) || _keeper.IsPending(pair.Value.Id))
                .Select(pair => pair.Key)
                .ToArray());

            if (roots.Length == Roots.Length)
            {
                Refresh(Wake(_keeper.ScanFinished()));
            }
        }

        private static string[] Wake(IReadOnlyList<Restoration> restorations) => [.. restorations.Select(restoration => restoration.Path)];

        private void Refresh(string[] paths)
        {
            foreach (var path in paths.OrderBy(_ => _random.Next()))
            {
                var title = _titles.Find(title => title.Path == path);
                if (title is null || !_library.TryGetValue(path, out var item))
                {
                    continue;
                }

                item = item with { ProviderIds = title.Ids, Season = title.Episode is null ? null : 1, Episode = title.Episode };
                var first = _unrefreshed.Remove(item.Id);
                if (title.LosesNumber && !first && _random.Next(2) == 0)
                {
                    item = item with { Episode = null };
                }

                Save(item with { DateCreated = _keeper.FindOriginalDate(item, first) ?? item.DateCreated }, edited: false);
            }
        }

        private void Save(TrackedItem item, bool edited)
        {
            _library[item.Path] = item;
            _keeper.Updated(item, edited);
        }

        private void Check()
        {
            foreach (var title in _titles)
            {
                var actual = _library[title.Path].DateCreated;
                if (!Same(actual, title.Expected))
                {
                    Assert.Fail($"{title.Path} has {actual:s} and should have {title.Expected:s}\n{string.Join('\n', _history)}");
                }
            }
        }

        private static bool Same(DateTime one, DateTime other) => (one - other).Duration() <= DateKeeper.Slack;
    }
}
