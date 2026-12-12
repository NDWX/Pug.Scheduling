namespace Pug.Scheduling.Data.Postgres
{
	// The time limits of a PostgreSQL schema migration (DbUpSchemaMigration.MigrateSchedulingSchema).
	// Every limit is optional, and null keeps the behaviour without the option. A limit given must be
	// positive.
	public sealed record DbUpSchemaMigrationOptions
	{
		// How long each statement of a step may run (DbUp's execution timeout, in whole seconds, rounded
		// up), or null for Npgsql's command timeout (the connection string's Command Timeout, 30 s unless
		// it says otherwise). A statement that runs longer is cancelled, and its step rolls back,
		// unjournaled.
		public TimeSpan? CommandTimeout { get; init; }

		// How long each step may wait for a lock on a table or a row (PostgreSQL's lock_timeout, set for
		// the step's transaction only), or null for the database's own setting (none unless the server, the
		// database or the role sets one). A step that waits longer fails and rolls back, unjournaled. It
		// keeps a step that must lock a busy table from queueing every other session behind its own wait.
		public TimeSpan? LockTimeout { get; init; }

		// How long the migration waits for the advisory lock that another migration of the database holds,
		// or null to wait without limit. When the limit passes, the migration throws an
		// InvalidOperationException and applies nothing.
		public TimeSpan? AdvisoryLockTimeout { get; init; }
	}
}
