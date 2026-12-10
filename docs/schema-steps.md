# Schema steps

How the schedule store's schema (the tables of the `Pug.Scheduling.Data.Postgres` and
`Pug.Scheduling.Data.SQLite` providers) is organized, changed, released and applied. The decisions
behind it are D36 in [`DECISIONS.md`](DECISIONS.md).

## Releases, plans and steps

The schema follows the model of the Sqetch migration tool:

- **A release** is named after the package version that ships it: a semantic version such as `0.1.0`
  or `0.2.0-beta.1`, without build metadata. A release is assigned only when that version is
  released. The manifest generates a closing **marker step** at the end of each release, with the
  identity `<release>/schema-release`. The marker's deploy writes the release's name into the one row
  (identifier 1) of the `schedulingSchema` table; its verify raises an error unless that row names the
  release; its rollback restores the previous release's name, or deletes the row for the first
  release. The marker is how a database records its release, however it was migrated.
- **A plan** groups the steps of one schema change, one issue or task, in the order they run. Its
  name is kebab-case. A plan may require other plans: each required plan must come earlier in the
  manifest, and a released plan may not require an unreleased one.
- **A step** has a kebab-case name and three SQL files per provider, in the provider project:
  `Schema/<plan>/<step>.deploy.sql`, `Schema/<plan>/<step>.verify.sql` and
  `Schema/<plan>/<step>.rollback.sql`. The provider's project file embeds every `Schema/**/*.sql`
  file under the logical name `Schema/<plan>/<step>.<kind>.sql`, so a new file needs no project
  change. The SQL is read with its line endings turned into LF, and `.gitattributes` keeps `*.sql` and
  `*.lock` files at LF.

**A step's identity** is `plan/step`, for example `schedule-store/occurrence-table`. It is fixed when
the step is written and never names a release, so the entry that a migration tool's journal keeps for
the step never changes when the step's plan is released. The marker steps are the only identities of
another shape (`0.1.0/schema-release`); a release name is never kebab-case, so the two cannot collide.

**A step's script** (`SchemaStep.Script`) is its deploy SQL, a blank line, then its verify SQL. It is
the one composition of a step's SQL, and every consumer that applies steps uses it: the DbUp adapters,
`GetSchemaUpgradeScripts()` and the file for database administrators. The verify therefore runs in the
deploy's transaction, so a deploy that did not take effect fails its verify and rolls the whole step
back.

**The DDL is provider-specific.** Each provider keeps its own SQL files and its own manifest, with the
same plan and step names on both (`SchemaManifestTests` checks that both manifests list the same
plans, steps and requirements). Only the loader types are shared: `SchemaStep`, `SchemaPlan`,
`SchemaRelease`, `SchemaManifest`, `ISchemaReleaseMarker` and the internal `SchemaLock`, in the
`Pug.Scheduling.Data.Schema` project, which holds no SQL of its own.

**The manifest** is each provider's `ScheduleStoreSchema.Manifest`
(`Pug.Scheduling.Data.Postgres.ScheduleStoreSchema`, `Pug.Scheduling.Data.SQLite.ScheduleStoreSchema`):
the releases in order, each with its plans, then the plans no release has shipped yet. The manifest,
not the file names, decides the order the steps run in and their names. The `.sql` files hold SQL
only; the reasons for the schema's shape are written as comments in `ScheduleStoreSchema.cs`, beside
the step they explain. The manifest is built and validated on first use, and reports every problem it
finds (a name not in kebab-case, a duplicate plan, step or release, a missing or later requirement, a
missing resource, an empty deploy, a plan without steps, a release without plans) at once, in one
`InvalidOperationException`.

**Today** no release has shipped, and every plan is unreleased, on both providers:

| Plan | Requires | Steps |
|---|---|---|
| `schedule-store` | | `schedule-table`, `occurrence-table`, `run-table`, `domain-settings-table` |
| `domain-exclusions` (#54) | `schedule-store` | `domain-exclusion-table` |
| `schema-release` (#66) | | `schema-release-table` (the `schedulingSchema` table) |

**`GetSchemaUpgradeScripts()`**, the providers' public API from `Pug.Application.Data`, is built from
the manifest (`SchemaManifest.ToSchemaVersions()`). Each release becomes a `SchemaVersion` numbered by
its position (1 for the first release), and the unreleased plans, when there are any, become the
version after the last release. Each step is one `UpgradeScript` named by its identity, whose script
is the step's script and whose rollback is the step's rollback. The order is the list's order: the
`SchemaUpgradeScript.Sequence` property is always 0 (NDWX/Pug.Application.Data#1), so nothing here
relies on it.

## The rules of a step

1. **One transaction per step.** A step's SQL holds no `begin`, `commit` or `rollback`. The DbUp
   adapters run each step in a transaction of its own, together with its journal row, and the file for
   database administrators wraps each step in `begin;` and `commit;`.
2. **The verify is read-only, cheap, and raises an error when the deploy did not take effect.** It
   reads the catalog, selects with a predicate that matches nothing, or reads the one row of
   `schedulingSchema`, and it fails by raising an error, never by returning something for a tool to
   inspect. The techniques:

   | Check | PostgreSQL | SQLite |
   |---|---|---|
   | The table and its columns | `select <every column> from <table> where false;` | the same with `where 0` |
   | An index | `select '<index>'::regclass;`, which fails when the index is missing (the names are unquoted, so Postgres folds them to lower case in the cast as in the DDL) | `select 1 from <table> indexed by <index> where <leading column> = ''`, repeating a partial index's predicate word for word so that the index fits the query; SQLite refuses to prepare the statement with "no such index", or with "no query solution" when the index does not fit |
   | A value | `do $$ begin if <condition> then raise exception '<message>'; end if; end $$;` | `select json( case when <condition> then '1' else '<message>' end );`, which fails with "malformed JSON" on the message, since SQLite has no statement that raises an error on a condition |

   On PostgreSQL a verify may hold several statements. On SQLite it is one statement (rule 3): the
   column check and the index checks are joined with `union all` and the statement ends with
   `limit 0`, as in the SQLite provider's `Schema/schedule-store/occurrence-table.verify.sql`.
3. **On SQLite, a verify is ONE statement and a deploy returns no rows.** Microsoft.Data.Sqlite's
   `ExecuteNonQuery`, which DbUp calls, stops at the first statement that returns columns and runs the
   statements after it while disposing its reader, discarding their errors. In a step's script (the
   deploy, then the verify) the verify must therefore be the first and only statement that returns
   columns: a deploy holds no statement starting with `select`, `with`, `values` or `pragma`, and a
   verify holds exactly one semicolon, at its end. `SchemaManifestTests` checks both, and
   `SqliteSchemaRenderApplyTests.ExecuteNonQueryWouldHideTheFailingVerify` shows the failure the rule
   prevents.
4. **The rollback is the exact inverse of the deploy:** it drops what the deploy created and restores
   what the deploy changed. DbUp never runs rollbacks; they are kept correct for the Sqetch adapter
   (#67), whose continuous integration can prove them.
5. **No `$word$` token** (such as `$body$`) anywhere in a step's SQL: DbUp reads it as a variable. The
   adapters disable DbUp's variables, and `SchemaManifestTests` refuses the token anyway. Postgres's
   untagged dollar quoting, `$$`, is not such a token.
6. **On SQLite, no line holding only `;`.** DbUp's SQLite connection manager splits a script at such a
   line, which would run the verify as a command of its own and break rule 3.
7. **Status literals** in partial indexes are the values of `OccurrenceStatuses`, written as in the
   claim's SQL in `DapperDataSessionBase`, so the planner matches the indexes.
8. **A statement that cannot run in a transaction** (such as Postgres's `create index concurrently`)
   goes in a step of its own, and needs support from the adapters first: today the DbUp adapters and
   the file for database administrators run every step in a transaction, so such a step would fail.

## Adding a plan in a branch

1. Name the plan in kebab-case after its issue or task, and name its steps.
2. For each step, write its three files on **both** providers, under the same names:
   `src/Pug.Scheduling.Data.Postgres/Schema/<plan>/<step>.{deploy,verify,rollback}.sql` and
   `src/Pug.Scheduling.Data.SQLite/Schema/<plan>/<step>.{deploy,verify,rollback}.sql`.
3. Append `new SchemaPlan( "<plan>", <required plans>, new[] { "<step>", … } )` to the unreleased
   plans of both `ScheduleStoreSchema.cs` files, with a comment explaining the shape of the change.
4. Change the store's SQL in `DapperDataSessionBase` as the plan needs (SQL changes go in the base; a
   provider overrides only its dialect).
5. Update the tests that list today's plans: `SchemaManifestTests` (the plan names, `ExpectedIdentities`;
   `EachRollbackDropsWhatItsDeployCreated` expects each step to create one table, which a step that
   alters a table does not). Every store-backed test database is migrated through the DbUp adapters,
   so the gate runs every deploy and verify on both providers.

Until it is released, a plan may still be edited in place. A development database that ran an earlier
form of the plan must then be dropped and recreated: the journal records the plan's steps as applied
and would not run them again.

## Releasing

The release commit is made once per package release that ships schema changes, by hand or by the
continuous integration's release step:

1. In both `ScheduleStoreSchema.cs` files, move every unreleased plan, in order, into a new
   `new SchemaRelease( "<package version>", new[] { … } )` at the end of the releases. The unreleased
   plans become empty.
2. Run the tests. `SchemaLockTests.TheLockHoldsExactlyTheReleasedSteps` fails for each provider with
   "Release '<version>' is not in the lock yet. Append these lines to the lock:" and the lines.
3. Append those lines, as printed, to each provider's `Schema/schema.lock`, and run the tests again.
   A lock line is `<release> <plan>/<step> <sha256 deploy> <sha256 verify> <sha256 rollback>`: the
   lower-case SHA-256 of each script's UTF-8 text with LF line endings, for every step of the release,
   its marker step included. Blank lines and lines starting with `#` are ignored.
4. At the first release only, update the tests that state the package has no release yet
   (`SchemaManifestTests.TheManifestListsTodaysStepsAsUnreleasedPlans` and
   `GetSchemaUpgradeScriptsListsTheStepsInManifestOrder`, and the `BeforeTheFirstRelease…` tests of
   `SchemaMigrationTests`).

A package version that changes no schema gets no schema release: its packages need the last release.
A release always holds at least one plan.

**The release build.** `dotnet test -p:SchemaRelease=true` turns on
`SchemaReleaseTests.NoSchemaPlanIsUnreleased`, which fails while any plan of either provider is
unreleased; without the property the test is skipped. The property is compiled into the test assembly
as assembly metadata, so the mode is fixed when the tests are built: the continuous integration must
not reuse test binaries built in one mode for a run in the other (for example `dotnet test --no-build`
after a build without the property).

## After the first release: the freeze

- **A released step never changes.** `SchemaLockTests` fails when a released step's SQL no longer has
  its locked hashes, when a released step is missing from the lock, disappeared from the manifest,
  moved to another release or runs in another order, and when the lock holds a release the manifest
  does not list. Never edit a locked line.
- **A fix is a corrective plan**: a new plan in a later release, never an edit of a released step.
- **D30's rule ends.** Until the first release, schema changes went into the unreleased plans, edited
  in place, and every pre-release database had to be recreated. From the first release on, every
  schema change is a new plan.
- **Versioning.** A schema change bumps at least the provider package's minor version. A change that
  the old code cannot run against bumps the major version, and the release notes say to migrate the
  database before upgrading the hosts.

## Applying the schema

**One migration tool per database, for the database's whole life.** Each tool keeps its own record of
what it applied: DbUp its journal table, Sqetch (#67) a record of its own, and a database migrated by
hand none at all. A tool that did not migrate a database from the start finds no record of the steps
already applied and would run them again. Switching tools is not supported.

**With DbUp.** The packages `Pug.Scheduling.Data.Postgres.DbUp` and `Pug.Scheduling.Data.SQLite.DbUp`
each hold `DbUpSchemaMigration.MigrateSchedulingSchema( connectionString, ILogger? logger = null )`,
in the provider's namespace. Call it before the host starts. It applies, in manifest order, every step
the journal does not list yet, the unreleased plans included (development and test databases need
them; a released package has none). Each step runs in a transaction of its own with its journal row,
with DbUp's variables disabled. It returns the identities it applied, and throws an
`InvalidOperationException` naming the failed step when a step fails (the steps before it stay applied
and journaled), or when the database cannot be reached.

- On PostgreSQL the journal is the table `schedulingschemajournal`, unqualified, so it follows the
  connection's `search_path` like the store's tables. A non-pooled connection holds a session-level
  advisory lock (`pg_advisory_lock`, key `DbUpSchemaMigration.AdvisoryLockKey`) around the upgrade, so
  hosts that start at once migrate one after the other. The wait for the lock has no time limit.
- On SQLite the journal is the table `schedulingSchemaJournal`. The migration takes no lock (a SQLite
  store belongs to one host) and sets the database's journal mode to WAL afterwards; an in-memory
  database cannot be in WAL mode, which is logged as a warning.

**By hand, for a database administrator.** `ScheduleStoreSchema.Manifest.Render( afterRelease )`
writes one SQL file: the steps of every release after `afterRelease` (of every release when it is
null, for a new database), each preceded by `-- step <identity> (release <release>)` and run between
`begin;` and `commit;`. Its header names the store, the releases it applies and the release the
database must already hold. It holds released steps only, so before the first release it holds no
step. Run it with a client that stops at the first error, so the failed step rolls back and nothing
after it runs: `psql -v ON_ERROR_STOP=1 -f <file>` on PostgreSQL, the `sqlite3` shell with `-bail` (or
`.bail on`) on SQLite. Never run it through Microsoft.Data.Sqlite's `ExecuteNonQuery`, which would
discard the errors of every statement after the first one that returns rows. Such a database has no
journal, so it is migrated by hand, with each later release's file, for its whole life; on SQLite the
administrator also sets WAL mode (`PRAGMA journal_mode=WAL;`). Attaching the files to each GitHub
release is left to the continuous integration and NuGet work.

**The start-up check (optional).** A host that migrates with this schema may call
`AddScheduleStoreSchemaValidation()` from `Pug.Scheduling.Data.Dapper.SchemaValidation`. The check
reads the release that the `schedulingSchema` table records, however the database was migrated, and
fails the host's start when the database is behind the release the provider package needs, ahead of
it, or cannot be read. Before the package's first release there is nothing to check a database
against, so a database that records no release passes. D36 describes the check.
