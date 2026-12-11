# Releasing

While Pug.Scheduling is at 0.x, every package shares one version: `<Version>` in the root
`Directory.Build.props` (decision D37 in `docs/DECISIONS.md`). Each package depends on the other
Pug.Scheduling packages at exactly that version, so a host cannot mix packages of two releases. You start a
release by pushing a tag to a commit on `main`. The release workflow (`.github/workflows/release.yml`)
then:

1. checks the tag (its version, its commit and the publishing settings) before it builds anything;
2. runs the tested build: the completion gate at the release's version, then the pack of that very
   build, plus, for a release, the SQL files for database administrators;
3. pushes the packages to nuget.org, after an approval in the `release` environment when it requires one;
4. attaches the packages and files to a **draft** GitHub release, which you publish yourself.

Every step lives in `build/build.ps1`, so each one also runs on a workstation (see
[Building locally](#building-locally)).

## Continuous integration

`.github/workflows/ci.yml` runs on a push to any branch. It calls the tested build,
`.github/workflows/build.yml`, which the release workflow calls too:

- `build/build.ps1 -Stage test`: a Release build of `Pug.Scheduling.slnx` with `-warnaserror`, then
  `tests/Pug.Scheduling.Tests` on that build, the Postgres tests against a Testcontainers PostgreSQL
  (Docker is present on the GitHub runner);
- `build/build.ps1 -Stage pack`: that build packed, one package and one symbol package per packable
  project, kept as the run's `packages` artifact.

A push to `develop` builds and packs `<Version>-preview.<run number>` and pushes the packages to GitHub
Packages (see [Preview packages](#preview-packages)). A push to any other branch builds
`<Version>-dev.<yyyyMMddHHmm>` (the UTC build time), which can never be mistaken for a release.

## Tags

| Tag | Builds | Publishes |
|---|---|---|
| `scheduling-v1.2.3` | version `1.2.3`, as a release (`-SchemaRelease`) | nuget.org, then a draft GitHub release with the SQL files for database administrators |
| `scheduling-pre-v1.2.3` | version `1.2.3-pre.<yyyyMMddHHmm>` (UTC build time) | nuget.org (as a pre-release), then a draft GitHub release marked *pre-release*, without SQL files |

- **Version check.** The tag's `X.Y.Z` must equal `<Version>`, or the workflow fails before it builds
  anything. `<Version>` is set in the release commit (below); tag that commit.
- **Tags go on `main`, both kinds.** Release and pre-release tags are put on `main` after `develop` is
  merged into it. The first job fetches `main` from GitHub and fails when the tagged commit is not on it.
  To try a change before it reaches `main`, use the previews of `develop` or a dry run instead.
- **A release version is published once.** A `scheduling-v` tag fails before it builds anything when its
  version is already on nuget.org from a different commit, as when the tag was moved. Bump `<Version>`
  instead. Moving a `scheduling-pre-v` tag is fine, since each build gets a new stamp.
- **Pre-release ordering.** Tagging the same `X.Y.Z` again with `-pre-` gives a newer stamp, so
  pre-releases sort in build order, and before the final `X.Y.Z`. A pre-release tag fails before it
  builds anything when `X.Y.Z` is already released on nuget.org, since its pre-release would sort before
  that release.
- **Publishing runs only after the tested build passes.** The push to nuget.org runs in the `release`
  GitHub environment, so you can require a reviewer to approve it. A pushed version cannot be deleted
  from nuget.org, only unlisted.
- **Re-running a failed release.** Re-running the workflow for the same tag is safe:
  - versions already on nuget.org are skipped;
  - an existing draft release has its files replaced;
  - a release you already published is never touched.

At 1.0 the packages split into three version lines with a tag prefix each (D37); the underscore in those
prefixes (`scheduling_server-v` and so on) keeps the patterns above from matching them.

## Built once

A release publishes exactly the packages its own tested build packed, never a rebuild, and those
packages hold the very assemblies the tests ran:

- The test stage builds the solution at the full version being released (`-p:Version=<version>`), runs
  the tests on that build (`dotnet test --no-build`), and only when they pass records what it built in
  `artifacts/build.json`: the version, whether it was a release build (`-SchemaRelease`) and the commit.
- The pack stage packs that build with `dotnet pack --no-build`. It fails before packing when its own
  arguments, or the commit, differ from the record, and fails after packing unless every assembly in the
  packages carries the recorded version and commit (its informational version), which any rebuild in
  between would have changed.
- Test and pack run in one job, and the jobs that publish download its artifact.

## The schema in a release

A release tag builds, tests and packs with `-SchemaRelease` (`-p:SchemaRelease=true`):

- `SchemaReleaseTests` fails while any schema plan is unreleased, and when either provider's newest
  schema release is named after a version newer than the packages' `X.Y.Z` (a mistyped release name);
- the pack of each provider fails while it embeds a schema step that its `Schema/schema.lock` does not
  list (`src/SchemaReleaseGuard.targets`);
- the schema-files stage writes the SQL files for database administrators into the release.

A pre-release tag and a dry run build without `-SchemaRelease`: unreleased plans are allowed in a
pre-release, which ships no SQL file. A dry run can build as a release would (see [Dry run](#dry-run)).
How the schema is organized, released and applied: `docs/schema-steps.md`.

## Releasing a version, step by step

1. **The release commit, on `develop`** (through a pull request, as any change):
   - `<Version>` in `Directory.Build.props` is the release's `X.Y.Z`. It normally already is, since
     `develop` was bumped past the previous release (step 7).
   - When the release ships schema changes, in both providers' `ScheduleStoreSchema.cs` move every
     unreleased plan, in order, into a new `new SchemaRelease( "X.Y.Z", new[] { … } )` at the end of the
     releases. Run the tests: `SchemaLockTests` prints, for each provider, the lines to append to its
     `Schema/schema.lock`. Append them as printed and run the tests again. At the first release, also
     update the tests that state that no release exists yet (`docs/schema-steps.md`, Releasing).
   - `version` in `claude/pug-scheduling/.claude-plugin/plugin.json` equals `<Version>` (see
     [Bumping the version](#bumping-the-version)), and the skills under `claude/pug-scheduling/skills`
     describe what the release changes.
   - Check it as the release will: `pwsh build/build.ps1 -Stage test -SchemaRelease`, which fails while a
     plan is unreleased or a lock line is missing.
2. **Merge `develop` into `main`** and push `main`.
3. **Optionally, a dry run on `main`** with *build as a release* ticked (see [Dry run](#dry-run)).
4. **Tag `main`** and push the tag:

   ```sh
   git fetch origin
   git tag scheduling-vX.Y.Z origin/main
   git push origin scheduling-vX.Y.Z
   ```

5. **Approve the `release` environment** in the workflow run when it requires a reviewer. The packages go
   to nuget.org, and the draft GitHub release follows.
6. **Publish the draft** on GitHub after reading it.
7. **Bump `<Version>` on `develop` past the release** (to the next version you expect to release, such as
   `X.Y+1.0`), with `plugin.json` in the same commit. Until then the previews of `develop` are not pushed:
   the push stage skips them with a warning, since they would sort before the release on nuget.org.

## Dry run

Go to *Actions → Release → Run workflow*. This tests and packs `<Version>-dev.<stamp>` and keeps the
packages as the `packages` workflow artifact. It publishes nothing, even when dispatched from a tag.

Tick *build as a release* (the `schema-release` input) to build, test and pack with `-SchemaRelease` as a
release tag does, and to put the SQL files for database administrators into the artifact. Run it on
`main` after merging a release commit, before tagging: a release commit that missed a plan or a lock line
then fails here instead of in the tag's run.

## What a release contains

- One `.nupkg` and one `.snupkg` for each packable project of `Pug.Scheduling.slnx` (every project under
  `src`), all at the release's version, each depending on the others at that exact version.
- For a release (not a pre-release), the SQL files for database administrators, for each provider
  (`postgres`, `sqlite`):
  - `pug-scheduling-<provider>-X.Y.Z.sql`: the schema of every schema release, for a new database;
  - `pug-scheduling-<provider>-<release>-to-X.Y.Z.sql`, one per earlier schema release: the upgrade of a
    database at that release to the one the packages of `X.Y.Z` need.

  A version that changes no schema has no schema release of its own; its files end at the newest earlier
  schema release, which is the one its packages need. How to run them: `docs/schema-steps.md`, "Applying
  the schema".
- `SHA256SUMS` covering every other file.

## Bumping the version

The `pug-scheduling` Claude Code plugin, at `claude/pug-scheduling`, documents the packages and is
versioned with them. **Every `<Version>` bump also bumps the plugin's version:** set `<Version>` in
`Directory.Build.props` and `version` in `claude/pug-scheduling/.claude-plugin/plugin.json` to the same
`X.Y.Z` in one commit. `build.ps1`'s `identify` and `test` stages fail when the two differ, so CI catches
a missed bump and a release tag cannot publish one.

## Building locally

All logic lives in `build/build.ps1`, which needs PowerShell 7. The workflows only call it, so the same
stages run on a workstation:

```sh
pwsh build/build.ps1 -Stage identify -Ref refs/tags/scheduling-pre-v0.1.0     # NUGET_USER must be set for a tag
pwsh build/build.ps1 -Stage test -Version 0.1.0-pre.1 [-SchemaRelease]
pwsh build/build.ps1 -Stage pack -Version 0.1.0-pre.1 [-SchemaRelease]
pwsh build/build.ps1 -Stage schema-files                                     # after a test and pack with -SchemaRelease
pwsh build/build.ps1 -Stage checksums
pwsh build/build.ps1 -Stage push -DryRun
pwsh build/build.ps1 -Stage release -Tag scheduling-pre-v0.1.0 -Version 0.1.0-pre.1 -Prerelease -DryRun
```

- `identify` with a tag reference runs every check a tag's run does: it needs `NUGET_USER` set to any
  value, fetches `main` from GitHub, and fails unless the checked-out commit is on it.
- The test stage needs Docker for the Postgres tests. In a shell started before your account joined the
  `docker` group, run it as `sg docker -c "pwsh build/build.ps1 -Stage test"`.
- Without `-Version` or `-PreviewSuffix`, `test` builds `<Version>-dev.<stamp>`, and `pack` packs the
  version that `test` recorded. Give `pack` the same `-Version`, `-PreviewSuffix` and `-SchemaRelease` as
  `test`, or none of the version arguments.
- Output goes to `artifacts/` (`-ArtifactsDir` to change it): the record `build.json`, and `dist/`, which
  holds exactly what a release publishes.
- `push` reads the API key from `NUGET_API_KEY`, and `release` uses the `gh` CLI with `GH_TOKEN`.
  `-DryRun` prints their commands instead of running them.
- The plain gate commands of `CONTRIBUTING.md` (`dotnet build … -warnaserror -m:1`, `dotnet test …`)
  build in Debug and remain a valid local gate; the script's test stage is what CI runs.

## Preview packages

Every push to `develop` publishes its packages to GitHub Packages, under the repository owner, as
`<Version>-preview.<run number>`, so a consuming application can try a change before it is released.
They carry no symbol packages. To use them, add the feed with a GitHub personal access token (classic)
that has the `read:packages` scope; GitHub Packages requires a token even for public packages:

```sh
dotnet nuget add source https://nuget.pkg.github.com/NDWX/index.json \
  --name pug-github --username <your GitHub user name> --password <token> --store-password-in-clear-text
```

or, in the application's `nuget.config`, with the token kept out of the file:

```xml
<configuration>
  <packageSources>
    <add key="pug-github" value="https://nuget.pkg.github.com/NDWX/index.json" />
  </packageSources>
  <packageSourceCredentials>
    <pug-github>
      <add key="Username" value="%GITHUB_USER%" />
      <add key="ClearTextPassword" value="%GITHUB_PACKAGES_TOKEN%" />
    </pug-github>
  </packageSourceCredentials>
</configuration>
```

Then reference a preview by its full version, such as `0.2.0-preview.57`, for every `Pug.Scheduling.*`
package at once: the exact-version dependencies refuse a mix.

## One-time setup

1. **The `main` branch on GitHub.** Release tags go on `main`, and the `identify` job fails while the
   repository has no `main` branch on GitHub. Create it from `develop` (or push it) before the first tag.
2. **Docker Hub login for the tests.** The tested build logs in to Docker Hub before the tests, because
   anonymous pulls are capped per IP address and GitHub's shared runners exhaust the cap. Two repository
   settings hold the login:
   - the `DOCKERHUB_USERNAME` repository **variable**;
   - the `DOCKERHUB_TOKEN` repository **secret**, a Docker Hub personal access token with read-only
     access to public repositories.

   Until the variable is set, the tests pull anonymously, and each run shows a warning.
3. **NuGet trusted publishing.** The workflow stores no API key. Its `nuget` job exchanges its GitHub
   OIDC token for a nuget.org API key that expires after an hour (`NuGet/login`).
   - On nuget.org, under *your profile → Trusted Publishing*, add a GitHub Actions policy: owner `NDWX`,
     repository `Pug.Scheduling`, workflow file `release.yml` (the file name only), environment
     `release`. The policy's owner, you or an organization you belong to, owns the packages it
     publishes, and the first push of each package creates it.
   - Add the `NUGET_USER` repository **variable**: the nuget.org profile name (not the e-mail address)
     that owns the policy. It must be a repository variable, not an environment-only one, because the
     first job checks it outside any environment.

   Renaming `release.yml` or the `release` environment breaks the policy match, and the login step fails.
4. **The `release` environment.** GitHub creates it on first use. Add required reviewers to it, which is
   recommended, so that each push to nuget.org waits for an approval.

GitHub Packages needs no setup: the `develop` runs push with their own token.

## From 1.0: three version lines

At 1.0 the packages split into three version lines, contracts, server, and worker and client, each with
its own version, props file and tag prefix, and package validation from each line's last release
(decision D37). That split is future work, in an issue of its own; until then everything above applies.
