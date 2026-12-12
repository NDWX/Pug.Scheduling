using Dapper;
using Npgsql;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;
using DapperData = Pug.Scheduling.Data.Postgres.DapperData;
using DbUpSchemaMigration = Pug.Scheduling.Data.Postgres.DbUpSchemaMigration;

namespace Pug.Scheduling.Tests.Infrastructure;

/// <summary>
/// Provisions a fresh, isolated PostgreSQL database for the schedule store in the run's shared
/// container, migrated the way a host migrates it: through the DbUp adapter
/// (<see cref="DbUpSchemaMigration"/>).
/// </summary>
public sealed class PostgresScheduleDatabaseFixture : IScheduleDatabaseFixture, IAsyncLifetime
{
	private string? _connectionString;

	public IApplicationData<IDataSession> ApplicationData { get; private set; } = null!;

	public async Task InitializeAsync()
	{
		_connectionString = await PostgresTestServer.CreateDatabaseAsync( "schedule" );

		DbUpSchemaMigration.MigrateSchedulingSchema( _connectionString );

		ApplicationData = new DapperData( _connectionString, NpgsqlFactory.Instance );
	}

	// now(), the autocommitted statement's start, rather than the store's clock_timestamp().
	public async Task<DateTime> SelectCurrentTimeAsync()
	{
		await using NpgsqlConnection connection = new( _connectionString );

		return await connection.ExecuteScalarAsync<DateTime>( "select now();" );
	}

	public async Task<int> ExecuteSqlAsync( string sql, object? parameters = null )
	{
		await using NpgsqlConnection connection = new( _connectionString );

		return await connection.ExecuteAsync( sql, parameters );
	}

	// Polls pg_stat_activity for a backend of this database waiting on a lock (a row lock shows as a
	// wait on a transaction or a tuple, of type 'Lock'). The database belongs to one test class, whose
	// tests run one at a time, so a waiter is the test's own. The loop ends at the first waiter seen, or
	// when bound passes (the delay then throws).
	public async Task<bool> WaitUntilAUnitWaitsForALockAsync( TimeSpan bound )
	{
		using CancellationTokenSource timeout = new( bound );
		await using NpgsqlConnection connection = new( _connectionString );

		while( await connection.ExecuteScalarAsync<long>(
						"select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock';" ) ==
				0 )
			await Task.Delay( TimeSpan.FromMilliseconds( 10 ), timeout.Token );

		return true;
	}

	public async Task DisposeAsync()
	{
		if( _connectionString is not null )
			await PostgresTestServer.DropDatabaseAsync( _connectionString );
	}
}
