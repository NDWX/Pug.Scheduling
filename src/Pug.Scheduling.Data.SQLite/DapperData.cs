using System.Data;
using System.Data.Common;
using System.Transactions;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling.Data.SQLite
{
	// The schedule store: the schedule, occurrence and run-history tables. A schedule's position is
	// its occurrence rows, each holding its own status, attempts, lease and last report
	// (docs/design/occurrences.md). DateTimes are stored as invariant ISO-8601 TEXT (chronologically
	// comparable); durations as whole seconds.
	public class DapperData : ApplicationData<IDataSession>
	{
		// The names of the manifest's releases, oldest first, which every session reports
		// (IScheduleStoreSchemaSession.SchemaReleases).
		private readonly IReadOnlyList<string> _schemaReleases;

		public DapperData( string location, DbProviderFactory dataProvider )
			: this( location, dataProvider, ScheduleStoreSchema.Manifest.Releases.Select( release => release.Name ).ToArray() )
		{
		}

		// The seam the tests use: the sessions report schemaReleases instead of the manifest's releases, so
		// the start-up check meets a package with releases before the first one ships. Only the sessions
		// see it: the upgrade scripts (GetSchemaUpgradeScripts) stay the manifest's, since ApplicationData
		// reads them in its constructor, before this constructor's body runs.
		internal DapperData( string location, DbProviderFactory dataProvider, IReadOnlyList<string> schemaReleases )
			: base( location, dataProvider )
		{
			_schemaReleases = schemaReleases;
		}

		// A session created inside a unit of work's scope enlists in it itself: Microsoft.Data.Sqlite
		// would otherwise autocommit every statement (see DapperDataSession).
		protected override IDataSession CreateApplicationDataSession( IDbConnection databaseSession, DbProviderFactory dataAccessProvider )
		{
			DapperDataSession session = new( databaseSession, _schemaReleases );

			if( Transaction.Current is not null )
				session.EnlistInAmbientTransaction( Transaction.Current );

			return session;
		}

		// The schema's steps come from the provider's manifest (ScheduleStoreSchema), as one schema
		// version per release and one more for the plans no release has shipped yet.
		protected override IEnumerable<SchemaVersion> InitializeUpgradeScripts() => ScheduleStoreSchema.Manifest.ToSchemaVersions();
	}
}
