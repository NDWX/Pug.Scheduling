using System.Data.Common;
using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Data.Dapper;
using Pug.Scheduling.Data.Dapper.SchemaValidation;
using Pug.Scheduling.Data.Schema;
using Pug.Scheduling.DependencyInjection;
using Pug.Scheduling.Tests.Infrastructure;
using static Pug.Scheduling.Tests.SchemaManifestTests;
using PostgresMigration = Pug.Scheduling.Data.Postgres.DbUpSchemaMigration;
using PostgresMigrationOptions = Pug.Scheduling.Data.Postgres.DbUpSchemaMigrationOptions;
using SqliteMigration = Pug.Scheduling.Data.SQLite.DbUpSchemaMigration;
using SqliteMigrationOptions = Pug.Scheduling.Data.SQLite.DbUpSchemaMigrationOptions;
using PostgresData = Pug.Scheduling.Data.Postgres.DapperData;
using SqliteData = Pug.Scheduling.Data.SQLite.DapperData;

namespace Pug.Scheduling.Tests;

// The DbUp adapters, DbUpSchemaMigration (issue #66), on a fresh database of each provider per test:
// the provider's manifest applied in order and journaled, a re-run that changes nothing, and a failing
// verify that fails the migration and leaves its step unapplied and unjournaled. Then the opt-in start-up
// check of the schema release (SchemaReleaseCheckService, AddScheduleStoreSchemaValidation), on databases
// migrated by the adapters, in a host started as a real one is.
public abstract class SchemaMigrationTests
{
	protected abstract string Provider { get; }

	// A verify, in the provider's dialect, that always raises an error.
	protected abstract string FailingVerify { get; }

	// A database the migration cannot open.
	protected abstract string UnreachableConnectionString { get; }

	// A verify, in the provider's dialect, that selects a table's column and returns no row.
	protected abstract string SelectNothingFrom( string table );

	protected abstract Task<string> CreateDatabaseAsync();

	protected abstract Task DropDatabaseAsync( string connectionString );

	// The adapter's public entry point, with the provider's manifest.
	protected abstract IReadOnlyList<string> Migrate( string connectionString );

	// The adapter's test seam, with a manifest of the test's own.
	protected abstract IReadOnlyList<string> Migrate( string connectionString, SchemaManifest manifest );

	// The journal's step names in the order they were applied.
	protected abstract Task<string[]> ReadJournalAsync( string connectionString );

	protected abstract Task<bool> TableExistsAsync( string connectionString, string table );

	// Runs sql, which returns no rows, on the database.
	protected abstract Task ExecuteAsync( string connectionString, string sql );

	// The adapter's journal table.
	protected abstract string JournalTable { get; }

	// The provider's store. With releases, its sessions report them in place of the provider manifest's
	// releases (DapperData's test seam); without, they report the manifest's: today, none.
	protected abstract IApplicationData<IDataSession> Store( string connectionString, IReadOnlyList<string>? releases = null );

	private SchemaManifest Manifest => SchemaManifestTests.Manifest( Provider );

	protected async Task WithDatabaseAsync( Func<string, Task> test )
	{
		string connectionString = await CreateDatabaseAsync();

		try
		{
			await test( connectionString );
		}
		finally
		{
			await DropDatabaseAsync( connectionString );
		}
	}

	[Fact]
	public Task AFreshDatabaseIsGivenEveryStepInManifestOrder() => WithDatabaseAsync( async connectionString =>
	{
		string[] expected = Manifest.Steps.Select( step => step.Identity ).ToArray();

		IReadOnlyList<string> applied = Migrate( connectionString );

		Assert.Equal( expected, applied );
		Assert.Equal( expected, await ReadJournalAsync( connectionString ) );

		// Each step's verify passes on the migrated database.
		foreach( SchemaStep step in Manifest.Steps )
			Assert.True( await TableExistsAsync( connectionString, CreatedTable( step ) ), $"{step.Identity} created no table." );
	} );

	[Fact]
	public Task ARerunAppliesNothingAndLeavesTheJournalAsItWas() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString );
		string[] journal = await ReadJournalAsync( connectionString );

		Assert.Empty( Migrate( connectionString ) );
		Assert.Equal( journal, await ReadJournalAsync( connectionString ) );
	} );

	// Two steps: the first creates firstTable and passes its verify, the second creates secondTable and
	// fails its verify. The migration fails naming the second step; the first stays applied and
	// journaled, and the second's deploy is rolled back with it, unjournaled.
	[Fact]
	public Task AFailingVerifyFailsTheMigrationAndRollsItsStepBack() => WithDatabaseAsync( async connectionString =>
	{
		Dictionary<string, string> resources = new()
		{
			[ "Schema/p/first.deploy.sql" ] = "create table firstTable( c integer );\n",
			[ "Schema/p/first.verify.sql" ] = SelectNothingFrom( "firstTable" ),
			[ "Schema/p/first.rollback.sql" ] = "drop table firstTable;\n",
			[ "Schema/p/second.deploy.sql" ] = "create table secondTable( c integer );\n",
			[ "Schema/p/second.verify.sql" ] = FailingVerify,
			[ "Schema/p/second.rollback.sql" ] = "drop table secondTable;\n"
		};

		SchemaManifest manifest = Build( resources, Array.Empty<SchemaRelease>(),
										new[] { Plan( "p", Array.Empty<string>(), "first", "second" ) } );

		InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => Migrate( connectionString, manifest ) );

		Assert.Contains( "'p/second'", exception.Message );
		Assert.IsAssignableFrom<DbException>( exception.InnerException );

		Assert.Equal( new[] { "p/first" }, await ReadJournalAsync( connectionString ) );
		Assert.True( await TableExistsAsync( connectionString, "firstTable" ) );
		Assert.False( await TableExistsAsync( connectionString, "secondTable" ) );
	} );

	[Fact]
	public void AnUnreachableDatabaseFailsTheMigration()
	{
		InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => Migrate( UnreachableConnectionString ) );

		Assert.NotNull( exception.InnerException );
	}

	// --- The release markers, guarded by the release the database holds ---

	// A database recording a release other than 0.1.0 (set by hand here) is not migrated to 0.2.0: the
	// marker's update changes no row, so its verify fails the marker step, which rolls back unjournaled,
	// and the database keeps the release it recorded.
	[Fact]
	public Task ALaterReleasesMarkerFailsOnADatabaseAtAnotherRelease() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Released( 1 ) );
		await ExecuteAsync( connectionString, "update schedulingSchema set release = '0.0.9' where identifier = 1;" );

		InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => Migrate( connectionString, Released( 2 ) ) );

		Assert.Contains( "'0.2.0/schema-release'", exception.Message );
		Assert.DoesNotContain( "0.2.0/schema-release", await ReadJournalAsync( connectionString ) );
		Assert.Equal( "0.0.9", await ReadReleaseAsync( Store( connectionString ) ) );
	} );

	// The first release's marker inserts the row: on a database that already records a release (its
	// journal entry removed here, so DbUp runs the marker again), the table's primary key refuses it.
	[Fact]
	public Task TheFirstReleasesMarkerFailsOnADatabaseThatRecordsARelease() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Released( 1 ) );
		await ExecuteAsync( connectionString, $"delete from {JournalTable} where scriptname = '0.1.0/schema-release';" );

		InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => Migrate( connectionString, Released( 1 ) ) );

		Assert.Contains( "'0.1.0/schema-release'", exception.Message );
		Assert.Equal( "0.1.0", await ReadReleaseAsync( Store( connectionString ) ) );
	} );

	// --- The start-up check of the schema release ---

	private const string MigrateAdvice =
		"Migrate the database to release 0.2.0 (with your migration tool, such as MigrateSchedulingSchema from the " +
		"provider's DbUp package, or the release's SQL file) before starting the host.";

	private static readonly string[] AtFirst = { "0.1.0" };

	private static readonly string[] AtSecond = { "0.1.0", "0.2.0" };

	// The manifest of a package with releases: today's plans released as 0.1.0 and, from two releases on,
	// a release 0.2.0 that adds one table. Each release closes with the provider's marker step, which
	// records the release in the schedulingSchema table, so the check meets real releases before the first
	// one ships.
	private SchemaManifest Released( int releases )
	{
		Func<string, string?> resources = ProviderResources( Provider, new Dictionary<string, string>
		{
			[ "Schema/extra/extra-table.deploy.sql" ] = "create table extraTable( c integer );\n",
			[ "Schema/extra/extra-table.verify.sql" ] = SelectNothingFrom( "extraTable" ),
			[ "Schema/extra/extra-table.rollback.sql" ] = "drop table extraTable;\n"
		} );

		SchemaRelease[] all =
		{
			new( "0.1.0", Manifest.Unreleased ),
			new( "0.2.0", new[] { Plan( "extra", Array.Empty<string>(), "extra-table" ) } )
		};

		return new SchemaManifest( resources, "test store", all.Take( releases ).ToArray(), Array.Empty<SchemaPlan>(),
									ReleaseMarker( Provider ) );
	}

	// A hosted service that records whether the host started it.
	private sealed class StartRecorder : IHostedService
	{
		public bool Started { get; private set; }

		public Task StartAsync( CancellationToken cancellationToken )
		{
			Started = true;

			return Task.CompletedTask;
		}

		public Task StopAsync( CancellationToken cancellationToken ) => Task.CompletedTask;
	}

	// Starts and stops a host over store, as a scheduler host that opts into the check is built:
	// AddScheduling, then AddScheduleStoreSchemaValidation, which registers the check, come after another
	// hosted service (earlier), as a host may register its worker groups or retention first. Returns the
	// start's exception, or null when the host started.
	private static async Task<Exception?> StartHostAsync( IApplicationData<IDataSession> store, StartRecorder earlier )
	{
		using IHost host = new HostBuilder()
							.ConfigureServices( services =>
							{
								services.AddSingleton<IHostedService>( earlier );
								services.AddSingleton( store );
								services.AddSingleton( SecurityManagerFactory.CreateAlwaysAuthorized() );
								services.AddScheduling( new SequentialIdGenerator( "schedule" ) );
								services.AddScheduleStoreSchemaValidation();
							} )
							.Build();

		try
		{
			await host.StartAsync();
		}
		catch( Exception exception )
		{
			return exception;
		}

		await host.StopAsync();

		return null;
	}

	// Asserts that the host did not start, with an InvalidOperationException carrying message, and that
	// the hosted service registered before the check was never started.
	private static async Task AssertTheStartFailsAsync( IApplicationData<IDataSession> store, string message )
	{
		StartRecorder earlier = new();

		Exception? exception = await StartHostAsync( store, earlier );

		Assert.Equal( message, Assert.IsType<InvalidOperationException>( exception ).Message );
		Assert.False( earlier.Started );
	}

	// The release the database records, read through the provider's session as the check reads it.
	private static async Task<string?> ReadReleaseAsync( IApplicationData<IDataSession> store ) =>
		await store.ReadAsync( ( session, _ ) => ( (IScheduleStoreSchemaSession)session ).GetSchemaReleaseAsync(), context: 0 );

	[Fact]
	public Task TheHostStartsOnADatabaseAtTheReleaseItNeeds() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Released( 2 ) );
		IApplicationData<IDataSession> store = Store( connectionString, AtSecond );
		StartRecorder earlier = new();

		Assert.Equal( "0.2.0", await ReadReleaseAsync( store ) );
		Assert.Null( await StartHostAsync( store, earlier ) );
		Assert.True( earlier.Started );
	} );

	[Fact]
	public Task TheHostDoesNotStartOnADatabaseBehindIt() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Released( 1 ) );

		await AssertTheStartFailsAsync(
				Store( connectionString, AtSecond ),
				"The scheduling database is at schema release 0.1.0, but this host needs release 0.2.0. " + MigrateAdvice );
	} );

	[Fact]
	public Task TheHostDoesNotStartOnADatabaseAheadOfIt() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Released( 2 ) );

		await AssertTheStartFailsAsync(
				Store( connectionString, AtFirst ),
				"The scheduling database is at schema release 0.2.0, which this host's package does not know (its latest " +
				"release is 0.1.0): a newer host migrated it. Upgrade this host's Pug.Scheduling packages before starting it." );
	} );

	// Migrated with today's manifest, whose plans are all unreleased: the schedulingSchema table exists
	// but no release marker wrote its row.
	[Fact]
	public Task ADatabaseRecordingNoReleaseIsBehindAHostThatNeedsOne() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString );

		Assert.True( await TableExistsAsync( connectionString, "schedulingSchema" ) );
		Assert.Null( await ReadReleaseAsync( Store( connectionString ) ) );

		await AssertTheStartFailsAsync( Store( connectionString, AtSecond ), NoReleaseMessage );
	} );

	[Fact]
	public Task ADatabaseNeverMigratedIsBehindAHostThatNeedsARelease() => WithDatabaseAsync( async connectionString =>
	{
		// The catalog is read before the table, so the missing table reads as no release, not as an error.
		Assert.Null( await ReadReleaseAsync( Store( connectionString ) ) );

		await AssertTheStartFailsAsync( Store( connectionString, AtSecond ), NoReleaseMessage );
	} );

	private const string NoReleaseMessage =
		"The scheduling database records no schema release: it was never migrated, or only with schema plans that no " +
		"release has shipped. This host needs release 0.2.0. " + MigrateAdvice;

	// Today's package has no release: there is nothing to check a database against, so a database migrated
	// with today's plans starts, and so does one never migrated (it fails at its first query instead).
	[Fact]
	public Task BeforeTheFirstReleaseADatabaseRecordingNoReleaseStarts() => WithDatabaseAsync( async connectionString =>
	{
		Assert.Empty( await Store( connectionString ).ReadAsync(
						( session, _ ) => Task.FromResult( ( (IScheduleStoreSchemaSession)session ).SchemaReleases ), context: 0 ) );

		StartRecorder neverMigrated = new();

		Assert.Null( await StartHostAsync( Store( connectionString ), neverMigrated ) );
		Assert.True( neverMigrated.Started );

		Migrate( connectionString );

		StartRecorder migrated = new();

		Assert.Null( await StartHostAsync( Store( connectionString ), migrated ) );
		Assert.True( migrated.Started );
	} );

	// Before the package's first release, a database that records any release was migrated by a newer
	// package.
	[Fact]
	public Task BeforeTheFirstReleaseADatabaseRecordingAReleaseIsAhead() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Released( 1 ) );

		await AssertTheStartFailsAsync(
				Store( connectionString ),
				"The scheduling database is at schema release 0.1.0, which this host's package does not know (it has no " +
				"release yet): a newer host migrated it. Upgrade this host's Pug.Scheduling packages before starting it." );
	} );

	[Fact]
	public async Task TheHostDoesNotStartOnADatabaseItCannotReach()
	{
		StartRecorder earlier = new();

		Exception? exception = await StartHostAsync( Store( UnreachableConnectionString, AtSecond ), earlier );

		InvalidOperationException failure = Assert.IsType<InvalidOperationException>( exception );

		Assert.StartsWith( "The schema release of the scheduling database could not be checked, so the host does not start: " +
							"reading it failed (", failure.Message );
		Assert.EndsWith( "). Make sure the host can reach the database with its connection string.", failure.Message );
		Assert.NotNull( failure.InnerException );
		Assert.False( earlier.Started );
	}

	// A database the host reaches but cannot read the release from (here a schedulingSchema table of
	// another shape: no release column): the message points at the user's grants and the schema, not at
	// the connection.
	[Fact]
	public Task TheHostDoesNotStartOnADatabaseWhoseReleaseItCannotRead() => WithDatabaseAsync( async connectionString =>
	{
		await ExecuteAsync( connectionString, "create table schedulingSchema( identifier integer );" );

		StartRecorder earlier = new();

		Exception? exception = await StartHostAsync( Store( connectionString, AtSecond ), earlier );

		InvalidOperationException failure = Assert.IsType<InvalidOperationException>( exception );

		Assert.StartsWith( "The schema release of the scheduling database could not be checked, so the host does not start: " +
							"reading it failed (", failure.Message );
		Assert.EndsWith( "). Check that the database user may read the schedulingSchema table, and that the database holds " +
						"the schema of a Pug.Scheduling Dapper store, which this check validates.", failure.Message );
		Assert.IsAssignableFrom<DbException>( failure.InnerException );
		Assert.False( earlier.Started );
	} );

	private static string CreatedTable( SchemaStep step ) =>
		System.Text.RegularExpressions.Regex.Match( step.Deploy, @"^create table (\w+)\(" ).Groups[ 1 ].Value;
}

public class SqliteSchemaMigrationTests : SchemaMigrationTests
{
	protected override string Provider => "SQLite";

	// json() fails with "malformed JSON" on text that is not JSON: SQLite's way for a verify to raise.
	protected override string FailingVerify => "select json( 'the verify failed' );\n";

	protected override string UnreachableConnectionString =>
		$"Data Source={Path.Combine( Path.GetTempPath(), $"pug_scheduling_missing_{Guid.NewGuid():N}", "store.db" )};Mode=ReadWrite;Pooling=False;";

	protected override string SelectNothingFrom( string table ) => $"select c from {table} where 0;\n";

	protected override Task<string> CreateDatabaseAsync() =>
		Task.FromResult( $"Data Source={Path.Combine( Path.GetTempPath(), $"pug_scheduling_migration_{Guid.NewGuid():N}.db" )};Pooling=False;" );

	// WAL mode leaves the -wal and -shm files beside the database while a connection is open; with no
	// pooling, none is left open, but the files are removed if SQLite kept them.
	protected override Task DropDatabaseAsync( string connectionString )
	{
		string file = new SqliteConnectionStringBuilder( connectionString ).DataSource;

		foreach( string path in new[] { file, file + "-wal", file + "-shm" } )
			File.Delete( path );

		return Task.CompletedTask;
	}

	protected override IReadOnlyList<string> Migrate( string connectionString ) => SqliteMigration.MigrateSchedulingSchema( connectionString );

	protected override IApplicationData<IDataSession> Store( string connectionString, IReadOnlyList<string>? releases = null ) =>
		releases is null
			? new SqliteData( connectionString, SqliteFactory.Instance )
			: new SqliteData( connectionString, SqliteFactory.Instance, releases );

	protected override IReadOnlyList<string> Migrate( string connectionString, SchemaManifest manifest ) =>
		SqliteMigration.MigrateSchedulingSchema( connectionString, manifest, null );

	protected override async Task<string[]> ReadJournalAsync( string connectionString )
	{
		await using SqliteConnection connection = new( connectionString );

		return ( await connection.QueryAsync<string>(
						$"select ScriptName from {SqliteMigration.JournalTable} order by SchemaVersionID;" ) ).ToArray();
	}

	protected override async Task<bool> TableExistsAsync( string connectionString, string table )
	{
		await using SqliteConnection connection = new( connectionString );

		return await connection.ExecuteScalarAsync<long>(
					   "select count(*) from sqlite_master where type = 'table' and name = @table;", new { table } ) == 1;
	}

	protected override async Task ExecuteAsync( string connectionString, string sql )
	{
		await using SqliteConnection connection = new( connectionString );

		await connection.ExecuteAsync( sql );
	}

	protected override string JournalTable => SqliteMigration.JournalTable;

	// Another connection holds the database's write lock (BEGIN IMMEDIATE) throughout: with a command
	// timeout of one second, the migration gives up after waiting about that long, instead of the
	// connection string's 30 s, and applies nothing.
	[Fact]
	public Task ACommandTimeoutBoundsTheWaitForTheDatabasesLock() => WithDatabaseAsync( async connectionString =>
	{
		await using SqliteConnection holder = new( connectionString );
		await holder.OpenAsync();
		await holder.ExecuteAsync( "create table held( c integer );" );
		await using SqliteTransaction transaction = holder.BeginTransaction( deferred: false );

		System.Diagnostics.Stopwatch waited = System.Diagnostics.Stopwatch.StartNew();

		Assert.Throws<InvalidOperationException>( () => SqliteMigration.MigrateSchedulingSchema(
														connectionString, null,
														new SqliteMigrationOptions { CommandTimeout = TimeSpan.FromSeconds( 1 ) } ) );

		Assert.InRange( waited.Elapsed, TimeSpan.FromSeconds( 0.9 ), TimeSpan.FromSeconds( 15 ) );

		transaction.Rollback();

		Assert.False( await TableExistsAsync( connectionString, "schedule" ) );
	} );

	[Fact]
	public void ANonPositiveCommandTimeoutIsRefused()
	{
		Assert.Throws<ArgumentOutOfRangeException>( () => SqliteMigration.MigrateSchedulingSchema(
														"Data Source=unused", null, new SqliteMigrationOptions { CommandTimeout = TimeSpan.Zero } ) );
	}

	[Fact]
	public Task TheMigratedDatabaseIsInWalMode() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString );

		await using SqliteConnection connection = new( connectionString );

		Assert.Equal( "wal", await connection.ExecuteScalarAsync<string>( "PRAGMA journal_mode;" ) );
	} );

	// An in-memory database cannot be in WAL mode: the migration still applies every step and does not
	// fail. A shared-cache in-memory database lives while a connection to it is open, so the test keeps
	// one open across the migration's own connections.
	[Fact]
	public async Task AnInMemoryDatabaseIsMigratedWithoutWal()
	{
		string connectionString = $"Data Source=pug_scheduling_migration_{Guid.NewGuid():N};Mode=Memory;Cache=Shared;";

		await using SqliteConnection keepAlive = new( connectionString );
		await keepAlive.OpenAsync();

		Assert.Equal( SchemaManifestTests.Manifest( Provider ).Steps.Select( step => step.Identity ), Migrate( connectionString ) );
		Assert.Equal( "memory", await keepAlive.ExecuteScalarAsync<string>( "PRAGMA journal_mode;" ) );
	}
}

[Trait( "Category", "Postgres" )]
public class PostgresSchemaMigrationTests : SchemaMigrationTests
{
	protected override string Provider => "Postgres";

	protected override string FailingVerify => "do $$ begin raise exception 'the verify failed'; end $$;\n";

	// Port 1 on the loopback interface: nothing listens there, so the connection is refused at once.
	protected override string UnreachableConnectionString => "Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none;Timeout=5;";

	protected override string SelectNothingFrom( string table ) => $"select c from {table} where false;\n";

	protected override Task<string> CreateDatabaseAsync() => PostgresTestServer.CreateDatabaseAsync( "pug_scheduling_migration" );

	protected override Task DropDatabaseAsync( string connectionString ) => PostgresTestServer.DropDatabaseAsync( connectionString );

	protected override IReadOnlyList<string> Migrate( string connectionString ) => PostgresMigration.MigrateSchedulingSchema( connectionString );

	protected override IApplicationData<IDataSession> Store( string connectionString, IReadOnlyList<string>? releases = null ) =>
		releases is null
			? new PostgresData( connectionString, NpgsqlFactory.Instance )
			: new PostgresData( connectionString, NpgsqlFactory.Instance, releases );

	protected override IReadOnlyList<string> Migrate( string connectionString, SchemaManifest manifest ) =>
		PostgresMigration.MigrateSchedulingSchema( connectionString, manifest, null );

	protected override async Task<string[]> ReadJournalAsync( string connectionString )
	{
		await using NpgsqlConnection connection = new( connectionString );

		return ( await connection.QueryAsync<string>(
						$"select scriptname from {PostgresMigration.JournalTable} order by schemaversionsid;" ) ).ToArray();
	}

	// Table names are unquoted, so to_regclass folds them to lower case as the DDL did.
	protected override async Task<bool> TableExistsAsync( string connectionString, string table )
	{
		await using NpgsqlConnection connection = new( connectionString );

		return await connection.ExecuteScalarAsync<bool>( "select to_regclass( @table ) is not null;", new { table } );
	}

	protected override async Task ExecuteAsync( string connectionString, string sql )
	{
		await using NpgsqlConnection connection = new( connectionString );

		await connection.ExecuteAsync( sql );
	}

	protected override string JournalTable => PostgresMigration.JournalTable;

	// A connection of the test's that holds the migrations' advisory lock until it is disposed. It is not
	// pooled, so disposing it ends its session, which releases the lock.
	private static async Task<NpgsqlConnection> HoldAdvisoryLockAsync( string connectionString )
	{
		NpgsqlConnection connection = new( new NpgsqlConnectionStringBuilder( connectionString ) { Pooling = false }.ConnectionString );

		await connection.OpenAsync();
		await connection.ExecuteAsync( "select pg_advisory_lock( @key );", new { key = PostgresMigration.AdvisoryLockKey } );

		return connection;
	}

	// Hosts starting at once, while the test holds the advisory lock: all four migrations wait for it
	// (pg_locks lists each wait as an advisory lock not granted) and none applies anything. Once the test
	// releases the lock, they run one after the other: every migration succeeds, each step is applied by
	// exactly one of them, and journaled once.
	[Fact]
	public Task ConcurrentMigrationsWaitForTheAdvisoryLockAndApplyEachStepOnce() => WithDatabaseAsync( async connectionString =>
	{
		string[] expected = SchemaManifestTests.Manifest( Provider ).Steps.Select( step => step.Identity ).ToArray();

		Task<IReadOnlyList<string>>[] migrations;

		await using( NpgsqlConnection holder = await HoldAdvisoryLockAsync( connectionString ) )
		{
			migrations = Enumerable.Range( 0, 4 ).Select( _ => Task.Run( () => Migrate( connectionString ) ) ).ToArray();

			// Polls until the four migrations wait for the lock. The bound only keeps a migration that never
			// reaches the lock (a defect) from hanging the test; the loop ends as soon as all four wait.
			const string waiting =
				"select count(*) from pg_locks where locktype = 'advisory' and not granted " +
				"and database = ( select oid from pg_database where datname = current_database() );";

			System.Diagnostics.Stopwatch polled = System.Diagnostics.Stopwatch.StartNew();

			while( await holder.ExecuteScalarAsync<long>( waiting ) < 4 )
			{
				Assert.True( polled.Elapsed < TimeSpan.FromSeconds( 30 ), "The four migrations did not all wait for the advisory lock." );
				Assert.DoesNotContain( migrations, migration => migration.IsCompleted );

				await Task.Delay( 20 );
			}

			Assert.DoesNotContain( migrations, migration => migration.IsCompleted );
			Assert.False( await TableExistsAsync( connectionString, JournalTable ) );
			Assert.False( await TableExistsAsync( connectionString, "schedule" ) );
		}

		IReadOnlyList<string>[] applied = await Task.WhenAll( migrations );

		Assert.Equal( expected.Order( StringComparer.Ordinal ),
					applied.SelectMany( identities => identities ).Order( StringComparer.Ordinal ) );
		Assert.Equal( expected, await ReadJournalAsync( connectionString ) );
	} );

	// The journal lives in the connection's current schema, the first schema of its search_path that
	// exists, beside the store's tables. Store A is migrated in public; store B's connection names
	// "b,public": its tables and its journal are created in b, and its migration does not read A's journal
	// in public (which an unqualified journal name would find through the search path, applying nothing).
	[Fact]
	public Task TheJournalLivesInTheConnectionsCurrentSchema() => WithDatabaseAsync( async connectionString =>
	{
		string[] expected = SchemaManifestTests.Manifest( Provider ).Steps.Select( step => step.Identity ).ToArray();

		Assert.Equal( expected, Migrate( connectionString ) );
		await ExecuteAsync( connectionString, "create schema b;" );

		string inB = new NpgsqlConnectionStringBuilder( connectionString ) { SearchPath = "b,public" }.ConnectionString;

		Assert.Equal( expected, Migrate( inB ) );
		Assert.Empty( Migrate( inB ) );

		Assert.True( await TableExistsAsync( connectionString, $"b.{JournalTable}" ) );
		Assert.True( await TableExistsAsync( connectionString, "b.schedule" ) );
		Assert.True( await TableExistsAsync( connectionString, "b.schedulingSchema" ) );

		await using NpgsqlConnection connection = new( connectionString );

		Assert.Equal( expected, await connection.QueryAsync<string>(
										$"select scriptname from b.{JournalTable} order by schemaversionsid;" ) );
		Assert.Equal( expected, await ReadJournalAsync( connectionString ) );
	} );

	// No schema of the search_path exists: there is nowhere to create the tables, and the migration says
	// so before it applies anything.
	[Fact]
	public Task ASearchPathWithoutAnExistingSchemaFailsTheMigration() => WithDatabaseAsync( async connectionString =>
	{
		string nowhere = new NpgsqlConnectionStringBuilder( connectionString ) { SearchPath = "nowhere" }.ConnectionString;

		InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => Migrate( nowhere ) );

		Assert.Contains( "no schema of the connection's search_path exists", exception.Message );
		Assert.False( await TableExistsAsync( connectionString, JournalTable ) );
	} );

	// The unlock finds the lock not held by the migration's session, as behind a pooler in transaction
	// mode, which ran the lock and the unlock on different server connections. The test stands in for the
	// pooler by releasing the lock on that session just before the unlock. The migration throws, saying
	// its steps were applied, and they were: applied and journaled, so migrating again applies nothing.
	[Fact]
	public Task AnUnlockThatFindsTheLockNotHeldFailsTheMigration() => WithDatabaseAsync( async connectionString =>
	{
		SchemaManifest manifest = SchemaManifestTests.Manifest( Provider );
		string[] expected = manifest.Steps.Select( step => step.Identity ).ToArray();

		InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => PostgresMigration.MigrateSchedulingSchema(
				connectionString, manifest, null, null,
				lockConnection =>
				{
					using NpgsqlCommand command = new( "select pg_advisory_unlock( @key );", lockConnection );

					command.Parameters.AddWithValue( "key", PostgresMigration.AdvisoryLockKey );
					Assert.Equal( true, command.ExecuteScalar() );
				} ) );

		Assert.Contains( $"applied its steps ({expected.Length} of them)", exception.Message );
		Assert.Contains( "did not hold its advisory lock", exception.Message );
		Assert.Contains( "pooler in transaction or statement mode", exception.Message );
		Assert.Equal( expected, await ReadJournalAsync( connectionString ) );
		Assert.Empty( Migrate( connectionString ) );
	} );

	// Another migration holds the advisory lock past the advisory lock timeout: the migration gives up
	// and applies nothing.
	[Fact]
	public Task AnAdvisoryLockTimeoutFailsTheMigrationWhileAnotherHoldsTheLock() => WithDatabaseAsync( async connectionString =>
	{
		await using( await HoldAdvisoryLockAsync( connectionString ) )
		{
			InvalidOperationException exception = Assert.Throws<InvalidOperationException>( () => PostgresMigration.MigrateSchedulingSchema(
					connectionString, null, new PostgresMigrationOptions { AdvisoryLockTimeout = TimeSpan.FromMilliseconds( 300 ) } ) );

			Assert.Contains( "another migration of this database holds its advisory lock", exception.Message );
			Assert.Equal( "55P03", Assert.IsType<PostgresException>( exception.InnerException ).SqlState );
		}

		Assert.False( await TableExistsAsync( connectionString, JournalTable ) );
		Assert.False( await TableExistsAsync( connectionString, "schedule" ) );
	} );

	// Two steps: p/first creates firstTable, p/second runs as given. The migration with the options fails
	// at p/second, which rolls back unjournaled, while p/first stays applied.
	private async Task<InvalidOperationException> FailsAtTheSecondStepAsync( string connectionString, string secondDeploy,
																			string secondVerify, PostgresMigrationOptions options )
	{
		Dictionary<string, string> resources = new()
		{
			[ "Schema/p/first.deploy.sql" ] = "create table firstTable( c integer );\n",
			[ "Schema/p/first.verify.sql" ] = SelectNothingFrom( "firstTable" ),
			[ "Schema/p/first.rollback.sql" ] = "drop table firstTable;\n",
			[ "Schema/p/second.deploy.sql" ] = secondDeploy,
			[ "Schema/p/second.verify.sql" ] = secondVerify,
			[ "Schema/p/second.rollback.sql" ] = "select 1;\n"
		};

		SchemaManifest first = Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "p", Array.Empty<string>(), "first" ) } );
		SchemaManifest both = Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "p", Array.Empty<string>(), "first", "second" ) } );

		Migrate( connectionString, first );

		InvalidOperationException exception = Assert.Throws<InvalidOperationException>(
				() => PostgresMigration.MigrateSchedulingSchema( connectionString, both, null, options ) );

		Assert.Contains( "'p/second'", exception.Message );
		Assert.Equal( new[] { "p/first" }, await ReadJournalAsync( connectionString ) );

		return exception;
	}

	// A statement that runs past the command timeout is cancelled, and its step rolls back.
	[Fact]
	public Task ACommandTimeoutFailsTheStepAndRollsItBack() => WithDatabaseAsync( async connectionString =>
	{
		await FailsAtTheSecondStepAsync( connectionString,
										"create table slowTable( c integer );\nselect pg_sleep( 10 );\n", SelectNothingFrom( "slowTable" ),
										new PostgresMigrationOptions { CommandTimeout = TimeSpan.FromSeconds( 1 ) } );

		Assert.False( await TableExistsAsync( connectionString, "slowTable" ) );
	} );

	// A step that waits for a table another session has locked gives up at the lock timeout, and rolls
	// back.
	[Fact]
	public Task ALockTimeoutFailsTheStepAndRollsItBack() => WithDatabaseAsync( async connectionString =>
	{
		Migrate( connectionString, Build( new Dictionary<string, string>
		{
			[ "Schema/p/first.deploy.sql" ] = "create table firstTable( c integer );\n",
			[ "Schema/p/first.verify.sql" ] = SelectNothingFrom( "firstTable" ),
			[ "Schema/p/first.rollback.sql" ] = "drop table firstTable;\n"
		}, Array.Empty<SchemaRelease>(), new[] { Plan( "p", Array.Empty<string>(), "first" ) } ) );

		await using NpgsqlConnection holder = new( connectionString );
		await holder.OpenAsync();
		await using NpgsqlTransaction transaction = await holder.BeginTransactionAsync();
		await holder.ExecuteAsync( "lock table firstTable in access exclusive mode;", transaction: transaction );

		InvalidOperationException exception = await FailsAtTheSecondStepAsync(
				connectionString, "alter table firstTable add column d integer;\n", "select d from firstTable where false;\n",
				new PostgresMigrationOptions { LockTimeout = TimeSpan.FromMilliseconds( 200 ) } );

		Assert.Equal( "55P03", Assert.IsAssignableFrom<PostgresException>( exception.InnerException ).SqlState );

		await transaction.RollbackAsync();

		await using NpgsqlConnection connection = new( connectionString );

		Assert.Equal( 0L, await connection.ExecuteScalarAsync<long>(
							"select count(*) from information_schema.columns where table_name = 'firsttable' and column_name = 'd';" ) );
	} );

	[Theory]
	[InlineData( "CommandTimeout" )]
	[InlineData( "LockTimeout" )]
	[InlineData( "AdvisoryLockTimeout" )]
	public void ANonPositiveOptionIsRefused( string option )
	{
		PostgresMigrationOptions options = option switch
		{
			"CommandTimeout" => new PostgresMigrationOptions { CommandTimeout = TimeSpan.Zero },
			"LockTimeout" => new PostgresMigrationOptions { LockTimeout = TimeSpan.FromSeconds( -1 ) },
			_ => new PostgresMigrationOptions { AdvisoryLockTimeout = TimeSpan.Zero }
		};

		ArgumentOutOfRangeException exception = Assert.Throws<ArgumentOutOfRangeException>(
				() => PostgresMigration.MigrateSchedulingSchema( "Host=unused", null, options ) );

		Assert.Contains( $"DbUpSchemaMigrationOptions.{option} must be positive.", exception.Message );
	}
}
