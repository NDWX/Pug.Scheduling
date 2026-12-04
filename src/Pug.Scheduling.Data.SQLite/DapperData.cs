using System.Data;
using System.Data.Common;
using System.Transactions;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;
using static System.String;

namespace Pug.Scheduling.Data.SQLite
{
	// The schedule store: the schedule, occurrence and run-history tables. A schedule's position is
	// its occurrence rows, each holding its own status, attempts, lease and last report
	// (docs/design/occurrences.md). DateTimes are stored as invariant ISO-8601 TEXT (chronologically
	// comparable); durations as whole seconds.
	public class DapperData : ApplicationData<IDataSession>
	{
		public DapperData( string location, DbProviderFactory dataProvider ) : base( location, dataProvider )
		{
		}

		// A session created inside a unit of work's scope enlists in it itself: Microsoft.Data.Sqlite
		// would otherwise autocommit every statement (see DapperDataSession).
		protected override IDataSession CreateApplicationDataSession( IDbConnection databaseSession, DbProviderFactory dataAccessProvider )
		{
			DapperDataSession session = new( databaseSession );

			if( Transaction.Current is not null )
				session.EnlistInAmbientTransaction( Transaction.Current );

			return session;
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
											    identifier text not null primary key,
											    domain text not null,
											    ownerType text not null,
											    owner text not null,
											    name text not null,
											    jobType text not null,
											    payload text,
											    cronExpression text,
											    intervalSeconds integer,
											    timeZone text not null,
											    notBefore text,
											    notAfter text,
											    misfireHandling text not null,
											    misfireThresholdSeconds integer not null,
											    maxAttempts integer not null,
											    retryBackoffSeconds integer not null,
											    timeoutSeconds integer not null,
											    allowMultipleInstances integer not null default 0,
											    enabled integer not null,
											    paused integer not null,
											    lastRun text,
											    registration text not null,
											    lastUpdate text,
											    lastPaused text,
											    lastEnabled text,
											    deleted text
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
							// allowMultipleInstances is the schedule's flag, copied like domain and jobType. leaseExpiry is in no index, as on
							// Postgres. 'trigger' is a keyword, hence occurrenceTrigger.
							new UpgradeScript(
									"Schedule store, stage 3: occurrence table", Empty,
									@"create table occurrence(
											    identifier text not null primary key,
											    schedule text not null,
											    domain text not null,
											    jobType text not null,
											    allowMultipleInstances integer not null default 0,
											    scheduledFor text not null,
											    dueAt text not null,
											    occurrenceTrigger text not null,
											    status text not null,
											    attempt integer not null,
											    run text,
											    holder text,
											    claimedAt text,
											    leaseExpiry text,
											    lastResult text,
											    lastOutcome text,
											    ended text,
											    created text not null
											);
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
											    identifier text not null primary key,
											    schedule text not null,
											    occurrence text not null,
											    domain text not null,
											    scheduledFor text not null,
											    started text not null,
											    finished text,
											    attempt integer not null,
											    runTrigger text not null,
											    result text,
											    outcome text,
											    claimedBy text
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
											    domain text not null primary key,
											    maximumInstances integer,
											    maximumResumeOccurrences integer,
											    lastUpdate text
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
											    domain text not null,
											    jobType text,
											    added text not null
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
