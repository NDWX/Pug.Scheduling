---
name: scheduling-api
description: Use when an application creates or manages Pug.Scheduling schedules, i.e. calling IScheduler in-process or over HTTP with SchedulerClient (and its basePath) to register a schedule (ScheduleDefinition, cron with an IANA time zone or an interval, NotBefore/NotAfter, misfire and retry policies, timeout and their defaults), register on behalf of another owner (CREATE_ON_BEHALF), list, read, choose the initial state (ScheduleStateRequirement: enabled, paused, first run time), update a definition (and what happens to the schedule's occurrences), delete (soft: 409 ScheduleDeletedException afterwards), pause, resume (RUN_ALL's count of missed occurrences), enable, disable (cancel or keep), run now (409 RunNowRefusedException / RunNowRefusedResultInfo while disabled, paused or while a manual run is pending), let a schedule run several instances at once (AllowMultipleInstances), read or set a domain's settings (ISchedulingAdministration, SchedulingAdministrationClient, GET/PUT schedulingDomains/settings?domain=, GET_DOMAIN_SETTINGS / SET_DOMAIN_SETTINGS) or read run history, or when handling its exceptions, HTTP status codes, SecurityOperations and the owner rule.
---

# Managing schedules with `IScheduler`

`IScheduler` (`Pug.Scheduling.Abstractions`) is the management API: configuration and observation only. Nothing it does executes a job. Run-now only records an occurrence that a worker claims. It has two implementations with **the same contract, exceptions included**:

- **in-process**, `Scheduler`, when your application hosts the scheduler (`AddScheduling`; see `scheduling-host`);
- **over HTTP**, `SchedulerClient` (`Pug.Scheduling.Client`), against a host that maps `MapSchedulingEndpoints()`.

Code against the interface and choose the implementation in DI. For what the states and triggers mean, see `scheduling-concepts`.

## Packages

| Package | For |
|---|---|
| `Pug.Scheduling.Abstractions` | `IScheduler`, `ISchedulingAdministration`, `AdministrationSecurityOperations`, `UnknownScheduleException`, `RunNowRefusedException` (with `RunNowRefusals`), `ScheduleDeletedException`, `SecurityOperations`, `SchedulerOptions` |
| `Pug.Scheduling.Common` | `RunResults`, `TimerBounds` and `SecurityObjectTypes`, in namespace `Pug.Scheduling` |
| `Pug.Scheduling.Models` | `ScheduleDefinition`, `Recurrence`, `MisfirePolicy`, `RetryPolicy`, `ScheduleInfo`, `OccurrenceInfo`, `ScheduleRun`, `ScheduleStateRequirement`, `DomainSettings`, and the string constants `MisfireHandlings`, `OccurrenceStatuses`, `RunTriggers` (`RunResults` is in `Pug.Scheduling.Common`). Brings in `Pug.Effable`, whose `Reference` is the owner type (`using Pug.Effable;`) |
| `Pug.Scheduling.Client` | `SchedulerClient` and `SchedulingAdministrationClient`, on `Pug.HttpApiClient`. Targets `net6.0`, `net8.0` and `net10.0` |
| `Pug.Scheduling.WebApi.Models` | `ScheduleRegistration` (the registration body), `DomainSettingsRequest` (the domain settings body), `RunNowRefusedResultInfo` and `ScheduleDeletedResultInfo`, for callers reading raw HTTP responses. `BadRequestResultInfo` (the 400 body) is in `Pug.Scheduling.WebApi.Common`; all in namespace `Pug.Scheduling.WebApi.Models` |

`NotAuthorized` comes from `Pug.Application.Security.Abstractions` (`using Pug.Application.Security;`). Keep every `Pug.Scheduling.*` package at one version.

## Calling a remote scheduler

```csharp
services.AddHttpClient();
services.AddSingleton<IScheduler>( p => new SchedulerClient(
	new HttpApiClient(
		new Uri( "https://scheduler.example.com/" ),   // the host, with any path it is served under
		p.GetRequiredService<IHttpClientFactory>(),
		messageDecorators: new IHttpRequestMessageDecorator[] { credentialsDecorator } ),   // carries the caller's credentials
	"schedules" ) );   // the host's SchedulingEndpointOptions.BasePath; omit for the default, "schedules"
```

- **`basePath`** must match where the host mapped the API. Leading and trailing `/` are ignored, and it is relative to the base address. An empty one throws `ArgumentException`.
- **Credentials** go in the `HttpApiClient`'s decorators. The server authorizes as the principal the token identifies, owner rule included.
- **Raw HTTP** routes, bodies and status codes are in [references/http.md](references/http.md).

In-process, inject `IScheduler`. **Every call needs a current principal** (`ISecurityManager.CurrentPrincipal`), because the scheduler derives the default owner, the owner rule and the audit stamps from it. Code running outside a request, such as a background job, must run under an explicit principal.

## Registering a schedule

```csharp
using Pug.Effable;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;

string id = await scheduler.RegisterAsync( new ScheduleDefinition
{
	Domain = "tenant-42",
	Name = "Weekly sales report",
	JobType = "report",
	Payload = JsonSerializer.Serialize( new { report = "sales", format = "pdf" } ),
	Recurrence = new Recurrence { CronExpression = "0 7 * * MON", TimeZone = "Australia/Melbourne" },
	MisfirePolicy = new MisfirePolicy { Handling = MisfireHandlings.FireOnce, Threshold = TimeSpan.FromMinutes( 30 ) },
	RetryPolicy = new RetryPolicy { MaximumAttempts = 3, Backoff = TimeSpan.FromMinutes( 5 ) },
	Timeout = TimeSpan.FromMinutes( 15 )
} );
```

| `ScheduleDefinition` | Rules |
|---|---|
| `Domain` | Required. The tenant scope of every check and listing. **Immutable** after registration |
| `Name` | Required. Listings are ordered by it |
| `JobType` | Required, and declared schedulable on the scheduler host (`AddSchedulableJobType` or `AddJobPayloadValidator`), or the call is refused with `ArgumentException`. Case-sensitive |
| `Payload` | Optional. A **string** holding JSON, opaque to the scheduler, handed to the handler unchanged. The job type's `IJobPayloadValidator`, if the host registered one, checks it at register and update |
| `Recurrence` | Required; see below |
| `MisfirePolicy` | Optional. `Handling` is `FIRE_ONCE`, `SKIP` or `RUN_ALL`. `Threshold` must not be negative |
| `RetryPolicy` | Optional. `MaximumAttempts` ≥ 1 counts the first attempt, so 1 means no retries. `Backoff` must not be negative; retry *n* waits `Backoff × 2^(n−1)` |
| `Timeout` | Optional. Zero means "use the default". Must not be negative or exceed `TimerBounds.Maximum` (about 49.7 days). The worker cancels the run when it elapses |

**Defaults.** Omitted policies and a zero timeout get the host's `SchedulerOptions` at registration, and the stored definition shows the values applied:

| `SchedulerOptions` | Default |
|---|---|
| `DefaultMisfirePolicy` | `FIRE_ONCE`, threshold 5 min |
| `DefaultRetryPolicy` | 3 attempts, backoff 1 min |
| `DefaultTimeout` | 10 min |
| `MinimumMisfireThreshold` | 15 s (floor for `Threshold`) |

Durations (`Interval`, `Threshold`, `Backoff`, `Timeout`) must be **whole seconds** (see Pitfalls). The schedule starts enabled, unpaused, with its first occurrence computed at the scheduler's clock, unless a `ScheduleStateRequirement` says otherwise:

```csharp
string id = await scheduler.RegisterAsync( definition, state: new ScheduleStateRequirement
{
	Paused = true,                                   // its first occurrence waits, PAUSED, for resume
	NextRun = new DateTime( 2026, 12, 7, 6, 0, 0, DateTimeKind.Utc )   // instead of the recurrence's first time
} );
```

- `NextRun` may be any time (an interval schedule then continues on the grid it starts), but must be UTC, a whole second, within `NotBefore`/`NotAfter`, and not earlier than now less 2 s on the scheduler's clock: otherwise `ArgumentException` (400).
- `Enabled = false`: no occurrence until `EnableAsync`; a `NextRun` with it is refused (400).
- Choosing the state needs no grant beyond registering. Over HTTP the body is `{ "definition": …, "state": … }`.

### Recurrence

Exactly one of `CronExpression` and `Interval` must be set:

- **Cron:** standard five-field Cronos syntax (minute, hour, day of month, month, day of week), with no seconds field. It is evaluated in `TimeZone`, so occurrences follow local time across DST. A local time skipped by DST fires at the jump, and an ambiguous one fires once.
- **Interval:** a positive `TimeSpan` (in practice, at least 1 s). Occurrences stay on a fixed grid (`anchor + k × Interval`) and never drift with late completions.
- **`TimeZone`** is required for both modes. It is an IANA identifier such as `Australia/Melbourne`, resolved by the scheduler host's time-zone database. An unknown one, or a Windows ID such as `AUS Eastern Standard Time`, is an `ArgumentException` (400).
- **`NotBefore` / `NotAfter`** are an optional window, UTC, inclusive at both ends. `NotBefore` must be strictly before `NotAfter`. Pass `DateTimeKind.Utc` values: the calculator treats any `DateTime` as UTC without converting it.

The first occurrence (stored at registration, and after a definition update that changes the recurrence):

| Recurrence | First occurrence |
|---|---|
| Cron, `NotBefore` in the future | The first cron time at or after `NotBefore` |
| Cron, otherwise | The first cron time after now |
| Interval with `NotBefore` | The first `NotBefore + k × Interval` (k ≥ 0) at or after now. `NotBefore` anchors the grid |
| Interval without `NotBefore` | now + `Interval` |
| Any result later than `NotAfter` | None: the schedule has no occurrence and is exhausted |

An exhausted schedule is kept, with its history. It runs again only through run-now, or after a definition update that moves the window.

### Owner, and registering on behalf

- `RegisterAsync( definition )` makes the caller the owner: `new Reference { Type = "USER", Identifier = <caller's identifier> }`. This needs **no grant**.
- `RegisterAsync( definition, owner )`, for any other owner, needs **`CREATE_ON_BEHALF`** on the owner principal in the definition's domain. The checked resource is `{ Domain = definition.Domain, Type = owner.Type, Identifier = owner.Identifier }`, so a caller is granted the right to act for specific principals, per domain.
- Over HTTP, the owner travels as `?ownerType=…&ownerIdentifier=…`. Giving only one of them gets 400.
- The job runs on behalf of `Owner`: handlers receive it as `ScheduledJobContext.Owner`. The audit stamps (`Registration`, `LastUpdate`) record the caller.

## Operations

| Call | Returns | Notes |
|---|---|---|
| `RegisterAsync( definition, owner = null, state = null )` | The new identifier | See above |
| `GetSchedulesAsync( domain, owner = null, jobType = null )` | `Task<IEnumerable<ScheduleInfo>>`, ordered by name | Always one domain; deleted schedules are not listed. The owner filter matches both the owner's `Type` and `Identifier`, and both must be non-blank (`ArgumentException` otherwise) |
| `GetScheduleAsync( identifier )` | `ScheduleInfo` | Includes `State` and the live `Occurrences` (what it owes: the next one, a retry waiting, a manual one, one in progress with its `Lease`). `GetSchedulesAsync` includes them too |
| `UpdateDefinitionAsync( identifier, definition )` | | Replaces the whole definition; see below |
| `DeleteAsync( identifier )` | | Marks it deleted (soft); see below |
| `PauseAsync( identifier )` / `ResumeAsync( identifier, occurrences = null )` | | Holds and releases its occurrences; see below |
| `DisableAsync( identifier, keep = false )` / `EnableAsync( identifier )` | | Cancels its work (or only the future, with `keep`) and creates none; enable starts it again after now |
| `RunNowAsync( identifier )` | | Adds a `MANUAL` occurrence; see below |
| `GetRunsAsync( identifier, from = null, to = null )` | `Task<IEnumerable<ScheduleRun>>`, most recent first | Bounded inclusively by `Started`. Includes in-progress runs (`Finished` null), `SKIPPED` runs and `ABORTED` ones (interrupted: their occurrence was claimed again or released; `Outcome` null). No paging |

### Updating a definition

`UpdateDefinitionAsync` **replaces the whole definition** and validates it as registration does, payload validator included.

- **Omitted policies and a zero `Timeout` reset to the service defaults**, not to the schedule's current values. Read, modify and write back:

  ```csharp
  ScheduleInfo current = await scheduler.GetScheduleAsync( id );

  await scheduler.UpdateDefinitionAsync( id, current.Definition with
  {
  	Recurrence = current.Definition.Recurrence with { CronExpression = "0 8 * * MON" }
  } );
  ```

- **A different `Domain` is refused** (`ArgumentException`). `JobType`, `Payload` and everything else may change.
- **`AllowMultipleInstances`:** turned on while the schedule's occurrence runs, the next occurrence is created at once and may start beside it; turned off, no run stops, and the next occurrence waits until none runs.
- **What happens to the occurrences:** when the `Recurrence` changed (any of its fields, the window included), the future occurrence is deleted and the new recurrence's first is created from now, as at registration. An unchanged recurrence keeps the occurrences. Occurrences already due, running or waiting for a retry are kept either way, and run with the new definition (job type, payload and timeout are read at each claim).
- Pause and enabled state are left as they are; a created occurrence is PAUSED while paused, and none is created while disabled.

### Pause, resume, disable, enable and delete

Every action is a no-op when already in effect (pausing a paused schedule changes nothing, `LastPaused` included).

- **Pause** turns `PENDING` occurrences into `PAUSED` (work a disable kept included), so nothing is claimed. A run in progress finishes as `PAUSING`: `COMPLETED` on success (the next occurrence is created `PAUSED`), `PAUSED` otherwise. Records `State.LastPaused`.
- **Resume** turns them back, even while disabled. Under `FIRE_ONCE` the late occurrence runs once as `MISFIRE` and the schedule continues after now; under `SKIP` it is skipped and the schedule continues after now. Under `RUN_ALL` the occurrences missed during the pause run: the paused occurrence that came due, then the recurrence's times after it up to now, inserted (trigger `MISFIRE`). After a pause longer than `SchedulerOptions.LongPauseThreshold` (7 days) that missed anything, or when more were missed than the domain's `DomainSettings.MaximumResumeOccurrences` (1,000 by default; see "Domain settings" below), pass `occurrences`: how many of the missed ones to run, most recent first, at most the cap (`0` runs none and continues after now). A paused occurrence the count does not reach is `SKIPPED` (with a `SKIPPED` run); one claimed before always runs and does not use up the count. A count given when nothing was missed is ignored. Example: weekly at 09:00, paused on 6 December; resumed on 15 December, `occurrences: 1` runs 14 December only, `occurrences: 2` runs 7 and 14 December. Without it, or out of range, the resume is refused with `ArgumentException` (400, parameter `occurrences`) stating the pause's length, the threshold and the cap; the schedule stays paused.

  ```csharp
  await scheduler.ResumeAsync( id, occurrences: 24 );   // POST {base}/{id}/resume?occurrences=24
  ```

- **Disable** cancels the pending and paused work (`CANCELLED`) and lets a run in progress finish as `CANCELLING` (`COMPLETED` on success, `CANCELLED` otherwise); no occurrence is created while disabled. With `keep: true` only the occurrences scheduled after now are cancelled; earlier work still runs. A second disable changes nothing, whatever its `keep`. **Enable** brings back the occurrences the disable cancelled that are still in the future (`PENDING`, or `PAUSED` while paused): disabled at 10:30 and enabled at 10:40, an hourly schedule runs 11:00; enabled at 11:30, it skips 11:00 and runs 12:00. With nothing to bring back and no kept work still live, it creates the next occurrence after now. A cancelled run in progress runs on. Records `State.LastEnabled`.
- **Delete** marks the schedule deleted (`State.Deleted`: who and when). It stays readable by identifier, with its runs, but appears in no list, and every other action is refused with `ScheduleDeletedException` (409). Its pending work is cancelled; a run in progress is not interrupted: its renewals still succeed and its report is recorded. A second delete changes nothing.

### Run now

```csharp
try
{
	await scheduler.RunNowAsync( id );   // 202 over HTTP: recorded, not yet executed
}
catch( RunNowRefusedException e )
{
	// 409: e.Reason is RunNowRefusals.Disabled, RunNowRefusals.Paused, or RunNowRefusals.ManualPending
	// (an earlier manual run has not been claimed yet, or waits for a retry). Nothing was recorded.
}
```

- It creates a `MANUAL` occurrence, scheduled for and due at now. A worker that claims this job type runs it as `MANUAL`. It never moves the schedule's other occurrences, and its conclusion creates no next one.
- **Accepted while a run is in progress:** the manual occurrence waits for that run to end (one run of a schedule at a time), unless the schedule allows multiple instances and fewer than the domain's `MaximumInstances` run.
- **Refused while disabled or paused, or while an earlier manual occurrence is still pending**, so requesting twice before a worker claims gives one run.
- **A manual run is retried** on failure like any occurrence (`RetryPolicy`).
- It has no priority: within a domain, claims take due work oldest first, so it may wait behind older due occurrences of the schedule's domain.
- It works on an exhausted schedule.
- It takes no parameters: the run uses the stored payload.

## Several instances at once

By default a schedule runs one occurrence at a time. With `ScheduleDefinition.AllowMultipleInstances = true`, up to the domain's `DomainSettings.MaximumInstances` (3 by default) of its occurrences run at once: the first claim of an occurrence creates the next one, which can start while the first still runs, and a `RUN_ALL` backlog is worked through concurrently. `PAUSING`, `CANCELLING` and `MANUAL` runs count toward the limit. Handlers of such a schedule must tolerate overlapping runs; each run keeps its own `(Schedule, ScheduledFor)`.

## Domain settings

`ISchedulingAdministration` (in-process `SchedulingAdministration`, registered by `AddScheduling`; over HTTP `SchedulingAdministrationClient`, against `MapSchedulingAdministrationEndpoints()`) reads and sets a domain's `DomainSettings`:

```csharp
ISchedulingAdministration administration = new SchedulingAdministrationClient( apiClient );   // basePath: "schedulingDomains"

DomainSettings settings = await administration.GetDomainSettingsAsync( "tenant-42" );   // nulls: the defaults

await administration.SetDomainSettingsAsync(
		new DomainSettings { Domain = "tenant-42", MaximumInstances = 5, MaximumResumeOccurrences = 200 } );
```

- `MaximumInstances`: 1 to 100, default 3. Lowering it stops no run; new starts wait until fewer run.
- `MaximumResumeOccurrences`: 1 to 100,000, default 1,000.
- Over HTTP the domain is a query value (`schedulingDomains/settings?domain=`), so any domain, one holding `/` included, can be addressed.
- A set replaces both values (null restores the default) and records `LastUpdate`. Outside the bounds: `ArgumentException` (400, parameter `settings`). A domain never configured reads back with every value null; there is no 404.
- Grants: `GET_DOMAIN_SETTINGS` and `SET_DOMAIN_SETTINGS` (`AdministrationSecurityOperations`) on `{ Domain, Type = "SCHEDULING_DOMAIN" }` (`SecurityObjectTypes.SchedulingDomain`). No owner rule: everyone needs the grant.

## Domain exclusions

The same facade excludes a domain's work from **shared** worker groups (those without `WorkerOptions.Domain`), leaving it to the domain's **dedicated** groups (`scheduling-concepts`, "Domains"; DECISIONS D33):

```csharp
await administration.AddDomainExclusionAsync( "tenant-42", "report" );   // null job type: every job type

foreach( DomainExclusion exclusion in await administration.GetDomainExclusionsAsync( "tenant-42" ) )
	Console.WriteLine( $"{exclusion.JobType ?? "(every job type)"}: oldest due {exclusion.OldestDue}" );

await administration.RemoveDomainExclusionAsync( "tenant-42", "report" );
```

- **Add and remove are idempotent.** An exclusion of every job type (null) and one of a single job type are separate: removing one leaves the other. The job type need not be registered. A change takes effect at the next claim.
- **`DomainExclusion { Domain, JobType, Added, OldestDue }`:** `Added` records who added it and when (a second add keeps the first record); `OldestDue` is the due time of the oldest due `PENDING` occurrence it covers, null when none is due. **Excluded work that no dedicated group claims is never claimed**: an old `OldestDue` says so.
- **Listing without a domain** (`GetDomainExclusionsAsync()`) returns the exclusions of every domain in which the caller holds `GET_DOMAIN_EXCLUSIONS`, and silently none of the others; with a domain, the grant is required (`NotAuthorized` otherwise).
- An exclusion is not a permission: it denies and authorizes no one. A worker's own running occurrence in an excluded domain is still re-taken by it.
- Errors: a blank domain, or a job type that is not null but blank (empty included), is `ArgumentException` (400). Through `SchedulingAdministrationClient` too: an empty job type or domain is refused, never sent as an omitted one, so it never widens an exclusion to every job type.
- Grants: `GET_DOMAIN_EXCLUSIONS`, `ADD_DOMAIN_EXCLUSION` and `REMOVE_DOMAIN_EXCLUSION` on `{ Domain, Type = "SCHEDULING_DOMAIN" }`. No owner rule.

## Permissions

`Scheduler` authorizes every call through the host's `ISecurityManager`. Over HTTP the endpoints authorize nothing themselves: they require an authenticated caller with a principal (plus any policies of the host's) and translate the outcome.

**Owner rule:** when the schedule's `Owner` is `{ Type = "USER", Identifier = <the caller's identifier> }`, the caller may read, update, delete, pause, resume, run and read the history of it with no grant. Everyone else needs the operation below. Schedules owned by a principal of any other type (a group, a service) are reachable only through grants. The one exception is listing: see `LIST` below.

| `SecurityOperations` | Needed for | Checked on |
|---|---|---|
| `CREATE_ON_BEHALF` | Registering for an owner other than yourself | `{ Domain, Type = owner.Type, Identifier = owner.Identifier }` |
| `LIST` | `GetSchedulesAsync`, unless the owner filter is `{ Type = "USER", Identifier = <you> }` | `{ Domain, Type = "SCHEDULE" }` |
| `GET_INFO` | `GetScheduleAsync` | `{ Domain, Type = "SCHEDULE", Identifier = schedule }` |
| `SET_DEFINITION` | `UpdateDefinitionAsync` | the same |
| `DELETE` | `DeleteAsync` | the same |
| `PAUSE`, `RESUME` | `PauseAsync`, `ResumeAsync` | the same |
| `ENABLE`, `DISABLE` | `EnableAsync`, `DisableAsync` | the same |
| `RUN_NOW` | `RunNowAsync` | the same |
| `GET_RUN_HISTORY` | `GetRunsAsync` | the same |

`"SCHEDULE"` is `SecurityObjectTypes.Schedule`. There is no `CREATE`: registering for yourself is always allowed. How grants map to roles is the host's choice (see `scheduling-host`).

## Errors

The same exceptions surface in-process and through `SchedulerClient`:

| Exception | When | HTTP |
|---|---|---|
| `ArgumentException` (and `ArgumentNullException`) | An invalid definition, an unregistered job type, payload validator errors, a changed `Domain`, a blank domain, a half-given owner, or a timeout over `TimerBounds.Maximum`. In-process, also a blank identifier (over HTTP, see Pitfalls) | 400 `BadRequestResultInfo { Type, RequestArgument, Message }` with `Type` `MISSING_ARGUMENT` or `INVALID_ARGUMENT`. The client rebuilds the `ArgumentException` |
| `NotAuthorized` | No grant, and not the owner | 403 |
| `UnknownScheduleException` | The schedule does not exist | 404 |
| `RunNowRefusedException` | Run-now while disabled or paused, or while a manual run is pending | 409 `RunNowRefusedResultInfo { Schedule, Reason }` |
| `ScheduleDeletedException` | Any action but reading or deleting, on a deleted schedule | 409 `ScheduleDeletedResultInfo { Schedule, Reason = "DELETED" }` |
| `System.Security.Authentication.AuthenticationException` | HTTP only: no or invalid credentials | 401 |

## Pitfalls

- **A partial update resets policies to the defaults.** Always start from `current.Definition with { … }`.
- **`Payload` is a string.** Serialize your object to JSON yourself. Over raw HTTP it is a JSON *string value*, not a nested object.
- **Times are UTC.** `NotBefore`, `NotAfter` and every returned `DateTime` are UTC, and a `DateTimeKind.Local` window value is misread, not converted. Show times in the user's zone only for display.
- **Durations are whole seconds.** `Interval`, `Threshold`, `Backoff` and `Timeout` with a fraction of a second are refused with `ArgumentException` (400). `Interval` must be at least 1 s and a specified `Timeout` at least 5 s (a zero `Timeout` means "use the default"), `Backoff` not negative, and `Threshold` at least the host's `MinimumMisfireThreshold` (default 15 s).
- **The payload is not secret.** Anyone with `LIST` or `GET_INFO` on the schedule reads it. Store references to secrets, never the secrets.
- **A blank or whitespace identifier is not reliably a 400 over HTTP.** Several schedule routes answer 500 today (a defect). Validate identifiers before calling.
- **Time zones are resolved on the scheduler host.** An identifier that works on your machine fails with 400 if the host's time-zone data lacks it (for example, a container image without tzdata).
- **Run-now on a disabled or paused schedule, or twice before a worker claims, gets 409.** It is a normal outcome. Surface it ("paused" or "already requested") rather than retrying in a loop.
- **Changing an interval schedule's recurrence (its window included) resets its phase**, because a recurrence change recomputes the next occurrence from now (or from `NotBefore`). Other edits keep it.
- **A `SKIP` schedule with a tight `Threshold` skips occurrences** whenever workers are busy or slow to poll. Keep the threshold well above the workers' poll interval.
- **The client's `basePath` must match the host's.** On a mismatch, calls that name a schedule report `UnknownScheduleException`, as if the schedule did not exist. `GetSchedulesAsync` and `RegisterAsync` surface the transport's `UnknownResourceException`.
- **No principal, no scheduler.** In-process calls from background code fail unless they run under an explicit principal.
- **Listing is per domain.** There is no cross-tenant query. Call `GetSchedulesAsync` once per domain the caller may see.
