# Design: occurrences stored as rows

Status: stages 1, 2 and 3 implemented (issue #53; `docs/DECISIONS.md` D30, D31, D32), with the resolutions in sections 15, 16 and 17. Agreed in conversation from 2026-11-22 to 2026-12-02.

## 1. Why

Today a schedule's position is a handful of values on the schedule row: `NextRun`, `Attempt`, the retried `Occurrence`, `RunRequested` and the execution lease. Everything else is implied. A `RUN_ALL` backlog, for example, is produced by stepping one occurrence at a time from `NextRun`. That makes several things hard or impossible to express:
- skipping the occurrences of a disabled period while keeping work owed from before it (issue #52);
- telling a pause apart from a disable when deciding which missed occurrences run;
- showing what a schedule owes, and why.

This design stores each **occurrence** as a row: a record of what needs to run and when, with a status. Pausing, disabling, retrying and running now become changes to occurrence rows.

## 2. Terms

- **Occurrence:** one row recording that a schedule must run at a given time. It holds its own status, attempts, lease and last report.
- **Scheduled time (`scheduledFor`):** the time the recurrence produced for the occurrence. With the schedule, it is the idempotency key handlers use, and it never changes.
- **Due time (`dueAt`):** when the occurrence may next be claimed. It equals the scheduled time, except while a retry waits: then it is the time of the failed report plus the backoff.
- **Future occurrence:** an occurrence whose scheduled time is later than now. "Now" is always the scheduling clock's time (the database's clock by default), read inside the unit of work that decides.
- **Live occurrence:** an occurrence whose status is not terminal (see section 3).
- **Conclusion:** an occurrence ending as COMPLETED or FAILED. A conclusion may create the next occurrence (section 5).
- **Staging:** creating, in memory, the occurrences missed during a pause, classifying them, and then inserting them (section 8.2).

## 3. Statuses

| Status | Meaning | Terminal? |
|---|---|---|
| PENDING | Waiting to be claimed once its due time has passed. A retry waiting for its backoff is PENDING with a later due time. | no |
| PAUSED | Held because the schedule is paused. Not claimable. | no |
| IN PROGRESS | Claimed by a worker, which holds its lease. | no |
| PAUSING | Running, but the schedule was paused. It finishes its current run, then becomes PAUSED or COMPLETED. | no |
| CANCELLING | Running, but the schedule was disabled with cancel, or deleted. It finishes its current run, then becomes CANCELLED or COMPLETED. | no |
| COMPLETED | Its run succeeded. A conclusion. | yes |
| FAILED | Its runs failed and no attempt is left. A conclusion. | yes |
| CANCELLED | Cancelled by a disable or a delete. | yes |
| SKIPPED | Skipped by the misfire policy. | yes |

The statuses PAUSING and CANCELLING are kept, rather than deciding everything from the schedule's flags at report time, so that the query for claimable occurrences does not need to join the schedule table.

## 4. Data

### 4.1 The `occurrence` table

| Column | Holds |
|---|---|
| `identifier` | the occurrence's identifier (primary key) |
| `schedule` | the schedule it belongs to |
| `domain` | the schedule's domain, copied so the claim can filter and rotate by domain without a join (see the domain design) |
| `jobType` | the schedule's job type, copied for the same reason |
| `scheduledFor` | the scheduled time; unique together with `schedule` |
| `dueAt` | the due time |
| `trigger` | how the occurrence arose: SCHEDULE, MISFIRE (staged after a pause), or MANUAL (run now) |
| `status` | one of the statuses in section 3 |
| `attempt` | the number of claims so far; incremented at each claim |
| `holder`, `claimedAt`, `leaseExpiry` | the current claim: the worker that holds it, when it was claimed, when the lease lapses |
| `lastReport` | the last report (result and outcome); cleared at each claim |
| `created` | when the occurrence was created |

Indexes: one serving the claim, on `(domain, status, dueAt)` with `jobType` as needed (the exact shape follows from the domain design's rotation query); the unique `(schedule, scheduledFor)`; and `(schedule, status)` for the management actions.

### 4.2 Changes to the `schedule` table

- `allowMultipleInstances` (boolean, part of the definition): whether several occurrences of the schedule may run at the same time.
- `deleted` (boolean): a deleted schedule is only marked as deleted and is never removed from the database.
- `lastPaused` and `lastEnabled`: when the schedule was last paused and last enabled, with who did it.
- The columns that hold the implied position today (`nextRun`, `attempt`, `occurrence`, `runRequested`, `activeRun`, `holder`, `leaseExpiry`) are replaced by occurrence rows.

### 4.3 Per-domain settings

Stored with the domain design's exclusions, in a domain settings table:
- the maximum number of occurrences of one schedule that may run at the same time when `allowMultipleInstances` is set (default 3);
- the maximum number of past occurrences a resume may stage (section 8.2).

### 4.4 Static configuration settings

Set in the host's configuration (for example `SchedulerOptions`), and the same for every domain:
- the long-pause threshold, 7 days by default (section 8.2);
- the retention period of concluded occurrences and of run records (section 12).

### 4.5 Run history

The `scheduleRun` table stays. A claim inserts a run record; the report completes it. The report is therefore written both to the occurrence (`lastReport`) and to its run record.

## 5. Creating occurrences

There is at most one future occurrence per schedule at any time. Several past, live occurrences can exist: a backlog staged on resume, kept occurrences, or a manual one.

The next occurrence is created only when **no future occurrence of the schedule exists**. That guard is what stops two chains of occurrences from forming. The rules:

1. **At registration,** unless the schedule is created disabled: one occurrence at the recurrence's first time (or at the chosen first run time, issue #17). It is PAUSED if the schedule is created paused, otherwise PENDING.
2. **At a conclusion** (COMPLETED or FAILED), unless the schedule is disabled or deleted:
   - **When:** for `allowMultipleInstances` off, at the conclusion; for `allowMultipleInstances` on, at the first claim instead (rule 3).
   - **Its scheduled time:** for RUN_ALL, the occurrence after the concluded occurrence's scheduled time, which may be in the past, so a backlog is worked through one occurrence at a time. For FIRE_ONCE and SKIP, the first occurrence after now.
   - **Its status:** PAUSED if the schedule is paused, otherwise PENDING.
3. **At the first claim of an occurrence,** when the schedule allows multiple instances. A retry, a re-take or a claim after a put-back is not a first claim.
4. **At a cancellation,** when the schedule is not disabled. No action cancels an occurrence directly today, but the rule stands.
5. **At an enable** (section 8.4), **after a definition update** (section 8.6), and **as part of staging on resume** (section 8.2).

The recurrence's `NotBefore` and `NotAfter` decide the scheduled time and whether an occurrence is created at all: none before `NotBefore`, and none after `NotAfter`, at which point the schedule is finished.

## 6. The claim

The claim follows the domain design (`docs/design/domain-partitioned-claims.md`): a dedicated claim takes work from its named domain; a shared claim takes it from the next domain in the rotation for its job type. Within the chosen domain, the claim considers, oldest due first and with `for update skip locked` (amended by issue #26, `docs/DECISIONS.md` D34: the candidate read joins the occurrence to its schedule and locks both rows, `for update of o, s skip locked`, skipping a candidate when either is held; when that finds nothing in the domain, one read that waits for the schedule's row alone is the claim's last resort):

1. **A PENDING occurrence whose due time has passed.** If it has never been claimed and it is later than the misfire threshold, it is first classified by the misfire policy (section 9). A late occurrence under SKIP is marked SKIPPED and the next occurrence is created; under FIRE_ONCE, the latest of several late occurrences runs and the others are marked SKIPPED. An occurrence that has been claimed before (a retry, or one put back by rule 2) is never classified as a misfire: its work has already started.
2. **An IN PROGRESS occurrence is checked against its lease expiry and its holder.**
   - **Held by the claiming worker** (the same claimant and worker number, after a restart; D20): the worker re-takes it at once, even while the lease is still live. This is a claim like any other (see below).
   - **Lease lapsed:** its worker is taken to have crashed, and the occurrence is put back to PENDING, due now, for re-circulation. It is then claimed like any other PENDING occurrence, by this claim or a later one.
   - **Held by another worker with a live lease:** left alone.
3. **A PAUSING or CANCELLING occurrence whose lease has lapsed, or that the claiming worker holds,** is not put back or re-taken. Its run is over (its worker crashed, or restarted and is claiming again), and no report will come, so it is finished instead: a PAUSING occurrence becomes PAUSED and a CANCELLING occurrence becomes CANCELLED.

Rules 2 and 3 are applied when the claim reaches the occurrence's domain and job type in the rotation.

When a claim succeeds:
- the occurrence's status becomes IN PROGRESS;
- its holder, claim time and lease expiry are recorded, and the lease is renewed by the worker's heartbeat as it is today;
- its attempt count is incremented, so a run whose worker crashed also uses an attempt when it is claimed again, and a handler that keeps crashing its worker runs out of attempts;
- its last report is cleared;
- a run record is inserted.

**Instances.** With `allowMultipleInstances` off, an occurrence is not claimed while another occurrence of the same schedule is IN PROGRESS, PAUSING or CANCELLING. With it on, at most the domain's limit (default 3) run at the same time; occurrences that are PAUSING or CANCELLING count, because they are still running.

## 7. The report

The report is written to the occurrence and completes its run record. What happens next depends on the occurrence's status and the result:

| Status at report | Success | Failure, attempts left | Failure, no attempt left |
|---|---|---|---|
| IN PROGRESS | COMPLETED (conclusion) | PENDING, due now + backoff | FAILED (conclusion) |
| PAUSING | COMPLETED (conclusion) | PAUSED | PAUSED |
| CANCELLING | COMPLETED (conclusion) | CANCELLED | CANCELLED |

A report for an occurrence the worker no longer holds is refused, as today.

## 8. Management actions

Every action below locks the schedule row first, then decides and writes, whatever the caller: several scheduler and coordinator instances can share one store, and one process serves many requests at once. The unique key on `(schedule, scheduledFor)` guards against duplicates, but not against decisions made on stale state.

### 8.1 Pause

- If the schedule is not disabled: every PENDING occurrence becomes PAUSED.
- Whether or not the schedule is disabled: every IN PROGRESS occurrence becomes PAUSING.
- A CANCELLING occurrence stays CANCELLING.

### 8.2 Resume

Only when the schedule is not disabled; while disabled, a resume only clears the paused flag.

1. Every PAUSING occurrence becomes IN PROGRESS again.
2. The occurrences missed during the pause are staged: the recurrence's occurrences after the latest existing occurrence (the largest scheduled time) up to now.
   - **For RUN_ALL after a pause longer than the long-pause threshold** (7 days by default, section 4.4), the caller must give the number of missed occurrences to stage, and the most recent ones are staged. The number may not exceed the domain's configured maximum. A resume after a longer pause without a number is refused with 400 (Bad Request), and the response states the reason.
3. The staged occurrences are classified **together with** the occurrences that were PAUSED since the schedule was last paused, by the misfire policy (section 9).
4. The staged occurrences are inserted.

### 8.3 Disable

The caller chooses to **cancel** (the default) or **keep** the schedule's pending work.

- **Cancel:**
  - every PENDING or PAUSED occurrence becomes CANCELLED;
  - every IN PROGRESS occurrence becomes CANCELLING;
  - every PAUSING occurrence becomes CANCELLING.
- **Keep:** only future occurrences become CANCELLED; earlier ones stay as they are.
  - A kept PENDING occurrence stays claimable while the schedule is disabled. When it concludes, no next occurrence is created, because the schedule is disabled (section 5).

### 8.4 Enable

- Future occurrences become PENDING, or PAUSED if the schedule is paused.
- If no future occurrence was updated, a new occurrence is created from the recurrence, PENDING or PAUSED in the same way.
- If the schedule is not paused, every CANCELLING occurrence becomes IN PROGRESS again.

### 8.5 Run now

- Refused while the schedule is disabled or paused.
- Otherwise it creates a MANUAL occurrence, PENDING and due now, to be claimed. The instance rules of section 6 apply to it, and the rules of section 5 apply after it concludes.

### 8.6 Definition update

- **When the recurrence changed** (any of its fields, the window included), all future occurrences are deleted: they conflict with the new definition, so they should never have existed. The next occurrence is then created as for a new schedule, observing the disabled and paused flags.
- **When the recurrence is unchanged**, the occurrences are kept (amended in stage 1: recreating them would move an interval schedule's next run to now plus the interval on any edit, a payload change for instance).
- Past live occurrences (for example a staged RUN_ALL backlog) and running ones are kept. They run with the new definition, because the job type, payload and timeout are read from the schedule at claim.

### 8.7 Delete

- The schedule is marked as deleted, never removed. A deleted schedule can still be read by its identifier, but it does not appear in any list.
- Every IN PROGRESS or PAUSING occurrence becomes CANCELLING. After its report it becomes COMPLETED on success, otherwise CANCELLED.
- Every PENDING or PAUSED occurrence becomes CANCELLED.
- No occurrence is created for a deleted schedule again.

## 9. Misfire classification

Used at the claim for late PENDING occurrences, and at resume for the staged and the previously PAUSED occurrences.

- **Not late:** an occurrence still in the future, or late by no more than the misfire threshold, is PENDING under every policy.
- **Late, RUN_ALL:** every late occurrence is PENDING.
- **Late, FIRE_ONCE:** the latest late occurrence is PENDING; the earlier ones are SKIPPED.
- **Late, SKIP:** every late occurrence is SKIPPED, and the next occurrence after now is created PENDING.

## 10. State changes in one table

| Status \ action | Pause | Resume (not disabled) | Disable (cancel) | Enable (not paused) | Delete |
|---|---|---|---|---|---|
| PENDING | PAUSED (if not disabled) | — | CANCELLED | — | CANCELLED |
| PAUSED | — | classified (section 9) | CANCELLED | — | CANCELLED |
| IN PROGRESS | PAUSING | — | CANCELLING | — | CANCELLING |
| PAUSING | — | IN PROGRESS | CANCELLING | — | CANCELLING |
| CANCELLING | stays CANCELLING | — | — | IN PROGRESS | — |

Disable with keep cancels only future occurrences. Terminal statuses never change.

## 11. Contract changes

- The worker contract identifies the claim by the run record, as today; `ScheduledJobContext` gains the occurrence's identifier. `(Schedule, ScheduledFor)` stays the idempotency key.
- `ScheduleInfo` shows the schedule's occurrences (or its live ones) instead of `NextRun`, `Attempt` and `RunRequested`.
- New parameters: disable's cancel or keep choice; resume's number of occurrences to stage; `allowMultipleInstances` on the definition.
- New per-domain settings and their management (section 4.3).
- These are breaking changes; the packages are unreleased.

## 12. Retention

Concluded occurrences (COMPLETED, FAILED, CANCELLED, SKIPPED) and run records are removed once they are older than the retention period, a static configuration setting (section 4.4). Live occurrences are never removed.

Open points for the design pass:
1. **What removes them:** a periodic task in the scheduler host, or a step of the claim pass.
2. **What "older than" measures:** the time the occurrence concluded, or its scheduled time.

## 13. Consequences of the decisions

- **A restarted worker re-takes its own occurrence at once,** as today (D20): an IN PROGRESS occurrence held by the same claimant and worker number is claimed again without waiting for its lease to lapse. Its PAUSING or CANCELLING occurrence is finished instead, because the schedule no longer wants it run.
- **A re-taken or put-back occurrence is a new claim.** Its attempt count goes up, its last report is cleared, and a new run record is inserted; the interrupted run's record stays unfinished in the history. So a worker that keeps crashing while running the same handler uses up the occurrence's attempts, then the occurrence is FAILED.

## 14. Related work

- **The domain design** (`docs/design/domain-partitioned-claims.md`): its rotation, exclusions and grants apply to occurrence rows. The claim reads the `occurrence` table instead of the `schedule` table, which replaces today's four-branch union with one indexed read.
- **Issue #17** (registration state, enable and disable): covered by sections 5 and 8.
- **Issue #52** (keeping owed work across a disable): covered by section 8.3.
- **Issue #26** (claims returning no job while due work remains): the domain design's "try the next domain" and the `skip locked` read cover it.

## 15. Resolutions made in stage 1

Decided while implementing stage 1 (issue #53; `docs/DECISIONS.md` D30):

- **Attempts are one-based:** the attempt count is the number of claims; an attempt is left while it is below `MaximumAttempts`. `ScheduleRun.Attempt` and `ScheduledJobContext.Attempt` carry the same count.
- **A claim with no attempt left fails the occurrence** (a conclusion): a put-back after a lapse with none left, or any claim beyond the limit. The one exception: the worker that holds an occurrence may re-take it once at the limit, so it can replay an unrecorded success or report a failure.
- **Interrupted runs are finished as `ABORTED`** when their occurrence is re-taken, put back or released, so a run record without a finish time is always one still running.
- **Releasing a claim on shutdown** (the worker's abandonment) returns the occurrence to PENDING, due now, and gives the attempt back.
- **A MANUAL occurrence is outside the recurrence:** its conclusion creates no next occurrence (continuing from its time would start a second chain and shift an interval's grid), and it is never classified as a misfire. It has no claim priority. Run now is refused while the schedule is paused or while another MANUAL occurrence is PENDING, and accepted while a run is in progress.
- **"Future"** means a scheduled time later than now.
- **The run trigger:** a first claim carries the occurrence's trigger (MISFIRE when late under FIRE_ONCE or RUN_ALL); every later claim carries RETRY.
- **Locks:** the schedule row is locked before any occurrence row. The claim locks its candidate occurrence and then the schedule with `skip locked`, so it never waits; renewal locks only the occurrence (heartbeats never contend with the schedule's other transitions); release and report lock the schedule, then the occurrence. (Amended by issue #26, `docs/DECISIONS.md` D34: the claim now locks the schedule first as well, through its candidate read, which locks the occurrence's row and its schedule's row and skips a candidate when another unit holds either, and returns the occurrence current. When a skipping read finds nothing in the domain, one read that waits for the schedule row alone is its last resort; only after that read is the occurrence read again, under its lock, since the wait can leave it stale.)
- **The claim's stage-1 domain** is the domain of the oldest claimable work, the caller's own claims first, until the rotation of the domain design. A domain that yields no job is left for the next one within the same claim. (Superseded by issue #54, `docs/DECISIONS.md` D33: a dedicated claim works in its own domain, and a shared claim tries its own held domains, then the domains in a rotation from a cursor; a domain that yields no job is still left for the next.)
- **The guard against two chains** (section 5) is stronger than "no future occurrence exists": nothing is created while another live non-MANUAL occurrence exists, future or past, and the next occurrence follows the chain's latest scheduled time, concluded occurrences included. Otherwise, after a recurrence change, an old occurrence concluding once the new recurrence's first was due (or concluded) would continue the old chain onto times the schedule already had.
- **"Claimed before"** means the occurrence has a last run: a release gives the attempt back, so the attempt count cannot tell.
- **A changed job type** is copied onto the live occurrences only; concluded ones keep the job type they ran under. (Amended in section 17: also onto the future CANCELLED occurrences an enable revives.)
- **An aborted run** (re-take, put-back, release) updates the schedule's last-run summary like any finished run.
- **In stage 1, a paused schedule's occurrences stay PENDING** and the claim leaves them by reading the schedule's flag; the PAUSED and PAUSING statuses come with stage 2. (Superseded by stage 2, section 16: the claim no longer reads the flags.)

## 16. Resolutions made in stage 2

Decided while designing and implementing stage 2 (issue #53; `docs/DECISIONS.md` D31). Where they differ from sections 8 and 10, they apply.

- **Invariants instead of flag checks.** The management actions keep the statuses in step with the schedule's flags: paused ⇒ no PENDING or IN_PROGRESS; not paused ⇒ no PAUSED or PAUSING; enabled and not deleted ⇒ no CANCELLING (a delete leaves the enabled flag as it was); deleted ⇒ nothing live but CANCELLING; disabled with cancel ⇒ no PENDING or PAUSED; disabled with keep ⇒ no live future occurrence. The claim therefore reads the occurrence table alone (section 3's intent), and never the schedule's flags.
- **Pause always pauses** (section 8.1 said "if not disabled"): work kept by a disable becomes PAUSED too, so "paused" means one thing.
- **Resume always releases**, even while disabled (section 8.2 said a resume while disabled only clears the flag): otherwise a PAUSED occurrence kept by a disable is stranded, and as the head of the recurrence's chain it would also block the creation of the next occurrence. While disabled, nothing is inserted and no count is needed.
- **Resume inserts nothing under FIRE_ONCE and SKIP** (section 8.2 staged every missed occurrence): the claim's misfire classification (section 9) already does what classification at resume would: FIRE_ONCE runs the late head once and continues after now, SKIP skips it and continues after now. Under RUN_ALL the missed occurrences are inserted, PENDING with trigger MISFIRE. The pause's length is the resume's time less the time it began (`LastPaused`). A count is needed past the long-pause threshold (7 days) and also when more were missed than `SchedulerOptions.MaximumResumeOccurrences` (1,000), which stands in for the per-domain setting until stage 3. (Superseded by stage 3, section 17: the cap is the domain's setting, and that option is removed.)
  - **The missed occurrences** are, oldest first, the paused occurrences of the recurrence never claimed and scheduled at or before now (normally the one head), then the recurrence's times after the latest existing occurrence up to now.
  - **The count** is how many of them run, most recent first. A head the count does not reach is SKIPPED, with a SKIPPED run recorded as the claim records a misfire skip; a time it does not reach is not inserted. A head claimed before always runs and does not use up the count; a head scheduled after now was never missed and is never skipped.
  - **A count is needed** past the long-pause threshold when anything was missed, and whenever more were missed than the cap. A count given when nothing was missed is ignored.
  - Example: a weekly schedule at 09:00, paused on 6 December with its head on 7 December. Resumed on 15 December, `occurrences=1` runs 14 December only and `occurrences=2` runs 7 and 14 December. Resumed on 14 December at 08:00, `occurrences=1` runs 7 December.
- **Enable** (section 8.4, as the user intended it): the future occurrences a disable cancelled and that were never claimed (CANCELLED, no run) become PENDING again, or PAUSED while paused. This is the one exception to "a terminal status never changes": such an occurrence ran nothing, and a disable followed soon by an enable should not lose it. One whose time has passed stays CANCELLED, so the disabled period is skipped. Example: an hourly schedule disabled at 10:30 and enabled at 10:40 runs 11:00; enabled at 11:30, it leaves 11:00 CANCELLED and creates 12:00. Enable creates an occurrence only when it revived none and no live occurrence of the recurrence exists: the next one after both the latest occurrence and now, on the recurrence's grid, PAUSED while paused. While paused, CANCELLING becomes PAUSING (the table only covered "not paused").
- **A recurrence change** deletes every future occurrence never claimed, whatever its status, a CANCELLED one included: an enable must not revive an occurrence of the old recurrence, and the new recurrence's occurrence at the same time would break the unique (schedule, scheduledFor) key.
- **RUN_ALL after an enable:** the chain never steps to a time at or before the schedule's last enable (`LastEnabled`), so an occurrence a disable kept that concludes after the enable does not backfill the disabled period.
- **A second disable does nothing**, whatever its `keep` (user decision): work left by a disable with keep can then be cancelled only by a delete.
- **Release on shutdown** depends on the status: PAUSING becomes PAUSED and CANCELLING becomes CANCELLED (the attempt given back, the run ABORTED).
- **A PAUSING occurrence's failure** waits as PAUSED, due after its backoff when an attempt is left; with none left it fails at its first claim after resume.
- **Soft delete** (section 8.7): the mark records who and when. Every other action on a deleted schedule is refused (409); a second delete does nothing.
- **Registration** (issue #17): a disabled schedule with a first run time is refused, since it would have nowhere to wait.
- **Rule 4** (create on cancellation while not disabled) cannot fire in stage 2: only a disable or a delete cancels.


## 17. Resolutions made in stage 3

Decided while designing and implementing stage 3 (issue #53; `docs/DECISIONS.md` D32): several instances of one schedule, the per-domain settings, and retention. Where they differ from sections 4, 5, 6 and 12, they apply.

### Several instances

- **One rule decides who holds the chain** (`OccurrenceRules.HoldsChain`). An occurrence holds the schedule's chain when it is live, not MANUAL, and either the schedule runs one instance at a time (then in any live status, running included) or it allows multiple instances and the occurrence was never claimed. While an occurrence holds the chain, nothing creates the chain's next occurrence. The conclusion (section 5, rule 2), enable, resume and the definition update all ask this one rule.
- **The invariant:** a next occurrence is created only by a transition after which nothing holds the chain, and always after the chain's latest scheduled time (section 15).
- **Rule 3, the first claim:** with `allowMultipleInstances` on, the first claim of an occurrence of the recurrence moves the chain on (the claim's decision says so: `ClaimDecision.AdvancesChain`), through the same creation step a conclusion uses. Under RUN_ALL a backlog is therefore worked through concurrently, one occurrence per first claim. A retry, a re-take, a claim after a put-back and a MANUAL occurrence advance nothing.
- **The instance limit** (section 6, "Instances"): an occurrence is not started while as many other occurrences of its schedule run (IN_PROGRESS, PAUSING or CANCELLING, MANUAL ones included) as the limit: 1 with the flag off, the domain's `maximumInstances` with it on. A lowered limit stops no run: it only refuses new starts until fewer run than the limit.
- **Toggling the flag:** turned on by a definition update while the current occurrence runs, the chain moves on at once (nothing holds it any more), so the next occurrence may start beside the running one rather than only after it. Turned off, nothing is created: the next occurrence, if one exists, waits until no run is left, and no run is stopped.
- **The copy and the pre-filter:** the occurrence carries a copy of the flag (`occurrence.allowMultipleInstances`), as it carries `domain` and `jobType`. A definition update rewrites both copies on every occurrence that can become live: the live ones, and the future, never-claimed CANCELLED ones an enable revives. Otherwise a revived occurrence would carry the old job type, the new job type's workers would never read it, and the chain would stall behind it. The claim's two reads (the domain choice and the due read) both count the running siblings of a multi-instance occurrence against its domain's limit, read in the same statement from `domainSettings` (the default when the domain stored none). So the SQL mirrors the rule exactly, and a domain whose due work is all at its limit is never chosen, where it would only cost the claim a candidate. The rule in C# stays the authority.

### Per-domain settings (section 4.3)

- **The table** `domainSettings( domain, maximumInstances, maximumResumeOccurrences, lastUpdate )`. A null column, or a missing row, means the default. (Amended by issue #54: the exclusions of the domain design live in a table of their own, `domainExclusion`, one row per exclusion, because a domain has any number of them, each of one job type or of every job type; `docs/DECISIONS.md` D33.)
- **The defaults are constants** of the `DomainSettings` model, 3 instances and 1,000 resume occurrences, rather than host options: every host sharing a store must agree on them, as on the one clock. The host option `SchedulerOptions.MaximumResumeOccurrences` is removed; the long-pause threshold stays a host option (section 4.4).
- **Bounds:** maximum instances from 1 to 100; resume occurrences from 1 to 100,000.
- **Management:** a separate administration facade (`ISchedulingAdministration`), with its own security operations (`GET_DOMAIN_SETTINGS`, `SET_DOMAIN_SETTINGS`) on an object type of its own (`SCHEDULING_DOMAIN`) qualified by the domain, its own endpoints and its own client. A domain's settings belong to its operators, so there is no owner rule.
- **Reads:** the claim and the management actions read the domain's settings once per unit, as a plain read, never locked: an administrator's write neither blocks a claim nor waits for one.

### Retention (section 12)

- **Open point 1, what removes them:** an opt-in hosted service in the scheduler host (`AddScheduleRetention`), sweeping on an interval, plus the method it calls (`IScheduleRetention.RemoveExpiredAsync`), which a host may call itself. In-process only: no route and no security operation. Not a step of the claim, which must stay short.
- **Open point 2, what "older than" measures:** the time the occurrence ended, recorded in a new column, `occurrence.ended`, when it enters a terminal status (COMPLETED, FAILED, CANCELLED or SKIPPED). The scheduled time would remove a long-retried or long-running occurrence soon after it ended, and keep a long-cancelled future one. Enable's revival of a CANCELLED occurrence clears it.
- **The retention period** (30 days by default, at least 1 day) is a host option (`ScheduleRetentionOptions.RetentionPeriod`), as section 4.4 says.
- **Never removed:** a live occurrence; the chain's latest non-MANUAL occurrence, however old, because every occurrence the schedule creates follows it (a conclusion, a RUN_ALL resume, an enable), and removing it would let the chain re-create, and run again, a scheduled time the schedule already had; a future CANCELLED occurrence never claimed, which an enable revives; the schedule's `lastRun` summary, which lives on the schedule row.
- **Run records** are removed with their occurrence, not separately: a run never outlives its occurrence.
- **Units:** one sweep pages through the schedules that have ended occurrences older than the cutoff, and removes them per schedule in batches of 500. Each batch is decided first on a plain read, and only when that read finds something removable does a unit lock the schedule and decide again (lock, decide, write; `RetentionRules` decides), so a schedule whose old rows are all kept is never locked, and none is held for long. The rows a batch keeps are left out of the next batch, so kept rows never hide removable ones behind them. One schedule's failure is logged and the sweep moves on to the next schedule.

### Amendment to section 4.2: deleted schedules are removed after their own retention period

Section 4.2 said a deleted schedule "is never removed from the database". Stage 3 amends it: a deleted schedule is kept, readable with its runs, for its own retention period (`ScheduleRetentionOptions.DeletedScheduleRetentionPeriod`, 90 days by default, at least 1 day, counted from the delete). Once it has passed and nothing of the schedule is live (a run still finishing as CANCELLING keeps it until that run ends), retention removes the schedule row with all its occurrences and runs. The decision is made under the schedule's lock, on the deleted mark's timestamp and the live occurrences read under it.
