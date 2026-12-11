using DbUp;
using DbUp.Builder;
using DbUp.Engine;
using Microsoft.Extensions.Logging;
using Npgsql;
using Pug.Scheduling.Data.Schema;

namespace Pug.Scheduling.Data.Postgres
{
	// Migrates a PostgreSQL schedule store with DbUp: every step of the provider's manifest
	// (ScheduleStoreSchema) that the database's journal does not list yet, in manifest order. A database
	// migrated this way must be migrated by DbUp, through this class, for its whole life: no other
	// migration tool reads this journal.
	//
	// The migration must reach PostgreSQL directly or through a pooler in session mode. A pooler in
	// transaction or statement mode (PgBouncer's pool_mode = transaction, for example) hands each
	// transaction a server connection of its own, so the session-level advisory lock below would be
	// taken on one server connection and released (or not) on another: migrations would no longer run
	// one after the other, and the lock could stay held, stopping the next migration.
	public static class DbUpSchemaMigration
	{
		// DbUp's journal of the store's steps, one row per applied step, named by the step's identity
		// ("plan/step", or "<release>/schema-release"). DbUp's PostgreSQL journal quotes the name it is
		// given, so the name is lower case: the table then behaves like the store's own tables, whose
		// unquoted names Postgres folds to lower case.
		public const string JournalTable = "schedulingschemajournal";

		// The key of the session-level advisory lock that serializes the migrations of one database: the
		// ASCII of "PugSched" read as a 64-bit integer. Advisory locks belong to the database they are
		// taken in, so migrations of different databases on one server do not wait for each other.
		public const long AdvisoryLockKey = 0x5075_6753_6368_6564;

		// The SQLSTATE of lock_not_available: a lock wait ended by lock_timeout.
		private const string LockNotAvailable = "55P03";

		// Applies the steps the database lacks and returns their identities in the order they were
		// applied (empty when the database was current). The manifest's unreleased plans are applied too:
		// development and test databases need them, and a release build fails while any plan is
		// unreleased (SchemaReleaseTests), so a shipped package has none.
		//
		// Each step runs in a transaction of its own, its verify after its deploy (SchemaStep.Script), and
		// its journal row is written in the same transaction: a failing step leaves nothing of itself, and
		// the steps before it stay applied and journaled. A failure throws an InvalidOperationException
		// naming the step, with DbUp's error as its inner exception; so does a database that cannot be
		// reached, with Npgsql's.
		//
		// The store's tables and the journal are created in the connection's current schema: the first
		// schema of its search_path that exists (the connection string's Search Path, else the role's or
		// the database's search_path setting, else "$user", public). When no schema of the search_path
		// exists, the migration throws an InvalidOperationException before it applies anything.
		//
		// Several hosts may start at once: each migration first takes the advisory lock (AdvisoryLockKey),
		// so they run one after the other, and each later one finds the earlier one's steps journaled.
		// options sets the time limits (DbUpSchemaMigrationOptions); without them, a statement has Npgsql's
		// command timeout, a step waits for locks as the database's lock_timeout allows, and the advisory
		// lock is awaited without limit. An option that is not positive throws an
		// ArgumentOutOfRangeException.
		public static IReadOnlyList<string> MigrateSchedulingSchema( string connectionString, ILogger? logger = null,
																	DbUpSchemaMigrationOptions? options = null ) =>
			MigrateSchedulingSchema( connectionString, ScheduleStoreSchema.Manifest, logger, options );

		// The seam the tests use to migrate with a manifest of their own. beforeUnlock, when given, runs on the
		// lock's session just before its unlock: a test releases the lock there to stand in for a pooler that
		// moved the session, which a test cannot reproduce without the pooler.
		internal static IReadOnlyList<string> MigrateSchedulingSchema( string connectionString, SchemaManifest manifest, ILogger? logger,
																	DbUpSchemaMigrationOptions? options = null,
																	Action<NpgsqlConnection>? beforeUnlock = null )
		{
			options ??= new DbUpSchemaMigrationOptions();

			// A null limit compares false, so only a limit given is checked.
			if( options.CommandTimeout <= TimeSpan.Zero )
				throw new ArgumentOutOfRangeException( nameof( options ), options.CommandTimeout,
														"DbUpSchemaMigrationOptions.CommandTimeout must be positive." );

			if( options.LockTimeout <= TimeSpan.Zero )
				throw new ArgumentOutOfRangeException( nameof( options ), options.LockTimeout,
														"DbUpSchemaMigrationOptions.LockTimeout must be positive." );

			if( options.AdvisoryLockTimeout <= TimeSpan.Zero )
				throw new ArgumentOutOfRangeException( nameof( options ), options.AdvisoryLockTimeout,
														"DbUpSchemaMigrationOptions.AdvisoryLockTimeout must be positive." );

			// The lock is held by a connection of its own, outside DbUp's connections and transactions. It is
			// not pooled: closing it ends its session, which releases a session-level advisory lock, whereas a
			// pooled connection's session would live on in the pool, still holding the lock, if the unlock
			// below failed.
			NpgsqlConnectionStringBuilder lockConnectionString = new( connectionString ) { Pooling = false };

			using NpgsqlConnection lockConnection = new( lockConnectionString.ConnectionString );

			string? journalSchema;

			try
			{
				lockConnection.Open();

				// The schema where an unqualified create table puts its table: the first schema of the
				// search_path that exists, or null when none does. The lock connection has the same
				// connection string, role and database as DbUp's connections, hence the same search_path.
				using( NpgsqlCommand command = new( "select current_schema();", lockConnection ) )
					journalSchema = command.ExecuteScalar() as string;

				// lock_timeout bounds the wait for the advisory lock (advisory locks are waited for like any
				// other lock); it is set on this session, which holds nothing else. Without a limit the wait
				// is the database's lock_timeout, none unless the server, the database or the role sets one,
				// as the command timeout is 0: until another host's migration releases the lock, or that
				// host's session ends. A migration that hangs then holds every other host's start.
				if( options.AdvisoryLockTimeout is not null )
				{
					using NpgsqlCommand command = new(
							$"set lock_timeout = '{Milliseconds( options.AdvisoryLockTimeout.Value )}ms';", lockConnection );

					command.ExecuteNonQuery();
				}

				using( NpgsqlCommand command = new( "select pg_advisory_lock( @key );", lockConnection ) )
				{
					command.CommandTimeout = 0;
					command.Parameters.AddWithValue( "key", AdvisoryLockKey );
					command.ExecuteNonQuery();
				}
			}
			catch( PostgresException exception ) when( exception.SqlState == LockNotAvailable )
			{
				throw new InvalidOperationException(
						"The scheduling schema migration applied nothing: another migration of this database holds its " +
						$"advisory lock (key {AdvisoryLockKey}) and did not release it within " +
						( options.AdvisoryLockTimeout is null
							? "the lock_timeout set on the database server, the database or the role. "
							: $"the advisory lock timeout ({options.AdvisoryLockTimeout.Value}). " ) +
						"Let the other migration finish, or end its session, and migrate again.",
						exception );
			}
			catch( NpgsqlException exception )
			{
				// An unreachable database fails here, before DbUp runs: reported like DbUp's own failures.
				throw new InvalidOperationException(
						$"The scheduling schema migration could not take its advisory lock: {exception.Message}", exception );
			}

			// Not caught above: this is a configuration problem, not a failure to reach the database. The
			// session (and the lock, if it was taken) ends when the connection is disposed.
			if( journalSchema is null )
				throw new InvalidOperationException(
						"The scheduling schema migration applied nothing: no schema of the connection's search_path exists, " +
						"so there is no schema to create the store's tables and the migration journal in. Create the schema, " +
						"or correct the search path (the connection string's Search Path, or the search_path setting of the " +
						"role or the database)." );

			// Transaction per step; no variable substitution, so no "$word$" in the SQL is rewritten. The
			// journal is qualified with the current schema, where the steps' unqualified create table
			// statements put the store's tables: unqualified, DbUp would look for it (to_regclass) through the
			// whole search_path and could find another store's journal in a later schema of the path, and so
			// apply nothing. The upgrader's schema stays null: given only a connection string, DbUp would take
			// the connection string's Search Path as a schema and create a schema of that name (the whole
			// list, commas included) before the first step.
			UpgradeEngineBuilder builder = DeployChanges.To.PostgresqlDatabase( connectionString, schema: null )
														.WithTransactionPerScript()
														.WithVariablesDisabled()
														.JournalToPostgresqlTable( journalSchema, JournalTable );

			// DbUp gives each statement of a script (it splits a script at its semicolons) the timeout in
			// whole seconds; rounding up keeps a limit under a second from becoming 0, which means none.
			if( options.CommandTimeout is not null )
				builder = builder.WithExecutionTimeout( TimeSpan.FromSeconds( Math.Ceiling( options.CommandTimeout.Value.TotalSeconds ) ) );

			// set local lasts for the step's own transaction. It is prepended here, as each step is handed to
			// DbUp, and is not part of the step's SQL (SchemaStep.Script), whose hashes the schema lock
			// freezes; DbUp's journal records a step's name only.
			string lockTimeout = options.LockTimeout is null
				? string.Empty
				: $"set local lock_timeout = '{Milliseconds( options.LockTimeout.Value )}ms';\n";

			// DbUp sorts scripts by RunGroupOrder, then by name: the step's position keeps manifest order.
			int position = 0;

			foreach( SchemaStep step in manifest.Steps )
				builder = builder.WithScript( step.Identity, lockTimeout + step.Script, new SqlScriptOptions { RunGroupOrder = position++ } );

			builder = logger is null ? builder.LogToNowhere() : builder.LogTo( logger );

			DatabaseUpgradeResult result;

			// Whether this session still held the advisory lock when it released it. False only behind a pooler
			// in transaction or statement mode, which ran the lock and the unlock on different server
			// connections: migrations of this database were then not serialized.
			bool lockWasHeld = true;

			try
			{
				result = builder.Build().PerformUpgrade();
			}
			finally
			{
				try
				{
					beforeUnlock?.Invoke( lockConnection );

					using NpgsqlCommand command = new( "select pg_advisory_unlock( @key );", lockConnection );

					command.Parameters.AddWithValue( "key", AdvisoryLockKey );

					lockWasHeld = command.ExecuteScalar() is not false;
				}
				catch( NpgsqlException )
				{
					// The connection is broken: its session is gone, or ends when the connection is disposed,
					// and the lock with it. The upgrade's own outcome is what the caller needs.
				}
			}

			// Thrown only after the upgrade, never from the finally block above, so it cannot hide an exception
			// the upgrade threw. A failed upgrade is reported first, with this as a note.
			string lockNotHeld =
				$"The migration did not hold its advisory lock (key {AdvisoryLockKey}) when it released it: its " +
				"connection probably goes through a pooler in transaction or statement mode (such as PgBouncer with " +
				"pool_mode = transaction), which ran the lock and the unlock on different server connections. Migrations " +
				"of this database were then not serialized, and the lock may still be held on a server connection, " +
				"stopping the next migration. Connect the migration to PostgreSQL directly or through a pooler in " +
				"session mode.";

			// DbUp names no step when it failed before the first one (reading its journal, for example).
			if( !result.Successful )
				throw new InvalidOperationException(
						( result.ErrorScript is null
							? $"The scheduling schema migration failed: {result.Error?.Message}"
							: $"The scheduling schema migration failed at step '{result.ErrorScript.Name}': {result.Error?.Message}" ) +
						( lockWasHeld ? string.Empty : " " + lockNotHeld ),
						result.Error );

			// The steps were applied and journaled, so migrating again once the connection is corrected applies
			// nothing more.
			if( !lockWasHeld )
				throw new InvalidOperationException(
						$"The scheduling schema migration applied its steps ({result.Scripts.Count()} of them), but it is " +
						"refused as unsafe. " + lockNotHeld + " The database is migrated: migrating again after correcting " +
						"the connection applies nothing more." );

			return result.Scripts.Select( script => script.Name ).ToArray();
		}

		// A limit as PostgreSQL's whole milliseconds, rounded up, so a positive limit never becomes 0,
		// which means no limit.
		private static long Milliseconds( TimeSpan timeout ) => (long)Math.Ceiling( timeout.TotalMilliseconds );
	}
}
