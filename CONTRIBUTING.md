# Contributing to Pug.Scheduling

## Before you change the design

Every major shape of this repository was decided deliberately, and the reasons are in
[`docs/DECISIONS.md`](docs/DECISIONS.md). Read the relevant decisions before changing a design, and
record a new decision, or an amendment to an existing one, when your change alters one.
[`CLAUDE.md`](CLAUDE.md) summarizes the solution's layout, its invariants and its conventions.

## Workflow

1. **Open an issue** describing the change, and assign it before work starts.
2. **Create a branch** named `GITHUB-<issue number>-<short-description>`, for example
   `GITHUB-66-schema-distribution`, from `develop`.
3. **Open a draft pull request** into `develop` early, and complete its checklist before marking it
   ready for review.

## The gate

A change is done only when both commands pass:

```sh
dotnet build Pug.Scheduling.slnx -warnaserror -m:1
dotnet test tests/Pug.Scheduling.Tests
```

or, in one command, as continuous integration runs it (PowerShell 7):

```sh
pwsh build/build.ps1 -Stage test
```

- **Continuous integration** (`.github/workflows/ci.yml`) runs the build script's test stage on every
  push to a branch of this repository, in the Release configuration, then packs that build. A pull
  request from a branch of this repository shows the result of its branch's run; a pull request from a
  fork gets no run, so run the gate yourself and say so in the pull request.
- **The Postgres tests need Docker:** they start PostgreSQL in Testcontainers. Without Docker, run
  `dotnet test tests/Pug.Scheduling.Tests --filter "Category!=Postgres"` for the rest, but the full
  run is the gate.
- **`-m:1`:** parallel MSBuild occasionally crashes the build host ("Internal CLR error"). That crash is
  not a compile failure; run the build again.

## Changing the database schema

The schedule store's schema is a list of releases, plans and steps, described in full in
[`docs/schema-steps.md`](docs/schema-steps.md). The tests enforce most of its rules, but not all of
them, so before changing anything that touches the database:

- **A change to the store's SQL** (`DapperDataSessionBase`) that needs a new or changed table, column
  or index needs a schema plan as well. Add one plan per issue, with the same plan and step names on
  both providers, as [Adding a plan in a branch](docs/schema-steps.md#adding-a-plan-in-a-branch)
  describes. Nothing but your review connects the SQL to the plan.
- **Every step** has a deploy, a verify that raises an error when the deploy did not take effect, and a
  rollback that is the exact inverse of the deploy. Follow
  [The rules of a step](docs/schema-steps.md#the-rules-of-a-step); in particular, on SQLite a verify is
  a single statement and a deploy returns no rows. No test runs the rollbacks yet.
- **A plan that no release has shipped** may still be edited. Say so in the pull request: every
  development database that already applied its earlier form must be recreated.
- **A released step never changes.** A fix is a new plan in a later release (see
  [After the first release: the freeze](docs/schema-steps.md#after-the-first-release-the-freeze)).
- **Releasing** a package version that changes the schema starts with a release commit, which moves
  the unreleased plans into a release named after the version and appends their lines to each
  provider's `Schema/schema.lock` (see [Releasing](docs/schema-steps.md#releasing)).

## Releasing

Versions, tags, the release workflow, the preview packages and the one-time setup are described in
[`RELEASING.md`](RELEASING.md). Every package shares one version, `<Version>` in the root
`Directory.Build.props`; bump the `pug-scheduling` plugin's `version` in
`claude/pug-scheduling/.claude-plugin/plugin.json` in the same commit, or the build script fails.

## Writing

Documentation, comments, commit messages, issues and pull request descriptions are read by people new
to the code. Qualify each noun fully ("the claim's skipping read", not "the read"), introduce an
identifier before using it, explain any shorthand, and write full sentences.
