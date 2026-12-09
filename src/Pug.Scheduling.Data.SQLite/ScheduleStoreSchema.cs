using Pug.Scheduling.Data.Dapper;

namespace Pug.Scheduling.Data.SQLite
{
	// The schedule store's schema on SQLite: its releases and plans in the order they run. Each step's
	// SQL is in Schema/<plan>/<step>.{deploy,verify,rollback}.sql, embedded in this assembly; those files
	// hold SQL only, and the reasons for the schema's shape are written here, beside the step they
	// explain. The PostgreSQL provider's manifest lists the same plans and steps with its own SQL.
	//
	// DateTimes are stored as invariant ISO-8601 TEXT (chronologically comparable).
	//
	// A step's verify is ONE statement, and its deploy returns no rows. Microsoft.Data.Sqlite's
	// ExecuteNonQuery, which DbUp calls, stops at the first statement that returns columns and runs the
	// statements after it while disposing its reader, discarding their errors: a second check would
	// never fail. The verify therefore selects every column of its table with 'where 0' and, joined by
	// 'union all', checks each index the step created with 'indexed by', in a query that constrains the
	// index's leading column and repeats a partial index's predicate word for word, so the index fits
	// it. SQLite refuses the statement when it is prepared if a column or an index is missing ("no such
	// index"), or if an index does not fit ("no query solution"), which fails the step.
	//
	// Status literals in the partial indexes are those of OccurrenceStatuses: the claim's reads in
	// DapperDataSessionBase state the same literals, so the planner can match the indexes.
	//
	// No release has shipped yet, so every plan is unreleased, and the plans may still be edited in
	// place (D30): a database created by earlier scripts must be dropped and recreated. At the first
	// package release they move into a SchemaRelease named after its version.
	public static class ScheduleStoreSchema
	{
		// Built on first use rather than in a static initializer, so a manifest that fails its validation
		// throws its own InvalidOperationException instead of a TypeInitializationException.
		private static readonly Lazy<SchemaManifest> LazyManifest = new( () => new SchemaManifest(
				typeof( ScheduleStoreSchema ).Assembly,
				"schedule store (SQLite)",
				Array.Empty<SchemaRelease>(),
				new[]
				{
					// The schedule store's tables (issue #53, collapsing the unreleased versions 1 to 3, and its
					// stage 3: multiple instances, domain settings, retention). A schedule's position is its
					// occurrence rows, each holding its own status, attempts, lease and last report
					// (docs/design/occurrences.md). Durations are stored as whole seconds.
					new SchemaPlan(
							"schedule-store", Array.Empty<string>(),
							new[]
							{
								"schedule-table",

								// The claim reads PENDING occurrences per domain by due time (ixOccurrenceDue, with
								// the job-type variant ixOccurrenceJobTypeDue), walks their distinct domains on
								// ixOccurrenceDue, and reads the running ones (IN_PROGRESS, PAUSING, CANCELLING)
								// through their own small partial index (ixOccurrenceRunning). PAUSED occurrences
								// are in no claim index. Retention reads a schedule's ended occurrences through
								// ixOccurrenceEnded (schedule, ended; ended rows only), and their runs through the
								// run table's ixScheduleRunOccurrence. allowMultipleInstances is the schedule's
								// flag, copied like domain and jobType. leaseExpiry is in no index, as on
								// PostgreSQL. 'trigger' is a keyword, hence the column name occurrenceTrigger.
								"occurrence-table",

								// One run per claim of an occurrence: (schedule, scheduledFor, attempt) is unique
								// among the runs that were not ABORTED (uxScheduleRunFire). An aborted run of a
								// released claim gave its attempt back, so the next claim records the same attempt
								// again.
								"run-table",

								// One row per configured domain (DomainSettings); a null setting, or no row, means
								// the default. lastUpdate holds an ActionContext as JSON, like the schedule's.
								"domain-settings-table"
							} ),

					// Issue #54. One row per exclusion of a domain's work from shared claims
					// (DomainExclusion); a null jobType excludes every job type. added holds an ActionContext
					// as JSON. The unique index uxDomainExclusion treats a null jobType as '' (no job type is
					// blank), so a domain has at most one exclusion per job type and one of every job type,
					// and the claim's 'not exists' probe reads it by its leading column, the domain.
					new SchemaPlan(
							"domain-exclusions", new[] { "schedule-store" },
							new[] { "domain-exclusion-table" } ),

					// Issue #66. The schedulingSchema table holds one row (identifier 1) recording the
					// release the database was last migrated to; each release's generated marker step
					// writes it (ReleaseMarker below). It needs no other table.
					new SchemaPlan(
							"schema-release", Array.Empty<string>(),
							new[] { "schema-release-table" } )
				},
				new ReleaseMarker() ) );

		public static SchemaManifest Manifest => LazyManifest.Value;

		// The release marker's SQL on SQLite. The first release inserts the table's one row, and each later
		// one updates it. SQLite has no statement that raises an error on a condition, so the verify hands
		// json() its message instead of a JSON value unless the row names the release: json() then fails
		// with "malformed JSON".
		// Internal, so the tests can build manifests holding releases with it.
		internal sealed class ReleaseMarker : ISchemaReleaseMarker
		{
			public string Deploy( string release, string? previous ) =>
				previous is null
					? $"insert into schedulingSchema( identifier, release ) values ( 1, '{release}' );"
					: $"update schedulingSchema set release = '{release}' where identifier = 1;";

			public string Verify( string release ) =>
				$"select json( case when ( select release from schedulingSchema ) = '{release}' then '1' " +
				$"else 'schedulingSchema.release is not {release}' end );";

			public string Rollback( string release, string? previous ) =>
				previous is null
					? "delete from schedulingSchema where identifier = 1;"
					: $"update schedulingSchema set release = '{previous}' where identifier = 1;";
		}
	}
}
