# Date added probe

The artifacts behind [§19 of DESIGN.md](../../DESIGN.md#19-keeping-the-date-added).
Run 2026-12-30 against Jellyfin 12.4.0.

The probe is a throwaway plugin that records every event and every provider call
an item goes through, and reads the stored dates with a task of its own. It is
built twice. One build only listens. The other also has the two metadata
providers the feature needs, and sets one date from inside a refresh. Both run
the same moves on servers of their own, so anything the providers cost shows up
as a difference between the two.

```
src/                 the probe
gate0.py             creates the media, runs both servers side by side
check.py             sums up what they recorded
results/gate0.txt    its output
```

```sh
dotnet build src -c Release -o out-events -p:ProbeHooks=false
dotnet build src -c Release -o out-hooks
python3 gate0.py && python3 check.py
```

`gate0.py` expects the server that [`scripts/gap/gap.sh`](../../scripts/gap/)
downloads to `~/.cache/jellyfin-gap`.

## What it answered

| Question | Answer |
|---|---|
| Does `ItemRemoved` carry a date that was edited by hand? | Yes, for movies and episodes. |
| Are the provider IDs known when a custom provider runs? | Yes. An episode gets them through its series, and has its numbers. |
| Does a date set there reach the database, and stay? | Yes, with the refresh's own save. The number of saves was the same in both builds, item by item, in every phase. |
| Does a pre-refresh provider still find the old date stored after a file was replaced? | Yes: 2017 in the database, 2026 on the item. |
| Does the second version of a title come by, with the ID it keeps? | Yes, on its first refresh, whatever the files are called. |

## What it turned up

- A better version that sorts first becomes the main one. The old file is demoted
  by a save that counts as an edit, and deleted later **without `ItemRemoved`**.
  The demotion is the last chance to see its date.
- When the main version goes, the one that takes over is announced as new, with
  the late date of its file.
- `/Library/Media/Updated` handles the old and the new path in either order.
- An NFO saver writes the date into the NFO after a hand edit, and Jellyfin reads
  it back after the move. The first run looked like a success for that reason
  alone. The libraries here have no savers, and the script checks for it.
