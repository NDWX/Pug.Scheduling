using System.Data.Common;
using System.Reflection;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.Sqlite;
using Npgsql;
using Pug.Scheduling.Data.Dapper;
using Pug.Scheduling.Tests.Infrastructure;
using static Pug.Scheduling.Tests.SchemaManifestTests;

namespace Pug.Scheduling.Tests;

// The DBA file, SchemaManifest.Render (issue #66): its shape on a manifest built here, with no database.
public class SchemaRenderTests
{
	// Plan a (step x) in release 0.1.0, plan b (step y) in 0.2.0, and plan c (step z) unreleased.
	private static SchemaManifest TwoReleasesAndAnUnreleasedPlan() =>
		Build( Resources( "a/x", "b/y", "c/z" ),
				new[]
				{
					new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
					new SchemaRelease( "0.2.0", new[] { Plan( "b", new[] { "a" }, "y" ) } )
				},
				new[] { Plan( "c", new[] { "b" }, "z" ) } );

	private static string[] StepHeadings( string file ) =>
		file.Split( '\n' ).Where( line => line.StartsWith( "-- step ", StringComparison.Ordinal ) ).ToArray();

	[Fact]
	public void AFileAfterAReleaseHoldsTheLaterReleasesStepsEachInItsOwnTransaction()
	{
		SchemaManifest manifest = TwoReleasesAndAnUnreleasedPlan();

		string file = manifest.Render( "0.1.0" );

		// The header: every line before the first step is a comment, and it names what the file covers,
		// what the database must hold, and how it must be run.
		string header = file[ ..file.IndexOf( "\n\n-- step ", StringComparison.Ordinal ) ];

		Assert.All( header.Split( '\n' ), line => Assert.StartsWith( "-- ", line ) );
		Assert.StartsWith( "-- Pug.Scheduling: the schema upgrade of the test store, to run by hand.\n", header );
		Assert.Contains( "-- Releases applied: 0.2.0.\n", header );
		Assert.Contains( "-- The database must already hold release 0.1.0 ", header );
		Assert.Contains( "migrated by hand, with the file of each later release, for its\n-- whole life", header );
		Assert.Contains( "psql -v ON_ERROR_STOP=1", header );
		Assert.Contains( "-bail (or .bail on) on SQLite", header );
		Assert.DoesNotContain( "FOR TESTING ONLY", header );

		Assert.Equal( new[] { "-- step b/y (release 0.2.0)", "-- step 0.2.0/schema-release (release 0.2.0)" }, StepHeadings( file ) );

		SchemaStep y = manifest.Steps[ 2 ];
		SchemaStep marker = manifest.Steps[ 3 ];

		Assert.EndsWith( "\n\n-- step b/y (release 0.2.0)\nbegin;\n" + y.Script.TrimEnd( '\n' ) + "\ncommit;\n" +
						"\n-- step 0.2.0/schema-release (release 0.2.0)\nbegin;\n" + marker.Script + "\ncommit;\n",
						file );
		Assert.DoesNotContain( "\r", file );
	}

	[Fact]
	public void AFileForANewDatabaseHoldsEveryRelease()
	{
		string file = TwoReleasesAndAnUnreleasedPlan().Render( null );

		Assert.Contains( "-- Releases applied: 0.1.0, 0.2.0.\n", file );
		Assert.Contains( "-- The database must be new: it must hold no release and none of the store's tables.\n", file );
		Assert.Equal( new[]
					{
						"-- step a/x (release 0.1.0)", "-- step 0.1.0/schema-release (release 0.1.0)",
						"-- step b/y (release 0.2.0)", "-- step 0.2.0/schema-release (release 0.2.0)"
					},
					StepHeadings( file ) );
	}

	// The unreleased plans are in the file only through the tests' option, and the header says so.
	[Fact]
	public void UnreleasedPlansAreRenderedOnlyForTesting()
	{
		string file = TwoReleasesAndAnUnreleasedPlan().Render( "0.2.0", includeUnreleased: true );

		Assert.Contains( "-- Releases applied: none.\n", file );
		Assert.Contains( "-- FOR TESTING ONLY: it also applies the unreleased plans c; never run it on a database that is kept.\n", file );
		Assert.Equal( new[] { "-- step c/z (unreleased)" }, StepHeadings( file ) );

		Assert.Empty( StepHeadings( TwoReleasesAndAnUnreleasedPlan().Render( "0.2.0" ) ) );
	}

	[Fact]
	public void AnUnknownReleaseIsRefused()
	{
		ArgumentException exception = Assert.Throws<ArgumentException>( () => TwoReleasesAndAnUnreleasedPlan().Render( "0.3.0" ) );

		Assert.Equal( "afterRelease", exception.ParamName );
	}
}

// The DBA file applied raw to a fresh database of each provider, the way a database administrator's
// client runs it: every statement's error stops the run.
public abstract class SchemaRenderApplyTests
{
	protected abstract string Provider { get; }

	// A verify, in the provider's dialect, that always raises an error.
	protected abstract string FailingVerify { get; }

	// A verify, in the provider's dialect, that selects a table's column and returns no row: a
	// statement that returns columns.
	protected abstract string SelectNothingFrom( string table );

	protected abstract Task<string> CreateDatabaseAsync();

	protected abstract Task DropDatabaseAsync( string connectionString );

	// Runs SQL text holding many statements so that any statement's error is thrown.
	protected abstract Task ApplyAsync( string connectionString, string sql );

	protected abstract Task<bool> TableExistsAsync( string connectionString, string table );

	private SchemaManifest Manifest => SchemaManifestTests.Manifest( Provider );

	private static string CreatedTable( SchemaStep step ) => Regex.Match( step.Deploy, @"^create table (\w+)\(" ).Groups[ 1 ].Value;

	private async Task WithDatabaseAsync( Func<string, Task> test )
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

	private static async Task<string?> ReleaseAsync( DbConnection connection ) =>
		await connection.QuerySingleOrDefaultAsync<string>( "select release from schedulingSchema;" );

	// Today's schema, every plan of which is unreleased: the file the tests' option renders creates
	// every table, and each step's verify passes again afterwards.
	[Fact]
	public Task TodaysSchemaRenderedWithItsUnreleasedPlansApplies() => WithDatabaseAsync( async connectionString =>
	{
		await ApplyAsync( connectionString, Manifest.Render( null, includeUnreleased: true ) );

		foreach( SchemaStep step in Manifest.Steps )
		{
			Assert.True( await TableExistsAsync( connectionString, CreatedTable( step ) ), $"{step.Identity} created no table." );

			await ApplyAsync( connectionString, step.Verify );
		}
	} );

	// Today's plans as a first release 0.1.0, then a release 0.2.0 adding one step: the file for a new
	// database records 0.1.0, and the file after 0.1.0, applied to that database, records 0.2.0. Each
	// manifest reads the provider assembly's resources, plus the 0.2.0 step's SQL given here.
	[Fact]
	public Task ReleasedFilesApplyInTurnAndRecordTheirRelease() => WithDatabaseAsync( async connectionString =>
	{
		Assembly assembly = ProviderAssembly( Provider );
		Dictionary<string, string> extra = new()
		{
			[ "Schema/extra/extra-table.deploy.sql" ] = "create table extraTable( c integer );\n",
			[ "Schema/extra/extra-table.verify.sql" ] = SelectNothingFrom( "extraTable" ),
			[ "Schema/extra/extra-table.rollback.sql" ] = "drop table extraTable;\n"
		};

		string? ReadResource( string name )
		{
			if( extra.TryGetValue( name, out string? sql ) )
				return sql;

			using Stream? stream = assembly.GetManifestResourceStream( name );

			if( stream is null )
				return null;

			using StreamReader reader = new( stream );

			return reader.ReadToEnd();
		}

		SchemaRelease first = new( "0.1.0", Manifest.Unreleased );
		SchemaRelease second = new( "0.2.0", new[] { Plan( "extra", Array.Empty<string>(), "extra-table" ) } );

		SchemaManifest atFirst = new( ReadResource, "test store", new[] { first }, Array.Empty<SchemaPlan>(), ReleaseMarker( Provider ) );
		SchemaManifest atSecond = new( ReadResource, "test store", new[] { first, second }, Array.Empty<SchemaPlan>(), ReleaseMarker( Provider ) );

		string newDatabase = atFirst.Render( null );

		Assert.DoesNotContain( "(unreleased)", newDatabase );

		await ApplyAsync( connectionString, newDatabase );

		await using( DbConnection connection = Connect( connectionString ) )
			Assert.Equal( "0.1.0", await ReleaseAsync( connection ) );

		await ApplyAsync( connectionString, atSecond.Render( "0.1.0" ) );

		await using( DbConnection connection = Connect( connectionString ) )
			Assert.Equal( "0.2.0", await ReleaseAsync( connection ) );

		Assert.True( await TableExistsAsync( connectionString, "extraTable" ) );
	} );

	// A step whose verify fails fails the file, after an earlier step whose verify returned columns (the
	// statement after which Microsoft.Data.Sqlite's ExecuteNonQuery would discard errors). The failed
	// step rolls back and the earlier one stays.
	[Fact]
	public Task AFailingVerifyFailsTheFileAndRollsItsStepBack() => WithDatabaseAsync( async connectionString =>
	{
		await Assert.ThrowsAnyAsync<DbException>( () => ApplyAsync( connectionString, FailingFile() ) );

		Assert.True( await TableExistsAsync( connectionString, "firstTable" ) );
		Assert.False( await TableExistsAsync( connectionString, "secondTable" ) );
	} );

	// Two steps: the first creates firstTable and passes its verify, the second creates secondTable and
	// fails its verify.
	protected string FailingFile()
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

		return Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "p", Array.Empty<string>(), "first", "second" ) } )
				.Render( null, includeUnreleased: true );
	}

	protected abstract DbConnection Connect( string connectionString );
}

public class SqliteSchemaRenderApplyTests : SchemaRenderApplyTests
{
	protected override string Provider => "SQLite";

	// json() fails with "malformed JSON" on text that is not JSON: SQLite's way for a verify to raise.
	protected override string FailingVerify => "select json( 'the verify failed' );\n";

	protected override string SelectNothingFrom( string table ) => $"select c from {table} where 0;\n";

	protected override Task<string> CreateDatabaseAsync() =>
		Task.FromResult( $"Data Source={Path.Combine( Path.GetTempPath(), $"pug_scheduling_render_{Guid.NewGuid():N}.db" )};Pooling=False;" );

	protected override Task DropDatabaseAsync( string connectionString )
	{
		File.Delete( new SqliteConnectionStringBuilder( connectionString ).DataSource );

		return Task.CompletedTask;
	}

	protected override DbConnection Connect( string connectionString ) => new SqliteConnection( connectionString );

	// The whole text as one command, read through a data reader that steps every statement and reads
	// every row: each statement's error is thrown when the reader reaches it. ExecuteNonQuery would not
	// do: it stops at the first statement that returns columns and runs the rest while disposing its
	// reader, discarding their errors. A failure leaves the failed step's transaction open; closing the
	// connection (no pooling) rolls it back, as the sqlite3 shell does when -bail stops it.
	protected override async Task ApplyAsync( string connectionString, string sql )
	{
		await using SqliteConnection connection = new( connectionString );
		await connection.OpenAsync();

		await using SqliteCommand command = connection.CreateCommand();
		command.CommandText = sql;

		await using SqliteDataReader reader = await command.ExecuteReaderAsync();

		do
		{
			while( await reader.ReadAsync() )
			{
			}
		}
		while( await reader.NextResultAsync() );
	}

	protected override async Task<bool> TableExistsAsync( string connectionString, string table )
	{
		await using SqliteConnection connection = new( connectionString );

		return await connection.ExecuteScalarAsync<long>(
					   "select count(*) from sqlite_master where type = 'table' and name = @table;", new { table } ) == 1;
	}

	// Why the apply reads every result: the same file through ExecuteNonQuery throws nothing, though its
	// second step's verify fails. If Microsoft.Data.Sqlite ever surfaces such errors, this test
	// fails, and the one-statement rule for SQLite verify SQL (SchemaManifestTests) can be revisited.
	[Fact]
	public async Task ExecuteNonQueryWouldHideTheFailingVerify()
	{
		string connectionString = await CreateDatabaseAsync();

		try
		{
			await using( SqliteConnection connection = new( connectionString ) )
			{
				await connection.OpenAsync();

				await using SqliteCommand command = connection.CreateCommand();
				command.CommandText = FailingFile();

				// No exception: the failing verify's error was discarded.
				await command.ExecuteNonQueryAsync();
			}
		}
		finally
		{
			await DropDatabaseAsync( connectionString );
		}
	}
}

[Trait( "Category", "Postgres" )]
public class PostgresSchemaRenderApplyTests : SchemaRenderApplyTests
{
	protected override string Provider => "Postgres";

	protected override string FailingVerify => "do $$ begin raise exception 'the verify failed'; end $$;\n";

	protected override string SelectNothingFrom( string table ) => $"select c from {table} where false;\n";

	protected override Task<string> CreateDatabaseAsync() => PostgresTestServer.CreateDatabaseAsync( "pug_scheduling_render" );

	protected override Task DropDatabaseAsync( string connectionString ) => PostgresTestServer.DropDatabaseAsync( connectionString );

	protected override DbConnection Connect( string connectionString ) => new NpgsqlConnection( connectionString );

	// Npgsql runs text holding many statements as one batch and throws the error of any of them. The
	// connection is not pooled, so a failed step's open transaction ends, rolled back, with it.
	protected override async Task ApplyAsync( string connectionString, string sql )
	{
		await using NpgsqlConnection connection = new( new NpgsqlConnectionStringBuilder( connectionString ) { Pooling = false }.ConnectionString );
		await connection.OpenAsync();

		await using NpgsqlCommand command = new( sql, connection );

		await command.ExecuteNonQueryAsync();
	}

	// Table names are unquoted, so to_regclass folds them to lower case as the DDL did.
	protected override async Task<bool> TableExistsAsync( string connectionString, string table )
	{
		await using NpgsqlConnection connection = new( connectionString );

		return await connection.ExecuteScalarAsync<bool>( "select to_regclass( @table ) is not null;", new { table } );
	}
}
