#!/usr/bin/env python3
"""Live proof that moved, renamed and replaced media keeps its date added.

    scripts/gap/dates.py --server JELLYFIN --plugin ARCHIVE [--scratch DIR] [--port N] [SCENARIO...]

gap.sh runs this with the server it downloaded and the archive it built. Each
scenario gets a disposable server of its own, so they run side by side. Exit
status is the result, and every line starting with a plus is an assertion that
held.
"""

import argparse
import json
import os
import pathlib
import re
import shutil
import signal
import sqlite3
import statistics
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request
import zipfile

PLUGIN_ID = "6b416775-6a90-436f-a034-796c52f5a317"
PASSWORD = "gap-admin-pw"
ORIGINAL = "2017-03-04T05:06:07"
CHOSEN = "2020-02-02T02:02:02"


def check(what, expected, actual):
    if expected != actual:
        sys.exit(f"\nFAILED {what}\n  expected: {expected}\n  actual:   {actual}")
    print(f"   + {what}", flush=True)


def step(what):
    print(f"\n== {what}", flush=True)


def wait(what, ready, seconds=60, every=0.1):
    deadline = time.monotonic() + seconds
    while not ready():
        if time.monotonic() > deadline:
            sys.exit(f"\nFAILED waited {seconds}s for {what}")
        time.sleep(every)


# --- media -------------------------------------------------------------------

FIXTURE = pathlib.Path(tempfile.gettempdir()) / f"date-fixture-{os.getpid()}.mp4"
COUNT = [0]


def video(path):
    """A playable file with content of its own. MP4 readers skip what follows the last box."""
    if not FIXTURE.exists():
        subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=black:s=32x32:d=1",
                        "-c:v", "libx264", "-pix_fmt", "yuv420p", str(FIXTURE)], check=True)
    COUNT[0] += 1
    path.parent.mkdir(parents=True, exist_ok=True)
    note = f"fixture {os.getpid()} {COUNT[0]}".encode()
    path.write_bytes(FIXTURE.read_bytes() + (len(note) + 8).to_bytes(4, "big") + b"free" + note)
    return path


def nfo(path, root, title, number):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(f'<?xml version="1.0" encoding="utf-8"?>\n<{root}><title>{title}</title><uniqueid type="tmdb">{number}</uniqueid>'
                    f'<uniqueid type="imdb" default="true">tt{number:07}</uniqueid></{root}>\n')


def movie(root, title, number, name=None):
    nfo(root / title / "movie.nfo", "movie", title, number)
    return video(root / title / f"{name or title}.mp4")


def show(root, title, number, episodes):
    nfo(root / title / "tvshow.nfo", "tvshow", title, number)
    return [video(root / title / f"Season 01/{title} S01E{n:02}.mp4") for n in range(1, episodes + 1)]


# --- a server ----------------------------------------------------------------

class Server:
    def __init__(self, args, name, port, plugin=True, media=None):
        self.binary, self.port = args.server, port
        self.base = f"http://127.0.0.1:{port}"
        self.root = args.scratch / name
        self.media = media or self.root / "media"
        for folder in ("data/plugins", "config", "cache", "log"):
            (self.root / folder).mkdir(parents=True)
        self.hot, self.cold = (self.media / tier / "movies" for tier in ("hot", "cold"))
        self.hot_shows, self.cold_shows = (self.media / tier / "shows" for tier in ("hot", "cold"))
        if plugin:
            with zipfile.ZipFile(args.plugin) as archive:
                archive.extractall(self.root / "data/plugins")
        (self.root / "config/network.xml").write_text(
            f'<?xml version="1.0" encoding="utf-8"?>\n<NetworkConfiguration><InternalHttpPort>{port}</InternalHttpPort>'
            f"<PublicHttpPort>{port}</PublicHttpPort><EnableHttps>false</EnableHttps><AutoDiscovery>false</AutoDiscovery>"
            "<EnableRemoteAccess>false</EnableRemoteAccess></NetworkConfiguration>")
        (self.root / "config/logging.json").write_text(json.dumps(
            {"Serilog": {"MinimumLevel": {"Override": {"Jellyfin.Plugin.UserDataRestore": "Debug"}}}}))
        self.token = self.process = None
        self.expected = {}

    def __enter__(self):
        # Emptying a library root makes Jellyfin treat it as unplugged and keep
        # its items, so every root has a title that never moves.
        for number, root in enumerate((self.hot, self.cold)):
            movie(root, f"Filler {number} (2000)", 900 + number)
        for number, root in enumerate((self.hot_shows, self.cold_shows)):
            show(root, f"Filler Show {number}", 800 + number, 1)
        return self

    def __exit__(self, *_):
        if self.process:
            self.process.kill()
            self.process.wait()

    def start(self):
        try:
            urllib.request.urlopen(self.base, timeout=2)
        except urllib.error.HTTPError:
            sys.exit(f"something is already serving on port {self.port}")
        except OSError:
            pass
        else:
            sys.exit(f"something is already serving on port {self.port}")
        with open(self.root / "server.log", "a", encoding="utf-8") as log:
            self.process = subprocess.Popen(
                [self.binary, "--datadir", self.root / "data", "--configdir", self.root / "config", "--cachedir", self.root / "cache",
                 "--logdir", self.root / "log", "--nonetchange", "--service"], stdout=log, stderr=log)
        wait("the server to start", self.ready, 180)
        if self.token:
            self.sign_in()

    def ready(self):
        if self.process.poll() is not None:
            sys.exit(f"\nFAILED the server died during startup, see {self.root}/server.log")
        try:
            return "Version" in json.load(urllib.request.urlopen(self.base + "/System/Info/Public", timeout=2))
        except (OSError, ValueError):
            return False

    def stop(self):
        self.process.terminate()
        self.process.wait(90)

    def crash(self):
        self.process.send_signal(signal.SIGKILL)
        self.process.wait()

    def api(self, method, path, body=None):
        auth = 'MediaBrowser Client="gap", Device="harness", DeviceId="gap-dates", Version="1"'
        request = urllib.request.Request(
            self.base + path, method=method, data=None if body is None else json.dumps(body).encode(),
            headers={"Authorization": auth + (f', Token="{self.token}"' if self.token else ""), "Content-Type": "application/json"})
        raw = urllib.request.urlopen(request, timeout=180).read()
        return json.loads(raw) if raw else None

    def sign_in(self):
        self.token = None
        answer = self.api("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": PASSWORD})
        self.token, self.user = answer["AccessToken"], answer["User"]["Id"]

    def setup(self, **options):
        """Goes through the wizard, creates the libraries, and imports what is on disk."""
        self.start()
        self.api("POST", "/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        self.api("GET", "/Startup/User")
        self.api("POST", "/Startup/User", {"Name": "admin", "Password": PASSWORD})
        self.api("POST", "/Startup/Complete")
        self.sign_in()
        self.api("POST", "/System/Configuration", self.api("GET", "/System/Configuration") | {"LibraryMonitorDelay": 1})
        self.api("POST", "/System/Configuration/metadata", {"UseFileCreationTimeForDateAdded": True})
        if options:
            self.configure(**options)
        libraries = [("movies", "&collectionType=movies", ["Movie"]), ("shows", "&collectionType=tvshows", ["Series", "Season", "Episode"])]
        if (self.media / "hot/mixed").exists():
            libraries.append(("mixed", "", ["Movie", "Series", "Season", "Episode"]))
        for name, kind, types in libraries:
            self.api("POST", f"/Library/VirtualFolders?name={name}{kind}&refreshLibrary=false", {"LibraryOptions": {
                "PathInfos": [{"Path": str(self.media / tier / name)} for tier in ("hot", "cold")],
                # An NFO saver would write the date next to the file and restore it with no help from the plugin.
                "EnableRealtimeMonitor": False, "SaveLocalMetadata": False, "MetadataSavers": [], "EnableInternetProviders": False,
                "TypeOptions": [{"Type": t, "MetadataFetchers": [], "MetadataFetcherOrder": [], "ImageFetchers": [], "ImageFetcherOrder": []}
                                for t in types]}})
        self.scan()

    def configure(self, **options):
        path = f"/Plugins/{PLUGIN_ID}/Configuration"
        self.api("POST", path, self.api("GET", path) | options)

    def scan_result(self):
        task = next(t for t in self.api("GET", "/ScheduledTasks") if t["Key"] == "RefreshLibrary")
        return task["Id"], task["State"], task.get("LastExecutionResult") or {}

    def start_scan(self):
        number, _, last = self.scan_result()
        self.api("POST", f"/ScheduledTasks/Running/{number}")
        return last.get("EndTimeUtc")

    def scan(self):
        before = self.start_scan()

        def over():
            _, state, last = self.scan_result()
            return state == "Idle" and last.get("EndTimeUtc") != before
        wait("the scan to end", over, 300)
        last = self.scan_result()[2]
        if last["Status"] != "Completed":
            sys.exit(f"\nFAILED the scan ended as {last['Status']}")
        start, end = (time.mktime(time.strptime(last[key][:19], "%Y-%m-%dT%H:%M:%S")) + float(re.search(r"\.\d+", last[key] + ".0")[0])
                      for key in ("StartTimeUtc", "EndTimeUtc"))
        return end - start

    def items(self, types="Movie,Episode"):
        found = self.api("GET", f"/Items?userId={self.user}&recursive=true&includeItemTypes={types}"
                                "&fields=Path,DateCreated,ProviderIds,MediaSources")["Items"]
        return {item["Path"]: item for item in found if item.get("Path")}

    def date(self, path):
        item = self.items().get(str(path))
        return item and item["DateCreated"][:19]

    def set_date(self, path, date):
        """Changes the date the way the metadata editor does."""
        item = self.api("GET", f"/Items/{self.items()[str(path)]['Id']}?userId={self.user}")
        self.api("POST", f"/Items/{item['Id']}", item | {"DateCreated": date + ".0000000Z"})
        check(f"{path.stem} has the date {date[:10]}", date, self.date(path))

    def report(self, *changes):
        """What Coldarr, Radarr and Sonarr do after a move."""
        self.api("POST", "/Library/Media/Updated", {"Updates": [{"Path": str(path), "UpdateType": kind} for kind, path in changes]})

    def keeps(self, what, path, date, seconds=60):
        """Waits for a date to be right, and remembers it for the check of the database at the end."""
        wait(f"{what}: {path.name} to have the date {date}, not {self.date(path)}", lambda: self.date(path) == date, seconds)
        self.expected[str(path)] = date
        check(what, date, self.date(path))

    def log(self):
        return (self.root / "server.log").read_text(encoding="utf-8", errors="replace")

    def journal(self):
        return next(self.root.glob("data/plugins/*/pending-dates.jsonl"), None)

    def rows(self, columns):
        """Reads the items from the database, which takes the server down with it unless it is stopped."""
        assert self.process.poll() is not None
        with sqlite3.connect(self.root / "data/data/jellyfin.db") as db:
            return db.execute(f"SELECT Path, Type, {columns} FROM BaseItems WHERE Path LIKE ?", (f"{self.media}/%",)).fetchall()

    def finish(self):
        """What every scenario has to end with."""
        leaked = [str(f) for f in self.media.rglob("*.nfo") if "dateadded" in f.read_text()]
        check("no NFO carries a date that could have done the job", [], leaked)
        self.stop()
        stored = {path: date[:19].replace(" ", "T") for path, _, date in self.rows("DateCreated")}
        expected = {path: date for path, date in self.expected.items() if pathlib.Path(path).exists()}
        check(f"the database has the right date for all {len(expected)} titles", expected, {path: stored.get(path) for path in expected})
        # Jellyfin's own splash page races the readiness poll, see gap.sh.
        blocks = re.split(r"(?m)^(?=\[\d\d:\d\d:\d\d)", self.log())
        errors = [b[:600] for b in blocks if re.match(r"\[[\d:.]+\] \[(ERR|FTL)\]", b) and "GetSmartApiUrl" not in b]
        check("the server logged no errors", [], errors)


# --- scenarios ---------------------------------------------------------------

def moves(args, port):
    with Server(args, "moves", port) as server:
        dune, heat, alien, contact = (movie(server.hot, title, number) for title, number in
                                      (("Dune (2021)", 438631), ("Heat (1995)", 949), ("Alien (1979)", 348), ("Contact (1997)", 686)))
        (heat.parent / "poster.jpg").write_bytes(picture())
        server.setup(RestoreDateAdded=True)
        for path in (dune, heat, alien):
            server.set_date(path, ORIGINAL)

        step("A move reported by path needs no full scan")
        last = server.scan_result()[2]["EndTimeUtc"]
        moved = server.cold / dune.parent.name / dune.name
        shutil.move(dune.parent, moved.parent)
        server.report(("Deleted", dune), ("Created", moved))
        server.keeps("the date came along", moved, ORIGINAL)
        renamed = moved.with_name("Dune - Part One (2021).mp4")
        moved.rename(renamed)
        server.report(("Created", renamed), ("Deleted", moved))
        server.keeps("and again with a rename, reported the other way round", renamed, ORIGINAL)
        check("no full scan ran", last, server.scan_result()[2]["EndTimeUtc"])

        step("Replacing all metadata the moment the moved item appears")
        moved = server.cold / heat.parent.name / heat.name
        shutil.move(heat.parent, moved.parent)
        server.report(("Deleted", heat), ("Created", moved))
        wait("the moved item to appear", lambda: str(moved) in server.items())
        number = server.items()[str(moved)]["Id"]
        server.api("POST", f"/Items/{number}/Refresh?metadataRefreshMode=FullRefresh&imageRefreshMode=FullRefresh"
                           "&replaceAllMetadata=true&replaceAllImages=true")
        server.keeps("the date is right", moved, ORIGINAL)
        time.sleep(3)
        item = server.items()[str(moved)]
        check("it still is once everything has settled", ORIGINAL, item["DateCreated"][:19])
        check("the metadata is there", ("Heat (1995)", "949"), (item["Name"], item["ProviderIds"].get("Tmdb")))
        check("the artwork is there", True, "Primary" in item["ImageTags"])

        step("A date set by hand wins")
        moved = server.cold / alien.parent.name / alien.name
        shutil.move(alien.parent, moved.parent)
        server.scan()
        server.keeps("the move kept the old date", moved, ORIGINAL)
        server.set_date(moved, CHOSEN)
        for mode in ("Default", "FullRefresh"):
            server.api("POST", f"/Items/{server.items()[str(moved)]['Id']}/Refresh?metadataRefreshMode={mode}&replaceAllMetadata=true")
            time.sleep(2)
            check(f"it survives a refresh ({mode})", CHOSEN, server.date(moved))
        server.scan()
        check("it survives a full scan", CHOSEN, server.date(moved))
        shutil.move(moved.parent, alien.parent)
        server.scan()
        server.keeps("it survives another move", alien, CHOSEN)

        step("Moves and hand edits in one go")
        late = server.date(contact)
        server.set_date(contact, CHOSEN)
        back, away = server.hot / renamed.parent.name / renamed.name, server.cold / contact.parent.name / contact.name
        shutil.move(renamed.parent, back.parent)
        shutil.move(contact.parent, away.parent)
        server.scan()
        server.keeps("the oldest date survives a third move", back, ORIGINAL)
        server.keeps("an edited title keeps the edit", away, CHOSEN)
        check("which is not the date of its file", True, late > CHOSEN)
        server.finish()


def picture():
    result = subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-f", "lavfi", "-i", "color=c=red:s=200x300", "-frames:v", "1",
                             "-f", "mjpeg", "-"], check=True, capture_output=True)
    return result.stdout


def series(args, port):
    with Server(args, "series", port) as server:
        bad = show(server.hot_shows, "Breaking Bad (2008)", 1396, 3)
        wire = show(server.hot_shows, "The Wire (2002)", 1438, 3)
        lost = show(server.hot_shows, "Lost (2004)", 4607, 3)
        # A TV library takes any folder at the top for a series. One without a type goes by what is inside.
        hot_mixed, cold_mixed = server.media / "hot/mixed", server.media / "cold/mixed"
        nested = show(hot_mixed / "Crime", "Fargo (2014)", 60622, 2)
        for number, root in enumerate((hot_mixed, cold_mixed)):
            movie(root, f"Filler {number + 2} (2000)", 902 + number)
        server.setup(RestoreDateAdded=True)
        everything = [*bad, *wire, *lost, *nested]
        dates = {path: f"2017-03-{n + 1:02}T05:06:07" for n, path in enumerate(everything)}
        for path, date in dates.items():
            server.set_date(path, date)

        def moved(paths, old=server.hot_shows, new=server.cold_shows):
            return [(new / path.relative_to(old), dates[path]) for path in paths]

        step("The old location is scanned first")
        shutil.move(bad[0].parents[1], server.root / "aside")
        server.scan()
        check("the old episodes are gone", False, any(str(path) in server.items() for path in bad))
        shutil.move(server.root / "aside", server.cold_shows / bad[0].parents[1].name)
        server.scan()
        for path, date in moved(bad):
            server.keeps(path.stem, path, date)

        step("The new location is scanned first")
        shutil.copytree(wire[0].parents[1], server.cold_shows / wire[0].parents[1].name)
        server.report(*(("Created", path) for path, _ in moved(wire)))
        wait("the new episodes to appear", lambda: all(str(path) in server.items() for path, _ in moved(wire)))
        check("the old ones are still there", True, all(str(path) in server.items() for path in wire))
        shutil.rmtree(wire[0].parents[1])
        server.scan()
        for path, date in moved(wire):
            server.keeps(path.stem, path, date)

        step("One scan sees both")
        shutil.move(lost[0].parents[1], server.cold_shows / lost[0].parents[1].name)
        server.scan()
        for path, date in moved(lost):
            server.keeps(path.stem, path, date)

        step("The folder above the series goes")
        shutil.move(hot_mixed / "Crime", cold_mixed / "Crime")
        server.scan()
        for path, date in moved(nested, hot_mixed, cold_mixed):
            server.keeps(path.stem, path, date)

        step("Only episodes are written to")
        touched = re.findall(r"Dates\.\w+: (?:Refreshing|Giving) (.+?) (?:to give|back)", server.log())
        check("the plugin worked on files alone", [], [path for path in touched if not path.endswith(".mp4")])
        check("and it did do the work", True, len(set(touched)) >= len(everything))
        parents = [i for path, i in server.items("Series,Season").items() if "/cold/" in path and "Filler" not in path]
        check("all four series are there", 4, sum(i["Type"] == "Series" for i in parents))
        check("no series or season took an episode's date", [], [i["Path"] for i in parents if i["DateCreated"][:4] == "2017"])
        server.finish()


def unknown(args, port):
    """Titles no provider knows, there and back again, each move followed up the way Coldarr does it."""
    with Server(args, "unknown", port) as server:
        films = [video(server.hot / "Home Movie/Home Movie.mp4"), video(server.hot / "Loose Ends.mp4")]
        holidays = [video(server.hot_shows / f"Holidays/Season 01/Holidays S01E{n:02}.mp4") for n in range(1, 4)]
        numbered = show(server.hot_shows, "Breaking Bad (2008)", 1396, 3)
        twins = [video(root / "Twin/Twin.mp4") for root in (server.hot, server.cold)]
        for number, root in enumerate((server.media / "hot/mixed", server.media / "cold/mixed")):
            movie(root, f"Filler {number + 2} (2000)", 902 + number)
        server.setup(RestoreDateAdded=True)
        dates = {path: f"2017-03-{n + 1:02}T05:06:07" for n, path in enumerate([*films, *holidays, *numbered, *twins])}
        for path, date in dates.items():
            server.set_date(path, date)
        items = server.items()
        check("no provider knows them", {}, {path.name: ids for path in films + holidays if (ids := items[str(path)]["ProviderIds"])})

        def replace_all(path):
            server.api("POST", f"/Items/{server.items('Movie,Series')[str(path)]['Id']}/Refresh?metadataRefreshMode=FullRefresh"
                               "&imageRefreshMode=FullRefresh&replaceAllMetadata=true&replaceAllImages=true")

        def move(old, new):
            """Copies, deletes, reports both, and replaces all metadata as soon as the title is there."""
            (shutil.copytree if old.is_dir() else shutil.copy)(old, new)
            (shutil.rmtree if old.is_dir() else os.remove)(old)
            server.report(("Deleted", old))
            server.report(("Created", new))
            path = new / f"{new.name}.mp4" if new.parent.name == "movies" and new.is_dir() else new
            wait(f"{new.name} to appear", lambda: str(path) in server.items("Movie,Series"))
            replace_all(path)

        for title, start, end in (("There", "hot", "cold"), ("And back again", "cold", "hot")):
            step(title)
            for name in ("movies/Home Movie", "movies/Loose Ends.mp4", "shows/Holidays", "shows/Breaking Bad (2008)"):
                move(server.media / start / name, server.media / end / name)
            here = {path: server.media / end / path.relative_to(server.media / "hot") for path in [*films, *holidays, *numbered]}
            for path, moved in here.items():
                server.keeps(path.stem, moved, dates[path])
            for name in ("Holidays", "Breaking Bad (2008)"):
                replace_all(server.media / end / "shows" / name)
            wait("the episodes to lose their numbers",
                 lambda: not any("IndexNumber" in server.items()[str(here[path])] for path in [*holidays, *numbered]))
            time.sleep(2)
            check("no episode has a number any more, and every title its date", {path.stem: (None, dates[path]) for path in here},
                  {path.stem: (item.get("IndexNumber"), item["DateCreated"][:19]) for path, moved in here.items()
                   if (item := server.items()[str(moved)])})

        step("Two titles from the same place")
        for path in twins:
            shutil.rmtree(path.parent)
        server.scan()
        twin = video(server.media / "hot/mixed/Twin/Twin.mp4")
        server.scan()
        check("neither date is guessed", True, server.date(twin) > CHOSEN)
        server.finish()


def replaced(args, port):
    with Server(args, "replaced", port) as server:
        heat = movie(server.hot, "Heat (1995)", 949)
        episode, other = show(server.hot_shows, "Breaking Bad (2008)", 1396, 2)
        shapes = {
            "Alien (1979)": (movie(server.hot, "Alien (1979)", 348, "Alien (1979) - 1080p"), "Alien (1979) - 2160p.mp4"),
            "Blade Runner (1982)": (movie(server.hot, "Blade Runner (1982)", 78, "Blade Runner (1982) - 2160p"), "Blade Runner (1982) - 1080p.mp4"),
            "Casablanca (1942)": (movie(server.hot, "Casablanca (1942)", 289), "Casablanca (1942) - 2160p.mp4"),
        }
        server.setup(RestoreDateAdded=True)
        for path in (heat, episode, other, *(old for old, _ in shapes.values())):
            server.set_date(path, ORIGINAL)

        step("A file replaced under the same name")
        time.sleep(2)
        for path in (heat, episode):
            path.unlink()
            video(path)
        server.scan()
        for path in (heat, episode):
            server.keeps(f"{path.stem} keeps its date", path, ORIGINAL)
        seen = [name for name in (heat.stem, episode.stem) if f"{name}.mp4 was replaced and keeps its date added" in server.log()]
        check("because the plugin put it back", [heat.stem, episode.stem], seen)

        step("A better version beside the old file")
        better = {title: video(old.parent / name) for title, (old, name) in shapes.items()}
        upgrade = video(other.with_name(other.stem + " - 2160p.mp4"))
        server.scan()
        for old, _ in shapes.values():
            old.unlink()
        other.unlink()
        server.scan()
        for title, path in better.items():
            server.keeps(f"{title} keeps its date in {path.stem}", path, ORIGINAL)
        server.keeps("so does the episode", upgrade, ORIGINAL)
        server.scan()
        for path in (*better.values(), upgrade):
            check(f"{path.stem} still has it after another scan", ORIGINAL, server.date(path))
        server.finish()


def crash(args, port):
    with Server(args, "crash", port) as server:
        titles = 12
        for number in range(titles):
            movie(server.hot, f"Movie {number:02} (1990)", 5000 + number)
        show(server.hot_shows, "Lost (2004)", 4607, 6)
        server.setup(RestoreDateAdded=True, KeepPendingDatesOnDisk=True)

        def files(shows, movies):
            return [*sorted(movies.glob("Movie */*.mp4")), *sorted(shows.glob("Lost */*/*.mp4"))]
        for path in files(server.hot_shows, server.hot):
            server.set_date(path, ORIGINAL)

        here, there = (server.hot, server.hot_shows), (server.cold, server.cold_shows)
        # How far in the plug is pulled: how many of the titles already have their date back.
        for restored in (0, 5, 14):
            step(f"kill -9 with {restored} of {titles + 6} dates put back")
            log = len(server.log())
            for old, new, pattern in ((here[0], there[0], "Movie *"), (here[1], there[1], "Lost *")):
                for folder in old.glob(pattern):
                    shutil.move(folder, new / folder.name)
            server.start_scan()
            wait("the scan to get that far",
                 lambda: server.journal() and server.journal().stat().st_size and server.log()[log:].count("Giving ") >= restored,
                 every=0.005)
            server.crash()
            check("the file outlived the server", True, server.journal() is not None)
            server.start()
            server.scan()
            server.expected.clear()
            for path in files(there[1], there[0]):
                wait(f"{path.name} to have its date, not {server.date(path)}", lambda: server.date(path) == ORIGINAL)
                server.expected[str(path)] = ORIGINAL
            check(f"all {titles + 6} dates are right after a restart and a scan", titles + 6, len(server.expected))
            wait("the file to go", lambda: server.journal() is None, 10)
            check("and the file is gone", None, server.journal())
            here, there = there, here
        server.finish()


def restart(args, port):
    with Server(args, "restart", port) as server:
        old = movie(server.hot, "Heat (1995)", 949)
        server.setup(RestoreDateAdded=True)
        server.set_date(old, ORIGINAL)

        step("A clean restart in the middle of a move, with the crash option off")
        shutil.move(old.parent, server.root / "aside")
        server.scan()
        check("nothing is on disk while the server runs", None, server.journal())
        server.stop()
        check("the shutdown wrote the date down", True, server.journal() is not None)
        server.start()
        check("the start read it and removed the file", None, server.journal())
        moved = server.cold / old.parent.name / old.name
        shutil.move(server.root / "aside", moved.parent)
        server.scan()
        server.keeps("the date came through", moved, ORIGINAL)
        server.finish()


def watching(args, port):
    """Log only, and switched off."""
    with Server(args, "watching", port) as server:
        heat, dune, alien = (movie(server.hot, title, number) for title, number in
                             (("Heat (1995)", 949), ("Dune (2021)", 438631), ("Alien (1979)", 348)))
        server.setup(RestoreDateAdded=True, DateAddedLogOnly=True)
        for path in (heat, dune, alien):
            server.set_date(path, ORIGINAL)

        step("Log only")
        moved = server.cold / heat.parent.name / heat.name
        shutil.move(heat.parent, moved.parent)
        dune.unlink()
        video(dune)
        server.scan()
        server.scan()
        check("the moved title has the date of its file", True, server.date(moved) > CHOSEN)
        check("so has the replaced one", True, server.date(dune) > CHOSEN)
        said = re.findall(r"\[INF\].*Log only: .*/(.+?)\.mp4 (would|was)", server.log())
        check("each was reported once", [("Dune (2021)", "was"), ("Heat (1995)", "would")], sorted(said))

        step("Switched off")
        server.configure(RestoreDateAdded=False, DateAddedLogOnly=False)
        quiet = len(server.log())
        moved = server.cold / alien.parent.name / alien.name
        shutil.move(alien.parent, moved.parent)
        server.scan()
        check("a move takes the date of the file, as Jellyfin does it", True, server.date(moved) > CHOSEN)
        check("and the plugin says nothing", [], re.findall(r".*UserDataRestore\.Dates.*", server.log()[quiet:]))
        server.finish()


def quiet(args, port):
    """A scan with nothing to restore costs the same with the plugin as without."""
    with Server(args, "quiet", port, plugin=False) as without, Server(args, "quiet-plugin", port + 1, media=without.media) as with_plugin:
        for number in range(200):
            movie(without.hot, f"Movie {number:03} (1990)", 5000 + number)
        show(without.hot_shows, "Long Show (1990)", 4000, 100)
        without.setup()
        with_plugin.setup(RestoreDateAdded=True, KeepPendingDatesOnDisk=True)
        servers = {"without": without, "with": with_plugin}
        before, times = {}, {name: [] for name in servers}
        for name, server in servers.items():
            server.scan()
            server.stop()
            before[name] = {path: saved for path, _, saved in server.rows("DateLastSaved")}
            server.start()

        step("Scans of 300 titles with nothing to restore")
        # One edit in each, to show that a save is seen at all.
        edited = without.hot / "Movie 007 (1990)/Movie 007 (1990).mp4"
        for server in servers.values():
            server.set_date(edited, ORIGINAL)
        for _ in range(5):
            for name, server in servers.items():
                times[name].append(server.scan())
        for name, server in servers.items():
            server.expected[str(edited)] = ORIGINAL
            check(f"nothing is waiting on disk ({name} the plugin)", None, server.journal())
            server.finish()
            changed = [path for path, _, saved in server.rows("DateLastSaved") if before[name].get(path) != saved]
            check(f"five scans saved nothing but the edited title ({name} the plugin)", [str(edited)], changed)
        one, other = (statistics.median(times[name]) for name in ("without", "with"))
        print(f"   median scan: {one:.2f}s without, {other:.2f}s with")
        check("a scan takes about as long with the plugin", True, other < one * 1.3 + 0.5)


SCENARIOS = {f.__name__: f for f in (moves, series, unknown, replaced, crash, restart, watching, quiet)}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--server", type=pathlib.Path, required=True, help="the jellyfin executable")
    parser.add_argument("--plugin", type=pathlib.Path, required=True, help="the plugin archive build.sh made")
    parser.add_argument("--scratch", type=pathlib.Path, help="an empty folder to keep everything in")
    parser.add_argument("--port", type=int, default=18110, help="the first of the ports to use, two for each scenario")
    parser.add_argument("--one", action="store_true", help=argparse.SUPPRESS)
    parser.add_argument("scenario", nargs="*", help=", ".join(SCENARIOS))
    args = parser.parse_args()
    # Lets every finally below run, so that no server outlives an interrupted run.
    signal.signal(signal.SIGTERM, lambda *_: sys.exit("interrupted"))
    names = args.scenario or list(SCENARIOS)
    if unknown := set(names) - set(SCENARIOS):
        parser.error(f"unknown scenario: {', '.join(unknown)}")

    if args.one:
        started = time.monotonic()
        try:
            SCENARIOS[names[0]](args, args.port)
            print(f"   {time.monotonic() - started:.0f} seconds")
        finally:
            FIXTURE.unlink(missing_ok=True)
        return

    keep = args.scratch is not None
    args.scratch = args.scratch or pathlib.Path(tempfile.mkdtemp(prefix="jellyfin-dates-"))
    args.scratch.mkdir(parents=True, exist_ok=True)
    running = {}
    for name in names:
        log = open(args.scratch / f"{name}.log", "w+", encoding="utf-8")
        command = [sys.executable, __file__, "--one", "--server", args.server, "--plugin", args.plugin, "--scratch", args.scratch,
                   "--port", str(args.port + 2 * list(SCENARIOS).index(name)), name]
        running[name] = subprocess.Popen(command, stdout=log, stderr=log), log
    failed = []
    try:
        for name, (process, log) in running.items():
            if process.wait() != 0:
                failed.append(name)
            log.seek(0)
            print(f"\n--- {name} ---\n{log.read().rstrip()}", flush=True)
            log.close()
    finally:
        for process, _ in running.values():
            if process.poll() is None:
                process.terminate()
                process.wait()
    if failed:
        sys.exit(f"\nFAILED scenarios: {', '.join(failed)}. Servers, logs and media are in {args.scratch}")
    if not keep:
        shutil.rmtree(args.scratch)


if __name__ == "__main__":
    main()
