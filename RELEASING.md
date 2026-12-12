# Releasing

While Pug.Scheduling is at 0.x, every package shares one version: `<Version>` in the root
`Directory.Build.props` (decision D37 in `docs/DECISIONS.md`). Each package depends on the other
Pug.Scheduling packages at exactly that version, so a host cannot mix packages of two releases. You start a
release by pushing a tag to a commit on `main`. The release workflow (`.github/workflows/release.yml`)
then:

1. checks the tag (its version, its commit, its GitHub release and the publishing settings) before it
   builds anything;
2. runs the tested build: the completion gate at the release's version, then the pack of that very
   build, plus, for a release, the SQL files for database administrators;
3. pushes the packages to nuget.org, once a reviewer approves the job in the `release` environment;
4. attaches the packages and files to a **draft** GitHub release, which you publish yourself.

Before the first tag, do the [one-time setup](#one-time-setup): until the `release` environment is
protected, nothing but the workflow file stands between a push to the repository and nuget.org.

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
  instead.
- **A tag is finished once its GitHub release is published.** Any tag, of either kind, fails before it
  builds anything when its GitHub release is already published: that release's files cannot be replaced,
  and the packages its run would push to nuget.org could not be taken back. A pre-release tag may
  therefore be moved to a new commit only while its GitHub release is still a draft; the run of the moved
  tag replaces the draft's files.
- **Pre-release ordering.** Tagging the same `X.Y.Z` again with `-pre-` gives a newer stamp, so
  pre-releases sort in build order, and before the final `X.Y.Z`. A pre-release tag fails before it
  builds anything when `X.Y.Z` is already released on nuget.org, since its pre-release would sort before
  that release, and when its commit already has a pre-release of `X.Y.Z` on nuget.org (see the next
  item).
- **Publishing runs only after the tested build passes**, and only once a reviewer approves the `nuget`
  job in the `release` environment. A pushed version cannot be deleted from nuget.org, only unlisted.
- **Re-running a failed release: use *Re-run failed jobs*.** It runs again only the jobs that failed and
  those after them, with the version the first job decided and the packages the tested build already
  packed:
  - versions already on nuget.org are skipped, so a partial push is completed;
  - an existing draft release has its files replaced;
  - a release you already published is never touched.

  *Re-run all jobs* runs the first job again, which decides the version again and builds again. For a
  pre-release tag that means a new stamp: the first run's packages stay on nuget.org beside the new ones,
  possibly as a partial set, so the first job refuses a pre-release tag whose commit already has a
  pre-release of `X.Y.Z` on nuget.org (it reads the commit each version's `Pug.Scheduling` package
  records). For a release tag the version stays the same, but the packages are built again: those
  already on nuget.org are skipped, the others are pushed from the new build, and the draft gets the new
  build's files, so the release would mix two builds of one commit. The first job allows this, as a
  version on nuget.org from the same commit is what a legitimate re-run of failed jobs also leaves
  behind; do not use *Re-run all jobs* on a release tag once its `nuget` job has started.

At 1.0 the packages split into three version lines with a tag prefix each (D37); the underscore in those
prefixes (`scheduling_server-v` and so on) keeps the patterns above from matching them.

## Built once

A release publishes exactly the packages its own tested build packed, never a rebuild, and those
packages hold the very assemblies the tests ran:

- The test stage builds the solution at the full version being released (`-p:Version=<version>`), runs
  the tests on that build (`dotnet test --no-build`), and only when they pass records what it built in
  `artifacts/build.json`: the version, whether it was a release build (`-SchemaRelease`), the commit,
  and whether the working tree held uncommitted changes. On GitHub Actions uncommitted changes fail the
  stage, so a published package is always exactly its commit.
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

A pre-release tag builds without `-SchemaRelease`: unreleased plans are allowed in a pre-release, which
ships no SQL file. A dry run builds without it too, unless asked to build as a release (see
[Dry run](#dry-run)).

The manifest itself refuses, in every build, schema release names that are not later versions than the
release before them, so a release commit that names its schema release `0.1.5` after a `0.2.0` fails
its tests.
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

5. **Approve the `release` environment** in the workflow run. The packages go to nuget.org, and the draft
   GitHub release follows. If a job fails, fix the cause and use *Re-run failed jobs* (see [Tags](#tags)).
6. **Publish the draft** on GitHub after reading it.
7. **Bump `<Version>` on `develop` past the release** (to the next version you expect to release, such as
   `X.Y+1.0`), with `plugin.json` in the same commit. Until then the previews of `develop` are not pushed:
   the push stage skips them with a warning, since they would sort before the release on nuget.org.

## Dry run

Go to *Actions → Release → Run workflow*. This tests and packs `<Version>-dev.<stamp>` and keeps the
packages as the `packages` workflow artifact. It publishes nothing, even when dispatched from a tag.

Tick *build as a release* (the `schema-release` input) to build, test and pack `<Version>` itself with
`-SchemaRelease`, exactly as the release tag will, and to put the SQL files for database administrators
into the artifact. It still publishes nothing. Run it on `main` after merging a release commit, before
tagging: a release commit that missed a plan or a lock line, or a pack warning that only a stable version
raises (such as NuGet's NU5104, a stable package depending on a pre-release one, which `-warnaserror`
makes an error), then fails here instead of in the tag's run. Its artifact holds packages at the release's
own version: never push them by hand; the tag's run builds and publishes its own.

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
  value, fetches `main` from GitHub, fails unless the checked-out commit is on it, and reads the tag's
  GitHub release and nuget.org.
- The test stage needs Docker for the Postgres tests. In a shell started before your account joined the
  `docker` group, run it as `sg docker -c "pwsh build/build.ps1 -Stage test"`.
- Without `-Version` or `-PreviewSuffix`, `test` builds `<Version>-dev.<stamp>`, and `pack` packs the
  version that `test` recorded. Give `pack` the same `-Version`, `-PreviewSuffix` and `-SchemaRelease` as
  `test`, or none of the version arguments.
- Locally the test stage builds uncommitted changes, with a warning that `pack` repeats, and records them
  in `build.json`; such packages are for local use only. On GitHub Actions it refuses them.
- Output goes to `artifacts/` (`-ArtifactsDir` to change it): the record `build.json`, and `dist/`, which
  holds exactly what a release publishes.
- `push` reads the API key from `NUGET_API_KEY`, and `release` uses the `gh` CLI with `GH_TOKEN`.
  `-DryRun` prints their commands instead of running them. `push` to nuget.org, its default `-Source`,
  takes only `X.Y.Z` and `X.Y.Z-pre.<stamp>`, and refuses a development or preview build, or a
  pre-release of an `X.Y.Z` already released there; push those to another feed with `-Source`.
- `release` checks that every package in `dist/` is at `-Version`, and that `-Version` and `-Prerelease`
  are what `-Tag` builds.
- `identify` reads whether a tag's GitHub release is published from the GitHub API, with `GH_TOKEN` (or
  `GITHUB_TOKEN`) when set; `GH_REPO` names the repository when the remote `origin` is not on github.com.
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
3. **The `release` environment, protected, before the first tag.** A nuget.org trusted publishing policy
   (the next step) matches the repository, the workflow file and the environment, but not the branch or
   tag that runs it. Any workflow run that names `environment: release` in a file called `release.yml`
   therefore receives a nuget.org key: a branch pushed by anyone with write access, carrying an edited
   copy of the file, would do. GitHub creates an environment that a job names on its first use, without
   any protection, so the environment must exist, protected, before the first run reaches it. Under
   *Settings → Environments → New environment*, create `release` with:
   - **Required reviewers**: you (and whoever else may publish). Each push to nuget.org then waits for an
     approval, which shows the tag and the commit.
   - **Deployment branches and tags** set to *Selected branches and tags*, with two **tag** rules,
     `scheduling-v*` and `scheduling-pre-v*`, and no branch rule. A run of any branch, or of any other tag,
     is then refused the environment and so the key.

   Also recommended: a **tag ruleset** (*Settings → Rules → Rulesets → New tag ruleset*) targeting
   `scheduling-v*` and `scheduling-pre-v*`, restricting creations, updates and deletions, with only you on
   its bypass list. The environment's tag rules admit any tag that matches, and a tag's run uses the
   `release.yml` of the commit it points at, which could be an edited one that skips the checks of the
   first job; with the ruleset only you can create or move a release tag, and the reviewers' approval is
   no longer the only gate.
4. **NuGet trusted publishing.** The workflow stores no API key. Its `nuget` job exchanges its GitHub
   OIDC token for a nuget.org API key that expires after an hour (`NuGet/login`).
   - On nuget.org, under *your profile → Trusted Publishing*, add a GitHub Actions policy: owner `NDWX`,
     repository `Pug.Scheduling`, workflow file `release.yml` (the file name only), environment
     `release`. The policy's owner, you or an organization you belong to, owns the packages it
     publishes, and the first push of each package creates it.
   - Add the `NUGET_USER` repository **variable**: the nuget.org profile name (not the e-mail address)
     that owns the policy. It must be a repository variable, not an environment-only one, because the
     first job checks it outside any environment.

   Renaming `release.yml` or the `release` environment breaks the policy match, and the login step fails.

GitHub Packages needs no setup: the `develop` runs push with their own token.

## From 1.0: three version lines

At 1.0 the packages split into three version lines, contracts, server, and worker and client, each with
its own version, props file and tag prefix, and package validation from each line's last release
(decision D37). That split is future work, in an issue of its own; until then everything above applies.
