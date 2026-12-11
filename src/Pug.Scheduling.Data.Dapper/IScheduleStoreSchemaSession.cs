namespace Pug.Scheduling.Data.Dapper
{
	// What a session of a Pug.Scheduling Dapper store tells about the schema this library provides (issue
	// #66): the releases of the provider's manifest and the release the database records. Only the
	// stores built on that schema implement it (DapperDataSessionBase, so the Postgres and SQLite
	// providers); a host with a store or a schema of its own implements nothing of it. Its one consumer is
	// the opt-in start-up check in Pug.Scheduling.Data.Dapper.SchemaValidation, which reads it from the
	// store's IDataSession.
	public interface IScheduleStoreSchemaSession
	{
		// The names of the provider's schema releases, oldest first: the releases of its manifest
		// (ScheduleStoreSchema, in the provider's package). The last one is the release this package needs
		// the database to hold, and the list is empty before the package's first release. It is a constant
		// of the package, not read from the database. It is on the session, although it belongs to the
		// package rather than to a unit, because the session is what the check already reaches through the
		// registered IApplicationData<IDataSession>: the check then needs no reference to a provider.
		IReadOnlyList<string> SchemaReleases { get; }

		// The schema release the database records: the release column of the schedulingSchema table's one
		// row, which the closing marker step of each release writes. Null when the database records none:
		// the table is missing (the database was never migrated) or holds no row (it was migrated only
		// with plans that no release has shipped yet). The catalog is read before the table, so a missing
		// table reads as null rather than failing; a database that cannot be reached fails as any read
		// does. A plain read.
		Task<string?> GetSchemaReleaseAsync();
	}
}
