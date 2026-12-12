# The claim's measurement harness

This console program measures the execution coordinator's claim under many simultaneous claims. It repeats the method of issue #14 (pull request #25). It produced the measurement of issue #54 (`docs/DECISIONS.md`, D33) and that of issue #26 (D34).

It is part of `Pug.Scheduling.slnx`, so the build gate keeps it compiling against the current API. It is neither packed nor run by the tests.

## What it does

- It starts Postgres 17 in Testcontainers and migrates a fresh database for each run, using the Postgres provider's schema scripts.
- It fills the domains of the variant's workload (below).
- It starts N execution coordinators at once, on the database clock. Each one makes claims back to back, every claim with a worker number of its own. The claims are shared claims, except in the `single-dedicated` variant. Claimed runs are left active, so no claim re-takes its own work and the claim is the only read that takes locks.
- A run ends when every claimable occurrence is claimed, or when a coordinator receives 20 empty claims in a row.
- Each printed row is the median of the runs.

The variants:

| Variant | Workload | Claims |
|---|---|---|
| `plain` | 20 domains: `tenant-00` holds a backlog of 2,000 occurrences due 2 hours earlier, one per schedule; each of the 19 other domains holds 5 occurrences due 1 minute earlier | shared |
| `excluded` | as `plain`, with `tenant-07` excluded from shared claims | shared |
| `ungranted` | as `plain`, with the claimant not granted `tenant-07` | shared |
| `single` | `tenant-00` alone, with its 2,000 occurrences, one per schedule | shared |
| `single-dedicated` | as `single` | dedicated claims of `tenant-00` |
| `clustered` | `tenant-00` alone, with 100 schedules that allow multiple instances, each with 20 occurrences due at adjacent times 2 hours earlier; the domain's `maximumInstances` is set to 20, so all 20 occurrences of a schedule may run at once | shared |

The `clustered` workload reproduces the case of issue #26: concurrent claims reach the occurrences of one schedule together, so a claim often finds that schedule's row held by a peer's claim. Since issue #26's rework, the claim's skipping candidate read locks the occurrence's row and its schedule's row and skips a candidate when either is held, so a held schedule costs the claim none of its examinations; when skipping finds nothing in a domain, the claim reads once more, waiting for the schedule's row only (its last resort there).

## Output columns

| Column | Meaning |
|---|---|
| claims/s | claims handed out per second, up to the last claim |
| p50 / p95 claim ms | the median and 95th-percentile latency of a claim, empty claims included |
| empty claims before the last | claims that returned no job while claimable work remained |
| empties at all | every claim that returned no job |
| largest unclaimed at an empty claim / bound N − 1 | the most occurrences still unclaimed when an empty claim returned, set against N − 1, the number of peers. A value at most N − 1 is consistent with every remaining occurrence being claimed by a peer at that moment. The figure has two kinds of slack (see below the table) |
| largest schedules with unclaimed work at an empty claim / bound N − 1 | the most schedules with an unclaimed occurrence when an empty claim returned, set against N − 1. A claim skips every occurrence of a schedule whose row another unit holds (issue #26), so where a schedule has several occurrences (`clustered`) this, not the occurrence count, is the figure N − 1 peers bound: an empty claim while work remains is expected only when every schedule with work left was held by a peer's claim, and the claim's last-resort wait in the domain then found its candidate taken. Where each schedule has one occurrence, it equals the previous column. The same two kinds of slack apply |
| first empty claim at % of the run | when the first empty claim made while work remained returned, as a percentage of the run (up to its last claim); `-` when there was none |
| held-schedule pass-overs | candidates passed over because another unit held their schedule's row, counted from the coordinator's log by message template. Only `develop` 06f1f25 and #60's first version (3e6e3d1) log these; on the current branch the candidate reads skip a held schedule before it becomes a candidate, so the column reads 0 by construction. It stays for the comparison |
| last-resort reads | the claims' waiting reads, one per domain at most, run when a skipping read found no candidate there ("last resort in domain"). Such a read waits only when a schedule row it reaches is held; the count includes those that found nothing to wait for. 0 on the earlier builds, which have none |
| no-longer-qualifies pass-overs | candidates `ClaimRules.Decide` passed over ("no longer qualifies"), counted likewise |
| claim errors (deadlocks) | candidates that failed to claim, as the coordinator logs them (at Error with an exception; a claim that throws has logged each of its failures so and is counted as empty, not again); in parentheses, those caused by a Postgres deadlock (40P01). Every unit that waits for a lock takes a schedule's row before an occurrence's, so any deadlock is a defect: the harness reports it on standard error and the run fails |
| last small domain first served at claim | the claim number at which the last of the 19 small domains got its first claim; `-` in the single-domain variants |
| claims of the left-out domain | claims of `tenant-07`, which must be 0 in the `excluded` and `ungranted` variants; `-` in the single-domain variants |

**Reading the two "largest … at an empty claim" columns.** Both figures are approximate in two directions:
- They can read high. Claims that peers committed but that the harness has not counted yet still count as unclaimed, which adds up to N − 1.
- They can read low. A figure is read when the empty claim returns, not when its candidate reads ran, and peers may have claimed more in between.

So a value up to about 2(N − 1) is inconclusive rather than a failure; only a value well above that shows a claim returning no job while work it could take remained. For `clustered`, judge the bound on the schedules column, not the occurrences column: a claim skips every occurrence of a schedule whose row another unit holds (issue #26), so the occurrences of the few schedules peers are claiming can far exceed N − 1 while the claim behaves as designed.

The pass-over, last-resort and error columns come from a logger that counts entries by their message template (`{OriginalFormat}`) and never formats one, so counting costs the claim almost nothing. A template is recognised by a phrase it contains, chosen so that the counts compare across `develop` 06f1f25, #60's first version (3e6e3d1) and the current branch.

## Running it

Docker is needed. On the development machine it is reached through `sg docker`:

```sh
sg docker -c "dotnet run -c Release --project benchmarking/Pug.Scheduling.ClaimMeasurement"
```

- The first argument is a comma-separated list of variants (`plain,excluded,ungranted,single,single-dedicated,clustered` by default).
- The second argument is a comma-separated list of coordinator counts (`1,4,8,16,32` by default).
- `RUNS` sets the number of runs per row (3 by default).
- `LABEL` names the build being measured in the output (`current` by default).
- `CLAIM_CANDIDATES` sets `ExecutionCoordinatorOptions.ClaimCandidates` (10 by default). On the current branch it is the most tries one claim makes before it answers no job: candidates whose unit failed, candidates found inconsistent (PENDING on a paused or deleted schedule), and windows of domains read after the first; it is also the size of a shared claim's window of domains. A held schedule, a candidate `ClaimRules.Decide` passes over and the last-resort reads use no try (D34). On `develop` and #60's first version (3e6e3d1) it was the most candidates one claim examined, whatever happened to them; on 3e6e3d1, with more claimers in one domain than this, a claim could meet a held schedule at every one of its examinations, which showed in the schedules column of `clustered` at 32 coordinators. Misfire SKIPs are bounded by their own limits, `MaximumMisfireSkipsPerSchedule` and `MaximumMisfireSkipsPerClaim`.
- `PGSS=1` prints the six most expensive statements of each run from `pg_stat_statements` to standard error.

For example, to measure the plain workload at 1, 8 and 32 coordinators:

```sh
sg docker -c "LABEL=develop dotnet run -c Release --project benchmarking/Pug.Scheduling.ClaimMeasurement -- plain 1,8,32"
```

## Comparing with an earlier commit

The harness compiles against the API of the commit it is checked out with. To measure an earlier commit:
1. Check that commit out into a separate worktree (`git worktree add`).
2. Copy this folder into the worktree.
3. Adapt the calls that differ, such as `ClaimDueJobAsync`'s signature or the exclusion primitives. Against `develop` 06f1f25 nothing needs adapting: the harness calls no `IDataSession` member that issue #26's change alters.
4. Run it there with a `LABEL` naming the commit.
