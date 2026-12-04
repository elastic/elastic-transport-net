# Contributing

Contributing back to these projects is very much appreciated. Whether you feel the need to change a single character or have a go at implementing a new integration, no pull request (PR) is too small or too big.

In fact many of our most awesome features/fixes have been provided to us by [these wonderful folks](https://github.com/elastic/ecs-dotnet/graphs/contributors) to which we are forever indebted. 

It's usually best to open an issue first to discuss a feature or bug, before opening a pull request. Doing so can save time and help further determine the fundamentals of an issue.

## Code of Conduct

Please read the Elastic [Community Code of Conduct](https://www.elastic.co/community/codeofconduct) to understand our stance on community engagement.

## Sign the CLA

We do ask that you sign the [Elasticsearch CLA](https://www.elastic.co/contributor-agreement) before we can accept pull requests from you. 

## Coding Styleguide

Please install the [Editorconfig Visual Studio extension](https://visualstudiogallery.msdn.microsoft.com/c8bccfe2-650c-4b42-bc5c-845e21f96328) this will automatically switch to our indentation, whitespace, newlines settings while working on our project **while leaving your default settings intact**.

In most cases we won't shun a PR just because it uses the wrong indentation settings, though it'll be **very** much appreciated if it is already done!

## Tests

PRs with tests are more likely to be reviewed faster because it makes the job of reviewing the PR much easier. That being said,
we respect that you may be fixing a bug for yourself and may not have the time or energy to submit a PR with complete tests. 

In those cases we tend to pull your code locally and write tests ourselves, but this may mean your PR might sit idle longer than you would like.

# Building the solution

The solution uses a number of awesome Open Source software tools to ease development:

## mise and Runna

[mise](https://mise.jdx.dev) installs the toolchain (the .NET SDK from `global.json`) and is the entry point; [Runna](https://runna.nullean.net) is the build automation behind it (`build/scripts`, typed targets with real `--help`). After cloning:

```
mise install
mise run ci
```

`mise tasks ls` lists the tasks (`build`, `test`, `api`, `verify-api`, `pack`, `ci`, `clean`), each of which runs one target of the build project. Without mise, the build script in the root directory does the same:

for Windows

```
.\build.bat
```

for OSX/Linux

```
./build.sh
```

This will

- Pull down all the dependencies for the build process as well as the solution
- Run the default build target for the solution

You can also compile the solution within Visual Studio if you prefer, but the build script is going to be _much_ faster.

For the full list of options available you are able to run:

```
.\build.bat help
```

## Tests

The `tests` folder contains unit and integration tests.

### Compile and run unit tests

```bat
.\build.bat
```

...with no target will run the `build` target, compiling the solution and running unit tests.

### HTTP journeys

`tests/Elastic.Transport.Journeys` runs `.http` files through a `DistributedTransport` and compares the responses with the verified files in `.snapshots/`. Each response also carries the audit trail of the transport (`x-transport-audit`: which nodes were tried and what came of each), so a change in how the transport retries, fails over or sniffs is a difference in a file.

- `http/*.http` run in every test run, in memory on a `VirtualCluster`; the cluster of a file is chosen by its name in `Scenarios.cs`. After an intended change, `snap review` shows the differences and accepts them (or `SNAPSHOT_ACCEPT=1 dotnet test --project tests/Elastic.Transport.Journeys`).
- `http-real/*.http` run against a real cluster, such as an Elastic Cloud serverless project, only on your machine and only when asked: `mise run journeys:secrets` says how to set the user secrets `ServerlessUrl` and `ApiKey` (id `elastic-transport-net-journeys`), then `mise run journeys:real`. Each run creates an index of its own and deletes it. Without the secrets, and in CI, they are skipped.

## Documentation

`docs/` is a [docs-builder](https://github.com/elastic/docs-builder) documentation set (`docs/docset.yml`). Every pull request builds it with the `docs-build` workflow, which fails on a broken link or an undefined substitution, and a preview is deployed for the pull request. To build it locally, download `docs-builder` from the [releases](https://github.com/elastic/docs-builder/releases) and run `docs-builder --path docs`. A new page needs an entry in `docs/docset.yml`. The release notes are written by hand in `docs/release-notes/` when a version is released.

## Changing the public API

The public API of `Elastic.Transport` and `Elastic.Transport.VirtualizedCluster` is committed in `api/`, one `.api` file per target framework where they differ. Two checks keep it honest:

- `./build.sh verify-api` (and the `verify-api` job on every pull request) fails when `api/` no longer matches the Release build.
- `Elastic.Transport.PublicApi.Tests` checks the net10.0 API against `.snapshots/` and prints each change with the version bump it calls for.

After an intended change, regenerate the files and commit them with the change. The diff of `api/` is the API change a reviewer reads:

```bash
./build.sh api
SNAPSHOT_ACCEPT=1 dotnet test --project tests/Elastic.Transport.PublicApi.Tests -c Release
```

On a pull request the `api-changes` job comments with what the change does to the API compared with the latest release on nuget.org, and sets the `breaking` label for a major change or `feature` for a minor one. A breaking change fails the check until a maintainer adds the `breaking-allowed` label, which says the break is intended.
