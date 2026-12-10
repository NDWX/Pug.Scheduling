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
using SqliteMigration = Pug.Scheduling.Data.SQLite.DbUpSchemaMigration;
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

	// Hosts starting at once: the advisory lock runs their migrations one after the other, so every
	// migration succeeds, each step is applied by exactly one of them, and journaled once.
	[Fact]
	public Task ConcurrentMigrationsApplyEachStepOnce() => WithDatabaseAsync( async connectionString =>
	{
		string[] expected = SchemaManifestTests.Manifest( Provider ).Steps.Select( step => step.Identity ).ToArray();

		IReadOnlyList<string>[] applied = await Task.WhenAll(
					Enumerable.Range( 0, 4 ).Select( _ => Task.Run( () => Migrate( connectionString ) ) ) );

		Assert.Equal( expected.Order( StringComparer.Ordinal ),
					applied.SelectMany( identities => identities ).Order( StringComparer.Ordinal ) );
		Assert.Equal( expected, await ReadJournalAsync( connectionString ) );
	} );

	// The journal follows the connection's search_path, like the store's tables: with a Search Path
	// naming a schema of the store's own, the tables and the journal are created there, nothing in
	// public, and a re-run finds the journal again.
	[Fact]
	public Task TheJournalFollowsTheConnectionsSearchPath() => WithDatabaseAsync( async connectionString =>
	{
		await using( NpgsqlConnection connection = new( connectionString ) )
			await connection.ExecuteAsync( "create schema scheduling;" );

		string inSchema = new NpgsqlConnectionStringBuilder( connectionString ) { SearchPath = "scheduling" }.ConnectionString;

		Assert.NotEmpty( Migrate( inSchema ) );
		Assert.Empty( Migrate( inSchema ) );

		Assert.True( await TableExistsAsync( connectionString, $"scheduling.{PostgresMigration.JournalTable}" ) );
		Assert.True( await TableExistsAsync( connectionString, "scheduling.schedule" ) );
		Assert.False( await TableExistsAsync( connectionString, $"public.{PostgresMigration.JournalTable}" ) );
		Assert.False( await TableExistsAsync( connectionString, "public.schedule" ) );
	} );
}
