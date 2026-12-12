namespace Pug.Scheduling.Data.Dapper.SchemaValidation
{
	// How the schema release a database records compares with the release a host's package needs.
	internal enum SchemaReleaseComparison
	{
		// The database holds the release the package needs, or neither has a release.
		Current,

		// The database must be migrated before the host can use it.
		Behind,

		// The database was migrated by a newer package than the host's.
		Ahead
	}

	// The rule of the start-up check (SchemaReleaseCheckService, issue #66). It is a sanity check of how a
	// host is deployed against the schema this library provides, not a rule of the scheduling domain, so it
	// lives here, beside the check and the Dapper stores it checks, rather than in Pug.Scheduling.
	internal static class SchemaReleaseRules
	{
		// releases: the names of the package's schema releases, oldest first
		// (IScheduleStoreSchemaSession.SchemaReleases). The last one is the release the package needs, and
		// the list is empty before the package's first release. database: the release the database records,
		// or null when it records none (IScheduleStoreSchemaSession.GetSchemaReleaseAsync).
		// - Current: the database records the package's last release, or neither side has a release.
		// - Behind: the database records an earlier release of the list, or none while the package has one.
		// - Ahead: the database records a release the list does not know, so a newer package migrated it.
		//   Before the package's first release, any release the database records is such a release.
		// Before the package's first release there is nothing to check against: a database that records no
		// release is current, whether it was migrated with the unreleased plans (the table exists without
		// its row) or never migrated at all (no table). A database never migrated then fails at its first
		// query, as it did before the check existed.
		public static SchemaReleaseComparison Compare( IReadOnlyList<string> releases, string? database )
		{
			if( database is null )
				return releases.Count == 0 ? SchemaReleaseComparison.Current : SchemaReleaseComparison.Behind;

			for( int position = 0; position < releases.Count; position++ )
				if( string.Equals( releases[ position ], database, StringComparison.Ordinal ) )
					return position == releases.Count - 1 ? SchemaReleaseComparison.Current : SchemaReleaseComparison.Behind;

			return SchemaReleaseComparison.Ahead;
		}
	}
}
