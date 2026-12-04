using System.Data;
using System.Data.Common;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;
using static System.String;

namespace Pug.Scheduling.Data.Postgres
{
	// The schedule store: the schedule, occurrence and run-history tables. A schedule's position is
	// its occurrence rows, each holding its own status, attempts, lease and last report
	// (docs/design/occurrences.md). Durations are stored as whole seconds.
	public class DapperData : ApplicationData<IDataSession>
	{
		public DapperData( string location, DbProviderFactory dataProvider ) : base( location, dataProvider )
		{
		}

		protected override IDataSession CreateApplicationDataSession( IDbConnection databaseSession, DbProviderFactory dataAccessProvider )
		{
			return new DapperDataSession( databaseSession );
		}

		// One schema version. Versions 1 to 3 of the unreleased packages were collapsed into it when
		// occurrences became rows (issue #53), and it was edited again for that issue's stage 3 (multiple
		// instances, domain settings, retention) and extended for issue #54 (domain exclusions). The script
		// names are new each time, so a database migrated by earlier scripts is not mistaken for this one
		// and must be dropped and recreated.
		//
		// Status literals in the partial indexes are those of OccurrenceStatuses: the claim's reads in
		// DapperDataSessionBase state the same literals, so the planner can match the indexes.
		protected override IEnumerable<SchemaVersion> InitializeUpgradeScripts()
		{
			return new[]
			{
				new SchemaVersion(
						1, new[]
						{
							new UpgradeScript(
									"Schedule store, stage 3: schedule table", Empty,
									@"create table schedule(
											    identifier character varying not null primary key,
											    domain character varying not null,
											    ownerType character varying not null,
											    owner character varying not null,
											    name character varying not null,
											    jobType character varying not null,
											    payload character varying,
											    cronExpression character varying,
											    intervalSeconds bigint,
											    timeZone character varying not null,
											    notBefore timestamp with time zone,
											    notAfter timestamp with time zone,
											    misfireHandling character varying not null,
											    misfireThresholdSeconds bigint not null,
											    maxAttempts integer not null,
											    retryBackoffSeconds bigint not null,
											    timeoutSeconds bigint not null,
											    allowMultipleInstances boolean not null default false,
											    enabled boolean not null,
											    paused boolean not null,
											    lastRun character varying,
											    registration character varying not null,
											    lastUpdate character varying,
											    lastPaused character varying,
											    lastEnabled character varying,
											    deleted character varying
											);
											create index ixScheduleDomain on schedule(domain, owner);
											create index ixScheduleDeleted on schedule(identifier) where deleted is not null;",
									@"drop table schedule;"
								),
							// The claim reads PENDING occurrences per domain by due time (ixOccurrenceDue,
							// with the job-type variant), walks their distinct domains on ixOccurrenceDue,
							// and reads the running ones (IN_PROGRESS, PAUSING, CANCELLING) through their own
							// small partial index (ixOccurrenceRunning). ixOccurrenceOldestDue served the
							// stage-1 domain choice; the #54 script below drops it.
							// PAUSED ones are in no claim index. Retention reads a schedule's ended occurrences
							// through ixOccurrenceEnded (schedule, ended; ended rows only), and their runs
							// through ixScheduleRunOccurrence.
							// allowMultipleInstances is the schedule's flag, copied like domain and jobType. leaseExpiry is in no index and no index
							// predicate, so a heartbeat is a heap-only (HOT) update; the fill factor leaves
							// the page room for one. 'trigger' is a keyword, hence occurrenceTrigger.
							new UpgradeScript(
									"Schedule store, stage 3: occurrence table", Empty,
									@"create table occurrence(
											    identifier character varying not null primary key,
											    schedule character varying not null,
											    domain character varying not null,
											    jobType character varying not null,
											    allowMultipleInstances boolean not null default false,
											    scheduledFor timestamp with time zone not null,
											    dueAt timestamp with time zone not null,
											    occurrenceTrigger character varying not null,
											    status character varying not null,
											    attempt integer not null,
											    run character varying,
											    holder character varying,
											    claimedAt timestamp with time zone,
											    leaseExpiry timestamp with time zone,
											    lastResult character varying,
											    lastOutcome character varying,
											    ended timestamp with time zone,
											    created timestamp with time zone not null
											) with (fillfactor = 90);
											create unique index uxOccurrence on occurrence(schedule, scheduledFor);
											create index ixOccurrenceSchedule on occurrence(schedule, status);
											create index ixOccurrenceDue on occurrence(domain, dueAt) where status = 'PENDING';
											create index ixOccurrenceJobTypeDue on occurrence(domain, jobType, dueAt) where status = 'PENDING';
											create index ixOccurrenceOldestDue on occurrence(dueAt) where status = 'PENDING';
											create index ixOccurrenceRunning on occurrence(domain)
												where status in ('IN_PROGRESS', 'PAUSING', 'CANCELLING');
											create index ixOccurrenceEnded on occurrence(schedule, ended) where ended is not null;",
									@"drop table occurrence;"
								),
							// One run per claim of an occurrence: (schedule, scheduledFor, attempt) is unique
							// among the runs that were not ABORTED. An aborted run of a released claim gave
							// its attempt back, so the next claim records the same attempt again.
							new UpgradeScript(
									"Schedule store, stage 3: run table", Empty,
									@"create table scheduleRun(
											    identifier character varying not null primary key,
											    schedule character varying not null,
											    occurrence character varying not null,
											    domain character varying not null,
											    scheduledFor timestamp with time zone not null,
											    started timestamp with time zone not null,
											    finished timestamp with time zone,
											    attempt integer not null,
											    runTrigger character varying not null,
											    result character varying,
											    outcome character varying,
											    claimedBy character varying
											);
											create unique index uxScheduleRunFire on scheduleRun(schedule, scheduledFor, attempt)
												where result is null or result <> 'ABORTED';
											create index ixScheduleRunSchedule on scheduleRun(schedule, started desc);
											create index ixScheduleRunOccurrence on scheduleRun(occurrence);",
									@"drop table scheduleRun;"
								),
							// One row per configured domain (DomainSettings); a null setting, or no row, means
							// the default. lastUpdate holds an ActionContext as JSON, like the schedule's.
							new UpgradeScript(
									"Schedule store, stage 3: domain settings table", Empty,
									@"create table domainSettings(
											    domain character varying not null primary key,
											    maximumInstances integer,
											    maximumResumeOccurrences integer,
											    lastUpdate character varying
											);",
									@"drop table domainSettings;"
								),
							// Issue #54. One row per exclusion of a domain's work from shared claims
							// (DomainExclusion); a null jobType excludes every job type. added holds an
							// ActionContext as JSON. The unique index treats a null jobType as '' (no job type
							// is blank), so a domain has at most one exclusion per job type and one of every
							// job type, and the claim's 'not exists' probe reads it by its leading column, the
							// domain. The stage-1 domain choice's index on PENDING occurrences by due time
							// (ixOccurrenceOldestDue) has no reader since the rotation replaced that choice.
							new UpgradeScript(
									"Schedule store, #54: domain exclusions", Empty,
									@"create table domainExclusion(
											    domain character varying not null,
											    jobType character varying,
											    added character varying not null
											);
											create unique index uxDomainExclusion on domainExclusion(domain, coalesce(jobType, ''));
											drop index ixOccurrenceOldestDue;",
									@"create index ixOccurrenceOldestDue on occurrence(dueAt) where status = 'PENDING';
											drop table domainExclusion;"
								)
						}
					)
			};
		}
	}
}
