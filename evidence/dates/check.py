import json, collections
def load(v, p): return json.load(open(f"run-{v}/phase-{p}.json"))
base = lambda p: (p or "").split("/media/")[-1]
def ev(v, p, hook, name): return [e for e in load(v, p)["events"] if e["hook"] == hook and name in (e.get("path") or "")]
def stored(v, p, name): return {base(r["Path"]): (r["Id"][:6], r["DateCreated"]) for r in load(v, p)["stored"] if name in r["Path"] and r["Path"].endswith("mp4")}
print("1 edited dates in ItemRemoved")
for n in ("The Matrix", "Contact", "S01E01"): print("  ", n, [e["date"][:19] for e in ev("hooks", "move", "ItemRemoved", n) if "Filler" not in e["path"]])
print("2 ids at Fetch")
for n in ("The Matrix", "Contact", "Breaking Bad"):
    for e in ev("hooks", "move", "Fetch", n): print("  ", base(e["path"]).split("/")[-1], e["ids"], e.get("series"), e.get("season"), e.get("episode"), "date", e["date"][:19])
print("3 stored after move"); 
for n in ("The Matrix", "Contact"): print("   hooks", stored("hooks", "move", n)); print("   events", stored("events", "move", n))
print("  and after next scan", stored("hooks", "after-move", "The Matrix"))
print("  ItemUpdated counts (events-only vs hooks)")
for p in "import edit move after-move same-name versions-added versions-old-deleted media-updated quiet".split():
    c = {v: collections.Counter(base(e.get("path")) for e in load(v, p)["events"] if e["hook"] == "ItemUpdated") for v in ("events", "hooks")}
    print(f"   {p:<22}", sum(c["events"].values()), sum(c["hooks"].values()), {k: (c["events"][k], c["hooks"][k]) for k in c["events"] | c["hooks"] if c["events"][k] != c["hooks"][k]} or "same per item")
print("4 same-name")
for e in ev("hooks", "same-name", "PreRefresh", "Heat"): print("   item", e["date"][:19], "stored", e["stored"][:19], e["mode"])
print("   after", stored("hooks", "same-name", "Heat"))
print("5 versions")
for n in ("Alien", "Blade Runner", "Casablanca"):
    for p in ("versions-added", "versions-old-deleted"):
        print("  ", p, n, stored("hooks", p, n))
        for h in ("ItemAdded", "ItemRemoved", "Fetch"):
            for e in ev("hooks", p, h, n): print("      ", h, base(e["path"]).split("/")[-1], e["id"][:6], "first" if e["firstRefresh"] else "", e["date"][:19], "pv", (e.get("primaryVersionId") or "-")[:6])
print("media-updated Dune", [(e["hook"], e["date"][:19]) for e in load("hooks", "media-updated")["events"] if "Dune" in (e.get("path") or "")])
