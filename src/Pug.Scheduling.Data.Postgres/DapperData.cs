using System.Data;
using System.Data.Common;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;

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

		// The schema's steps come from the provider's manifest (ScheduleStoreSchema), as one schema
		// version per release and one more for the plans no release has shipped yet.
		protected override IEnumerable<SchemaVersion> InitializeUpgradeScripts() => ScheduleStoreSchema.Manifest.ToSchemaVersions();
	}
}
