---
name: scheduling-host
description: Use when hosting Pug.Scheduling's scheduler and execution coordinator in an application, i.e. wiring AddScheduling with SchedulerOptions and ExecutionCoordinatorOptions and an IdentifierGenerator, the SQLite or Postgres store and its schema (MigrateSchedulingSchema from the provider's DbUp package, WAL, the optional AddScheduleStoreSchemaValidation start-up check, the SQL file for database administrators), ISecurityManager and the grants (owner rule, CREATE_ON_BEHALF, claimant-qualified coordinator operations, worker management), schedulable job types and payload validators, MapSchedulingEndpoints / MapExecutionCoordinatorEndpoints / MapSchedulingAdministrationEndpoints with base paths and authorization policies and their status codes, retention of the store (AddScheduleRetention, ScheduleRetentionOptions, IScheduleRetention), the domain settings grants (GET_DOMAIN_SETTINGS, SET_DOMAIN_SETTINGS), the scheduling clock (DatabaseClock, TimeProviderClock), or choosing a topology (all-in-one, remote workers, API-only).
---

# Hosting Pug.Scheduling

Pug.Scheduling is a library. The host embeds three singleton facades: **`IScheduler`** (manage schedules), **`ISchedulingAdministration`** (a domain's settings) and **`IExecutionCoordinator`** (the only surface workers use to claim, renew, abandon and complete runs), and optionally **retention** of the store. Neither executes anything; workers do (see `scheduling-workers`). For the model and its guarantees see `scheduling-concepts`; for calling `IScheduler` see `scheduling-api`.

The host supplies what the library never chooses for itself:

1. a **store**, migrated (it is the only store: execution leases live on its occurrence rows);
2. an **`ISecurityManager`** that resolves the current caller and decides grants;
3. an **`IdentifierGenerator`** for schedule and run identifiers;
4. **authentication** for the HTTP surface, and **logging** (`ILogger<T>`);
5. the **job types** it accepts, and optional payload validators.

## Packages

| Package | For |
|---|---|
| `Pug.Scheduling.DependencyInjection` | `AddScheduling`, `AddScheduleRetention`, `AddSchedulableJobType`, `AddJobPayloadValidator<T>`. Brings in `Pug.Scheduling` (the facades, the clocks, `ResourceQualifiers`), `Pug.Scheduling.Abstractions`, `Pug.Scheduling.Models` and `Pug.Scheduling.Services` (the hosted `ScheduleRetentionService`, which a host that wires its own hosted services may construct itself) |
| `Pug.Scheduling.Data.Postgres` or `Pug.Scheduling.Data.SQLite` | The store, `DapperData` |
| The engine's ADO.NET provider | `Npgsql`, or `Microsoft.Data.Sqlite` (the full package: the SQLite store references only `Microsoft.Data.Sqlite.Core`, so the host supplies the native bundle) |
| `Pug.Scheduling.WebApi` | `MapSchedulingEndpoints`, `MapExecutionCoordinatorEndpoints`, `MapSchedulingAdministrationEndpoints`. Skip it for in-process-only use |
| `Pug.Scheduling.Worker.DependencyInjection` | Workers in this process (`scheduling-workers`) |
| `Pug.Scheduling.Worker.WebApi` | `MapScheduleWorkerEndpoints`, only where workers run (`scheduling-workers`) |
| `Pug.Application.Security` | `SecurityManager`, unless you have your own `ISecurityManager`. The library references `Pug.Application.Security.Abstractions` 3.1.0 |
| `Pug.Scheduling.Data.Postgres.DbUp` or `Pug.Scheduling.Data.SQLite.DbUp` | `DbUpSchemaMigration.MigrateSchedulingSchema`: migrates the store with DbUp in one call (brings DbUp) |
| `Pug.Scheduling.Data.Dapper.SchemaValidation` | Optional: `AddScheduleStoreSchemaValidation()`, which stops the host's start when the database is not at the schema release the store package needs |

The implementation packages target **net10.0**, so the host does too. The contracts (the `Models`, `Abstractions`, `Common` and `WebApi` models projects, `JobHandler.Abstractions`, and both clients) also target net6.0 and net8.0. Keep every `Pug.Scheduling.*` package at one version.

## A complete host (Postgres, workers in-process and remote)

```csharp
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Npgsql;
using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Data.Dapper.SchemaValidation;
using Pug.Scheduling.DependencyInjection;
using Pug.Scheduling.WebApi;
using Pug.Scheduling.Worker;
using Pug.Scheduling.Worker.DependencyInjection;

WebApplicationBuilder builder = WebApplication.CreateBuilder( args );
string connectionString = builder.Configuration.GetConnectionString( "Scheduling" )!;

// 1. Store
Pug.Scheduling.Data.Postgres.DapperData store = new( connectionString, NpgsqlFactory.Instance );
builder.Services.AddSingleton<IApplicationData<IDataSession>>( store );

// 2. Security: who is calling (resolved per call), and what they may do. Yours, see "Security".
builder.Services.AddSingleton<ISecurityManager>( p => new SecurityManager(
	"Scheduling", p.GetRequiredService<IPrincipalIdentityAccessor>(), p.GetService<IPrincipalRoleProvider>(),
	p.GetRequiredService<IAuthorizationProvider>() ) );

// 3. Authentication for the endpoints
builder.Services.AddAuthentication( JwtBearerDefaults.AuthenticationScheme ).AddJwtBearer( o => builder.Configuration.Bind( "Jwt", o ) );
builder.Services.AddAuthorization();

// 4. The facades, and what may be scheduled here
builder.Services.AddScheduling( new GuidIdentifierGenerator() );
builder.Services.AddSchedulableJobType( "report" );
builder.Services.AddJobPayloadValidator<ReportPayloadValidator>( "report" );   // also marks "report" schedulable

// 5. Optional: retention (ended occurrences after 30 days, deleted schedules after 90)
builder.Services.AddScheduleRetention();

// Optional: refuse to start while the database is not at the schema release the store package needs
builder.Services.AddScheduleStoreSchemaValidation();

// 6. Optional: workers in this process (scheduling-workers)
builder.Services.AddScheduledJobHandler<ReportJobHandler>( "report" );
builder.Services.AddSchedulingWorkers( new WorkerOptions { Workers = 2 } );

WebApplication app = builder.Build();

// Migrate before the host starts (Pug.Scheduling.Data.Postgres.DbUp)
Pug.Scheduling.Data.Postgres.DbUpSchemaMigration.MigrateSchedulingSchema( connectionString, app.Logger );

app.UseAuthentication();
app.UseAuthorization();

app.MapSchedulingEndpoints();             // schedules/…
app.MapExecutionCoordinatorEndpoints();   // executionCoordinator/…, only for workers in other processes
app.MapSchedulingAdministrationEndpoints();   // schedulingDomains/settings?domain=…, schedulingDomains/exclusions?domain=&jobType=

app.Run();

sealed class GuidIdentifierGenerator : IdentifierGenerator
{
	public string GetNext() => Guid.NewGuid().ToString( "N" );
}
```

`MigrateSchedulingSchema` and the check are under "Store and schema". The rest of this skill explains each piece.

## `AddScheduling` and its options

`AddScheduling( IdentifierGenerator identifierGenerator, SchedulerOptions options = null, ExecutionCoordinatorOptions coordinatorOptions = null )` registers, each with `TryAdd` (a registration made before it wins):

- `IScheduler` (`Scheduler`), `ISchedulingAdministration` (`SchedulingAdministration`) and `IExecutionCoordinator` (`ExecutionCoordinator`), singletons;
- `IJobTypeRegistry`, fed by `AddSchedulableJobType` / `AddJobPayloadValidator<T>` in either order;
- `ISchedulingClock` as `DatabaseClock` (see "The clock").

It needs `IApplicationData<IDataSession>`, `ISecurityManager` and logging already registered. A web or generic host registers logging itself.

`SchedulerOptions` (`Pug.Scheduling.Abstractions`): defaults applied to a definition that omits them.

| Option | Default | Notes |
|---|---|---|
| `DefaultMisfirePolicy` | `FIRE_ONCE`, threshold 5 min | Used when `Definition.MisfirePolicy` is null |
| `DefaultRetryPolicy` | `MaximumAttempts = 3`, `Backoff = 1 min` | Used when `Definition.RetryPolicy` is null |
| `MinimumMisfireThreshold` | 15 s | The floor for every `MisfirePolicy.Threshold`, including the default's. Whole seconds, not negative. Stops a too-small threshold from turning every claim into a misfire (under `SKIP`, skipping nearly every occurrence). Keep it larger than the workers' `PollInterval` (10 s by default; see below) |
| `LongPauseThreshold` | 7 days | A `RUN_ALL` schedule resumed after a longer pause runs only as many missed occurrences as the caller says (`ResumeAsync`'s `occurrences`). Positive |
| `DefaultTimeout` | 10 min | Used when `Definition.Timeout` is zero (a negative timeout is refused). At least 5 s; above `TimerBounds.Maximum` (2^32−2 ms, about 49.7 days) the `Scheduler` constructor throws `ArgumentException` |

The limits that every host sharing a store must agree on are not host options but **per-domain settings** stored in it (`DomainSettings`, managed through `ISchedulingAdministration`; see `scheduling-api`): how many instances of a multi-instance schedule run at once (default 3) and the most missed occurrences a `RUN_ALL` resume runs (default 1,000).

**Keep the misfire minimum above the workers' poll interval.** A claim can come back empty while work is due: at that instant, the row of every schedule with work left is held by other workers' claims, so the claim passes those schedules over, waits once for one of them, and finds its occurrence taken (issue #26). The worker then claims again only after its `WorkerOptions.PollInterval` (10 s by default), so an occurrence can start about one `PollInterval` late. A schedule's misfire threshold, and therefore `MinimumMisfireThreshold`, must stay larger than the workers' `PollInterval`. A host that raises `PollInterval` must raise `MinimumMisfireThreshold` with it; otherwise such late claims become misfires, which `SKIP` skips.

These defaults are copied into each definition and stored with it. Every schedule duration must be **whole seconds**; the `Scheduler` constructor throws `ArgumentException` for a default that is not, for a `DefaultMisfirePolicy` threshold below `MinimumMisfireThreshold`, or for a `DefaultTimeout` under 5 s. Definitions need an interval of at least 1 s and, when specified, a timeout of at least 5 s.

`ExecutionCoordinatorOptions` (`Pug.Scheduling.Abstractions`):

| Option | Default | Notes |
|---|---|---|
| `LeaseDuration` | 2 min | Validity of a claim, renewed by each worker heartbeat; handed to workers as `ClaimedJob.ClaimDuration`, which they time their claims by (heartbeats capped at a third of it, less 0.5 s). Must comfortably exceed the workers' renewal round trip plus any forward step of the clock. **The same on every coordinator instance over one store**: a renewal restarts the full duration the worker was handed. From `ExecutionCoordinatorOptions.MinimumLeaseDuration` (10 s) to `TimerBounds.Maximum`, or the coordinator throws `ArgumentException` when first resolved |
| `ClaimCandidates` | 10 | The most tries a claim makes before it answers no job: candidates whose unit failed (a broken occurrence) or that showed a defect (a PENDING occurrence of a paused or deleted schedule), plus windows of domains a shared claim reads after its first. Contention costs no try: a candidate a peer took or that no longer qualifies, a domain that came up empty, and the claim's one waiting read per domain. Also the size of a shared claim's window of domains. Below 1, the coordinator throws `ArgumentException` when first resolved |
| `MaximumMisfireSkipsPerSchedule` | 5 | The most misfire SKIPs (SKIPPED runs, whatever misfire handling produced them) one claim makes for one schedule. At the limit the claim leaves the next late occurrence as it is and ends its turn in the domain: a shared claim goes on to its next domain, a dedicated claim answers no job. Below 1, the coordinator throws `ArgumentException` |
| `MaximumMisfireSkipsPerClaim` | 15 | The most misfire SKIPs one claim makes in all, across its domains, with the same behaviour at the limit. It keeps a backlog of late occurrences from holding one claim, and its worker, for long. Below 1, the coordinator throws `ArgumentException` |

**Job types.** A definition whose `JobType` is not registered here is refused with `ArgumentException` (400). Registering a handler (`AddScheduledJobHandler<T>`) does **not** make a type schedulable. A host that accepts schedules for a type calls `AddSchedulableJobType( type )` or `AddJobPayloadValidator<T>( type )`, wherever the type executes.

**Payload validators.** `IJobPayloadValidator.ValidateAsync( ScheduleDefinition )` returns error strings. Any error refuses the registration or update with `ArgumentException` (400). It runs before the authorization check. It is registered as a **keyed singleton** under the job type.

## Store and schema

- **Register the store** as a singleton `IApplicationData<IDataSession>` (`Pug.Application.Data`; `IDataSession` from `Pug.Scheduling.Data.Abstractions`): `new Pug.Scheduling.Data.Postgres.DapperData( connectionString, NpgsqlFactory.Instance )`, or `new Pug.Scheduling.Data.SQLite.DapperData( connectionString, SqliteFactory.Instance )`.
- **The library never migrates by itself; the host migrates before it starts.** The provider's DbUp package does it in one call, `DbUpSchemaMigration.MigrateSchedulingSchema( string connectionString, ILogger? logger = null, DbUpSchemaMigrationOptions? options = null )`, in the provider's namespace:

  ```csharp
  // Pug.Scheduling.Data.Postgres.DbUp
  IReadOnlyList<string> applied = Pug.Scheduling.Data.Postgres.DbUpSchemaMigration.MigrateSchedulingSchema( connectionString, logger );

  // Pug.Scheduling.Data.SQLite.DbUp
  IReadOnlyList<string> applied = Pug.Scheduling.Data.SQLite.DbUpSchemaMigration.MigrateSchedulingSchema( connectionString, logger );
  ```

  - It applies, in the order of the provider's manifest (`ScheduleStoreSchema`), every schema step the journal does not list yet, and returns their identities (`plan/step`, such as `schedule-store/occurrence-table`), empty when the database was current. A pre-release package's unreleased plans are applied too; a released package has none.
  - Each step runs in a transaction of its own, its deploy followed by its verify, with its journal row. A failing step leaves nothing of itself; the steps before it stay applied. A failure throws `InvalidOperationException` naming the step, with DbUp's error inside; so does a database it cannot reach.
  - The journal is DbUp's table `schedulingschemajournal` on Postgres, in the connection's current schema (the first schema of its `search_path` that exists, where the store's tables go too; when none exists, the migration fails before applying anything), and `schedulingSchemaJournal` on SQLite.
  - **Postgres:** a session-level advisory lock (`pg_advisory_lock`, key `DbUpSchemaMigration.AdvisoryLockKey`) is held around the upgrade, so hosts starting at once migrate one after the other. Connect the migration directly or through a pooler in **session** mode: a pooler in transaction or statement mode (PgBouncer's `pool_mode = transaction`) takes and releases the lock on different server connections, so migrations overlap and the lock can stay held; when its unlock finds the lock not held, the migration throws `InvalidOperationException`, although its steps were applied (migrating again after fixing the connection applies nothing more). By default the wait for the lock has no time limit: a migration that hangs holds every other host's start.
  - **Time limits** (`DbUpSchemaMigrationOptions`, all null by default): `CommandTimeout` (Postgres: each statement; SQLite: each step's wait for the database's lock, through the connections' Default Timeout); Postgres only, `LockTimeout` (each step's wait for a table or row lock) and `AdvisoryLockTimeout` (the wait for another migration; past it the migration throws and applies nothing). A step that exceeds a limit rolls back, unjournaled.
  - **SQLite:** it sets the WAL journal mode after migrating (an in-memory database cannot have it, which is logged as a warning, not thrown). It takes no lock: one host owns a SQLite store.
  - The logger receives DbUp's output; without one, nothing is logged.

  The tables are plain-named (`schedule`, `occurrence`, `scheduleRun`, `schedulingSchema`, …): give the store its own database or Postgres schema if the names could clash. The packages are pre-release: a database created by earlier pre-release scripts must be dropped and recreated.
- **One migration tool per database, for its whole life.** DbUp (through the adapter), Sqetch later (#67), or a database administrator by hand: none reads another's record of the steps it applied (a database migrated by hand has none), so a second tool would run every step again.
- **By hand, for a database administrator:** `ScheduleStoreSchema.Manifest.Render( afterRelease )` (`Pug.Scheduling.Data.Postgres` or `.SQLite`) writes one SQL file holding every release after `afterRelease` (every release when it is null, for a new database), each step in its own transaction. Run it with `psql -v ON_ERROR_STOP=1 -f <file>` or the `sqlite3` shell with `.bail on` (never through `ExecuteNonQuery`, which hides errors after the first statement that returns rows). Its first statement checks that the database is at `afterRelease` (or, for a new database, records no release) and stops the file otherwise, before any step. Each release's marker step is guarded the same way, so DbUp also refuses a database at an unexpected release. Before the first release it holds no step. Such a database is migrated by hand, release by release, for good; on SQLite set WAL yourself.
- **The optional start-up check:** `AddScheduleStoreSchemaValidation()` (`Pug.Scheduling.Data.Dapper.SchemaValidation`; `AddScheduling` registers none) registers a hosted service that reads the release the database's `schedulingSchema` table records, however it was migrated, before any hosted service starts (in `StartingAsync`, so no worker, retention sweep or web server starts). It fails the start with an `InvalidOperationException` whose message says what to do:
  - **behind** (an earlier release, or none recorded while the package has one): migrate the database to the release the host needs, then start;
  - **ahead** (a release the package does not know): a newer host migrated it; upgrade this host's Pug.Scheduling packages;
  - **unreachable** (the connection does not open, or breaks): check the connection string and the network;
  - **unreadable** (the database answered with an error, such as a missing grant or a `schedulingSchema` table of another shape): check the database user's grants and that the database holds this store's schema;
  - **not a Pug.Scheduling Dapper store** (the registered store's sessions do not implement `IScheduleStoreSchemaSession`): remove the check or register the Postgres or SQLite `DapperData`.

  Before the package's first release there is nothing to check against: a database that records no release passes (a database never migrated then fails at its first query), and one that records any release is ahead. It needs a registered `IApplicationData<IDataSession>` and logging. How the schema is organized and released: `docs/schema-steps.md` in the repository.
- **Postgres:** Npgsql enlists in the units' `TransactionScope`s itself; don't turn that off (`Enlist=false`). Several hosts may share one Postgres store: a claim picks its candidate with `for update of o, s skip locked`, locking the occurrence and its schedule and passing over any candidate a peer holds, so concurrent claims land on different schedules; only when nothing else is left in a domain does it wait, once, for a schedule row (then the occurrence), the order every waiting unit follows, and the database clock judges every lease.
- **SQLite:**
  - WAL mode is required. `MigrateSchedulingSchema` sets it (it persists in the file); on a database migrated by hand run `PRAGMA journal_mode=WAL;` once. Every write unit takes the database write lock up front (`BEGIN IMMEDIATE`). In WAL mode, reads block no writer.
  - Writers wait for that lock. Microsoft.Data.Sqlite retries a busy database until the command timeout, `Default Timeout` in the connection string (30 s by default). `PRAGMA busy_timeout` affects only the connection that runs it.
  - `Microsoft.Data.Sqlite` 10.0.0 brings `SQLitePCLRaw.lib.e_sqlite3` 2.1.11, which NuGet flags as vulnerable (NU1903). Reference a newer `SQLitePCLRaw.bundle_e_sqlite3` (3.0.3 or later) explicitly.
  - **SQLite is single-host.** Its clock is its host's clock (see "The clock"), and all writers share one lock. Use Postgres when several hosts share a store.

## Retention

Without retention the store keeps every ended occurrence and run, and every deleted schedule, for good. `AddScheduleRetention( ScheduleRetentionOptions options = null )` opts in: it registers `IScheduleRetention` (`ScheduleRetention`) and a hosted service that sweeps at start-up and then `Interval` after each sweep ends. A failed sweep is logged at Error and tried again after the interval.

| `ScheduleRetentionOptions` | Default | Notes |
|---|---|---|
| `RetentionPeriod` | 30 days | Ended occurrences (`OccurrenceInfo.Ended`: `COMPLETED`, `FAILED`, `CANCELLED`, `SKIPPED`) older than this go, with their runs. At least 1 day |
| `DeletedScheduleRetentionPeriod` | 90 days | A deleted schedule goes, with everything it had, this long after its delete, once nothing of it is live (a run finishing as `CANCELLING` keeps it). At least 1 day |
| `Interval` | 1 hour | Between sweeps. Positive, within `TimerBounds.Maximum` |

- **Never removed:** live occurrences; each schedule's latest occurrence of the recurrence (every later occurrence follows it, so removing it would let a removed time be re-created and run again); a future `CANCELLED` occurrence never claimed (an enable revives it); the schedule's `State.LastRun`.
- **In-process only:** no route and no grant. Several hosts on one store may each run it; they wait on each other's schedule locks.
- **Your own trigger instead:** resolve `IScheduleRetention` (or construct `ScheduleRetention`) and call `RemoveExpiredAsync( cancellationToken )`, for example from a job of your own. Each sweep works in small transactions, one per schedule and batch of 500, and locks a schedule only when a plain read first shows something of it can go. One schedule's failure is logged at Error and the sweep moves on.

## Security: `ISecurityManager` and grants

The facades and the worker management endpoints ask `ISecurityManager.CurrentPrincipal.IsAuthorizedAsync( context, operation, NounQualifier resource, purpose )`. A refusal throws `NotAuthorized` (`Pug.Application.Security`), which is 403 over HTTP.

- **The facades are singletons**, so `CurrentPrincipal` must resolve the *current* caller each time it is read. `SecurityManager` does this through its `IPrincipalIdentityAccessor`.
- **The caller's identity** is `CurrentPrincipal.Identity.Identifier`. The `Scheduler` records it as `{ Type = "USER", Identifier }` on `Registration` / `LastUpdate`, and uses that as the default `Owner`, whatever kind of principal the caller is.
- **The `Scheduler` requires a principal.** It reads the caller's identity on every call, so a call without one fails. Background code that manages schedules must run under an explicit identity.
- **The coordinator skips its check when `CurrentPrincipal` is null.** It treats a null principal as an in-process caller. An in-process worker therefore needs no identity or grants. **But** an `ISecurityManager` that returns a non-null principal for background work (an anonymous or "system" principal) is *checked*, and that principal must hold the coordinator grants.
- **Under no supported configuration does a request through the mapped endpoints reach a facade with a null principal.** Every API group carries an endpoint filter that runs whatever your policies admit (a permissive `DefaultPolicy` included) and even under `.AllowAnonymous()` on the returned group. It challenges an unauthenticated caller (401) and forbids an authenticated caller your `ISecurityManager` maps to no principal (403, logged as a warning).
  - Your `ISecurityManager` must return a principal for every authenticated request, or those callers get 403.
  - **Register `ISecurityManager` in every host that maps the scheduling or coordinator endpoints**, a gateway included: the filter resolves it, and without it every request is a 500.
- **Warning: any other transport in front of the coordinator must establish the principal itself.** Your own controller, a gRPC service or a message consumer calling `IExecutionCoordinator` gets none of the above. The coordinator takes a call without a principal for an in-process one, so every coordinator grant is skipped for that transport's callers.

What is checked (constants: `SecurityOperations` in `Pug.Scheduling.Abstractions`, `CoordinatorSecurityOperations` in `Pug.Scheduling.ExecutionCoordinator.Abstractions`, `WorkerSecurityOperations` in `Pug.Scheduling.Worker.Abstractions` (namespace `Pug.Scheduling.Worker`), `SecurityObjectTypes` in `Pug.Scheduling.Common`; the qualifiers are built by `Pug.Scheduling.ResourceQualifiers`):

| Call | Operation(s) | Resource (`NounQualifier`) | Not checked when |
|---|---|---|---|
| List a domain's schedules | `LIST` | `{ Domain, Type = "SCHEDULE" }` | the `owner` filter is the caller as `USER` (`{ Type = "USER", Identifier = caller }`) |
| Read, update, delete, pause, resume, enable, disable, run-now, read runs | `GET_INFO`, `SET_DEFINITION`, `DELETE`, `PAUSE`, `RESUME`, `ENABLE`, `DISABLE`, `RUN_NOW`, `GET_RUN_HISTORY` | `{ Domain, Type = "SCHEDULE", Identifier = schedule }` | the caller owns it (**owner rule**: `Owner.Type == "USER"` and `Owner.Identifier` is the caller's) |
| Register for another owner | `CREATE_ON_BEHALF` | `{ Domain = definition's, Type = owner.Type, Identifier = owner.Identifier }` | the owner is omitted or is the caller. There is no `CREATE` operation: registering for oneself needs no grant |
| Claim, renew, abandon, complete | `CLAIM_JOBS`, `RENEW_CLAIM`, `ABANDON_CLAIM`, `REPORT_COMPLETION` | `{ Domain, Type = "EXECUTION_COORDINATOR", Identifier = claimant }`: a dedicated claim's domain, each domain a shared claim tries, or the run's domain | `CurrentPrincipal` is null; a renewal, release or report of a run that does not exist (no domain to check in: answered as not held or unknown) |
| Worker management | `GET_INFO`, `PAUSE`, `RESUME` | `{ Type = "SCHEDULE_WORKER", Identifier = claimant }`, no domain | never; no owner rule |
| Read or set a domain's settings | `GET_DOMAIN_SETTINGS`, `SET_DOMAIN_SETTINGS` (`AdministrationSecurityOperations`) | `{ Domain, Type = "SCHEDULING_DOMAIN" }` | never; no owner rule |
| List, add or remove a domain's exclusions from shared claims | `GET_DOMAIN_EXCLUSIONS`, `ADD_DOMAIN_EXCLUSION`, `REMOVE_DOMAIN_EXCLUSION` | `{ Domain, Type = "SCHEDULING_DOMAIN" }`; a listing without a domain checks each domain it read and drops those not granted | never; no owner rule |

- **Coordinator grants are qualified by the claimant** being acted as **and by the domain** of the work (DECISIONS D33), so one worker group's credentials cannot claim or complete runs as another's, and a tenant's own worker host cannot touch another tenant's work. Grant each remote worker host's service principal the four operations on its own claimant(s) (`scheduling-workers`):
  - **a dedicated host** (its groups set `WorkerOptions.Domain`): in its domain, on the full qualifier (domain, `EXECUTION_COORDINATOR`, its claimant);
  - **a shared host:** in every domain it should serve. How "any domain" is expressed is your provider's. Pug.Authorized looks a grant up from the exact object (domain, `EXECUTION_COORDINATOR`, claimant), to the type in the domain (domain, `EXECUTION_COORDINATOR`), to the operation in the domain on no type (domain), both of which let a host act as **every claimant in that domain**, to the operation on no object, which covers **every domain and every claimant**. **Under Pug.Authorized a shared host's grant is the operation on no object**, so give it only to a shared host's service principal, which may then act as any claimant.
  - A shared claim skips a domain its claimant lacks `CLAIM_JOBS` in (logged at Error once per claimant and domain, for at most 10,000 such pairs) and is never refused for missing grants: it answers no job, so a shared claimant granted nowhere shows only through those Errors, never as `WorkerInfo.Fault` = `CLAIM_REFUSED`.
- **Decide on `( resource.Type, operation )`, never on the operation alone.** `GET_INFO`, `PAUSE` and `RESUME` exist for both `SCHEDULE` and `SCHEDULE_WORKER`, and `CREATE_ON_BEHALF` arrives with the owner's type (`USER`, …) as its resource type.
- **Tenancy is yours:** `Domain` is on every schedule qualifier. Your provider decides which domains a principal may act in.
- **Payloads are not secret:** anyone holding `LIST` or `GET_INFO` on a schedule reads its `Payload`. Keep credentials out of it; store a reference the handler resolves.

## HTTP endpoints

```csharp
app.MapSchedulingEndpoints();                                   // schedules/…
app.MapExecutionCoordinatorEndpoints( new ExecutionCoordinatorEndpointOptions
{
	BasePath = "api/scheduling/coordinator",
	AuthorizationPolicies = new[] { "scheduling-workers" }      // registered by the host with AddAuthorization
} );
```

- **Options** (`SchedulingEndpointOptions`, `ExecutionCoordinatorEndpointOptions`, `SchedulingAdministrationEndpointOptions`, all in `Pug.Scheduling.WebApi`):
  - `BasePath` defaults to `schedules`, `executionCoordinator` or `schedulingDomains`. Leading and trailing `/` are ignored.
  - `AuthorizationPolicies` defaults to empty, which applies your `DefaultPolicy`. Policies given are all required, together with an authenticated user; your `DefaultPolicy` is then not applied.
  - An empty base path or a blank policy name throws `ArgumentException` when mapping. An unregistered policy fails at request time.
- **The return value** is the endpoints' `RouteGroupBuilder`, for further conventions (rate limiting, CORS, OpenAPI). To mount under a further prefix, map onto a group: `app.MapGroup( "api" ).MapSchedulingEndpoints()`.
- **A policy is a transport gate, not the grant decision.** It narrows who may call the API at all. Whatever it admits, the filter still requires an authenticated caller with a principal (see "Security"). The facades still check every grant above, for in-process callers too. Keep the two consistent: a policy that admits a caller the provider refuses only moves the 403 later.
- **Clients take the same base path:** `new SchedulerClient( httpApiClient, "api/scheduling/schedules" )`, `new ExecutionCoordinatorClient( httpApiClient, basePath )`. A mismatch shows up as 404.
- **OpenAPI:** every endpoint carries a name, a tag and its response types. The library serves no document itself.

Routes, relative to each base path. An unauthenticated caller gets **401**; an authenticated caller with no principal, a refused policy or a refused grant is **403**. Use a bearer or API-key scheme for these endpoints: a cookie scheme turns 401 and 403 into redirects to a login page.

| Route | Success | Errors |
|---|---|---|
| `GET schedules?domain=&ownerType=&ownerIdentifier=&jobType=` | 200 `ScheduleInfo[]` | 400 (`domain` missing, owner pair half-given) |
| `POST schedules?ownerType=&ownerIdentifier=` (body `ScheduleDefinition`) | 201, body the new identifier | 400 `BadRequestResultInfo` |
| `GET schedules/{identifier}` | 200 `ScheduleInfo` | 404 |
| `PUT schedules/{identifier}` (body `ScheduleDefinition`) | 200 | 400, 404 |
| `DELETE schedules/{identifier}` | 200 (soft delete; again: no-op) | 404 |
| `POST schedules/{identifier}/pause` · `/resume?occurrences=` · `/disable?keep=` · `/enable` | 200 | 400 (resume's count); 404; 409 `ScheduleDeletedResultInfo` when deleted |
| `POST schedules/{identifier}/run` | 202 (manual occurrence recorded) | 404; 409 `RunNowRefusedResultInfo` while disabled, paused or while a manual run is pending, `ScheduleDeletedResultInfo` when deleted |
| `GET schedules/{identifier}/runs?from=&to=` | 200 `ScheduleRun[]` | 404 |
| `GET schedulingDomains/settings?domain=` | 200 `DomainSettings` (nulls: the defaults) | 400 (`domain` missing); 403 |
| `PUT schedulingDomains/settings?domain=` (body `DomainSettingsRequest { MaximumInstances, MaximumResumeOccurrences }`) | 200 | 400 (`domain` or body missing, or out of bounds); 403 |
| `GET schedulingDomains/exclusions?domain=` (domain optional) | 200 `DomainExclusion[]` (each with `OldestDue`) | 400 (`domain` blank); 403 |
| `PUT` · `DELETE schedulingDomains/exclusions?domain=&jobType=` (no `jobType`: every job type) | 200 (idempotent) | 400 (`domain` missing or empty, `jobType` empty or blank); 403 |
| `POST executionCoordinator/JobRunClaims` (body `JobRunClaimRequest { Claimant, Worker, JobType, Domain }`; no `Domain`: a shared claim) | 200 `ClaimedJob`; 204 nothing due | 400 |
| `POST executionCoordinator/JobRuns/{run}/leaseRenewal?claimant=&worker=` | 200 `bool` (false: claim lost) | 400 |
| `POST executionCoordinator/JobRuns/{run}/abandonment?claimant=&worker=` | 200 `bool` (false: not held) | 400 |
| `POST executionCoordinator/JobRuns/{run}/completion?claimant=&worker=` (body `JobRunCompletion { Result, Outcome }`) | 200 | 400; 404 unknown run; 409 claim not held |

The exception mapping is fixed: `ArgumentException` 400 (`BadRequestResultInfo`), `NotAuthorized` 403, `UnknownScheduleException` / `UnknownRunException` 404, `RunNowRefusedException` / `ScheduleDeletedException` / `ClaimNotHeldException` 409. `Pug.Scheduling.Client` maps them back, so remote callers see the same exceptions (401 stays the transport's `AuthenticationException`). The worker management routes are in `scheduling-workers`.

## The clock

Every time the facades decide on or record is read from **`ISchedulingClock`** inside the deciding transaction, after its row lock. That covers due-ness, misfire, lease expiry, retry and next-occurrence times, and run and audit timestamps.

- **`DatabaseClock`** (the default `AddScheduling` registers) reads the database's time: Postgres `clock_timestamp()`; SQLite `strftime( …, 'now' )`, which is the SQLite host's own clock. On Postgres, every coordinator host judges leases by one clock, so skew between hosts does not matter.
- **`TimeProviderClock( TimeProvider )`** is opt-in, for tests (with a fake `TimeProvider`) and single-host deployments. Register it as `ISchedulingClock`, before or after `AddScheduling`. With several hosts, each judges leases by its own clock: a host whose clock runs ahead treats live leases as lapsed and puts back occurrences that are still executing. `LeaseDuration` must then exceed the skew.
- **A registered `TimeProvider` is ignored by the facades.** Only an `ISchedulingClock` registration changes their clock. Workers use a registered `TimeProvider` only to stamp `WorkerInfo.LastPoll`.
- **Forward jumps:** on any clock, a forward step (an NTP correction on the database server, say) shortens every live lease by the size of the step. Workers time their claims on their own clocks with only a 0.5 s tolerance, so keep `LeaseDuration` comfortably above a renewal's round trip plus any step you expect.

## Topologies

| Topology | This host | Elsewhere |
|---|---|---|
| **All-in-one** | `AddScheduling`, job types, handlers and `AddSchedulingWorkers`; `MapSchedulingEndpoints` (+ `MapScheduleWorkerEndpoints`). No coordinator endpoints. SQLite works | nothing |
| **Scheduler + coordinator, remote workers** | `AddScheduling`, job types; `MapSchedulingEndpoints` and `MapExecutionCoordinatorEndpoints`; a service identity per worker group, granted the coordinator operations on its claimant | worker hosts bind `ExecutionCoordinatorClient` (`scheduling-workers`) and reference no store |
| **API-only** | `AddScheduling`, job types; `MapSchedulingEndpoints` only, no workers | jobs execute in hosts on the same Postgres store with in-process workers, or in remote workers through a coordinator host |

These combine: several scheduler or coordinator hosts on one Postgres store are safe, because every transition locks the rows it acts on (the schedule's, then the occurrence's) and judges by the database clock. On SQLite, keep everything in one host.

## Pitfalls

- **Every scheduler or coordinator host needs ICU and an up-to-date IANA tz database** (Linux containers: `libicu` and `tzdata`, no `InvariantGlobalization`). Completion re-resolves the schedule's time zone on the coordinator's host, and a host that cannot resolve it fails every completion of that schedule: the run never records. Time zones must be IANA IDs; Windows IDs are refused at registration.
- **Scheduling a type that is not schedulable here.** Registration answers 400 "Job type '…' is not registered". Handler registration doesn't count, so add `AddSchedulableJobType` in every host that accepts schedules for the type.
- **Two migration tools on one database.** Each keeps its own record of what it applied (DbUp its journal, a database administrator none), so a second tool runs every step again and fails on the existing tables. Pick one for the database's whole life.
- **Starting the host before migrating, with the check on.** `AddScheduleStoreSchemaValidation()` fails the start of a host whose database is behind, so call `MigrateSchedulingSchema` (or apply the release's SQL file) before `app.Run()`. Without the check, such a host starts and fails at its first query.
- **An older host on a database a newer host migrated.** With the check on it does not start (the database is ahead); upgrade its packages. So, with the check on, deploy **every** schema release in this order, even an additive one: stop every old host, migrate, start the new hosts. A rolling deployment would leave old hosts that cannot restart. Without the check, only a change the old code cannot run against needs that order (its release notes say so).
- **Migrating through a transaction-pooling PgBouncer.** The advisory lock is session-level, so the migration must reach Postgres directly or through session pooling; otherwise concurrent migrations overlap and a lock left held stops the next one (set `AdvisoryLockTimeout` to fail instead of waiting forever).
- **SQLite shared by several hosts.** Each host's clock judges the others' leases, and they contend for one write lock. Use Postgres.
- **A "system" principal for background work.** An in-process worker running under a non-null principal is checked against the coordinator grants, and every claim is refused until that principal is granted them (the worker shows `WorkerInfo.Fault = CLAIM_REFUSED` and retries every `RefusedPollRetryInterval`). Return null outside requests, or grant it.
- **An `ISecurityManager` that fails closed during an outage.** Workers cannot tell its refusals from a missing grant, so they retry rather than stop: renewals and reports are retried within the lease, claims at the worker's `RefusedPollRetryInterval`. A long outage still costs re-executed runs (claims lost; reports dropped, though a dropped success is replayed on the same host). Have the provider log its outages, so operators can tell them from a missing grant.
- **An `ISecurityManager` that returns null for an authenticated caller.** The endpoints answer 403 to every such request. Map each authenticated caller to a principal.
- **Your own transport in front of the coordinator.** Calls that don't come through `MapExecutionCoordinatorEndpoints` reach it as in-process calls: without a principal, they skip every grant.
- **Mapping the endpoints without `ISecurityManager` in DI.** Every request is a 500. A gateway that maps them needs one too.
- **Cookie authentication on the API.** Its 401 and 403 become redirects, which the clients can't map back to exceptions. Authenticate the endpoints with a bearer or API-key scheme.
- **Authorizing on the operation alone.** `GET_INFO`, `PAUSE` and `RESUME` are both schedule and worker operations. Match on the resource type as well.
- **Expecting a `TimeProvider` registration to move the facades' clock.** It doesn't; register `ISchedulingClock`.
- **`TimeProviderClock` on several hosts.** Skew puts back live runs. Keep `DatabaseClock` unless there is one host.
- **A `LeaseDuration` too short for the workers' network.** Workers renew at least three times per window (`HeartbeatInterval`, capped at a third of the lease less 0.5 s) and give up a claim no renewal confirmed within it, so a lease near the 10 s minimum loses claims to two slow renewals, and the occurrence is executed again.
- **Coordinator calls without finite timeouts.** Workers do not bound a single completion report, so a coordinator call that hangs holds its worker. Keep the store's timeouts finite (Npgsql's command timeout, 30 s by default; SQLite's busy timeout) and, for remote workers, the transport's (HttpClient, 100 s by default).
- **Upgrading worker hosts first.** A coordinator older than the worker may send no `ClaimDuration`, which a new worker reads as zero: it fails every run it claims without executing it. Upgrade the scheduler hosts first.
- **Endpoints without authentication.** Map them only in a host with `AddAuthentication` / `AddAuthorization` and `UseAuthentication()` / `UseAuthorization()`. They refuse with `Results.Forbid()`, which needs an authentication scheme.
- **Mismatched base paths.** A client built with a base path other than the host's mapping gets 404 on every call.
- **Forgetting retention.** Without `AddScheduleRetention` (or your own calls to `IScheduleRetention`) ended occurrences, runs and deleted schedules accumulate for good.
- **Scoped services in a payload validator.** Validators are keyed singletons. Create a scope inside the validator if it needs scoped services.
