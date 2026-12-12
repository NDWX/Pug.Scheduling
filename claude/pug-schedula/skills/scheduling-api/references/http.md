# The schedule management HTTP API

What `MapSchedulingEndpoints()` serves, for callers that don't use `SchedulerClient`. Routes are relative to the API's base path: `schedules` by default, or the host's `SchedulingEndpointOptions.BasePath`, plus any prefix the host mounts it under.

Every route requires an authenticated caller (401 otherwise) whom the host maps to a principal (403 otherwise), plus the authorization policies the host configured for the API (its default policy when it configured none). A refused policy is 403. Beyond that gate, every grant decision is the scheduler's (see "Permissions" in the skill).

| Route | Input | Success | Failure |
|---|---|---|---|
| `GET {base}?domain=&ownerType=&ownerIdentifier=&jobType=` | `domain` is required. Owner as a pair, both or neither | 200 `ScheduleInfo[]` | 400, 403 |
| `POST {base}?ownerType=&ownerIdentifier=` | Body: `ScheduleRegistration { definition, state? }`. Owner pair optional (on-behalf) | 201, body: the new identifier as a JSON string | 400, 403 |
| `GET {base}/{identifier}` | | 200 `ScheduleInfo` | 400, 403, 404 |
| `PUT {base}/{identifier}` | Body: `ScheduleDefinition` (the whole definition) | 200 | 400, 403, 404 |
| `DELETE {base}/{identifier}` | | 200 (also when already deleted) | 400, 403, 404 |
| `POST {base}/{identifier}/pause` | No body needed | 200 | 400, 403, 404, 409 deleted |
| `POST {base}/{identifier}/resume?occurrences=` | No body needed. `occurrences`: for RUN_ALL after a long pause, how many missed occurrences to run | 200 | 400 (count missing or out of range), 403, 404, 409 deleted |
| `POST {base}/{identifier}/disable?keep=` | No body needed. `keep=true` cancels only the future | 200 | 400, 403, 404, 409 deleted |
| `POST {base}/{identifier}/enable` | No body needed | 200 | 400, 403, 404, 409 deleted |
| `POST {base}/{identifier}/run` | No body needed | **202** (recorded, not yet run) | 400, 403, 404, **409** `RunNowRefusedResultInfo` or `ScheduleDeletedResultInfo` |
| `GET {base}/{identifier}/runs?from=&to=` | `from`, `to`: optional UTC instants with a `Z` (`2026-11-15T03:00:00Z`), inclusive, on `Started` | 200 `ScheduleRun[]`, most recent first | 400, 403, 404 |

## Bodies

JSON uses ASP.NET Core's web defaults: camelCase names, and case-insensitive on input. Constants such as `FIRE_ONCE` are plain strings. A `TimeSpan` is a string in `[d.]hh:mm:ss` form, and a `DateTime` is ISO 8601 in UTC. **Send timestamps in UTC with a `Z` suffix.** The scheduler treats any `DateTime` as UTC without converting it, so an unsuffixed value is taken as UTC, and a value with an offset is not reliably converted.

A registration body, `ScheduleRegistration`: the `definition` below and an optional `state`:

```json
{ "definition": { … }, "state": { "enabled": true, "paused": false, "nextRun": "2026-12-07T06:00:00Z" } }
```

A `ScheduleDefinition`:

```json
{
  "domain": "tenant-42",
  "name": "Weekly sales report",
  "jobType": "report",
  "payload": "{\"report\":\"sales\",\"format\":\"pdf\"}",
  "recurrence": { "cronExpression": "0 7 * * MON", "timeZone": "Australia/Melbourne" },
  "misfirePolicy": { "handling": "FIRE_ONCE", "threshold": "00:30:00" },
  "retryPolicy": { "maximumAttempts": 3, "backoff": "00:05:00" },
  "timeout": "00:15:00",
  "allowMultipleInstances": false
}
```

- `payload` is a JSON **string** holding the job's JSON document, not a nested object.
- For an interval, send `"interval": "01:00:00"` instead of `cronExpression`. Add `"notBefore"` / `"notAfter"` (UTC, with a `Z`) for a window.
- Omit `misfirePolicy`, `retryPolicy` or `timeout` to get the host's defaults. On `PUT` this **resets** them.
- `allowMultipleInstances` (default false) lets up to the domain's `maximumInstances` occurrences run at once.

A 400 carries `BadRequestResultInfo`:

```json
{ "type": "INVALID_ARGUMENT", "requestArgument": "recurrence", "message": "Unknown or invalid time zone 'Mars/Olympus'. (Parameter 'recurrence')" }
```

`type` is `MISSING_ARGUMENT` (a required query, route or body value was absent) or `INVALID_ARGUMENT` (the scheduler rejected a value). `requestArgument` names the parameter.

A 409 from `run` carries `RunNowRefusedResultInfo`:

```json
{ "schedule": "s-1", "reason": "MANUAL_PENDING" }
```

`reason` is `DISABLED`, `PAUSED`, or `MANUAL_PENDING` (an earlier manual run has not been claimed yet, or waits for a retry). On a deleted schedule every action route (`run` included; `PUT` too) answers 409 with `ScheduleDeletedResultInfo`, `{ "schedule": "s-1", "reason": "DELETED" }`; the reason tells it from a refused run-now.

403 and 404 have no body.

## The administration API

What `MapSchedulingAdministrationEndpoints()` serves: a domain's settings and its exclusions from shared claims. Routes are relative to its base path, `schedulingDomains` by default (`SchedulingAdministrationEndpointOptions.BasePath`). The domain is a query value (URL-encoded), as for `GET schedules?domain=`, so a domain may hold any character, `/` included. The same gate applies (401 without authentication, 403 without a principal, plus the host's policies); the grants are `GET_DOMAIN_SETTINGS`, `SET_DOMAIN_SETTINGS`, `GET_DOMAIN_EXCLUSIONS`, `ADD_DOMAIN_EXCLUSION` and `REMOVE_DOMAIN_EXCLUSION` on the domain.

| Route | Input | Success | Failure |
|---|---|---|---|
| `GET {base}/settings?domain=` | `domain` is required | 200 `DomainSettings { domain, maximumInstances, maximumResumeOccurrences, lastUpdate }`; null values are the defaults (3 and 1,000) | 400 (`domain` missing or blank), 403 |
| `PUT {base}/settings?domain=` | `domain` is required. Body: `DomainSettingsRequest { maximumInstances?, maximumResumeOccurrences? }`; null restores the default | 200 | 400 (`domain` missing or blank; missing body; or a value outside 1–100 / 1–100,000, `requestArgument` `settings`), 403 |
| `GET {base}/exclusions?domain=` | `domain` is optional: omitted, every domain the caller holds `GET_DOMAIN_EXCLUSIONS` in; empty is a 400 | 200 `DomainExclusion[] { domain, jobType, added, oldestDue }`; `jobType` null excludes every job type; `oldestDue` is the due time of the oldest due work the exclusion covers | 400 (`domain` blank), 403 (a named domain without the grant) |
| `PUT {base}/exclusions?domain=&jobType=` | `domain` is required; `jobType` omitted means every job type, and an empty `jobType` is a 400 (never read as omitted). No body | 200, also when the exclusion already exists | 400 (`domain` missing or blank, `jobType` blank), 403 |
| `DELETE {base}/exclusions?domain=&jobType=` | as for `PUT` | 200, also when there was no such exclusion | 400, 403 |

A domain needs no registration, so neither route answers 404 for a domain: one never configured reads back with null values.
