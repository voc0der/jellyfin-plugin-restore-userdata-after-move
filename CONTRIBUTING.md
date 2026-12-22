# Contributing to Restore User Data After Move

Issues and pull requests are welcome!

## Getting Started

1. Fork the repository
2. Create a feature branch from `main`
3. Make your changes
4. Submit a pull request

## Building

```bash
./build.sh
```

That runs the tests and writes the plugin archive to `artifacts/`. For a plain
compile:

```bash
dotnet build --configuration Release
```

The plugin targets `net10.0` and Jellyfin 12.0.0. The adapter tests reference
Jellyfin.Controller, which needs the ASP.NET Core 10 runtime installed to run.

## Testing

```bash
dotnet test
```

For coverage, run each suite separately. A whole-solution run with the collector
attached builds and runs three test hosts in parallel and has been seen to
exhaust memory on a 14 GB machine:

```bash
export DOTNET_gcServer=0 DOTNET_GCHeapHardLimit=0x18000000
for p in Core Database Jellyfin; do
  dotnet test tests/Jellyfin.Plugin.UserDataRestore.$p.Tests -m:1 \
    --collect:"XPlat Code Coverage" --results-directory cov \
    -- RunConfiguration.MaxCpuCount=1 xUnit.MaxParallelThreads=1
done
```

Each suite's report covers only the code that suite exists to test, set by the
`coverage.runsettings` beside its project: the core suite measures
`Jellyfin.Plugin.UserDataRestore.Core`, the adapter suite measures the plugin
assembly, and the database suite measures the `UserDataReader` and
`DatabaseModelGate` sources it compiles in. Without that, each report also counted
whatever else its suite happened to load, and the database suite's measured none of
its own code at all. Lint fails when any of the three is below **99.5% line
coverage** (`coverage-minimum` in `.github/workflows/lint.yml`):

```bash
python3 ../jellyfin-plugins/plugin-ci/coverage.py cov --minimum 99.5
```

The collector stays off in a plain `dotnet test`; only `--collect` turns it on.

Merging the reports needs the `filename` paths normalised first: the suites spell
the same source file two different ways, and a naive merge double counts every
file and reports about half the real number. The README badge counts `src/` only,
not `tools/`.

Matching, classification, and plan generation live in
`src/Jellyfin.Plugin.UserDataRestore.Core/`, which references no Jellyfin
assembly, so they can be tested without a server. Keep them there. If a change
needs a Jellyfin type to be tested, that is usually a sign the logic belongs in
the core with the host type mapped at the boundary.

Above that sit two suites the boundary makes necessary: one that builds real
`Movie`, `Episode` and `Series` entities to check what the adapter asks the
server for, and one that runs the database reads against the host's own
`JellyfinDbContext` on the Entity Framework provider the server ships, since an
untranslatable query is a runtime failure nothing else would catch.

Past all of them is [`scripts/gap/gap.sh`](scripts/gap/gap.sh), which stands up a
throwaway Jellyfin, strands user data by moving files, and proves the restore on
a real server:

```bash
scripts/gap/gap.sh                 # around 10 minutes
```

You do not have to run it — CI runs it on every push and on any pull request
that touches `src/`, `build.sh` or the harness — but if you are changing what
the plugin asks of Jellyfin, it is the only thing that will tell you the truth.
Nothing else in the repository starts a server.

## Linting

Run lint checks locally before opening a PR:

```bash
dotnet format whitespace --verify-no-changes
dotnet format style --verify-no-changes --severity warn
python3 ../jellyfin-plugins/plugin-ci/check-workflows.py
python3 .github/workflows/check-live-matrix.py
```

The last two guard invariants that fail silently rather than loudly: that every
labelled merge still gets its own release, among the other promises the workflows make
each other, and that CI's live proof still covers every server line the harness supports.
The first is the shared check from
[voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins/tree/main/plugin-ci),
checked out beside this repository; Lint runs both.

## Before changing behaviour

Read [DESIGN.md](DESIGN.md) first. This plugin reads a database that holds the
only surviving copy of someone's watch history, so several things that look like
obvious improvements are refused on purpose — fuzzy title matching, treating a
bare number as a TMDb ID, merging into existing user state, editing the sentinel
rows. §15 lists them with reasons, and PLAN.md §5 lists what has already been
decided.

Those are not closed forever, but reopening one takes evidence, not preference.

One task analyses and restores in the same pass. There is no separate apply
task, no plan to arm, and no whole-plan preflight — an earlier design had all
three, and the parts of DESIGN.md describing them are marked SUPERSEDED rather
than deleted, because the reasoning is still why the current shape is what it is.
What replaced the preflight is per-write: every condition that admitted a target
is asked again of the live item immediately before writing to it.

Three properties are load-bearing and worth stating plainly:

- **The run accounts for itself.** Every `UserData` row is fingerprinted before
  and after, and every planned write is recorded with what became of it —
  restored, skipped, failed, uncertain, or never attempted. A change that lets a
  run mutate user data without leaving that record is wrong, however convenient.
- **Uncertainty stops the run.** A write whose result cannot be established stops
  the batch rather than being counted and stepped over. The stranded rows are
  never modified, so nothing is lost by retrying tomorrow.
- **An honest "cannot tell" beats a plausible guess.** A high no-match or
  ambiguity rate is a real result about a library, not a bug to be tuned away.

## Reporting Issues

- Search existing issues before opening a new one
- Include Jellyfin version, plugin version, and relevant logs
- For classification problems, the `summary` block of your plan file is the most
  useful thing you can attach — counts only, no titles or user IDs

## Rules

- Keep branches, commits, and PRs focused. Do not mix unrelated local changes into the same PR.
- Use semantic names by default.

## Naming

- Branches: `fix/<scope>-<summary>`, `feat/<scope>-<summary>`, `refactor/<scope>-<summary>`
- Commits: `fix(scope): summary`, `feat(scope): summary`, `refactor(scope): summary`
- PR titles: `fix(scope): summary`, `feat(scope): summary`, `refactor(scope): summary`

## Pull Requests

- Keep changes focused and minimal
- Test against a running Jellyfin instance before submitting
- Describe what your PR changes and why
- Merging to `main` does not publish anything by itself. Add the `release` label before merging to cut a new tag and release; unlabelled changes go out with the next labelled merge

## CI

The workflows in `.github/workflows` call the shared plugin workflows in
[voc0der/jellyfin-plugins](https://github.com/voc0der/jellyfin-plugins/blob/main/plugin-ci/README.md),
which build, test, scan and release every plugin in the catalogue the same way. This repository
supplies their inputs, and `build.sh`, which runs the tests, builds the plugin and packages the
installable archive into `artifacts/`:

```bash
./build.sh                  # versioned as the project file says
VERSION=1.0.0.1 ./build.sh  # what a release does
```

Every pull request's **Build and Release** run keeps a develop build as an artifact, versioned
`0.0.0.<pull request>` so it can never outrank a release, for trying it on a server before it
merges. `<JellyfinTargetAbi>` is the Jellyfin ABI the archive and the catalogue declare; revisit
it whenever the Jellyfin packages move.

## LLM Disclosure

This project uses LLM-assisted development. Contributions generated with
AI assistance are welcome, but please review and test all code before submitting.
