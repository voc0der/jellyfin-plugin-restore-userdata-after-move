#!/usr/bin/env python3
"""Runs the same moves against both builds of the date probe, each on a fresh server."""
import json, os, pathlib, shutil, subprocess, sys, time, urllib.error, urllib.request

HERE = pathlib.Path(__file__).resolve().parent
SERVER = pathlib.Path.home() / ".cache/jellyfin-gap/srv/12.4/jellyfin/jellyfin"
PORTS = {"events": 18124, "hooks": 18126}
PW = "probe-pw"


class Run:
    def __init__(self, variant):
        self.variant = variant
        self.port = PORTS[variant]
        self.base = f"http://127.0.0.1:{self.port}"
        self.root = HERE / f"run-{variant}"
        shutil.rmtree(self.root, ignore_errors=True)
        for d in ("data/plugins/DateProbe_1.0.0.0", "config", "cache", "log", "media"):
            (self.root / d).mkdir(parents=True)
        for f in (f"out-{variant}/Jellyfin.Plugin.DateProbe.dll", "src/meta.json"):
            shutil.copy(HERE / f, self.root / "data/plugins/DateProbe_1.0.0.0")
        self.media = self.root / "media"
        self.log = self.root / "probe.jsonl"
        self.control = self.root / "control.txt"
        self.dumpfile = self.root / "dump.json"
        self.token = None
        self.proc = None

    # --- server
    def start(self):
        try:
            urllib.request.urlopen(self.base + "/System/Info/Public", timeout=2)
            sys.exit(f"port {self.port} is already in use")
        except (urllib.error.URLError, OSError):
            pass
        (self.root / "config/network.xml").write_text(f"""<?xml version="1.0" encoding="utf-8"?>
<NetworkConfiguration><InternalHttpPort>{self.port}</InternalHttpPort><PublicHttpPort>{self.port}</PublicHttpPort>
<EnableHttps>false</EnableHttps><AutoDiscovery>false</AutoDiscovery><EnableRemoteAccess>false</EnableRemoteAccess></NetworkConfiguration>""")
        env = dict(os.environ, DATEPROBE_LOG=str(self.log), DATEPROBE_CONTROL=str(self.control), DATEPROBE_DUMP=str(self.dumpfile))
        out = open(self.root / "server.log", "a")
        self.proc = subprocess.Popen([str(SERVER), "--datadir", str(self.root / "data"), "--configdir", str(self.root / "config"),
                                      "--cachedir", str(self.root / "cache"), "--logdir", str(self.root / "log"),
                                      "--nonetchange", "--service"], stdout=out, stderr=out, env=env)
        for _ in range(180):
            if self.proc.poll() is not None:
                sys.exit("server died during startup")
            try:
                if "Version" in json.load(urllib.request.urlopen(self.base + "/System/Info/Public", timeout=2)):
                    return
            except Exception:
                pass
            time.sleep(1)
        sys.exit("server never became ready")

    def stop(self):
        if self.proc:
            self.proc.terminate()
            self.proc.wait(60)

    def api(self, method, path, body=None):
        auth = 'MediaBrowser Client="probe", Device="probe", DeviceId="probe", Version="1"'
        if self.token:
            auth += f', Token="{self.token}"'
        req = urllib.request.Request(self.base + path, method=method, headers={"Authorization": auth, "Content-Type": "application/json"},
                                     data=None if body is None else json.dumps(body).encode())
        raw = urllib.request.urlopen(req, timeout=180).read()
        return json.loads(raw) if raw else None

    def setup(self):
        self.api("POST", "/Startup/Configuration", {"UICulture": "en-US", "MetadataCountryCode": "US", "PreferredMetadataLanguage": "en"})
        self.api("GET", "/Startup/User")
        self.api("POST", "/Startup/User", {"Name": "admin", "Password": PW})
        self.api("POST", "/Startup/Complete")
        self.token = self.api("POST", "/Users/AuthenticateByName", {"Username": "admin", "Pw": PW})["AccessToken"]
        self.user = self.api("GET", "/Users/Me")["Id"]
        conf = self.api("GET", "/System/Configuration")
        conf["LibraryMonitorDelay"] = 3
        self.api("POST", "/System/Configuration", conf)
        for name, kind, types in (("Movies", "movies", ["Movie"]), ("Shows", "tvshows", ["Series", "Season", "Episode"])):
            opts = {"LibraryOptions": {"PathInfos": [{"Path": str(self.media / t / name.lower())} for t in ("hot", "cold")],
                    "EnableRealtimeMonitor": False, "SaveLocalMetadata": False, "MetadataSavers": [], "EnableInternetProviders": False,
                    "TypeOptions": [{"Type": t, "MetadataFetchers": [], "MetadataFetcherOrder": [], "ImageFetchers": [], "ImageFetcherOrder": []} for t in types]}}
            self.api("POST", f"/Library/VirtualFolders?name={name}&collectionType={kind}&refreshLibrary=false", opts)

    # --- work
    def task(self, key):
        find = lambda: next(t for t in self.api("GET", "/ScheduledTasks") if t["Key"] == key)
        before = (find().get("LastExecutionResult") or {}).get("EndTimeUtc")
        self.api("POST", f"/ScheduledTasks/Running/{find()['Id']}")
        while True:
            t = find()
            r = t.get("LastExecutionResult") or {}
            if t["State"] == "Idle" and r.get("EndTimeUtc") != before:
                assert r["Status"] == "Completed", r
                return
            time.sleep(0.3)

    def dump(self):
        self.task("DateProbeDump")
        return {r["Path"]: r for r in json.loads(self.dumpfile.read_text())}

    def items(self):
        got = self.api("GET", f"/Items?userId={self.user}&recursive=true&includeItemTypes=Movie,Episode&fields=Path,DateCreated,ProviderIds")
        return {i["Path"]: i for i in got["Items"]}

    def edit_date(self, path, date):
        item = self.api("GET", f"/Items/{self.items()[str(path)]['Id']}?userId={self.user}")
        item["DateCreated"] = date
        self.api("POST", f"/Items/{item['Id']}", item)

    def mark(self):
        return len(self.log.read_text().splitlines())

    def since(self, mark):
        return [json.loads(l) for l in self.log.read_text().splitlines()[mark:]]

    def phase(self, name, action, settle=0):
        mark = self.mark()
        action()
        if settle:
            time.sleep(settle)
        else:
            self.task("RefreshLibrary")
        events, stored = self.since(mark), self.dump()
        # An NFO that carries the date would restore it without any plugin.
        leaked = [str(f) for f in self.media.rglob("*.nfo") if "dateadded" in f.read_text()]
        assert not leaked, leaked
        (self.root / f"phase-{name}.json").write_text(json.dumps({"events": events, "stored": list(stored.values())}, indent=1))
        return events, stored


COUNTER = [0]


def video(path):
    path.parent.mkdir(parents=True, exist_ok=True)
    COUNTER[0] += 1
    subprocess.run(["ffmpeg", "-nostdin", "-loglevel", "error", "-y", "-f", "lavfi", "-i", "color=c=black:s=32x32:d=1",
                    "-metadata", f"comment=fixture {COUNTER[0]}", "-c:v", "libx264", "-pix_fmt", "yuv420p", str(path)], check=True)
    return path


def nfo(path, root, title, tmdb, imdb):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(f'<?xml version="1.0" encoding="utf-8"?>\n<{root}><title>{title}</title>'
                    f'<uniqueid type="tmdb">{tmdb}</uniqueid><uniqueid type="imdb" default="true">{imdb}</uniqueid></{root}>\n')


def movie(folder, title, tmdb, imdb, *names):
    nfo(folder / title / "movie.nfo", "movie", title, tmdb, imdb)
    return [video(folder / title / f"{n}.mp4") for n in names]


def scenario(variant):
    r = Run(variant)
    hot, cold = r.media / "hot/movies", r.media / "cold/movies"
    hs, cs = r.media / "hot/shows", r.media / "cold/shows"
    for n, d in enumerate((hot, cold)):
        movie(d, f"Filler {n} (2000)", 900 + n, f"tt000090{n}", f"Filler {n} (2000)")
    for n, d in enumerate((hs, cs)):
        nfo(d / f"Filler Show {n}/tvshow.nfo", "tvshow", f"Filler Show {n}", 800 + n, f"tt000080{n}")
        video(d / f"Filler Show {n}/Season 01/Filler Show {n} S01E01.mp4")

    matrix, = movie(hot, "The Matrix (1999)", 603, "tt0133093", "The Matrix (1999)")
    control, = movie(hot, "Contact (1997)", 686, "tt0118884", "Contact (1997)")
    heat, = movie(hot, "Heat (1995)", 949, "tt0113277", "Heat (1995)")
    dune, = movie(hot, "Dune (2021)", 438631, "tt1160419", "Dune (2021)")
    versions = {
        "better": (movie(hot, "Alien (1979)", 348, "tt0078748", "Alien (1979) - 1080p")[0], "Alien (1979) - 2160p.mp4"),
        "worse": (movie(hot, "Blade Runner (1982)", 78, "tt0083658", "Blade Runner (1982) - 2160p")[0], "Blade Runner (1982) - 1080p.mp4"),
        "plain": (movie(hot, "Casablanca (1942)", 289, "tt0034583", "Casablanca (1942)")[0], "Casablanca (1942) - 2160p.mp4"),
    }
    nfo(hs / "Breaking Bad (2008)/tvshow.nfo", "tvshow", "Breaking Bad", 1396, "tt0903747")
    episodes = [video(hs / f"Breaking Bad (2008)/Season 01/Breaking Bad (2008) S01E0{n}.mp4") for n in (1, 2)]

    r.start()
    try:
        r.setup()
        r.phase("import", lambda: None)

        def edits():
            r.edit_date(matrix, "2019-03-04T05:06:07.0000000Z")
            r.edit_date(control, "2019-04-05T05:06:07.0000000Z")
            r.edit_date(heat, "2017-07-07T07:07:07.0000000Z")
            r.edit_date(dune, "2016-06-06T06:06:06.0000000Z")
            for old, _ in versions.values():
                r.edit_date(old, "2015-05-05T05:05:05.0000000Z")
            r.edit_date(episodes[0], "2018-08-08T08:08:08.0000000Z")
        r.phase("edit", edits)

        # One title gets the date set in FetchAsync, one moves alongside it untouched.
        r.control.write_text("The Matrix (1999).mp4|2019-03-04T05:06:07.0000000Z\n")

        def move():
            shutil.move(str(matrix.parent), str(cold / matrix.parent.name))
            shutil.move(str(control.parent), str(cold / control.parent.name))
            shutil.move(str(hs / "Breaking Bad (2008)"), str(cs / "Breaking Bad (2008)"))
        r.phase("move", move)
        r.phase("after-move", lambda: None)

        def replace():
            time.sleep(2)
            heat.unlink()
            video(heat)
        r.phase("same-name", replace)

        def add():
            for old, new in versions.values():
                video(old.parent / new)
        r.phase("versions-added", add)
        r.phase("versions-old-deleted", lambda: [old.unlink() for old, _ in versions.values()])

        def report():
            target = cold / dune.parent.name
            shutil.move(str(dune.parent), str(target))
            r.api("POST", "/Library/Media/Updated", {"Updates": [
                {"Path": str(dune), "UpdateType": "Deleted"}, {"Path": str(target / dune.name), "UpdateType": "Created"}]})
        r.phase("media-updated", report, settle=20)

        r.phase("quiet", lambda: None)
    finally:
        r.stop()


if __name__ == "__main__":
    if len(sys.argv) > 1:
        scenario(sys.argv[1])
    else:
        # The two servers share nothing, so they run side by side.
        runs = [subprocess.Popen([sys.executable, __file__, v]) for v in PORTS]
        sys.exit(max(r.wait() for r in runs))
