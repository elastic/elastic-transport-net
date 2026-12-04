# Working in elastic-transport-net

`mise` bootstraps the toolchain and is the entry point: `mise install` once (it reads the .NET SDK from `global.json`),
then `mise run <task>`. `mise tasks ls` lists them. Each task runs one target of the build project in `build/scripts`;
`./build.sh <target>` (`build.bat` on Windows) is the same thing.

| Task | What it does |
|---|---|
| `mise run build` | Build the solution (Release) |
| `mise run test` | Run the tests: unit, property, public API, in-process integration, and the Elasticsearch integration tests (which start an Elasticsearch themselves) |
| `mise run api` | Regenerate `api/*.api`, the committed public API per target framework |
| `mise run verify-api` | Fail when `api/` does not match the build |
| `mise run format` | Format the C# code with curb (CI fails a pull request that `mise run format-check` would change) |
| `mise run pack` | Pack the NuGet packages and validate them |
| `mise run ci` | What CI runs on a push: build, API check, tests, packages |
| `mise run clean` | Delete build output |

## Rules that bite

- **Public API changes** need `mise run api` and the PublicApi snapshot accepted
  (`SNAPSHOT_ACCEPT=1 dotnet test --project tests/Elastic.Transport.PublicApi.Tests -c Release`). CI compares each pull request with its base
  and with the latest release on nuget.org (the `assembly-differ` check) and fails on a breaking change unless the
  `breaking-allowed` label is on the pull request.
- **Warnings are errors**, and `Elastic.Transport` and `Elastic.Transport.VirtualizedCluster` must document every public member (`CS1591`).
- **A refactor keeps behaviour identical**, diagnostics included. Compare test counts per target framework before and after, and
  break the code on purpose to see the tests fail.
- Targets: `netstandard2.0`, `netstandard2.1`, `net462`, `net8.0`, `net10.0`, `net11.0`; the test projects also run on `net481`
  (Windows only).
- Nothing is released from a pull request. `release-drafter` keeps a draft release from the labels of merged pull requests (one release label per pull
  request, checked by `pr-labels`); publishing the draft releases. `.claude/skills/releasing` says how: publish the latest draft with `gh`, and only when the user asks.
