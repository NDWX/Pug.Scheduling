# The claim's measurement harness

This console program measures the execution coordinator's claim under many simultaneous claims. It repeats the method of issue #14 (pull request #25). It produced the measurement of issue #54 (`docs/DECISIONS.md`, D33), which is posted on issue #26.

It lives in its own solution, `Pug.Scheduling.Benchmarking.slnx` in the root of the repository, outside `Pug.Scheduling.slnx`. The build gate therefore does not compile it, and an API change can leave it broken until it is next built:

```sh
dotnet build Pug.Scheduling.Benchmarking.slnx -m:1
```

It is neither packed nor run by the tests.

## What it does

- It starts Postgres 17 in Testcontainers and migrates a fresh database for each run, using the Postgres provider's schema scripts.
- It fills 20 domains:
  - `tenant-00` holds a backlog of 2,000 occurrences due 2 hours earlier;
  - each of the 19 other domains holds 5 occurrences due 1 minute earlier.
- It starts N execution coordinators at once, on the database clock. Each one makes shared claims back to back, every claim with a worker number of its own. Claimed runs are left active, so no claim re-takes its own work and the claim is the only read that takes locks.
- A run ends when every claimable occurrence is claimed, or when a coordinator receives 20 empty claims in a row.
- Each printed row is the median of the runs.

The variants:

| Variant | What changes |
|---|---|
| `plain` | nothing |
| `excluded` | `tenant-07` is excluded from shared claims |
| `ungranted` | the claimant is not granted `tenant-07` |

## Output columns

| Column | Meaning |
|---|---|
| claims/s | claims handed out per second, up to the last claim |
| p50 / p95 claim ms | the median and 95th-percentile latency of a claim, empty claims included |
| empty claims before the last | claims that returned no job while claimable work remained |
| empties at all | every claim that returned no job |
| last small domain first served at claim | the claim number at which the last of the 19 small domains got its first claim |
| claims of the left-out domain | claims of `tenant-07`, which must be 0 in the `excluded` and `ungranted` variants |

## Running it

Docker is needed. On the development machine it is reached through `sg docker`:

```sh
sg docker -c "dotnet run -c Release --project benchmarking/Pug.Scheduling.ClaimMeasurement"
```

- The first argument is a comma-separated list of variants (`plain,excluded,ungranted` by default).
- The second argument is a comma-separated list of coordinator counts (`1,4,8,16,32` by default).
- `RUNS` sets the number of runs per row (3 by default).
- `LABEL` names the build being measured in the output (`current` by default).
- `PGSS=1` prints the six most expensive statements of each run from `pg_stat_statements` to standard error.

For example, to measure the plain workload at 1, 8 and 32 coordinators:

```sh
sg docker -c "LABEL=develop dotnet run -c Release --project benchmarking/Pug.Scheduling.ClaimMeasurement -- plain 1,8,32"
```

## Comparing with an earlier commit

The harness compiles against the API of the commit it is checked out with. To measure an earlier commit:
1. Check that commit out into a separate worktree (`git worktree add`).
2. Copy this folder into the worktree.
3. Adapt the calls that differ, such as `ClaimDueJobAsync`'s signature or the exclusion primitives.
4. Run it there with a `LABEL` naming the commit.

## Not measured yet

Issue #26 asks for three things this harness does not yet do:
- recording when each empty claim happened;
- counting failed "no longer qualifies" checks;
- a workload of a single domain.
