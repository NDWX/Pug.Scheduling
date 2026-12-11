using DbUp;
using DbUp.Builder;
using DbUp.Engine;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using Pug.Scheduling.Data.Schema;

namespace Pug.Scheduling.Data.SQLite
{
	// Migrates a SQLite schedule store with DbUp: every step of the provider's manifest
	// (ScheduleStoreSchema) that the database's journal does not list yet, in manifest order, then sets
	// the database's journal mode to WAL, which the store needs. A database migrated this way must be
	// migrated by DbUp, through this class, for its whole life: no other migration tool reads this
	// journal.
	//
	// It takes no lock: a SQLite database belongs to one host, which migrates it once, before it starts.
	public static class DbUpSchemaMigration
	{
		// DbUp's journal of the store's steps, one row per applied step, named by the step's identity
		// ("plan/step", or "<release>/schema-release").
		public const string JournalTable = "schedulingSchemaJournal";

		// Applies the steps the database lacks and returns their identities in the order they were
		// applied (empty when the database was current). The manifest's unreleased plans are applied too:
		// development and test databases need them, and a release build fails while any plan is
		// unreleased (SchemaReleaseTests), so a shipped package has none.
		//
		// Each step runs in a transaction of its own, its verify after its deploy (SchemaStep.Script), and
		// its journal row is written in the same transaction: a failing step leaves nothing of itself, and
		// the steps before it stay applied and journaled. A failure throws an InvalidOperationException
		// naming the step, with DbUp's error as its inner exception.
		//
		// DbUp's SQLite connection manager splits a script only at a line holding nothing but ";", which
		// no step's SQL contains (SchemaManifestTests), so each step runs as ONE command through
		// ExecuteNonQuery. Microsoft.Data.Sqlite's ExecuteNonQuery discards the errors of the statements
		// after the first one that returns columns; a step's deploy returns none and its verify is a single
		// statement, last in the script, so the verify is that first statement and its error is thrown.
		//
		// WAL needs a file database: an in-memory one keeps its "memory" journal mode, which is logged as a
		// warning (when a logger is given) and does not fail the migration.
		//
		// options sets how long a step waits for the database's lock (DbUpSchemaMigrationOptions); without
		// it, the connection string's Default Timeout does. An option that is not positive throws an
		// ArgumentOutOfRangeException.
		public static IReadOnlyList<string> MigrateSchedulingSchema( string connectionString, ILogger? logger = null,
																	DbUpSchemaMigrationOptions? options = null ) =>
			MigrateSchedulingSchema( connectionString, ScheduleStoreSchema.Manifest, logger, options );

		// The seam the tests use to migrate with a manifest of their own.
		internal static IReadOnlyList<string> MigrateSchedulingSchema( string connectionString, SchemaManifest manifest, ILogger? logger,
																	DbUpSchemaMigrationOptions? options = null )
		{
			options ??= new DbUpSchemaMigrationOptions();

			// A null limit compares false, so only a limit given is checked.
			if( options.CommandTimeout <= TimeSpan.Zero )
				throw new ArgumentOutOfRangeException( nameof( options ), options.CommandTimeout,
														"DbUpSchemaMigrationOptions.CommandTimeout must be positive." );

			// The limit is the migration's connections' Default Timeout, in whole seconds (rounded up, so a
			// limit under a second does not become 0, which means none): each step begins with BEGIN
			// IMMEDIATE, whose wait for the database's write lock Microsoft.Data.Sqlite bounds by the
			// connection's Default Timeout, not by a command's timeout, and each command's timeout defaults to
			// it as well.
			if( options.CommandTimeout is not null )
				connectionString = new SqliteConnectionStringBuilder( connectionString )
									{
										DefaultTimeout = (int)Math.Ceiling( options.CommandTimeout.Value.TotalSeconds )
									}.ConnectionString;

			// Transaction per step; no variable substitution, so no "$word$" in the SQL is rewritten.
			UpgradeEngineBuilder builder = DeployChanges.To.SqliteDatabase( connectionString )
														.WithTransactionPerScript()
														.WithVariablesDisabled()
														.JournalToSqliteTable( JournalTable );

			// DbUp sorts scripts by RunGroupOrder, then by name: the step's position keeps manifest order.
			int position = 0;

			foreach( SchemaStep step in manifest.Steps )
				builder = builder.WithScript( step.Identity, step.Script, new SqlScriptOptions { RunGroupOrder = position++ } );

			builder = logger is null ? builder.LogToNowhere() : builder.LogTo( logger );

			DatabaseUpgradeResult result = builder.Build().PerformUpgrade();

			// DbUp names no step when it failed before the first one (opening the database, for example).
			if( !result.Successful )
				throw new InvalidOperationException(
						result.ErrorScript is null
							? $"The scheduling schema migration failed: {result.Error?.Message}"
							: $"The scheduling schema migration failed at step '{result.ErrorScript.Name}': {result.Error?.Message}",
						result.Error );

			// Set after every successful migration, whether or not it applied a step: the mode persists in the
			// database file, so this is a no-op on a database already in WAL mode. The pragma answers the
			// mode the database is in afterwards.
			string? journalMode;

			try
			{
				using SqliteConnection connection = new( connectionString );
				connection.Open();

				using SqliteCommand command = connection.CreateCommand();
				command.CommandText = "PRAGMA journal_mode=WAL;";

				journalMode = command.ExecuteScalar() as string;
			}
			catch( SqliteException exception )
			{
				throw new InvalidOperationException(
						$"The scheduling schema was migrated, but setting the database's WAL journal mode failed: {exception.Message}",
						exception );
			}

			if( !string.Equals( journalMode, "wal", StringComparison.OrdinalIgnoreCase ) )
				logger?.LogWarning(
						"The SQLite schedule store's journal mode is {JournalMode}, not WAL: WAL needs a file database.",
						journalMode );

			return result.Scripts.Select( script => script.Name ).ToArray();
		}
	}
}
