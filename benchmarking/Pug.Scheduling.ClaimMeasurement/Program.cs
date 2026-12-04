using System.Collections.Concurrent;
using System.Diagnostics;
using DbUp;
using DbUp.Builder;
using DbUp.Engine;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Npgsql;
using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Effable;
using Pug.Scheduling;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;
using Testcontainers.PostgreSql;
using DapperData = Pug.Scheduling.Data.Postgres.DapperData;

// The claim's measurement under many simultaneous claims, repeating the method of issue #14 (pull
// request #25), as used for issue #54 (D33) and issue #26. See README.md beside this file.
//
// N coordinators start together and claim back to back through shared claims. Each claim uses a
// worker number of its own, and claimed runs are left active, so no claim re-takes its own work and
// the claim is the only read that takes locks. A run ends once every claimable occurrence is claimed.
// Postgres 17 in Testcontainers, with the database clock. The workload is 20 domains: tenant-00 holds a
// backlog of 2,000 occurrences due 2 hours earlier, and each of the other 19 holds 5 due 1 minute
// earlier. Each printed row is the median of RUNS runs (3 by default).
const int BigBacklog = 2000;
const int SmallDomains = 19;
const int SmallBacklog = 5;
int Runs = Environment.GetEnvironmentVariable( "RUNS" ) is { } runs ? int.Parse( runs ) : 3;
int[] coordinatorCounts = { 1, 4, 8, 16, 32 };

// The variants: "plain"; "excluded", where tenant-07 is excluded from shared claims; and "ungranted",
// where the claimant is not granted tenant-07. LABEL names the build being measured in the output.
string[] variants = { "plain", "excluded", "ungranted" };
string version = Environment.GetEnvironmentVariable( "LABEL" ) ?? "current";

// Optional arguments: a comma-separated list of variants, then of coordinator counts.
if( args.Length > 0 )
	variants = args[0].Split( ',' );

if( args.Length > 1 )
	coordinatorCounts = args[1].Split( ',' ).Select( int.Parse ).ToArray();

PostgreSqlContainer container = new PostgreSqlBuilder( "postgres:17-alpine" )
								.WithCommand( "-c", "max_connections=500", "-c", "fsync=off", "-c", "synchronous_commit=off",
												"-c", "shared_preload_libraries=pg_stat_statements" )
								.Build();

await container.StartAsync();

Console.WriteLine( $"| version | variant | N | claims/s | p50 / p95 claim ms | empty claims before the last | empties at all | last small domain first served at claim | claims of the left-out domain |" );
Console.WriteLine( "|---|---|---|---|---|---|---|---|---|" );

foreach( string variant in variants )
	foreach( int n in coordinatorCounts )
	{
		List<Result> results = new();

		for( int run = 0; run < Runs; run++ )
			results.Add( await RunAsync( container, variant, n ) );

		Result median = Result.Median( results );

		Console.WriteLine(
				$"| {version} | {variant} | {n} | {median.ClaimsPerSecond:F0} | {median.P50:F1} / {median.P95:F1} | " +
				$"{median.EmptyBeforeLast} | {median.EmptyTotal} | {median.LastSmallFirstServed} | {median.LeftOutClaims} |" );
	}

await container.DisposeAsync();

static async Task<Result> RunAsync( PostgreSqlContainer container, string variant, int n )
{
	string database = $"m_{Guid.NewGuid():N}";

	await using( NpgsqlConnection connection = new( container.GetConnectionString() ) )
	{
		await connection.OpenAsync();
		await using NpgsqlCommand create = new( $"create database \"{database}\";", connection );
		await create.ExecuteNonQueryAsync();
	}

	string connectionString = new NpgsqlConnectionStringBuilder( container.GetConnectionString() )
							{ Database = database, MaxPoolSize = 200 }.ConnectionString;

	DapperData data = new( connectionString, NpgsqlFactory.Instance );

	UpgradeEngineBuilder builder = DeployChanges.To.PostgresqlDatabase( connectionString );
	int order = 0;

	foreach( SchemaUpgradeScript script in data.GetSchemaUpgradeScripts() )
		builder = builder.WithScript( script.UpgradeScript.Name, script.UpgradeScript.Script,
									new DbUp.Engine.SqlScriptOptions { RunGroupOrder = order++ } );

	if( !builder.LogToNowhere().Build().PerformUpgrade().Successful )
		throw new InvalidOperationException( "migration failed" );

	IApplicationData<IDataSession> store = data;

	// The left-out domain: excluded from shared claims, or not granted to the claimant.
	const string LeftOut = "tenant-07";

	DateTime now = await store.ReadAsync( ( session, clock ) => clock.GetUtcNowAsync( session ), new DatabaseClock() );

	List<(ScheduleInfo Schedule, OccurrenceInfo Occurrence)> rows = new();

	for( int i = 0; i < BigBacklog; i++ )
		rows.Add( NewSchedule( "tenant-00", now.AddHours( -2 ).AddMilliseconds( i ), now ) );

	for( int domain = 1; domain <= SmallDomains; domain++ )
		for( int i = 0; i < SmallBacklog; i++ )
			rows.Add( NewSchedule( $"tenant-{domain:D2}", now.AddMinutes( -1 ).AddMilliseconds( i ), now ) );

	await store.WriteAsync(
			async ( session, context ) =>
			{
				foreach( (ScheduleInfo schedule, OccurrenceInfo occurrence) in context )
				{
					await session.InsertAsync( schedule );
					await session.InsertOccurrenceAsync( occurrence );
				}
			},
			rows );

	ISecurityManager security = NoPrincipal();
	int total = rows.Count;

	if( variant == "excluded" )
	{
		await store.WriteAsync(
				( session, context ) => session.InsertDomainExclusionAsync(
						new DomainExclusion
						{
							Domain = context, JobType = null,
							Added = new ActionContext<Reference> { Actor = new Reference { Type = "USER", Identifier = "m" }, Timestamp = now }
						} ),
				LeftOut );

		total -= SmallBacklog;
	}

	if( variant == "ungranted" )
	{
		security = GrantingAllBut( LeftOut );
		total -= SmallBacklog;
	}

	bool profile = Environment.GetEnvironmentVariable( "PGSS" ) == "1";

	if( profile )
		await using( NpgsqlConnection connection = new( connectionString ) )
		{
			await connection.OpenAsync();
			await using NpgsqlCommand setup = new( "create extension if not exists pg_stat_statements; select pg_stat_statements_reset();", connection );
			await setup.ExecuteNonQueryAsync();
		}

	ExecutionCoordinator[] coordinators = Enumerable.Range( 0, n )
											.Select( index => new ExecutionCoordinator(
													new Ids( $"r{index}" ), store, security, new ExecutionCoordinatorOptions(),
													new DatabaseClock(), NullLogger<ExecutionCoordinator>.Instance ) )
											.ToArray();

	int worker = 0;
	int claimed = 0;
	int emptyBeforeLast = 0;
	int emptyTotal = 0;
	int leftOutClaims = 0;
	ConcurrentBag<double> latencies = new();
	ConcurrentDictionary<string, int> firstServed = new();
	long lastClaimTicks = 0;

	// The claimers start together, once all are created.
	TaskCompletionSource gate = new( TaskCreationOptions.RunContinuationsAsynchronously );
	Stopwatch elapsed = new();

	Task[] claimers = coordinators.Select(
			coordinator => Task.Run(
					async () =>
					{
						await gate.Task;

						int consecutiveEmpty = 0;

						// Bounded by the claimable total, or by 20 empty claims in a row (a coordinator that
						// finds nothing more, as with left-out work it never claims).
						while( Volatile.Read( ref claimed ) < total && consecutiveEmpty < 20 )
						{
							int number = Interlocked.Increment( ref worker );
							long before = Stopwatch.GetTimestamp();
							ClaimedJob job = await coordinator.ClaimDueJobAsync( "measure", number, null, null );
							latencies.Add( Stopwatch.GetElapsedTime( before ).TotalMilliseconds );

							if( job is null )
							{
								consecutiveEmpty++;
								Interlocked.Increment( ref emptyTotal );

								if( Volatile.Read( ref claimed ) < total )
									Interlocked.Increment( ref emptyBeforeLast );

								continue;
							}

							consecutiveEmpty = 0;

							int index = Interlocked.Increment( ref claimed );

							Interlocked.Exchange( ref lastClaimTicks, elapsed.Elapsed.Ticks );
							firstServed.TryAdd( job.Context.Domain, index );

							if( job.Context.Domain == LeftOut )
								Interlocked.Increment( ref leftOutClaims );
						}
					} ) ).ToArray();

	elapsed.Start();
	gate.SetResult();
	await Task.WhenAll( claimers );

	double seconds = TimeSpan.FromTicks( Interlocked.Read( ref lastClaimTicks ) ).TotalSeconds;
	double[] sorted = latencies.OrderBy( latency => latency ).ToArray();

	int lastSmallFirstServed = Enumerable.Range( 1, SmallDomains )
										.Select( domain => $"tenant-{domain:D2}" )
										.Where( domain => domain != LeftOut || variant == "plain" )
										.Select( domain => firstServed.TryGetValue( domain, out int index ) ? index : -1 )
										.Max();

	if( profile )
		await using( NpgsqlConnection connection = new( connectionString ) )
		{
			await connection.OpenAsync();
			await using NpgsqlCommand top = new(
					"select calls, round(total_exec_time)::bigint, round(mean_exec_time::numeric, 2), shared_blks_hit, left(regexp_replace(query, '\\s+', ' ', 'g'), 160) " +
					"from pg_stat_statements order by total_exec_time desc limit 6;", connection );
			await using NpgsqlDataReader reader = await top.ExecuteReaderAsync();

			Console.Error.WriteLine( $"== profile {variant} N={n}" );

			while( await reader.ReadAsync() )
				Console.Error.WriteLine( $"{reader.GetInt64( 0 ),7} calls {reader.GetInt64( 1 ),7} ms total {reader.GetDecimal( 2 ),7} ms mean {reader.GetInt64( 3 ),10} hits | {reader.GetString( 4 )}" );
		}

	NpgsqlConnection.ClearAllPools();

	await using( NpgsqlConnection connection = new( container.GetConnectionString() ) )
	{
		await connection.OpenAsync();
		await using NpgsqlCommand drop = new( $"drop database if exists \"{database}\" with (force);", connection );
		await drop.ExecuteNonQueryAsync();
	}

	if( claimed != total )
		Console.Error.WriteLine( $"!! {variant} N={n}: claimed {claimed} of {total}" );

	return new Result(
			claimed / seconds, Percentile( sorted, 0.50 ), Percentile( sorted, 0.95 ), emptyBeforeLast, emptyTotal,
			lastSmallFirstServed, leftOutClaims );
}

static double Percentile( double[] sorted, double fraction ) =>
	sorted.Length == 0 ? 0 : sorted[Math.Min( sorted.Length - 1, (int)Math.Ceiling( fraction * sorted.Length ) - 1 )];

static (ScheduleInfo, OccurrenceInfo) NewSchedule( string domain, DateTime due, DateTime now )
{
	string identifier = $"s-{Guid.NewGuid():N}";

	ScheduleDefinition definition = new()
	{
		Domain = domain,
		Name = "measure",
		JobType = "report",
		Recurrence = new Recurrence { Interval = TimeSpan.FromDays( 1 ), TimeZone = "Etc/UTC" },
		MisfirePolicy = new MisfirePolicy { Handling = MisfireHandlings.FireOnce, Threshold = TimeSpan.FromDays( 1 ) },
		RetryPolicy = new RetryPolicy { MaximumAttempts = 3, Backoff = TimeSpan.FromMinutes( 1 ) },
		Timeout = TimeSpan.FromMinutes( 10 )
	};

	ScheduleInfo schedule = new()
	{
		Identifier = identifier,
		Owner = new Reference { Type = "USER", Identifier = "owner" },
		Definition = definition,
		State = new ScheduleState { Enabled = true, Paused = false },
		Registration = new ActionContext<Reference> { Actor = new Reference { Type = "USER", Identifier = "owner" }, Timestamp = now }
	};

	OccurrenceInfo occurrence = new()
	{
		Identifier = $"{identifier}-first",
		Schedule = identifier,
		Domain = domain,
		JobType = "report",
		ScheduledFor = due,
		DueAt = due,
		Trigger = RunTriggers.Schedule,
		Status = OccurrenceStatuses.Pending,
		Attempt = 0,
		Created = now
	};

	return ( schedule, occurrence );
}

static ISecurityManager NoPrincipal()
{
	Mock<ISecurityManager> manager = new();
	manager.Setup( x => x.CurrentPrincipal ).Returns( (IPrincipal)null );

	return manager.Object;
}

static ISecurityManager GrantingAllBut( string domain )
{
	Mock<IPrincipal> principal = new();
	principal.Setup( x => x.IsAuthorizedAsync( It.IsAny<IDictionary<string, string>>(), It.IsAny<string>(),
												It.IsAny<NounQualifier>(), It.IsAny<string>() ) )
			.ReturnsAsync( ( IDictionary<string, string> _, string _, NounQualifier resource, string _ ) => resource.Domain != domain );

	Mock<ISecurityManager> manager = new();
	manager.Setup( x => x.CurrentPrincipal ).Returns( principal.Object );

	return manager.Object;
}

sealed class Ids( string prefix ) : IdentifierGenerator
{
	private int _next;

	public string GetNext() => $"{prefix}-{Interlocked.Increment( ref _next ):D7}-{Guid.NewGuid():N}";
}

sealed record Result( double ClaimsPerSecond, double P50, double P95, int EmptyBeforeLast, int EmptyTotal,
					int LastSmallFirstServed, int LeftOutClaims )
{
	public static Result Median( List<Result> results )
	{
		T Middle<T>( Func<Result, T> metric ) => results.Select( metric ).OrderBy( value => value ).ElementAt( results.Count / 2 );

		return new Result(
				Middle( r => r.ClaimsPerSecond ), Middle( r => r.P50 ), Middle( r => r.P95 ), Middle( r => r.EmptyBeforeLast ),
				Middle( r => r.EmptyTotal ), Middle( r => r.LastSmallFirstServed ), Middle( r => r.LeftOutClaims ) );
	}
}
