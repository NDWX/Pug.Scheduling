using System.Collections.Concurrent;
using System.Diagnostics;
using DbUp;
using DbUp.Builder;
using DbUp.Engine;
using Microsoft.Extensions.Logging;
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
// N coordinators start together and claim back to back (through shared claims, except in the
// single-dedicated variant). Each claim uses a worker number of its own, and claimed runs are left
// active, so no claim re-takes its own work and the claim is the only read that takes locks. A run ends
// once every claimable occurrence is claimed. Postgres 17 in Testcontainers, with the database clock.
// Each printed row is the median of RUNS runs (3 by default).
//
// The workloads, by variant:
// - plain, excluded, ungranted: 20 domains. tenant-00 holds a backlog of 2,000 occurrences due 2 hours
//   earlier, one per schedule, and each of the other 19 holds 5 due 1 minute earlier. In excluded,
//   tenant-07 is excluded from shared claims; in ungranted, the claimant is not granted tenant-07.
// - single, single-dedicated: tenant-00 alone, with its 2,000 occurrences, one per schedule; claimed
//   through shared claims, or through dedicated claims of tenant-00.
// - clustered: tenant-00 alone, with 100 schedules that allow multiple instances, each with 20
//   occurrences due at adjacent times 2 hours earlier, and the domain's maximumInstances set to 20, so
//   all 20 may run at once. Concurrent claims meet one schedule's occurrences together, and so its row,
//   held by a peer's claim (issue #26).
const int BigBacklog = 2000;
const int SmallDomains = 19;
const int SmallBacklog = 5;
const int ClusteredSchedules = 100;
const int ClusteredOccurrences = 20;
int Runs = Environment.GetEnvironmentVariable( "RUNS" ) is { } runs ? int.Parse( runs ) : 3;
int[] coordinatorCounts = { 1, 4, 8, 16, 32 };

// LABEL names the build being measured in the output.
string[] variants = { "plain", "excluded", "ungranted", "single", "single-dedicated", "clustered" };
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

Console.WriteLine(
		"| version | variant | N | claims/s | p50 / p95 claim ms | empty claims before the last | empties at all | " +
		"largest unclaimed at an empty claim / bound N − 1 | " +
		"largest schedules with unclaimed work at an empty claim / bound N − 1 | first empty claim at % of the run | " +
		"held-schedule pass-overs | last-resort reads | no-longer-qualifies pass-overs | claim errors (deadlocks) | " +
		"last small domain first served at claim | claims of the left-out domain |" );
Console.WriteLine( "|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|---|" );

foreach( string variant in variants )
	foreach( int n in coordinatorCounts )
	{
		List<Result> results = new();

		for( int run = 0; run < Runs; run++ )
			results.Add( await RunAsync( container, variant, n ) );

		Result median = Result.Median( results );

		// A negative value is "not applicable": no empty claim while work remained, or a single-domain
		// workload, which has no small domains and no left-out one.
		static string Shown( double value, string format ) => value < 0 ? "-" : value.ToString( format );

		Console.WriteLine(
				$"| {version} | {variant} | {n} | {median.ClaimsPerSecond:F0} | {median.P50:F1} / {median.P95:F1} | " +
				$"{median.EmptyBeforeLast} | {median.EmptyTotal} | {median.LargestUnclaimedAtEmpty} / {n - 1} | " +
				$"{median.LargestSchedulesAtEmpty} / {n - 1} | " +
				$"{Shown( median.FirstEmptyPercent, "F1" )} | {median.HeldSchedulePassOvers} | {median.LastResortReads} | " +
				$"{median.NoLongerQualifies} | {median.ClaimErrors} ({median.Deadlocks}) | " +
				$"{Shown( median.LastSmallFirstServed, "F0" )} | {Shown( median.LeftOutClaims, "F0" )} |" );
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

	// The domain of the single-domain workloads, and the big backlog's domain of the 20-domain ones.
	const string BigDomain = "tenant-00";

	bool singleDomain = variant is "single" or "single-dedicated" or "clustered";

	DateTime now = await store.ReadAsync( ( session, clock ) => clock.GetUtcNowAsync( session ), new DatabaseClock() );

	List<(ScheduleInfo Schedule, OccurrenceInfo[] Occurrences)> rows = new();

	if( variant == "clustered" )
	{
		// Each schedule's occurrences are due at adjacent times, so the oldest due work is always several
		// occurrences of one schedule.
		for( int schedule = 0; schedule < ClusteredSchedules; schedule++ )
			rows.Add(
				NewSchedule(
					BigDomain,
					Enumerable.Range( 0, ClusteredOccurrences )
							.Select( index => now.AddHours( -2 ).AddMilliseconds( schedule * ClusteredOccurrences + index ) )
							.ToArray(),
					now, allowMultipleInstances: true ) );

		await store.WriteAsync(
				( session, context ) => session.SetDomainSettingsAsync(
						new DomainSettings
						{
							Domain = BigDomain, MaximumInstances = ClusteredOccurrences,
							LastUpdate = new ActionContext<Reference> { Actor = new Reference { Type = "USER", Identifier = "m" }, Timestamp = context }
						} ),
				now );
	}
	else
	{
		for( int i = 0; i < BigBacklog; i++ )
			rows.Add( NewSchedule( BigDomain, new[] { now.AddHours( -2 ).AddMilliseconds( i ) }, now, allowMultipleInstances: false ) );

		if( !singleDomain )
			for( int domain = 1; domain <= SmallDomains; domain++ )
				for( int i = 0; i < SmallBacklog; i++ )
					rows.Add(
						NewSchedule(
							$"tenant-{domain:D2}", new[] { now.AddMinutes( -1 ).AddMilliseconds( i ) }, now,
							allowMultipleInstances: false ) );
	}

	await store.WriteAsync(
			async ( session, context ) =>
			{
				foreach( (ScheduleInfo schedule, OccurrenceInfo[] occurrences) in context )
				{
					await session.InsertAsync( schedule );

					foreach( OccurrenceInfo occurrence in occurrences )
						await session.InsertOccurrenceAsync( occurrence );
				}
			},
			rows );

	ISecurityManager security = NoPrincipal();
	int total = rows.Sum( row => row.Occurrences.Length );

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

	// One logger for every coordinator of the run: it counts the pass-overs, formatting nothing.
	CountingLogger logger = new();

	ExecutionCoordinator[] coordinators = Enumerable.Range( 0, n )
											.Select( index => new ExecutionCoordinator(
													new Ids( $"r{index}" ), store, security, new ExecutionCoordinatorOptions { ClaimCandidates = ClaimCandidates() },
													new DatabaseClock(), logger ) )
											.ToArray();

	// A dedicated claim names the domain; a shared claim names none.
	string claimDomain = variant == "single-dedicated" ? BigDomain : null;

	int worker = 0;
	int claimed = 0;
	int emptyBeforeLast = 0;
	int emptyTotal = 0;
	int leftOutClaims = 0;

	// Of the empty claims that returned while claimable work remained: the most occurrences still
	// unclaimed when one returned, the most schedules with an unclaimed occurrence then, and when the
	// first one returned (ticks of the elapsed stopwatch; long.MaxValue while there was none). A claim
	// skips every occurrence of a schedule whose row a peer holds (issue #26), so with several
	// occurrences per schedule (clustered) the schedules, not the occurrences, are what N - 1 peers can
	// hold at once.
	int largestUnclaimedAtEmpty = 0;
	int largestSchedulesAtEmpty = 0;
	long firstEmptyTicks = long.MaxValue;

	// The unclaimed occurrences of each schedule with claimable work, and how many such schedules remain.
	ConcurrentDictionary<string, int> unclaimedBySchedule = new(
		rows.Where( row => !( variant is "excluded" or "ungranted" && row.Schedule.Definition.Domain == LeftOut ) )
			.Select( row => KeyValuePair.Create( row.Schedule.Identifier, row.Occurrences.Length ) ) );
	int schedulesWithWork = unclaimedBySchedule.Count;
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
							ClaimedJob job;

							// A claim that throws (every candidate it examined failed) is taken as empty, so the
							// run goes on. It is not counted here: the coordinator logged each of those failures
							// at Error with its exception, which the logger counted (a deadlock among them fails
							// the run below).
							try
							{
								job = await coordinator.ClaimDueJobAsync( "measure", number, null, claimDomain );
							}
							catch( Exception )
							{
								job = null;
							}

							latencies.Add( Stopwatch.GetElapsedTime( before ).TotalMilliseconds );

							if( job is null )
							{
								consecutiveEmpty++;
								Interlocked.Increment( ref emptyTotal );

								// The occurrences still unclaimed as the empty claim returned. A peer's claim that
								// committed but has not yet been counted below still counts as unclaimed here.
								int unclaimed = total - Volatile.Read( ref claimed );
								int schedules = Volatile.Read( ref schedulesWithWork );

								if( unclaimed > 0 )
								{
									Interlocked.Increment( ref emptyBeforeLast );

									// Lock-free maxima and minimum: retried until no peer changed the value
									// between the read and the exchange.
									int largest;

									while( unclaimed > ( largest = Volatile.Read( ref largestUnclaimedAtEmpty ) ) &&
											Interlocked.CompareExchange( ref largestUnclaimedAtEmpty, unclaimed, largest ) != largest )
									{
									}

									while( schedules > ( largest = Volatile.Read( ref largestSchedulesAtEmpty ) ) &&
											Interlocked.CompareExchange( ref largestSchedulesAtEmpty, schedules, largest ) != largest )
									{
									}

									long at = elapsed.Elapsed.Ticks;
									long first;

									while( at < ( first = Interlocked.Read( ref firstEmptyTicks ) ) &&
											Interlocked.CompareExchange( ref firstEmptyTicks, at, first ) != first )
									{
									}
								}

								continue;
							}

							consecutiveEmpty = 0;

							// The claimed count first, then the schedule's: an empty claim reading both between the
							// two steps sees the occurrence counted claimed while its schedule still counts as having
							// work. So the schedule count it records can only read high, never low, and cannot hide a
							// breach of the bound N - 1.
							int index = Interlocked.Increment( ref claimed );

							if( unclaimedBySchedule.AddOrUpdate( job.Context.Schedule, 0, ( _, count ) => count - 1 ) == 0 )
								Interlocked.Decrement( ref schedulesWithWork );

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

	// -1: not applicable to a single-domain workload.
	int lastSmallFirstServed = singleDomain
								? -1
								: Enumerable.Range( 1, SmallDomains )
											.Select( domain => $"tenant-{domain:D2}" )
											.Where( domain => domain != LeftOut || variant == "plain" )
											.Select( domain => firstServed.TryGetValue( domain, out int index ) ? index : -1 )
											.Max();

	// The first empty claim while work remained, as a percentage of the run (up to its last claim); -1
	// when there was none.
	double firstEmptyPercent = firstEmptyTicks == long.MaxValue || lastClaimTicks == 0
								? -1
								: 100.0 * firstEmptyTicks / lastClaimTicks;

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

	// Every unit locks the schedule's row before an occurrence's (issue #26), so a deadlock is a defect.
	if( logger.Deadlocks > 0 )
		Console.Error.WriteLine( $"!! {variant} N={n}: {logger.Deadlocks} deadlock(s) (40P01): the run FAILS" );

	return new Result(
			claimed / seconds, Percentile( sorted, 0.50 ), Percentile( sorted, 0.95 ), emptyBeforeLast, emptyTotal,
			largestUnclaimedAtEmpty, largestSchedulesAtEmpty, firstEmptyPercent, logger.HeldSchedulePassOvers,
			logger.LastResortReads, logger.NoLongerQualifies, logger.ClaimErrors, logger.Deadlocks,
			lastSmallFirstServed, singleDomain ? -1 : leftOutClaims );
}

// CLAIM_CANDIDATES overrides ExecutionCoordinatorOptions.ClaimCandidates (10 by default): the most
// tries one claim makes (failed or inconsistent candidates, and windows of domains read after the
// first) before it answers no job, and the size of a shared claim's window of domains.
static int ClaimCandidates() =>
	Environment.GetEnvironmentVariable( "CLAIM_CANDIDATES" ) is { } value ? int.Parse( value ) : new ExecutionCoordinatorOptions().ClaimCandidates;

static double Percentile( double[] sorted, double fraction ) =>
	sorted.Length == 0 ? 0 : sorted[Math.Min( sorted.Length - 1, (int)Math.Ceiling( fraction * sorted.Length ) - 1 )];

// A schedule of the domain and its occurrences, PENDING and never claimed, one due at each time of due.
static (ScheduleInfo, OccurrenceInfo[]) NewSchedule( string domain, DateTime[] due, DateTime now, bool allowMultipleInstances )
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
		Timeout = TimeSpan.FromMinutes( 10 ),
		AllowMultipleInstances = allowMultipleInstances
	};

	ScheduleInfo schedule = new()
	{
		Identifier = identifier,
		Owner = new Reference { Type = "USER", Identifier = "owner" },
		Definition = definition,
		State = new ScheduleState { Enabled = true, Paused = false },
		Registration = new ActionContext<Reference> { Actor = new Reference { Type = "USER", Identifier = "owner" }, Timestamp = now }
	};

	OccurrenceInfo[] occurrences = due.Select(
										( time, index ) => new OccurrenceInfo
										{
											Identifier = $"{identifier}-{index}",
											Schedule = identifier,
											Domain = domain,
											JobType = "report",
											AllowMultipleInstances = allowMultipleInstances,
											ScheduledFor = time,
											DueAt = time,
											Trigger = RunTriggers.Schedule,
											Status = OccurrenceStatuses.Pending,
											Attempt = 0,
											Created = now
										} )
									.ToArray();

	return ( schedule, occurrences );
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

// Counts the coordinator's log entries by their message template ({OriginalFormat}), without
// formatting any entry. A template is matched by a phrase it contains, so the harness counts the same
// events on develop 06f1f25, on #60's first version (3e6e3d1) and on the current branch:
// - held-schedule pass-overs: a candidate whose schedule's row another unit held, "another unit holds
//   the schedule's row". Since issue #26's rework the candidate reads skip such a schedule before it
//   becomes a candidate, so the current branch never logs this and the column reads 0 by construction;
//   it stays for the comparison with the earlier builds.
// - last-resort reads: a claim's one waiting read in a domain, "last resort in domain" (current branch
//   only). It waits only if a schedule row it reaches is held.
// - no-longer-qualifies pass-overs: a candidate ClaimRules.Decide passed over, "no longer qualifies".
// - claim errors: entries at Error or above that carry an exception (a candidate that failed to claim;
//   a claim that throws has logged each of its failures so); deadlocks: those whose exception is, or
//   wraps, a Postgres deadlock (40P01).
// Every coordinator of a run logs to one instance from many threads, hence the interlocked counts.
sealed class CountingLogger : ILogger<ExecutionCoordinator>
{
	private const string HeldSchedulePhrase = "another unit holds the schedule's row";
	private const string LastResortPhrase = "last resort in domain";
	private const string NoLongerQualifiesPhrase = "no longer qualifies";

	private int _heldSchedulePassOvers;
	private int _lastResortReads;
	private int _noLongerQualifies;
	private int _claimErrors;
	private int _deadlocks;

	public int HeldSchedulePassOvers => Volatile.Read( ref _heldSchedulePassOvers );
	public int LastResortReads => Volatile.Read( ref _lastResortReads );
	public int NoLongerQualifies => Volatile.Read( ref _noLongerQualifies );
	public int ClaimErrors => Volatile.Read( ref _claimErrors );
	public int Deadlocks => Volatile.Read( ref _deadlocks );

	public IDisposable BeginScope<TState>( TState state ) where TState : notnull => null;

	// Every level, so the Debug pass-overs reach Log.
	public bool IsEnabled( LogLevel logLevel ) => true;

	// A claim failure: an Error entry's exception.
	private void CountFailure( Exception exception )
	{
		Interlocked.Increment( ref _claimErrors );

		for( Exception cause = exception; cause is not null; cause = cause.InnerException )
			if( cause is PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } )
			{
				Interlocked.Increment( ref _deadlocks );

				return;
			}
	}

	public void Log<TState>( LogLevel logLevel, EventId eventId, TState state, Exception exception,
							Func<TState, Exception, string> formatter )
	{
		// A candidate that failed to claim is logged at Error with its exception; the Errors without one
		// (a missing grant in the ungranted variant) are no claim failures.
		if( logLevel >= LogLevel.Error && exception is not null )
		{
			CountFailure( exception );

			return;
		}

		if( state is not IReadOnlyList<KeyValuePair<string, object>> values )
			return;

		foreach( KeyValuePair<string, object> value in values )
		{
			if( value.Key != "{OriginalFormat}" || value.Value is not string template )
				continue;

			if( template.Contains( HeldSchedulePhrase, StringComparison.Ordinal ) )
				Interlocked.Increment( ref _heldSchedulePassOvers );
			else if( template.Contains( LastResortPhrase, StringComparison.Ordinal ) )
				Interlocked.Increment( ref _lastResortReads );
			else if( template.Contains( NoLongerQualifiesPhrase, StringComparison.Ordinal ) )
				Interlocked.Increment( ref _noLongerQualifies );

			return;
		}
	}
}

// One run's figures. A negative FirstEmptyPercent, LastSmallFirstServed or LeftOutClaims means "not
// applicable" (see RunAsync).
sealed record Result( double ClaimsPerSecond, double P50, double P95, int EmptyBeforeLast, int EmptyTotal,
					int LargestUnclaimedAtEmpty, int LargestSchedulesAtEmpty, double FirstEmptyPercent, int HeldSchedulePassOvers,
					int LastResortReads, int NoLongerQualifies, int ClaimErrors, int Deadlocks,
					int LastSmallFirstServed, int LeftOutClaims )
{
	public static Result Median( List<Result> results )
	{
		T Middle<T>( Func<Result, T> metric ) => results.Select( metric ).OrderBy( value => value ).ElementAt( results.Count / 2 );

		return new Result(
				Middle( r => r.ClaimsPerSecond ), Middle( r => r.P50 ), Middle( r => r.P95 ), Middle( r => r.EmptyBeforeLast ),
				Middle( r => r.EmptyTotal ), Middle( r => r.LargestUnclaimedAtEmpty ), Middle( r => r.LargestSchedulesAtEmpty ),
				Middle( r => r.FirstEmptyPercent ),
				Middle( r => r.HeldSchedulePassOvers ), Middle( r => r.LastResortReads ), Middle( r => r.NoLongerQualifies ),
				Middle( r => r.ClaimErrors ), Middle( r => r.Deadlocks ), Middle( r => r.LastSmallFirstServed ),
				Middle( r => r.LeftOutClaims ) );
	}
}
