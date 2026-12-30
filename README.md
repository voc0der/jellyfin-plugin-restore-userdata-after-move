# Restore User Data After Move

<p align="center">
  <img src="icon.png" alt="jellyfin-plugin-restore-userdata-after-move icon" width="180" />
</p>

<p align="center">
  <a href="https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move">
    <img src="https://img.shields.io/badge/since-08%2F12%2F2026-2563EB?style=flat-square&logo=github&logoColor=white" alt="Since" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move/releases/latest">
    <img src="https://img.shields.io/github/v/release/voc0der/jellyfin-plugin-restore-userdata-after-move?label=&style=flat-square&logo=github" alt="Release" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move/blob/main/manifest.json">
    <img src="https://img.shields.io/badge/jellyfin-12.4%2B-AA5CC3?style=flat-square&logo=jellyfin" alt="Jellyfin Version" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move/tree/main/tests">
    <img src="https://img.shields.io/badge/coverage-100%25-brightgreen?style=flat-square&logo=dotnet" alt="Coverage" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move/actions/workflows/codeql.yml">
    <img src="https://img.shields.io/github/actions/workflow/status/voc0der/jellyfin-plugin-restore-userdata-after-move/codeql.yml?branch=main&label=codeql&style=flat-square&logo=githubactions" alt="CodeQL" />
  </a>
  <a href="https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move/issues">
    <img src="https://img.shields.io/github/issues/voc0der/jellyfin-plugin-restore-userdata-after-move?color=DAA520&style=flat-square&logo=github" alt="Issues" />
  </a>
  <a href="LICENSE">
    <img src="https://img.shields.io/github/license/voc0der/jellyfin-plugin-restore-userdata-after-move?label=&color=97CA00&style=flat-square&logo=opensourceinitiative" alt="License" />
  </a>
</p>

A Jellyfin plugin that restores watch state lost when media files move. Jellyfin derives an item's ID from its path, so a moved file becomes a new item and the old one's user data is left behind, detached but not deleted. This plugin finds those rows, works out which item each belongs to now, and puts back the played status, play count, resume position, favorite, last played date and rating, per user, for movies and episodes.

It can also keep the original date added when media is moved, renamed, upgraded or replaced, so that "recently added" stays a list of what is new. This is off by default.

<p align="center">
  <img src="docs/images/restore-userdata-settings.png" alt="Restore User Data After Move plugin configuration screen in Jellyfin" width="880" />
</p>
<p align="center">
  <em>Configuration page inside the Jellyfin dashboard</em>
</p>

## Installation

Requires Jellyfin 12.4.0 or later. Add this repository under **Dashboard > Plugins > Repositories**, install **Restore User Data After Move** from the catalog, and restart.

```
https://raw.githubusercontent.com/voc0der/jellyfin-plugin-restore-userdata-after-move/main/manifest-jellyfin-12.json
```

> [!NOTE]
> Full repository of this author's plugins: [voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins).

### Manual

1. Download the ZIP from the [releases page](https://github.com/voc0der/jellyfin-plugin-restore-userdata-after-move/releases)
2. Extract it into `<jellyfin-data>/plugins/`
3. Restart Jellyfin

#### Building from source

```bash
./build.sh
```

Runs the tests and writes the plugin archive to `artifacts/`.

## Configuration

**Dashboard > Plugins > Restore User Data After Move**: tick the movie and TV libraries you want recovered, and save. Nothing is ticked on a fresh install, and nothing ticked means no history is restored.

**Dashboard > Scheduled Tasks > Restore user data after move**: the task ships with no schedule, since it is only useful once your files have finished moving and the library has been rescanned. Add a trigger timed to land after both; daily at 3 AM is a reasonable default. That page also runs it by hand and reports the results.

Leave it on a recurring schedule rather than running it once. When a moved item is not yet identified, its rows strand and Jellyfin never retries; each run picks them up as soon as the provider IDs arrive.

If an NFO is added after an item was scanned, use **Refresh metadata** on that item so Jellyfin picks up its provider IDs before the next restore run. A library scan alone may not read the new NFO.

**Also restore date added**, on the same page, works by itself while the server runs, for movies and episodes in every library. It covers changes made from the moment you turn it on; dates that are already lost cannot be recovered. A title Jellyfin cannot identify is recognized by its folder and file name, so it keeps its date when it is moved but not when it is renamed. **Only log what would change** shows in the server log what it would do, without doing it. **Keep pending dates on disk** protects a move that is still being scanned against a crash or a power cut.

Each run of the task writes a plan and a per-write ledger to `<jellyfin-data>/plugins/Jellyfin.Plugin.UserDataRestore/plans/`.

## Documentation

[DESIGN.md](DESIGN.md) covers the specification, safety invariants and measurements, plus [upgrade notes and known limits](DESIGN.md#18-operator-notes). [CONTRIBUTING.md](CONTRIBUTING.md) covers building and linting.
