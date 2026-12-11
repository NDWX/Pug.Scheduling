# Pug.Scheduling

Tenant-aware, database-backed job scheduling for the `Pug.*` family. Schedules carry their tenant
(`Domain`), owner principal, and an arbitrary job payload as first-class, queryable data; workers
claim due occurrences through a single facade and never touch a data store, wherever they are
hosted.

Design rationale for every major shape lives in [`docs/DECISIONS.md`](https://github.com/NDWX/Pug.Scheduling/blob/main/docs/DECISIONS.md).

## Packages

| Package | What it is for |
|---|---|
| `Pug.Scheduling.Models` | Entities and wire contracts. Referenced by everything. |
| `Pug.Scheduling.ExecutionCoordinator.Models` · `.Worker.Models` | `ClaimedJob`, `ScheduledJobContext` and `JobOutcome` (a claim, the run a handler receives, its result), and `WorkerInfo` (a worker's status), each beside its contract; namespace `Pug.Scheduling.Models`. |
| `Pug.Scheduling.Common` | `SecurityObjectTypes` and `TimerBounds`, shared by every side. |
| `Pug.Scheduling.Abstractions` | `IScheduler`, `ISchedulingAdministration`, `IScheduleRetention`, options, the scheduler's security constants. |
| `Pug.Scheduling.ExecutionCoordinator.Abstractions` | `IExecutionCoordinator`, the workers' only surface, with its exceptions and security constants. |
| `Pug.Scheduling.Worker.Abstractions` | `IScheduleWorker`, `IScheduleWorkerRegistry` and `WorkerSecurityOperations`, worker management. |
| `Pug.Scheduling` | The facades: `Scheduler` (management), `SchedulingAdministration` (domain settings) and `ExecutionCoordinator` (execution), plus `ScheduleRetention`. |
| `Pug.Scheduling.Data.Abstractions` · `.Data.Dapper` · `.Data.Postgres` · `.Data.SQLite` | Schedule store contract (storage primitives and `UnitsOfWork`), the shared Dapper session, and the Postgres and SQLite providers, each carrying its schema as embedded SQL listed by a manifest. |
| `Pug.Scheduling.Data.Schema` | The schema's releases, plans and steps, shared by the providers and the migration packages, and the SQL file for database administrators (`SchemaManifest.Render`). |
| `Pug.Scheduling.Data.Postgres.DbUp` · `.Data.SQLite.DbUp` | Optional: `MigrateSchedulingSchema`, which migrates the store with DbUp in one call. |
| `Pug.Scheduling.Data.Dapper.SchemaValidation` | Optional: `AddScheduleStoreSchemaValidation()`, a start-up check that the database is at the schema release the provider package needs. |
| `Pug.Scheduling.JobHandler.Abstractions` | `IScheduledJobHandler`, `IScheduledJobHandlerFactory` and its registry — all a handler author references. |
| `Pug.Scheduling.Worker` | `ScheduleWorker` — the execution pump, one attended job at a time — and `WorkerOptions`. |
| `Pug.Scheduling.Worker.DependencyInjection` | `AddSchedulingWorkers` (one call per worker group), `AddScheduledJobHandler<T>`, `AddScheduledJobHandlerFactory<T>` — the worker host's DI. |
| `Pug.Scheduling.DependencyInjection` | `AddScheduling`, `AddScheduleRetention` (opt-in), job type registration (`AddSchedulableJobType`, `AddJobPayloadValidator`). |
| `Pug.Scheduling.Services` | The scheduler's hosted service: `ScheduleRetentionService`, which `AddScheduleRetention` registers, or a host constructs itself. |
| `Pug.Scheduling.WebApi.Common` · `.WebApi.Models` · `.ExecutionCoordinator.WebApi.Models` | HTTP surface contracts shared by the endpoints and the clients: those every surface shares, the scheduler's and administration's, and the coordinator's. |
| `Pug.Scheduling.WebApi` | `MapSchedulingEndpoints()`, `MapExecutionCoordinatorEndpoints()`, `MapSchedulingAdministrationEndpoints()`. |
| `Pug.Scheduling.Worker.WebApi` | `MapScheduleWorkerEndpoints()` — separate so a worker host references nothing it does not need. |
| `Pug.Scheduling.Client` | `SchedulerClient` and `SchedulingAdministrationClient` over the HTTP surfaces. |
| `Pug.Scheduling.ExecutionCoordinator.Client` | `ExecutionCoordinatorClient` over the coordinator endpoints, for remote worker hosts. |

## Concepts

A **schedule** is a recurrence (cron in an IANA time zone, or a fixed interval) plus a job type and
an opaque payload, owned by a principal. The scheduler computes the next occurrence; it never
executes anything.

A **worker** polls `IExecutionCoordinator` for due occurrences, hands each to an
`IScheduledJobHandler` created by the factory registered for its job type (disposed after the run),
and reports the outcome. Running a job elsewhere, such as calling a webhook, is the handler's business.
Registering a handler does not make a job type schedulable; hosts that accept schedules for it also
call `AddSchedulableJobType`. Due-ness, claim exclusivity,
misfire handling, retry scheduling, and next-occurrence computation all live behind the
coordinator — a worker sees none of it, and binds the same interface whether it runs in-process or
against a remote scheduler.

A schedule's position is a set of **occurrence** rows: each records that the schedule must run at a
given time (`ScheduledFor`), with its own status (live: `PENDING`, `PAUSED`, `IN_PROGRESS`, `PAUSING`,
`CANCELLING`; terminal: `COMPLETED`, `FAILED`, `CANCELLED`, `SKIPPED`), due time, attempt count, lease and last report. `ScheduleInfo.Occurrences` lists the live
ones. Registration stores the first occurrence; each conclusion (`COMPLETED`, or `FAILED` with no
attempt left) creates the next, unless another occurrence of the recurrence still holds the chain
(design: `docs/design/occurrences.md`). Exclusivity comes from the lease on the occurrence row (its current
run, holder and expiry): every claim, renewal and report is one transaction that locks the rows,
decides, and writes. Every claim records a new run and uses one of the occurrence's attempts, so a
worker that keeps crashing on the same handler uses them up and the occurrence fails. Leases are
short (2 minutes by default) and heartbeat-renewed, so a crashed worker's occurrence is put back and
claimed again once its lease lapses (its interrupted run is finished as `ABORTED`): execution is
**at-least-once**, and handlers should key side effects on `(Schedule, ScheduledFor)`. Due-ness, misfires and lease expiry are
judged by the database's clock, read inside each transition after its row lock, so clock skew
between scheduler hosts does not matter. A handler must honour
its cancellation token: one that does not is detached after `CancellationGrace` and may still be
running when its occurrence is retried. On a graceful shutdown a worker whose handler has stopped
releases its claim (`AbandonClaimAsync`, grant `ABANDON_CLAIM`, bounded by `WorkerOptions.AbandonTimeout`,
default 5 s), so the occurrence is due again at once, with its attempt given back, instead of after
the lease; a detached handler's claim is left to lapse.

A worker times its claim itself: each claim carries `ClaimDuration` (the coordinator's
`LeaseDuration`), and the worker treats a claim no renewal confirmed within that duration, less a
0.5 s tolerance, as lost: it cancels the handler and reports nothing. It claims nothing else until
the run's report is settled, retrying one that does not get through until the lease runs out. A
success it could not get recorded is remembered by occurrence (`UnrecordedSuccesses`, shared by the
host's workers on one coordinator, in memory, 24 h and 1,000 entries at most) and **replayed** when
the occurrence is claimed again on that host: the outcome is reported, the handler is not run.
Handlers must still be idempotent on `(Schedule, ScheduledFor)`: a restart or another host runs the
job again. **The worker never pauses itself**: a coordinator refusal (403) is retried like any other
failure, since a security provider failing closed during an outage refuses exactly as a missing grant
does. A refused renewal is retried until the claim's deadline, a refused report until the lease runs
out, and a refused claim (a dedicated group's: a shared group's claim is never refused for missing
grants) every `WorkerOptions.RefusedPollRetryInterval` (1 min), shown meanwhile as
`WorkerInfo.Fault` = `CLAIM_REFUSED`. Each case logs an Error naming the grant: alert on them, since a
grant that really is missing keeps the occurrence claimed (and, for `RENEW_CLAIM`, cuts and repeats
every run longer than the window, the lease less 0.5 s) until it is granted. After a run whose report was not recorded, the
worker waits `PollInterval` before claiming again, so it does not re-take its own occurrence straight back.

A single completion report is bounded only by the coordinator's transport and store, so keep their
timeouts finite (HttpClient's 100 s default, Npgsql's 30 s command timeout, SQLite's busy timeout),
and allow for one report in flight in the worker host's shutdown budget.

**Upgrading:** upgrade the scheduler (coordinator) hosts before the worker hosts. A coordinator from
before #35 sends no `ClaimDuration`, which a new worker reads as zero, and it then fails every run it
claims without executing it.

Run-now (`POST schedules/{identifier}/run`) creates a `MANUAL` occurrence, due now; it never moves
the schedule's other occurrences, and its conclusion creates none. It is accepted while a run is in
progress (the manual occurrence waits for it: one run of a schedule at a time, unless the schedule
allows several) and is retried on
failure like any occurrence. It is refused with `RunNowRefusedException` (409, reason `DISABLED`,
`PAUSED`, or `MANUAL_PENDING` while an earlier manual occurrence is still pending). Manual occurrences have no
priority of their own: within a domain, claims take due work oldest first.

**Claims are partitioned by domain** (D33, `docs/design/domain-partitioned-claims.md`). A schedule's
domain is, in practice, a tenant. A worker group with `WorkerOptions.Domain` set is **dedicated**: its
claims take that domain's work only. A group without one is **shared**: each of its claims is offered
the domains with claimable work in turn (a **rotation** the coordinator instance keeps per job-type
filter, after the worker's own held work), so one tenant's backlog never holds every claim, concurrent
claims spread over the domains, and a claim moves on to the next domain instead of returning nothing
while another has work due. **Exclusions** (`ISchedulingAdministration.AddDomainExclusionAsync(
domain, jobType )`, a null job type meaning every job type; `PUT`/`DELETE`/`GET
schedulingDomains/exclusions?domain=&jobType=`, where only an omitted `jobType` means every job type
and an empty one is a 400) leave a domain's work of a job type to its dedicated
groups: shared claims pass it over, except an occurrence the claiming worker itself holds. An exclusion
is not a permission. **Excluded work that no dedicated group claims is never claimed**: the exclusion
listing shows each exclusion's `OldestDue`, the due time of the oldest due work it covers.

A definition update that changes the recurrence replaces the future occurrence with the new
recurrence's first; one that keeps the recurrence keeps the occurrences. Occurrences already due,
running or waiting for a retry are kept either way, and run with the new definition.

**Pause, resume, disable, enable, delete** (`docs/design/occurrences.md`, D31):
- **Pause** turns `PENDING` occurrences into `PAUSED` (work a disable kept included); a run in progress
  finishes as `PAUSING`, then is `COMPLETED` or `PAUSED`. Claims read statuses only, so nothing paused
  is claimed.
- **Resume** turns them back (even while disabled). Under `FIRE_ONCE` the late occurrence runs once as
  a misfire, under `SKIP` it is skipped; both then continue after now. Under `RUN_ALL` the occurrences
  missed during the pause (the paused occurrence that came due, then the times inserted after it) each
  run; after a pause longer than `SchedulerOptions.LongPauseThreshold` (7 days) that missed anything,
  or when more were missed than the domain's `DomainSettings.MaximumResumeOccurrences` (1,000 by
  default), the caller must say how many of the
  missed ones run, most recent first (`ResumeAsync( id, occurrences )`,
  `POST schedules/{id}/resume?occurrences=n`), or it is a 400 stating why.
- **Disable** (`POST …/disable`) cancels the pending work and lets a run in progress finish as
  `CANCELLING`; with `?keep=true` it cancels only what is scheduled after now, and earlier work still
  runs. A second disable changes nothing. **Enable** brings back the cancelled occurrences still in the
  future; the ones whose time passed stay cancelled, so the disabled period is skipped. With nothing to
  bring back, it creates the next occurrence after now.
- **Delete** marks the schedule deleted (who and when): it stays readable with its runs, is absent from
  lists, and refuses every other action with `ScheduleDeletedException` (409). Its pending work is
  cancelled; a run in progress finishes (`CANCELLING`), its report still recorded.
- **Registration** may choose the initial state: `RegisterAsync( definition, owner, new
  ScheduleStateRequirement { Enabled, Paused, NextRun } )`, over HTTP the body
  `{ "definition": …, "state": … }`. `NextRun` is the first occurrence's time (UTC, within the window,
  not in the past); a disabled schedule takes none.

**Several instances of one schedule** (D32): by default a schedule runs one occurrence at a time. With
`ScheduleDefinition.AllowMultipleInstances`, up to the domain's `DomainSettings.MaximumInstances`
(default 3) run at once: the first claim of an occurrence creates the next one, which may then start
beside it, and a `RUN_ALL` backlog is worked through concurrently. Handlers of such a schedule must
tolerate overlapping runs.

**Domain settings** (`DomainSettings`: `MaximumInstances`, 1–100, default 3; `MaximumResumeOccurrences`,
1–100,000, default 1,000) are stored per domain and managed through `ISchedulingAdministration`
(`GET`/`PUT schedulingDomains/settings?domain=`, grants `GET_DOMAIN_SETTINGS` / `SET_DOMAIN_SETTINGS`
on `SecurityObjectTypes.SchedulingDomain` in the domain, no owner rule). A null setting means the
default; every host sharing the store therefore agrees on it.

**Retention** (opt-in, `AddScheduleRetention( ScheduleRetentionOptions )`): a hosted service removes
occurrences that ended more than `RetentionPeriod` (30 days) ago, with their runs, and deleted
schedules more than `DeletedScheduleRetentionPeriod` (90 days) after their delete, once nothing of
them is live. It never removes a live occurrence, each schedule's latest occurrence of the recurrence
(so a removed time is never re-created), or a future cancelled occurrence an enable would revive. A
host may call `IScheduleRetention.RemoveExpiredAsync` itself instead.

## Hosting the scheduler

The host registers the schedule store (the only store: execution state lives on its occurrence rows,
and there is no separate lease provider), then the framework:

```csharp
services.AddSingleton<IApplicationData<IDataSession>>(
        new Pug.Scheduling.Data.Postgres.DapperData( scheduleConnectionString, NpgsqlFactory.Instance ) );

// ISecurityManager comes from the host's own security stack.

services.AddScheduling( identifierGenerator );
services.AddScheduleRetention();                                      // optional: prune ended occurrences and deleted schedules

services.AddSchedulableJobType( "report" );                          // accepted at registration
services.AddScheduledJobHandler<ReportJobHandler>( "report" );      // executes here (Worker.DependencyInjection)
services.AddJobPayloadValidator<ReportPayloadValidator>( "report" ); // optional, checked at registration

services.AddSchedulingWorkers( new WorkerOptions { Workers = 4 } );   // omit where jobs execute elsewhere
// WorkerOptions also sets Claimant, JobType, PollInterval, RefusedPollRetryInterval
// (default 1 min), HeartbeatInterval, CancellationGrace (default 10 s),
// MaxDetachedHandlers (default 2) and AbandonTimeout (default 5 s).
```

**Schema.** Migrate the database before the host starts. The provider's DbUp package does it in one
call:

```csharp
// Pug.Scheduling.Data.Postgres.DbUp; on SQLite, Pug.Scheduling.Data.SQLite.DbUp has the same call.
IReadOnlyList<string> applied =
        Pug.Scheduling.Data.Postgres.DbUpSchemaMigration.MigrateSchedulingSchema( scheduleConnectionString, logger );

services.AddScheduleStoreSchemaValidation();   // optional (Pug.Scheduling.Data.Dapper.SchemaValidation)
```

`MigrateSchedulingSchema` applies the steps that DbUp's journal (`schedulingschemajournal` on Postgres,
`schedulingSchemaJournal` on SQLite) does not list yet, each in a transaction of its own, and returns
their identities; it throws `InvalidOperationException` naming the step that failed. On Postgres,
the tables and the journal go in the connection's current schema (the first schema of its
`search_path` that exists), and hosts that start at once take turns under a session-level advisory
lock, so the migration must connect directly or through a pooler in session mode, never in transaction
or statement mode. On SQLite it also sets WAL mode. An optional third argument,
`DbUpSchemaMigrationOptions`, sets time limits: `CommandTimeout`, and on Postgres `LockTimeout` (per
step) and `AdvisoryLockTimeout` (the wait for another host's migration, unlimited by default). A
database is migrated by one tool for its whole life. A database administrator who migrates by hand
runs the SQL file that `ScheduleStoreSchema.Manifest.Render( afterRelease )` writes, with
`psql -v ON_ERROR_STOP=1` or the `sqlite3` shell with `.bail on`, and keeps doing so for every later
release; the file first checks that the database is at `afterRelease` (or new) and stops otherwise.
The optional `AddScheduleStoreSchemaValidation()` makes the host refuse to start, before any hosted
service starts, when the database is behind or ahead of the schema release the provider package
needs, or cannot be read. With it on, deploy every schema release by stopping the old hosts,
migrating, then starting the new ones: a migrated database is ahead of an old host, which then does not
restart, even after an additive change. A package built before the schema's first release carries no
schema release: with it the check passes a database that records
none, and a database created by such a package's scripts must be dropped and recreated before a
released package can migrate it. How the schema is organized, changed and released:
[`docs/schema-steps.md`](https://github.com/NDWX/Pug.Scheduling/blob/main/docs/schema-steps.md).

**Claim limits.** `ExecutionCoordinatorOptions` (passed to `AddScheduling`) bounds each claim.
`ClaimCandidates` (10) is the most tries a claim makes before it answers no job: candidates whose
unit failed or that showed a defect (a PENDING occurrence of a paused or deleted schedule), plus
windows of domains a shared claim reads after its first; contention (a candidate a
peer took, a domain that came up empty, the claim's one waiting read per domain) costs no try. It is
also the size of a shared claim's window of domains. `MaximumMisfireSkipsPerSchedule` (5) and
`MaximumMisfireSkipsPerClaim` (15) bound the misfire SKIPs one claim makes, for one schedule and in
all: at either limit the claim leaves the next late occurrence for a later claim and ends its turn in
the domain, so a shared claim goes on to its next domain and a dedicated claim answers no job. Each is
at least 1, or the coordinator throws `ArgumentException` when first resolved.

**Clock.** `AddScheduling` registers `DatabaseClock` as `ISchedulingClock`: every time the facades
decide on or record (due-ness, lease expiry, run and audit timestamps) is the database's
(`clock_timestamp()` on Postgres; on SQLite, the host's own clock, so a SQLite store is single-host).
Register another `ISchedulingClock`, such as `new TimeProviderClock( timeProvider )`, for tests or
a single host. Several hosts on their own clocks judge each other's leases by them, so
`LeaseDuration` must then exceed their clock skew. A registered `TimeProvider` alone does not change
the facades' clock. On any clock, a forward step (for example an NTP correction on the database
server) shortens every live lease by the size of the step, so `LeaseDuration` must comfortably exceed
a renewal's round trip plus any such step (workers renew at least three times per window, the
lease less 0.5 s). `LeaseDuration` is at least 10 s (`ExecutionCoordinatorOptions.MinimumLeaseDuration`)
and must be the same on every coordinator instance over one store: a renewal restarts the full
duration the worker was handed.

**Time zones.** `Recurrence.TimeZone` must be an IANA identifier (`Australia/Melbourne`); a Windows ID
(`AUS Eastern Standard Time`) is refused at registration and update with `ArgumentException` (400).
The zone is looked up again at every completion, on the coordinator's host, so every host running the
`Scheduler` or the coordinator needs ICU and an up-to-date IANA time-zone database: on Linux
containers install `libicu` and `tzdata`, and do not enable `InvariantGlobalization`. A host that
cannot resolve a schedule's zone fails every completion of it.

**SQLite host requirements.** WAL journal mode (`MigrateSchedulingSchema` sets it; on a database
migrated by hand, run `PRAGMA journal_mode = WAL` once) and a busy timeout: units of work run as real transactions (a write begins `IMMEDIATE`), and under WAL readers
do not block the writer. Set the busy timeout in the connection string with Microsoft.Data.Sqlite's
`Default Timeout` keyword (seconds), e.g. `Data Source=app.db;Default Timeout=5`; a
`PRAGMA busy_timeout` run on another connection does not apply to the store's connections.

Microsoft.Data.Sqlite 10.0.0 pulls in SQLitePCLRaw 2.1.11, which carries a vulnerability advisory
(NU1903). Reference `SQLitePCLRaw.bundle_e_sqlite3` 3.0.3 or later in the host, as the tests do.

**Durations and `SchedulerOptions`.** Every schedule duration (`Recurrence.Interval`,
`MisfirePolicy.Threshold`, `RetryPolicy.Backoff`, `Timeout`) must be a whole number of seconds, or
registration and definition updates fail with `ArgumentException` (400). The interval must be at
least 1 s; a `Timeout` of zero means "omitted" and takes `DefaultTimeout`; a timeout is otherwise at
least 5 s and at most `TimerBounds.Maximum`; a backoff is not negative. A `MisfirePolicy.Threshold`
must be at least `SchedulerOptions.MinimumMisfireThreshold` (default 15 s, whole seconds, not
negative): a threshold shorter than a claim takes to arrive would turn every claim into a misfire
and, under `SKIP`, skip nearly every occurrence. A claim can also come back empty while work is due:
at that instant, the row of every schedule with work left is held by other workers' claims, so the
claim passes those schedules over, waits once for one of them, and finds its occurrence taken. The
worker then claims again only after its `PollInterval` (10 s by default), so an occurrence can start
about one `PollInterval` late.
A schedule's misfire threshold, and therefore `SchedulerOptions.MinimumMisfireThreshold`, must stay
larger than the workers' `PollInterval`. A host that raises `PollInterval` must raise the minimum
with it; otherwise such late claims become misfires, which `SKIP` skips. The `Scheduler` constructor
validates the options and throws `ArgumentException` for a sub-second or negative minimum, a
`DefaultMisfirePolicy` threshold that is below the minimum or not whole seconds, a
`DefaultRetryPolicy` backoff that is not whole seconds, or a `DefaultTimeout` that is not whole
seconds or is under 5 s.

**Status codes.** The facades' exceptions map to the endpoints' responses, and the clients map them
back:

| Response | Exception | Raised by |
|---|---|---|
| 400 `BadRequestResultInfo` | `ArgumentException` | invalid definition, including a sub-second duration or a `Timeout` over `TimerBounds.Maximum` (about 49.7 days) |
| 403 | `NotAuthorized` | any operation without the grant |
| 404 | `UnknownScheduleException` / `UnknownRunException` | unknown schedule or run |
| 409 `RunNowRefusedResultInfo` | `RunNowRefusedException` | run-now while disabled or paused, or while a manual run is pending |
| 409 `ScheduleDeletedResultInfo` | `ScheduleDeletedException` | any action but reading or deleting on a deleted schedule |
| 409 | `ClaimNotHeldException` | completion by a worker that does not hold the run |

401 stays the transport's `AuthenticationException`; any other failure status (a 503 from a proxy,
say) surfaces from the clients as `HttpApiRequestException`, never as success.

Endpoints carry their own route prefixes, so map them at the root. Each call takes optional options for
the API's base path and authorization policies, and returns the endpoints' route group:

```csharp
app.MapSchedulingEndpoints();            // schedules/...
app.MapExecutionCoordinatorEndpoints();  // executionCoordinator/...   (only if workers run elsewhere)
app.MapScheduleWorkerEndpoints();       // workers/...                (only if workers run here)
app.MapSchedulingAdministrationEndpoints(); // schedulingDomains/settings?domain=...

// A different base path, and a policy (registered by the host with AddAuthorization) gating the API.
// The policy narrows who may call the API at all; the facades still enforce the grants.
app.MapSchedulingEndpoints( new SchedulingEndpointOptions
{
    BasePath = "api/v1/schedules",
    AuthorizationPolicies = new[] { "scheduling-api" }
} );
```

With no policies given, an API applies the host's `DefaultPolicy`; policies given are required
together with an authenticated user. Either way, an endpoint filter guarantees an authenticated
caller whom the host's `ISecurityManager` maps to a principal, regardless of the policies: neither a
permissive policy nor `AllowAnonymous()` on the returned group admits anyone else. An
unauthenticated caller is challenged (401); an authenticated one with no principal is forbidden
(403). The filter resolves `ISecurityManager`, so a host mapping the scheduling or coordinator
endpoints (a gateway, say) must register one; without it every request is a 500.

`SchedulerClient`, `SchedulingAdministrationClient` and `ExecutionCoordinatorClient` take the matching base path as an optional second argument
(`new SchedulerClient( httpClient, "api/v1/schedules" )`); without one they use the defaults.

## Hosting a worker out-of-process

The worker host references `Pug.Scheduling.Worker.DependencyInjection` and `Pug.Scheduling.ExecutionCoordinator.Client` — no data stores, no
server-side packages — and binds the coordinator to its HTTP client:

```csharp
services.AddSingleton<IExecutionCoordinator>(
        provider => new ExecutionCoordinatorClient(
                new HttpApiClient(
                        schedulerBaseUrl,
                        provider.GetRequiredService<IHttpClientFactory>(),
                        messageDecorators: new[] { credentialsDecorator } ) ) );

services.AddScheduledJobHandler<ReportJobHandler>( "report" );
services.AddSchedulingWorkers( new WorkerOptions { Claimant = workerIdentity, Workers = 2 } );
```

`ScheduleWorker` is unchanged by this: it is written against `IExecutionCoordinator` and never
learns which implementation it holds.

## Worker groups

Each `AddSchedulingWorkers` call registers a **group**: `Workers` workers sharing one `Claimant`
(the identity grants are qualified by) and, optionally, one `JobType` they alone claim and one
`Domain` they alone claim in (a dedicated group; without one, a shared group). Every
worker attends a single job at once, so a slow job holds up only its own worker. A group may bring its
own coordinator, for instance a client carrying the group's own credentials:

```csharp
services.AddScheduledJobHandler<ReportJobHandler>( "report" );
services.AddScheduledJobHandler<CleanupJobHandler>( "cleanup" );

// Workers 1-2: any job type, using the host's IExecutionCoordinator and credentials.
services.AddSchedulingWorkers( new WorkerOptions { Claimant = "jobs-host-a", Workers = 2 } );

// Workers 3-6: reports only, under their own claimant and credentials.
services.AddSchedulingWorkers(
        new WorkerOptions { Claimant = "jobs-host-a-reports", Workers = 4, JobType = "report" },
        provider => new ExecutionCoordinatorClient(
                new HttpApiClient(
                        schedulerBaseUrl,
                        provider.GetRequiredService<IHttpClientFactory>(),
                        messageDecorators: new[] { reportCredentialsDecorator } ) ) );
```

Worker numbers run 1..N across all groups in registration order, and each worker holds its claims
as `claimant/number`. `Claimant` defaults to the machine name, so a restarted host presents the
same holders and re-takes its own claimed occurrences (each as a new run). **Two worker processes on one
machine must therefore set distinct claimants.** The management endpoints address workers by
number: `GET workers`, `GET workers/{worker}`, `POST workers/{worker}/pause|resume`. `WorkerInfo`
reports `JobType` and `Domain` (the group's filters), `Paused` (an operator's) and `Fault`
(`CLAIM_REFUSED` while the coordinator refuses its claims; it clears by itself).

## Authorization

Facades authorize; endpoints only require an authenticated caller with a principal and translate
outcomes.

- **Schedules** — the owner rule first: the schedule's `Owner` may create their own schedules and
  view, modify, and delete them with no ACL grant. Everyone else falls through to role-based
  Pug.Authorized ACLs on `SecurityObjectTypes.Schedule`, qualified by domain. Registering on behalf
  of another owner is checked as `CREATE_ON_BEHALF` against the **owner principal** (its type and
  identifier as the object type and identifier) in the schedule's domain.
- **Execution** — `CoordinatorSecurityOperations` on `SecurityObjectTypes.ExecutionCoordinator`,
  qualified by the **claimant identity being acted as** and by the **domain** of the work (D33): a
  dedicated claim's domain, each domain a shared claim tries, or the run's domain for a renewal,
  release or report. So one worker cannot claim or complete runs as another, and a tenant's own worker
  host cannot touch another tenant's work.

  **Grants.** Pug.Authorized looks a grant up in this order, and the first it finds decides:
  1. the exact object: (domain, `EXECUTION_COORDINATOR`, claimant);
  2. the object's type in the domain: (domain, `EXECUTION_COORDINATOR`, any identifier), which lets a
     host act as every claimant in that domain;
  3. the operation in the domain on no type: (domain, no type, no identifier), which also lets a host
     act as every claimant in that domain;
  4. the operation on no object at all, which covers every domain and **every claimant**.

  Grant a **dedicated host** on the full qualifier (domain, `EXECUTION_COORDINATOR`, its claimant), in
  its domain. A **shared host** needs the grants in every domain it serves: under Pug.Authorized that is
  the operation granted on no object, which covers every claimant too, so give it only to shared hosts'
  service principals. A shared claim skips a domain its claimant is not granted (an Error once per
  claimant and domain, for at most 10,000 such pairs) and is **never refused** for missing grants: it
  answers no job. A shared claimant granted nowhere therefore shows only through those Errors, never as
  `WorkerInfo.Fault` = `CLAIM_REFUSED`. A dedicated claim without its domain's grant is refused (403).
  A call arriving with no security principal at all is taken for an in-process
  one and is trusted — an in-process worker needs no identity of its own. Under no supported
  configuration does a call through `MapExecutionCoordinatorEndpoints` arrive that way: their
  endpoint filter refuses a caller without authentication or without a principal, whatever the
  policies admit and even under `AllowAnonymous()`.
  **Warning:** any other transport you put in front of the coordinator — your own controller, a gRPC
  service, a message consumer — must establish the caller's principal before calling
  `IExecutionCoordinator`. Otherwise the coordinator takes its calls for in-process ones and skips
  every grant.
- **Domain settings and exclusions** — `AdministrationSecurityOperations` (`GET_DOMAIN_SETTINGS`,
  `SET_DOMAIN_SETTINGS`, `GET_DOMAIN_EXCLUSIONS`, `ADD_DOMAIN_EXCLUSION`, `REMOVE_DOMAIN_EXCLUSION`) on
  `SecurityObjectTypes.SchedulingDomain`, qualified by the domain. No owner exemption. Listing the
  exclusions without a domain returns those of the domains the caller is granted only.
- **Worker management** — `WorkerSecurityOperations` on `SecurityObjectTypes.ScheduleWorker`,
  qualified by the addressed worker's claimant; `GET workers` lists only the workers the caller
  may view. No owner exemption: this is an operator concern.

## Building

```sh
dotnet build Pug.Scheduling.slnx -warnaserror -m:1
dotnet test tests/Pug.Scheduling.Tests
```

Tests run against real SQLite stores and, through Testcontainers (Docker required; on this
machine `sg docker -c "dotnet test tests/Pug.Scheduling.Tests"`), PostgreSQL. Use
`--filter "Category!=Postgres"` without Docker.
