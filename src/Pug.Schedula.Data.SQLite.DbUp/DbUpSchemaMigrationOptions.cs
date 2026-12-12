namespace Pug.Scheduling.Data.SQLite
{
	// The time limit of a SQLite schema migration (DbUpSchemaMigration.MigrateSchedulingSchema). The
	// limit is optional, and null keeps the behaviour without the option. A limit given must be positive.
	public sealed record DbUpSchemaMigrationOptions
	{
		// How long each step, and each of its statements, waits while another connection holds the
		// database's lock, or null for the connection string's Default Timeout (30 s unless it says
		// otherwise). The migration's connections take it as their Default Timeout, in whole seconds,
		// rounded up: Microsoft.Data.Sqlite bounds by it the BEGIN IMMEDIATE that starts each step's
		// transaction, and each command. A step that waits longer fails, applying and journaling nothing.
		// SQLite never interrupts a statement that is running, so this bounds waits only.
		public TimeSpan? CommandTimeout { get; init; }
	}
}
