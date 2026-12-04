---
name: releasing
description: Use when asked to release, tag, or publish a new Elastic.Transport version, to look at the next release draft, or to fix what a release will contain.
---

# Releasing elastic-transport-net

`release-drafter` keeps one draft release up to date. Publishing the draft is the release. Do not write release notes by
hand and do not create tags.

## How it works

1. A push to `main` runs `.github/workflows/release-drafter.yml`. It reads the labels of the pull requests merged since
   the last release (`.github/release-drafter.yml`), sorts them into sections and picks the next version: `breaking` is
   a major release, `feature` or `enhancement` a minor one, anything else a patch.
2. Publishing the draft creates the tag on `main`. The tag and the title are the bare version (`1.2.0`, never `v1.2.0`):
   MinVer derives the package version from the tag.
3. Publishing starts `ci.yml` (`release: published`). It builds and tests the tag, pushes the packages to nuget.org with
   a short-lived key from trusted publishing (`NuGet/login` with the nuget.org user in the `NUGET_USER` secret), and
   adds the public API changes of each package to the body of the release, under the `<!-- public-api-changes -->`
   marker (a repeated run replaces that part).

## Conventions (must follow)

**Never publish the draft.** The user reviews it and publishes it. A request to "release X.Y.Z" is not authorization to
publish. A published NuGet version cannot be replaced.

**Fix the notes with labels, not by editing the body.** A pull request without one of the labels `breaking`, `feature`,
`enhancement`, `bug`, `documentation`, `performance`, `chore`, `dependencies`, `ci`, `Infra` is missing from the
sections, and the `pr-labels` check fails it. `changelog:skip` leaves a pull request out. The draft is rebuilt on the
next push to `main`, or run the workflow by hand: `gh workflow run release-drafter.yml -R elastic/elastic-transport-net`.

**The version is the draft's.** To release another version, change the tag of the draft in the GitHub UI before
publishing, and tell the user. Do not rename a tag that exists.

## Workflow

1. Look at the draft and what is in it:

   ```
   gh release list -R elastic/elastic-transport-net --limit 5
   gh release view <version> -R elastic/elastic-transport-net --json body,isDraft,tagName -q .
   ```

2. List merged pull requests that carry no release label, and propose the label for each:

   ```
   gh pr list -R elastic/elastic-transport-net --state merged --base main --search "merged:>=<last-release-date>" \
     --json number,title,labels -q '.[] | select(.labels | length == 0) | "#\(.number) \(.title)"'
   gh pr edit <num> -R elastic/elastic-transport-net --add-label bug
   ```

3. Hand the URL of the draft to the user, with the version it will release and what is in it.

## Breaking changes

A breaking change fails the `assembly-differ` check on its pull request until a maintainer adds `breaking-allowed`.
That label says the break is intended; `breaking` (set by the check) is what makes the release major. Do not add
`breaking-allowed` without the user's go-ahead.

## Common mistakes

| Mistake | Why wrong |
|---------|-----------|
| Publishing the draft | That releases to nuget.org, so the user does it |
| Pushing a tag by hand | The draft creates it; a hand-made tag is a release without notes |
| Tagging as `v1.2.0` | Tags have no `v` prefix |
| Editing the notes in the draft | The next run of the drafter overwrites them; fix the labels |
| Leaving a pull request without a label | It is missing from the notes and fails `pr-labels` |
