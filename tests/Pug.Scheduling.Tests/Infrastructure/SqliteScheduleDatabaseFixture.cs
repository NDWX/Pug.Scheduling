using Dapper;
using DbUp;
using Microsoft.Data.Sqlite;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;
using DapperData = Pug.Scheduling.Data.SQLite.DapperData;

namespace Pug.Scheduling.Tests.Infrastructure;

/// <summary>
/// Provisions a fresh, isolated SQLite database for the schedule store (migrated from the
/// <see cref="DapperData"/> schema scripts).
/// </summary>
public sealed class SqliteScheduleDatabaseFixture : IScheduleDatabaseFixture, IAsyncLifetime
{
	private string? _dbPath;
	private string? _connectionString;
	private bool _disposed;

	public IApplicationData<IDataSession> ApplicationData { get; private set; } = null!;

	public Task InitializeAsync()
	{
		_dbPath = Path.Combine( Path.GetTempPath(), $"pug_scheduling_schedule_test_{Guid.NewGuid():N}.db" );

		// Pooling=False ensures each connection is physically closed when disposed. Default Timeout
		// (seconds) is the busy timeout of every connection; a PRAGMA would only reach one.
		string connectionString = $"Data Source={_dbPath};Pooling=False;Default Timeout=5;";

		_connectionString = connectionString;

		DapperData data = new( connectionString, SqliteFactory.Instance );

		UpgradeDatabase( connectionString, data );

		ApplicationData = data;

		return Task.CompletedTask;
	}

	public Task DisposeAsync()
	{
		Cleanup();
		return Task.CompletedTask;
	}

	// Milliseconds since the Unix epoch from SQLite's Julian day, rather than the store's strftime text.
	public async Task<DateTime> SelectCurrentTimeAsync()
	{
		await using SqliteConnection connection = new( _connectionString );

		double milliseconds = await connection.ExecuteScalarAsync<double>(
				"select (julianday('now') - 2440587.5) * 86400000.0;" );

		return DateTime.UnixEpoch.AddMilliseconds( milliseconds );
	}

	public async Task<int> ExecuteSqlAsync( string sql, object? parameters = null )
	{
		await using SqliteConnection connection = new( _connectionString );

		return await connection.ExecuteAsync( sql, parameters );
	}

	// SQLite has no row locks to wait on, and shows no waiting connection.
	public Task<bool> WaitUntilAUnitWaitsForALockAsync( TimeSpan bound ) => Task.FromResult( false );

	private static void UpgradeDatabase( string connectionString, DapperData data )
	{
		SchemaUpgrade.Apply( DeployChanges.To.SqliteDatabase( connectionString ), data.GetSchemaUpgradeScripts() );

		using SqliteConnection connection = new( connectionString );
		connection.Open();
		using SqliteCommand cmd = connection.CreateCommand();
		cmd.CommandText = "PRAGMA journal_mode=WAL;";
		cmd.ExecuteNonQuery();
	}

	private void Cleanup()
	{
		if( _disposed ) return;
		_disposed = true;

		if( _dbPath != null && File.Exists( _dbPath ) )
			File.Delete( _dbPath );
	}
}
