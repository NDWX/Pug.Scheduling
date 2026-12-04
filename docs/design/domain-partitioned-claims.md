# Design: claims partitioned by domain

Status: draft for discussion. Not implemented. Agreed in conversation on 2026-11-30. Written before occurrences became rows (issue #53, `docs/DECISIONS.md` D30): where it speaks of due schedules, retries, run-now requests and adoptable runs, read the claimable occurrences (due PENDING ones, and IN_PROGRESS ones the caller holds or whose lease lapsed). Stage 1 of #53 already claims one domain at a time, moving to the next domain when one yields no job; the rotation replaces its choice of domain.

## 1. Why

A schedule belongs to a **domain**, which in practice is a tenant. Today the execution coordinator ignores domains when it hands out work. Every claim, from every coordinator instance, reads the same short list of candidates: the first `ClaimCandidates` due schedules (10 by default) across all domains, ordered by next run time. The only filter is a worker group's optional job type.

That causes three problems this design addresses.

- **Contention.** All coordinators compete for the same few schedule rows, even when the work belongs to different tenants and never overlaps. This is part of issue #26, where claims return no job although due schedules remain.
- **Fairness.** One tenant with a large backlog takes every claim until its backlog is cleared, so another tenant's on-time run waits behind it.
- **Isolation.** A tenant cannot have workers of its own. Some tenants will run their own worker hosts, so the coordinator must also make sure that such a host can only claim its own tenant's work.

## 2. Terms

- **Domain:** the `ScheduleDefinition.Domain` of a schedule; one tenant.
- **Worker group:** the workers created by one `AddSchedulingWorkers( options )` call in a worker host. They share one `WorkerOptions`, so they share one claimant (the identity that coordinator grants are given to), one job-type filter and one coordinator. Each worker in a group claims one job at a time.
- **Dedicated claim:** a claim that names a domain. It is made by a **dedicated worker group**, one configured with a domain.
- **Shared claim:** a claim that names no domain. It is made by a **shared worker group**, one configured without a domain. The coordinator chooses the domain for it.
- **Rotation:** the order in which the coordinator offers domains to shared claims, one domain per claim, in turn.

## 3. Overview

- A worker group either names one domain or names none. There are no lists of domains and no exclusions on the worker side.
- **A dedicated claim** takes work only from its named domain. It does not read or move any rotation cursor.
- **A shared claim** is given work from the next domain in the rotation that has work due, that is not excluded for the work's job type, and that the caller is allowed to claim in.
- **Exclusions** are stored in the database. An exclusion says that shared claims leave a domain's work of a given job type, or of every job type, to that domain's dedicated workers.
- **Grants** are checked for every claim. `CLAIM_JOBS`, and the other coordinator operations, are qualified by the domain as well as by the claimant.
- **Within the chosen domain,** the claim reads its candidates with `for update skip locked`, so coordinators that land on the same domain skip each other's locked rows instead of competing for them (the remaining fix from issue #26).

## 4. The claim contract

- `JobRunClaimRequest` and `IExecutionCoordinator.ClaimDueJobAsync` gain one optional `Domain`. Null means a shared claim.
- `WorkerOptions` gains one optional `Domain`. A worker host that gives several tenants dedicated workers configures one worker group per domain.
- `WorkerInfo` shows the group's `Domain`, so the workers API makes a group's role visible.
- The routes and `ExecutionCoordinatorClient` carry the new field.

Out of scope for the first version: a single worker group that serves several named domains by rotating them itself and sending one domain per claim. The contract above allows it to be added later without change.

## 5. The rotation cursor

### 5.1 One cursor per job type, kept by the coordinator

- The coordinator keeps one rotation cursor for each job-type filter that shared claims use, including one for "any job type".
- A cursor holds only **the last domain it served**: one string. It does not hold a list of domains.
- Cursors live in the coordinator's memory. Each coordinator instance has its own cursors. Rotation is fair on each instance; across several instances it is fair only approximately, which is acceptable at the current scale.
- Why per job type: two shared groups with different job types (for example one claims only `REPORT`, the other only `EMAIL`) would otherwise keep moving one shared cursor, and one group's claims could repeatedly send the other back to the same domain.

### 5.2 How the domains in the rotation are found

If occurrences become rows (`docs/design/occurrences.md`), everything below reads the `occurrence` table instead of the `schedule` table: "claimable work" is a PENDING occurrence that is due, an IN PROGRESS occurrence whose lease has lapsed, or a lapsed PAUSING or CANCELLING occurrence to finish. The rotation itself is unchanged.

The cursor needs no population and no maintenance. On each shared claim, the coordinator reads from the store which domains have claimable work for this claim, using the same conditions as the claim itself:
- schedules that are due;
- pending retries that are due;
- pending run-now requests;
- held runs that can be adopted (a lapsed lease, or one this caller holds).

The domains with such work, minus the work excluded for its job type (section 6), are the rotation for this claim. As a result:
- a new tenant joins the rotation as soon as its first schedule is due;
- a tenant whose schedules are all deleted simply stops appearing;
- a cursor whose domain no longer appears still works, because "the first domain after it" is still defined.

The current requirement is a low number of tenants, so this read is cheap. ~~An index on `(domain, nextRun)` serves it~~ (superseded: occurrences are rows since issue #53 stage 1, and the claim reads the `occurrence` table through partial indexes on PENDING `(domain, dueAt)` and `(domain, jobType, dueAt)` and on IN_PROGRESS `(domain)`; `docs/DECISIONS.md` D30). The design pass must confirm the rotation query's plan on Postgres and SQLite.

### 5.3 Who moves the cursor

- Only shared claims read and move a cursor.
- Dedicated claims never read or move any cursor. A busy dedicated group therefore cannot disturb the shared rotation.

## 6. The exclusion list

### 6.1 What an exclusion means

An exclusion is a **domain plus a job type**, or a domain for every job type. It means: "shared claims do not take this domain's work of this job type". Usually a dedicated worker group serves that work.

- **It affects only shared claims.** A dedicated claim ignores exclusions, which is how a dedicated group still gets its tenant's excluded work.
- **It is matched against each schedule's job type, not only against the domain.**
  - A shared group that claims only `REPORT` skips a domain whose `REPORT` work is excluded.
  - A shared group that claims any job type can still take that domain's other job types; only the excluded job type is left alone.
- **It is not a permission.** Adding an exclusion does not deny anyone, and removing one does not authorize anyone. Grants are checked separately (section 7).

Whether a tenant with dedicated workers also gets help from shared workers is therefore configurable: exclude the tenant's work to keep it to its dedicated workers, or leave it out of the list so that shared workers help when the dedicated ones are busy.

### 6.2 Storage

- A new table, for example `domainExclusion`, with:
  - `domain` (not null);
  - `jobType` (null meaning every job type);
  - an audit context, recording who added the exclusion and when, as an `ActionContext<Reference>` in JSON like the schedule's `registration`.
- A unique key on `(domain, jobType)`.
- A new schema version on both providers. The due-candidate query joins this table.

### 6.3 Management

- Operations to add, remove and list exclusions, each with its own security operation (names to be decided, for example `ADD_EXCLUSION`, `REMOVE_EXCLUSION`, `LIST_EXCLUSIONS`).
- They are administrative, not per schedule, so they belong either on the `IScheduler` facade or on a separate administration interface. To be decided in the design pass.
- HTTP routes and client methods to match.

### 6.4 Consistency between coordinators

The coordinator reads the exclusions inside each claim, which is cheap with few rows, so a change takes effect on every coordinator instance at once. Caching them briefly is possible later if the read shows up in measurements.

## 7. Grants

### 7.1 Domain-qualified coordinator operations

- `CLAIM_JOBS`, `RENEW_CLAIM`, `ABANDON_CLAIM` and `REPORT_COMPLETION` are qualified by the claimant, as today, **and by the domain**.
- For renew, abandon and report, the domain is the run's domain. A host therefore cannot act on another tenant's run even with a guessed run identifier.
- An in-process caller with no principal is still trusted, as today (D16).

### 7.2 Dedicated claims

A dedicated claim needs `CLAIM_JOBS` for its claimant in its named domain. Without it, the claim is refused (`NotAuthorized`, 403). The worker then reports the fault `CLAIM_REFUSED` and retries after `RefusedPollRetryInterval`, as it does today for a refused claim.

### 7.3 Shared claims

- Shared workers are expected to hold `CLAIM_JOBS` for **any** domain. How "any" is expressed (a wildcard qualifier, or a grant with no domain qualifier) is up to the host's security provider. The coordinator asks, per domain, whether the caller may claim there.
- **A domain the caller may not claim in is skipped.** It misses its turn, and the claim moves on to the next domain in the rotation and takes that domain's work. The cursor moves past the skipped domain as usual, so the next claim does not land on it again at once.
- **The misconfiguration is logged at Error,** naming the claimant, the domain and the missing grant. It is logged once per claimant and domain until the grant is fixed, so a busy shared group does not flood the log. (To confirm: once per claimant and domain, or on every claim.)
- **The claim is refused (`CLAIM_REFUSED`) only when the caller may claim in no domain at all.**

## 8. The claim, step by step

### 8.1 A dedicated claim (names domain D)

1. Check `CLAIM_JOBS` for the claimant in domain D; refuse the claim if it is not granted.
2. Read domain D's candidates (due schedules, due retries, run-now requests, adoptable runs) matching the job-type filter, oldest first, with `for update skip locked`.
3. Lock, decide and claim the first candidate that still qualifies, as stage 1 of issue #53 does (`ClaimRules.Decide`, then the transition).
4. Return the job, or nothing when domain D has no claimable work.

Exclusions and cursors are not involved.

### 8.2 A shared claim (names no domain)

1. Read the domains that have claimable work matching the claim's job-type filter, excluding work that an exclusion covers for its job type.
2. Order them, starting with the first domain after the cursor for this job-type filter, wrapping around.
3. For each domain in that order:
   1. Check `CLAIM_JOBS` for the claimant in that domain. If it is not granted, log the misconfiguration (section 7.3) and continue with the next domain.
   2. Read that domain's non-excluded candidates, oldest first, with `for update skip locked`.
   3. Lock, decide and claim the first candidate that still qualifies.
   4. If a job was claimed, set the cursor to this domain and return the job.
   5. If none qualified (for example a peer took the last one a moment earlier), continue with the next domain.
4. If every domain was tried without a claim, return nothing. If every domain was refused for lack of a grant, refuse the claim.

Trying the next domain within the same claim, instead of returning nothing, is what prevents a claim from returning no job while due work remains elsewhere (issue #26).

### 8.3 Adoption, retries and run-now requests

They follow the same rules as due schedules: a dedicated claim takes them only from its domain; a shared claim takes them through the rotation, subject to exclusions and grants. A worker that restarts with the same claimant and number still re-takes its own held runs, but only through a claim that can reach that run's domain.

## 9. Changes in behaviour

- **Order of work.** "The oldest due schedule first" becomes "the oldest due schedule first within a domain, with domains in turn". A late schedule waits at most one turn of the other domains that have work due.
- **Excluded work** is claimed only by dedicated claims for its domain. If a tenant's work is excluded and it has no dedicated worker group, that work is never claimed. The exclusion management operations should make this visible (for example by listing exclusions together with whether a dedicated group recently claimed from that domain), or the docs must warn about it.
- **A missing grant** for one domain no longer stops a shared group; that domain alone misses its turns and an Error is logged.

## 10. Storage summary

- ~~`schedule`: an index on `(domain, nextRun)` with the same "due" conditions as today's due indexes, plus whatever the design pass finds the retry, run-now and adoption branches need per domain.~~ Superseded by the `occurrence` table's indexes (issue #53 stage 1, D30); the stage-1 claim already works one domain at a time, choosing the domain of the oldest claimable work, which the rotation replaces.
- `domainExclusion`: new table (section 6.2).
- No change to `scheduleRun`.

## 11. Contract summary

- `IExecutionCoordinator.ClaimDueJobAsync( claimant, worker, jobType, domain )`.
- `JobRunClaimRequest.Domain`.
- `WorkerOptions.Domain` and `WorkerInfo.Domain`.
- Coordinator grants qualified by domain (section 7.1).
- Exclusion management operations, security operations, routes and client methods (section 6.3).
- These are breaking changes; the packages are unreleased.

## 12. Points for the design pass

1. **"Any domain" grants.** Confirm how Pug.Application.Security and the host's `ISecurityManager` express a grant for any domain, and how a denial for one domain combines with it.
2. **The rotation query.** Confirm one efficient query, on both providers, for "the domains with claimable, non-excluded work for this job-type filter", and check its plans with `EXPLAIN`.
3. **Where exclusion management lives** (the `IScheduler` facade or a separate administration interface), and the names of its security operations.
4. **The Error log for a missing grant:** once per claimant and domain, or on every claim.
5. **Excluded work with no dedicated group** (section 9): how to make it visible.
6. **Several coordinator instances.** Rotation fairness is per instance. Confirm that is acceptable, or keep the alternative of a stored "last served" time per domain in reserve.

## 13. Related work

- **Issue #26** (claims return no job while due schedules remain): this design covers contention between tenants and the "try the next domain" fallback. Issue #26 keeps the `for update skip locked` read of the candidates within a domain.
- **The occurrence design** (`docs/design/occurrences.md`, issue #53): occurrences become rows, so the claim reads the `occurrence` table, and the domain filter, exclusions, grants and rotation apply to it, with an index on `(domain, status, dueAt)`. That work comes first, and this design (issue #54) builds on it.
- **Issue #52** (keeping owed work across a disable): independent of this design.
