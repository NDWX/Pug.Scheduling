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
		// Several hosts may start at once: each migration first takes the advisory lock (AdvisoryLockKey),
		// so they run one after the other, and each later one finds the earlier one's steps journaled.
		public static IReadOnlyList<string> MigrateSchedulingSchema( string connectionString, ILogger? logger = null ) =>
			MigrateSchedulingSchema( connectionString, ScheduleStoreSchema.Manifest, logger );

		// The seam the tests use to migrate with a manifest of their own.
		internal static IReadOnlyList<string> MigrateSchedulingSchema( string connectionString, SchemaManifest manifest, ILogger? logger )
		{
			// Transaction per step; no variable substitution, so no "$word$" in the SQL is rewritten. The
			// journal's schema is null: the table name is then left unqualified, so it is created and found
			// through the connection's search_path, like the store's tables. Naming "public" would pin it
			// there even when the store's tables follow a search_path set on the connection or the role.
			// The upgrader's schema is null too: given only a connection string, DbUp would take the
			// connection string's Search Path as a schema and create a schema of that name (the whole list,
			// commas included) before the first step.
			UpgradeEngineBuilder builder = DeployChanges.To.PostgresqlDatabase( connectionString, schema: null )
														.WithTransactionPerScript()
														.WithVariablesDisabled()
														.JournalToPostgresqlTable( null, JournalTable );

			// DbUp sorts scripts by RunGroupOrder, then by name: the step's position keeps manifest order.
			int position = 0;

			foreach( SchemaStep step in manifest.Steps )
				builder = builder.WithScript( step.Identity, step.Script, new SqlScriptOptions { RunGroupOrder = position++ } );

			builder = logger is null ? builder.LogToNowhere() : builder.LogTo( logger );

			UpgradeEngine engine = builder.Build();

			// The lock is held by a connection of its own, outside DbUp's connections and transactions. It is
			// not pooled: closing it ends its session, which releases a session-level advisory lock, whereas a
			// pooled connection's session would live on in the pool, still holding the lock, if the unlock
			// below failed.
			NpgsqlConnectionStringBuilder lockConnectionString = new( connectionString ) { Pooling = false };

			DatabaseUpgradeResult result;

			using( NpgsqlConnection lockConnection = new( lockConnectionString.ConnectionString ) )
			{
				try
				{
					lockConnection.Open();

					// Waits, with no time limit (CommandTimeout 0), until no other session of this database holds
					// the lock: until another host's migration releases it, or that host's session ends. A
					// migration that hangs therefore holds every other host's start.
					using NpgsqlCommand command = new( "select pg_advisory_lock( @key );", lockConnection );

					command.CommandTimeout = 0;
					command.Parameters.AddWithValue( "key", AdvisoryLockKey );
					command.ExecuteNonQuery();
				}
				catch( NpgsqlException exception )
				{
					// An unreachable database fails here, before DbUp runs: reported like DbUp's own failures.
					throw new InvalidOperationException(
							$"The scheduling schema migration could not take its advisory lock: {exception.Message}", exception );
				}

				try
				{
					result = engine.PerformUpgrade();
				}
				finally
				{
					try
					{
						using NpgsqlCommand command = new( "select pg_advisory_unlock( @key );", lockConnection );

						command.Parameters.AddWithValue( "key", AdvisoryLockKey );
						command.ExecuteNonQuery();
					}
					catch( NpgsqlException )
					{
						// The connection is broken: its session is gone, or ends when the connection is disposed
						// below, and the lock with it. The upgrade's own outcome is what the caller needs.
					}
				}
			}

			// DbUp names no step when it failed before the first one (reading its journal, for example).
			if( !result.Successful )
				throw new InvalidOperationException(
						result.ErrorScript is null
							? $"The scheduling schema migration failed: {result.Error?.Message}"
							: $"The scheduling schema migration failed at step '{result.ErrorScript.Name}': {result.Error?.Message}",
						result.Error );

			return result.Scripts.Select( script => script.Name ).ToArray();
		}
	}
}
