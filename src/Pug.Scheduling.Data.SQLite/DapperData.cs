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
		// occurrences became rows (issue #53); the script names are new, so a database migrated by the
		// earlier scripts is not mistaken for this one and must be dropped and recreated.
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
									"Schedule store: schedule table", Empty,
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
											    enabled integer not null,
											    paused integer not null,
											    lastRun text,
											    registration text not null,
											    lastUpdate text,
											    lastPaused text,
											    lastEnabled text,
											    deleted text
											);
											create index ixScheduleDomain on schedule(domain, owner);",
									@"drop table schedule;"
								),
							// The claim reads PENDING occurrences per domain by due time (ixOccurrenceDue,
							// with the job-type variant), the stage-1 domain choice reads them across
							// domains (ixOccurrenceOldestDue), and the running ones (IN_PROGRESS, PAUSING,
							// CANCELLING) through their own small partial index (ixOccurrenceRunning).
							// PAUSED ones are in no claim index. leaseExpiry is in no index, as on
							// Postgres. 'trigger' is a keyword, hence occurrenceTrigger.
							new UpgradeScript(
									"Schedule store: occurrence table", Empty,
									@"create table occurrence(
											    identifier text not null primary key,
											    schedule text not null,
											    domain text not null,
											    jobType text not null,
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
											    created text not null
											);
											create unique index uxOccurrence on occurrence(schedule, scheduledFor);
											create index ixOccurrenceSchedule on occurrence(schedule, status);
											create index ixOccurrenceDue on occurrence(domain, dueAt) where status = 'PENDING';
											create index ixOccurrenceJobTypeDue on occurrence(domain, jobType, dueAt) where status = 'PENDING';
											create index ixOccurrenceOldestDue on occurrence(dueAt) where status = 'PENDING';
											create index ixOccurrenceRunning on occurrence(domain)
												where status in ('IN_PROGRESS', 'PAUSING', 'CANCELLING');",
									@"drop table occurrence;"
								),
							// One run per claim of an occurrence: (schedule, scheduledFor, attempt) is unique
							// among the runs that were not ABORTED. An aborted run of a released claim gave
							// its attempt back, so the next claim records the same attempt again.
							new UpgradeScript(
									"Schedule store: run table", Empty,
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
											create index ixScheduleRunSchedule on scheduleRun(schedule, started desc);",
									@"drop table scheduleRun;"
								)
						}
					)
			};
		}
	}
}
