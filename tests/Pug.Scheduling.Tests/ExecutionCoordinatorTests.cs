using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pug.Application.Security;
using Pug.Effable;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.DependencyInjection;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

// The execution coordinator's transitions on occurrence rows — claim, re-take, put-back, misfire,
// retry, renewal, release and report — and the management writes that race them, exercised against
// a real schedule store of each provider by the subclasses below (which declare the class fixture).
//
// Time is the test's own clock (a TimeProviderClock), shared by every coordinator and scheduler a
// test creates: a claim lapses when the clock passes its lease, exactly as it would in production.
// The database clock, production's default, has tests of its own (Database clock, below).
public abstract class ExecutionCoordinatorTests<TScheduleDatabase>
	where TScheduleDatabase : class, IScheduleDatabaseFixture
{
	private const string Owner = "owner-1";
	private const string Claimant = "worker-1";

	private static readonly TimeSpan LeaseDuration = new ExecutionCoordinatorOptions().LeaseDuration;

	private static readonly string[] AllStatuses =
	{
		OccurrenceStatuses.Pending, OccurrenceStatuses.Paused, OccurrenceStatuses.InProgress, OccurrenceStatuses.Pausing,
		OccurrenceStatuses.Cancelling, OccurrenceStatuses.Completed, OccurrenceStatuses.Failed, OccurrenceStatuses.Cancelled,
		OccurrenceStatuses.Skipped
	};

	// The database is shared by every test of the class, and a worker re-takes its own claims, so
	// each test claims within a job type and a domain of its own: occurrences another test left due
	// or claimed never reach it.
	private readonly string _jobType = $"test-{Guid.NewGuid():N}";
	private readonly string _otherJobType;
	private readonly string _domain = $"tenant-{Guid.NewGuid():N}";

	private readonly TScheduleDatabase _scheduleDatabase;
	// Whole milliseconds: Postgres keeps microseconds, so stored times then compare exactly.
	private readonly ManualTimeProvider _clock = new( DateTime.UnixEpoch.AddMilliseconds(
			Math.Floor( ( DateTime.UtcNow - DateTime.UnixEpoch ).TotalMilliseconds ) ) );
	private readonly ExecutionCoordinator _coordinator;
	private readonly Scheduler _scheduler;

	protected ExecutionCoordinatorTests( TScheduleDatabase scheduleDatabase )
	{
		_scheduleDatabase = scheduleDatabase;
		_otherJobType = $"{_jobType}-other";

		// The coordinator authorizes every operation against the claimant identity; these tests
		// cover the state machine, so the grant is unconditional here — CoordinatorAuthorization
		// covers denial.
		_coordinator = CreateCoordinator( "run", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ) );

		// Owns the schedules InsertScheduleAsync creates, so the owner rule admits every operation.
		_scheduler = new Scheduler(
				new SequentialIdGenerator( "schedule-management" ),
				_scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Owner ),
				new FakeJobTypeRegistry( _jobType, _otherJobType ),
				new SchedulerOptions(),
				new TimeProviderClock( _clock ) );
	}

	private DateTime Now => _clock.GetUtcNow().UtcDateTime;

	private ExecutionCoordinator CreateCoordinator( string runPrefix, ISecurityManager securityManager,
													ExecutionCoordinatorOptions? options = null,
													TimeProvider? timeProvider = null,
													ILogger<ExecutionCoordinator>? logger = null ) =>
		new(
				new SequentialIdGenerator( runPrefix ),
				_scheduleDatabase.ApplicationData,
				securityManager,
				options ?? new ExecutionCoordinatorOptions(),
				new TimeProviderClock( timeProvider ?? _clock ),
				logger ?? NullLogger<ExecutionCoordinator>.Instance );

	private ScheduleDefinition NewDefinition( string jobType, string misfireHandling = MisfireHandlings.FireOnce,
											TimeSpan? misfireThreshold = null, int maximumAttempts = 3,
											TimeSpan? interval = null, string? domain = null,
											bool allowMultipleInstances = false ) =>
		new()
		{
			Domain = domain ?? _domain,
			Name = "Coordinator test schedule",
			JobType = jobType,
			Payload = /*lang=json*/ """{"configuration":"report-1"}""",
			Recurrence = new Recurrence { Interval = interval ?? TimeSpan.FromHours( 1 ), TimeZone = "Etc/UTC" },
			MisfirePolicy = new MisfirePolicy
			{
				Handling = misfireHandling,
				Threshold = misfireThreshold ?? TimeSpan.FromMinutes( 5 )
			},
			RetryPolicy = new RetryPolicy { MaximumAttempts = maximumAttempts, Backoff = TimeSpan.FromMinutes( 1 ) },
			Timeout = TimeSpan.FromMinutes( 10 ),
			AllowMultipleInstances = allowMultipleInstances
		};

	// The identifier InsertScheduleAsync gives a schedule's first occurrence.
	private static string FirstOccurrence( string schedule ) => $"{schedule}-first";

	// Inserts a schedule and, unless scheduledFor is null, its first occurrence (FirstOccurrence):
	// PENDING, due at scheduledFor, never claimed.
	private async Task<string> InsertScheduleAsync( DateTime? scheduledFor, string misfireHandling = MisfireHandlings.FireOnce,
													TimeSpan? misfireThreshold = null, int maximumAttempts = 3,
													string? jobType = null, string? domain = null,
													bool allowMultipleInstances = false )
	{
		ScheduleInfo schedule = new()
		{
			Identifier = $"schedule-{Guid.NewGuid():N}",
			Owner = new Reference { Type = "USER", Identifier = Owner },
			Definition = NewDefinition(
					jobType ?? _jobType, misfireHandling, misfireThreshold, maximumAttempts, domain: domain,
					allowMultipleInstances: allowMultipleInstances ),
			State = new ScheduleState { Enabled = true, Paused = false },
			Registration = new ActionContext<Reference>
			{
				Actor = new Reference { Type = "USER", Identifier = Owner },
				Timestamp = Now
			}
		};

		OccurrenceInfo? occurrence =
			scheduledFor is null
				? null
				: OccurrenceRules.New(
						schedule.Identifier, schedule.Definition, FirstOccurrence( schedule.Identifier ), scheduledFor.Value,
						RunTriggers.Schedule, OccurrenceStatuses.Pending, Now );

		await _scheduleDatabase.ApplicationData.WriteAsync(
				async ( session, context ) =>
				{
					await session.InsertAsync( context.schedule );

					if( context.occurrence is not null )
						await session.InsertOccurrenceAsync( context.occurrence );
				},
				new { schedule, occurrence } );

		return schedule.Identifier;
	}

	private Task<string> InsertDueScheduleAsync( string misfireHandling = MisfireHandlings.FireOnce,
												int maximumAttempts = 3 ) =>
		InsertScheduleAsync( Now.AddSeconds( -1 ), misfireHandling, maximumAttempts: maximumAttempts );

	private async Task<ScheduleInfo> GetScheduleAsync( string identifier ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetScheduleAsync( context ), identifier ) )!;

	// Inserts further occurrences of the schedule, PENDING and never claimed, one at each scheduled time
	// (due then), as a RUN_ALL resume inserts the times a pause missed. Returns their identifiers.
	private async Task<string[]> InsertOccurrencesAsync( string schedule, params DateTime[] scheduledFor )
	{
		ScheduleDefinition definition = ( await GetScheduleAsync( schedule ) ).Definition;

		OccurrenceInfo[] occurrences = scheduledFor
										.Select(
												time => OccurrenceRules.New(
														schedule, definition, $"{schedule}-{Guid.NewGuid():N}", time,
														RunTriggers.Schedule, OccurrenceStatuses.Pending, Now ) )
										.ToArray();

		await _scheduleDatabase.ApplicationData.WriteAsync(
				async ( session, context ) =>
				{
					foreach( OccurrenceInfo occurrence in context )
						await session.InsertOccurrenceAsync( occurrence );
				},
				occurrences );

		return occurrences.Select( occurrence => occurrence.Identifier ).ToArray();
	}

	private async Task<OccurrenceInfo> GetOccurrenceAsync( string identifier ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetOccurrenceAsync( context ), identifier ) )!;

	// The schedule's occurrences with one of statuses (every status by default), by scheduled time.
	private async Task<OccurrenceInfo[]> GetOccurrencesAsync( string schedule, IReadOnlyCollection<string>? statuses = null ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetOccurrencesAsync( new[] { context.schedule }, context.statuses ),
				new { schedule, statuses = statuses ?? AllStatuses } ) ).ToArray();

	private Task<OccurrenceInfo[]> GetLiveAsync( string schedule ) =>
		GetOccurrencesAsync( schedule, OccurrenceStatuses.Live );

	private async Task<ScheduleRun[]> GetRunsAsync( string schedule ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetRunsAsync( context ), schedule ) ).ToArray();

	private async Task<ScheduleRun> GetRunAsync( string run ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetRunAsync( context ), run ) )!;

	// Settles a race iteration: the next one then claims only its own schedule.
	private Task DeleteScheduleAsync( string schedule ) =>
		_scheduleDatabase.ApplicationData.WriteAsync( ( session, context ) => session.DeleteAsync( context ), schedule );

	// Every claim made so far lapses: its worker is taken to have crashed.
	private void LapseClaims() => _clock.Advance( LeaseDuration + TimeSpan.FromSeconds( 1 ) );

	private async Task<ClaimedJob> ClaimSingleAsync( string schedule, int worker = 1, ExecutionCoordinator? coordinator = null,
													string claimant = Claimant, string? jobType = null )
	{
		ClaimedJob? job = await ( coordinator ?? _coordinator ).ClaimDueJobAsync( claimant, worker, jobType ?? _jobType, null );

		Assert.NotNull( job );
		Assert.Equal( schedule, job.Context.Schedule );

		return job;
	}

	private Task CompleteAsync( ClaimedJob job, int worker = 1, string result = RunResults.Succeeded ) =>
		_coordinator.ReportCompletionAsync(
				job.Context.Run, Claimant, worker, result,
				new JobOutcome { Successful = result == RunResults.Succeeded } );

	// True when the store locks single rows (Postgres); false when a write unit holds the whole
	// database's write lock instead (SQLite's BEGIN IMMEDIATE), so no two units contend for a row.
	protected abstract bool LocksRows { get; }

	// Bounds a transition that must not wait for a held row. A transition that does wait would
	// wait until the holder is released, which these tests do only after the bound, so the bound
	// never decides a pass: it only turns a wait into a failure instead of a hang.
	private static readonly TimeSpan NoWaitBound = TimeSpan.FromSeconds( 5 );

	// How long a transition that must wait is observed still waiting before its holder is released.
	// A shorter span could only let a non-waiting transition pass unnoticed, never fail a correct one.
	private static readonly TimeSpan ObservedWait = TimeSpan.FromMilliseconds( 300 );

	// Opens a write unit of its own that locks rows (RowLock.Wait, through lockRow) until the returned
	// release completes: a peer's transition caught mid-unit (RowHolder.HoldAsync).
	private Task<(Task Unit, TaskCompletionSource Release)> HoldRowAsync( Func<IDataSession, Task> lockRow ) =>
		RowHolder.HoldAsync( _scheduleDatabase.ApplicationData, lockRow, NoWaitBound );

	private Task<(Task Unit, TaskCompletionSource Release)> HoldScheduleRowAsync( string schedule ) =>
		HoldRowAsync( session => session.GetScheduleAsync( schedule, RowLock.Wait ) );

	private Task<(Task Unit, TaskCompletionSource Release)> HoldOccurrenceRowAsync( string occurrence ) =>
		HoldRowAsync( session => session.GetOccurrenceAsync( occurrence, RowLock.Wait ) );

	// == Claim ==

	[Fact]
	public async Task DueOccurrenceIsClaimedWithRunRecorded()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		Assert.Equal( FirstOccurrence( schedule ), job.Context.Occurrence );
		Assert.Equal( _domain, job.Context.Domain );
		Assert.Equal( Owner, job.Context.Owner.Identifier );
		Assert.Equal( _jobType, job.Context.JobType );
		Assert.Equal( RunTriggers.Schedule, job.Context.Trigger );
		Assert.Equal( 1, job.Context.Attempt );
		Assert.Equal( TimeSpan.FromMinutes( 10 ), job.Timeout );
		Assert.Equal( Now + LeaseDuration, job.ClaimExpiry );

		// What the worker times its claim by.
		Assert.Equal( LeaseDuration, job.ClaimDuration );

		ScheduleRun run = Assert.Single( await GetRunsAsync( schedule ) );

		Assert.Equal( job.Context.Run, run.Identifier );
		Assert.Equal( job.Context.Occurrence, run.Occurrence );
		Assert.Equal( 1, run.Attempt );
		Assert.Null( run.Finished );

		// The lease is on the occurrence row, held by the individual worker, not by its group.
		OccurrenceInfo occurrence = await GetOccurrenceAsync( job.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.InProgress, occurrence.Status );
		Assert.Equal( 1, occurrence.Attempt );
		Assert.Equal( job.Context.Run, occurrence.Run );
		Assert.Equal( Now, occurrence.ClaimedAt );
		Assert.Equal(
				new ExecutionLease { Run = job.Context.Run, ClaimedBy = $"{Claimant}/1", Expiry = job.ClaimExpiry },
				occurrence.Lease );
	}

	// Due-ness, the run's start and the claim's expiry follow the injected clock: an occurrence due
	// tomorrow by the system clock is claimed when the coordinator's clock says it is tomorrow.
	[Fact]
	public async Task ClaimTakesItsTimeFromTheInjectedClock()
	{
		DateTime due = Now.AddDays( 1 );
		ManualTimeProvider tomorrow = new( due.AddSeconds( 1 ) );
		ExecutionCoordinator coordinator = CreateCoordinator(
				"run-clock", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ), timeProvider: tomorrow );

		string schedule = await InsertScheduleAsync( due );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		ClaimedJob job = await ClaimSingleAsync( schedule, coordinator: coordinator );

		Assert.Equal( tomorrow.GetUtcNow().UtcDateTime + LeaseDuration, job.ClaimExpiry );
		Assert.Equal( tomorrow.GetUtcNow().UtcDateTime, Assert.Single( await GetRunsAsync( schedule ) ).Started,
					TimeSpan.FromMilliseconds( 1 ) );
	}

	// == Database clock ==

	// A coordinator wired by AddScheduling judges time by the database, not by its host. The host
	// here registers a TimeProvider six hours ahead, as a host with a skewed clock would. What proves
	// the database clock is used: an occurrence due by that host clock but not by the database's is
	// not claimed, and the claim's expiry and the run's start fall within database-clock reads taken
	// around the claim.
	[Fact]
	public async Task ClaimFollowsTheDatabaseClockNotASkewedHostClock()
	{
		ManualTimeProvider skewedHostClock = new( DateTime.UtcNow.AddHours( 6 ) );

		ServiceCollection services = new();
		services.AddLogging();
		services.AddSingleton( _scheduleDatabase.ApplicationData );
		services.AddSingleton( SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ) );
		services.AddSingleton<TimeProvider>( skewedHostClock );
		services.AddScheduling( new SequentialIdGenerator( "run-database-clock" ) );

		await using ServiceProvider provider = services.BuildServiceProvider();

		IExecutionCoordinator coordinator = provider.GetRequiredService<IExecutionCoordinator>();

		DateTime databaseNow = await _scheduleDatabase.ReadDatabaseClockAsync();

		string due = await InsertScheduleAsync( databaseNow.AddSeconds( -1 ) );
		string dueOnlyByTheHostClock = await InsertScheduleAsync( databaseNow.AddHours( 1 ) );

		DateTime before = await _scheduleDatabase.ReadDatabaseClockAsync();
		ClaimedJob? job = await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null );
		DateTime after = await _scheduleDatabase.ReadDatabaseClockAsync();

		Assert.Equal( due, job?.Context.Schedule );
		Assert.InRange( job!.ClaimExpiry, before + LeaseDuration, after + LeaseDuration );
		Assert.InRange( Assert.Single( await GetRunsAsync( due ) ).Started, before, after );

		// Another worker finds nothing: the occurrence due only by the host clock is not due.
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );
		Assert.Empty( await GetRunsAsync( dueOnlyByTheHostClock ) );
	}

	[Fact]
	public async Task NothingDueYieldsNoClaim()
	{
		await InsertScheduleAsync( Now.AddHours( 1 ) );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
	}

	[Fact]
	public async Task ConcurrentCoordinatorsAdmitASingleClaim()
	{
		string schedule = await InsertDueScheduleAsync();

		ExecutionCoordinator second =
			CreateCoordinator( "run2", SecurityManagerFactory.CreateAlwaysAuthorized( "worker-b" ) );

		ClaimedJob?[] claims = await Task.WhenAll(
				_coordinator.ClaimDueJobAsync( "worker-a", 1, _jobType, null ),
				second.ClaimDueJobAsync( "worker-b", 1, _jobType, null ) );

		Assert.Equal( 1, claims.Count( job => job?.Context.Schedule == schedule ) );
		Assert.Single( await GetRunsAsync( schedule ) );
	}

	[Fact]
	public async Task ManyCoordinatorsRacingOverManySchedulesClaimEachExactlyOnce()
	{
		const int scheduleCount = 12;
		const int coordinatorCount = 6;

		HashSet<string> schedules = new();

		for( int index = 0; index < scheduleCount; index++ )
			schedules.Add( await InsertScheduleAsync( Now.AddSeconds( -1 - index ) ) );

		// Every claim may examine every candidate, so one coming back empty means all are taken.
		ExecutionCoordinatorOptions options = new() { ClaimCandidates = scheduleCount };

		TaskCompletionSource start = new( TaskCreationOptions.RunContinuationsAsynchronously );

		// Each claim of a racer is made by a fresh worker number: a holder re-takes its own claim,
		// so one worker claiming repeatedly would get its first job back forever. The bound stops a
		// racer that claims more than there is; the count assertion then fails.
		Task<List<(string Holder, ClaimedJob Job)>>[] racers =
			Enumerable.Range( 0, coordinatorCount )
					.Select(
							index => Task.Run(
									async () =>
									{
										string claimant = $"racer-{index}";

										ExecutionCoordinator coordinator = CreateCoordinator(
												$"run-racer-{index}",
												SecurityManagerFactory.CreateAlwaysAuthorized( claimant ), options );

										List<(string, ClaimedJob)> claimed = new();

										await start.Task;

										for( int worker = 1; worker <= scheduleCount + 1; worker++ )
										{
											ClaimedJob? job = await coordinator.ClaimDueJobAsync( claimant, worker, _jobType, null );

											if( job is null )
												break;

											claimed.Add( ( $"{claimant}/{worker}", job ) );
										}

										return claimed;
									} ) )
					.ToArray();

		start.SetResult();

		(string Holder, ClaimedJob Job)[] claims =
			( await Task.WhenAll( racers ) ).SelectMany( claimed => claimed ).ToArray();

		Assert.Equal( scheduleCount, claims.Length );
		Assert.True( schedules.SetEquals( claims.Select( claim => claim.Job.Context.Schedule ) ) );

		foreach( (string holder, ClaimedJob job) in claims )
		{
			ScheduleRun run = Assert.Single( await GetRunsAsync( job.Context.Schedule ) );

			Assert.Equal( job.Context.Run, run.Identifier );
			Assert.Equal( holder, run.ClaimedBy );
			Assert.Equal( holder, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Lease?.ClaimedBy );
		}
	}

	[Fact]
	public async Task WorkersOfOneClaimantNeverShareAClaim()
	{
		string schedule = await InsertDueScheduleAsync();

		// Same group identity, different worker numbers: the lease is per worker, so only one of
		// them may hold the occurrence.
		ClaimedJob?[] claims = await Task.WhenAll(
				_coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ),
				_coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

		ClaimedJob job = Assert.Single( claims.OfType<ClaimedJob>() );

		Assert.Equal( schedule, job.Context.Schedule );
		Assert.Single( await GetRunsAsync( schedule ) );

		int winner = Array.IndexOf( claims, job ) + 1;

		Assert.Equal( $"{Claimant}/{winner}", ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Lease?.ClaimedBy );

		// The loser keeps coming back empty while the winner holds the claim.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 3 - winner, _jobType, null ) );
	}

	// A claim passes over an occurrence a live peer holds to the next due one, even when it may
	// examine only one candidate.
	[Fact]
	public async Task ClaimPassesOverAnOccurrenceHeldByALivePeer()
	{
		string contested = await InsertScheduleAsync( Now.AddMinutes( -2 ) );
		string next = await InsertDueScheduleAsync();

		ExecutionCoordinator peer = CreateCoordinator( "run-peer", SecurityManagerFactory.CreateAlwaysAuthorized( "peer" ) );

		await ClaimSingleAsync( contested, coordinator: peer, claimant: "peer" );

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = 1 } );

		await ClaimSingleAsync( next, coordinator: narrow );

		Assert.Equal( "peer/1", ( await GetOccurrenceAsync( FirstOccurrence( contested ) ) ).Lease?.ClaimedBy );
		Assert.Single( await GetRunsAsync( contested ) );
	}

	// #14, #26: a claim passes over a candidate whose schedule's row another unit holds, instead of
	// queuing on it. On Postgres the held candidate (the oldest due) is passed over and the next one
	// claimed at once; released, it is claimable again. On SQLite nothing is skipped: the holder's unit
	// holds the database's write lock, so the claim waits for it whole and then claims the oldest.
	[Fact]
	public async Task ClaimPassesOverACandidateWhoseScheduleRowAPeerHolds()
	{
		string held = await InsertScheduleAsync( Now.AddMinutes( -2 ) );
		string next = await InsertDueScheduleAsync();

		await AssertClaimPassesOverAsync( held, next, await HoldScheduleRowAsync( held ) );
	}

	// Runs the claim while holder holds its rows, and checks that it waits for the holder's unit on
	// every provider: on Postgres a unit is seen waiting for a row lock, and on both the claim is still
	// running after ObservedWait; the holder is then released, and the claim's answer is returned.
	private async Task<ClaimedJob?> AssertClaimWaitsAsync( (Task Unit, TaskCompletionSource Release) holder,
															Func<Task<ClaimedJob?>> claimAsync )
	{
		Task<ClaimedJob?> claim;

		try
		{
			// Off the test's thread: SQLite's BEGIN IMMEDIATE waits for the write lock synchronously.
			claim = Task.Run( claimAsync );

			if( LocksRows )
				Assert.True( await _scheduleDatabase.WaitUntilAUnitWaitsForALockAsync( NoWaitBound ) );

			await Task.Delay( ObservedWait );

			Assert.False( claim.IsCompleted, "The claim should wait for the holder's unit." );
		}
		finally
		{
			holder.Release.TrySetResult();
		}

		await holder.Unit;

		return await claim.WaitAsync( NoWaitBound );
	}

	// The same for a candidate whose own occurrence row another unit holds without the schedule's row
	// (a renewal, or a peer's skipping read): the skipping candidate read locks the occurrence too, so on
	// Postgres it skips the row.
	[Fact]
	public async Task ClaimPassesOverACandidateWhoseOccurrenceRowAPeerHolds()
	{
		string held = await InsertScheduleAsync( Now.AddMinutes( -2 ) );
		string next = await InsertDueScheduleAsync();

		await AssertClaimPassesOverAsync( held, next, await HoldOccurrenceRowAsync( FirstOccurrence( held ) ) );
	}

	// #26: every occurrence a claim may examine (ClaimCandidates = 2) is taken while due work remains
	// beyond them. Here peers claimed and committed ClaimCandidates + 2 older occurrences: they are
	// IN_PROGRESS under live leases, so the claim's candidate reads never return them, and the claim
	// gets the later occurrence.
	[Fact]
	public async Task AClaimGetsDueWorkBeyondMoreOccurrencesThanItMayExamineThatPeersClaimed()
	{
		const int claimCandidates = 2;

		string[] taken = new string[claimCandidates + 2];

		for( int index = 0; index < taken.Length; index++ )
			taken[index] = await InsertScheduleAsync( Now.AddMinutes( -10 + index ) );

		string next = await InsertDueScheduleAsync();

		ExecutionCoordinator peer = CreateCoordinator( "run-peer", SecurityManagerFactory.CreateAlwaysAuthorized( "peer" ) );

		// Oldest first, each by a worker of its own (a worker's next claim would re-take its own).
		for( int index = 0; index < taken.Length; index++ )
			await ClaimSingleAsync( taken[index], worker: index + 1, coordinator: peer, claimant: "peer" );

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = claimCandidates } );

		await ClaimSingleAsync( next, coordinator: narrow );
	}

	// #26: the same with the older work's schedule rows held by a peer's unit instead of committed. One
	// unit locks the schedule rows of ClaimCandidates + 1 older schedules. On Postgres the claim's
	// candidate read skips their occurrences, using none of the claim's ClaimCandidates attempts, and
	// the claim gets the next occurrence without waiting. On SQLite the claim waits for the holder's
	// unit, then claims the oldest.
	[Fact]
	public async Task AClaimPassesOverMoreHeldScheduleRowsThanItMayExamine()
	{
		const int claimCandidates = 2;

		string[] held = new string[claimCandidates + 1];

		for( int index = 0; index < held.Length; index++ )
			held[index] = await InsertScheduleAsync( Now.AddMinutes( -10 + index ) );

		string next = await InsertDueScheduleAsync();

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = claimCandidates } );

		await AssertClaimPassesOverAsync(
				held[0], next,
				await HoldRowAsync(
						async session =>
						{
							foreach( string schedule in held )
								await session.GetScheduleAsync( schedule, RowLock.Wait );
						} ),
				() => narrow.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
	}

	// #26: a schedule whose row another unit holds costs the claim nothing, however many due occurrences
	// it has. The held schedule has three, all due before another schedule's occurrence, as after a
	// RUN_ALL resume, and the claim may examine one candidate only (ClaimCandidates = 1). On Postgres the
	// dedicated claim's candidate read skips the held schedule's occurrences and the claim gets the other
	// schedule's occurrence at once; the held schedule's occurrences stay PENDING, with no run. On SQLite
	// the claim waits for the holder's unit, then claims the held schedule's oldest occurrence.
	[Fact]
	public async Task ADedicatedClaimPassesOverAHeldScheduleWithMoreDueOccurrencesThanItMayExamine()
	{
		// RUN_ALL, so that none of the late occurrences is skipped as a misfire: each one is claimable.
		string held = await InsertScheduleAsync( Now.AddMinutes( -10 ), MisfireHandlings.RunAll );
		await InsertOccurrencesAsync( held, Now.AddMinutes( -9 ), Now.AddMinutes( -8 ) );
		string next = await InsertDueScheduleAsync();

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = 1 } );

		await AssertClaimPassesOverAsync(
				held, next, await HoldScheduleRowAsync( held ),
				() => narrow.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ),
				async () =>
				{
					Assert.Equal( 3, ( await GetOccurrencesAsync( held, new[] { OccurrenceStatuses.Pending } ) ).Length );
					Assert.Empty( await GetRunsAsync( held ) );
				} );
	}

	// #26, the claim's last resort: when every due candidate of the domain belongs to a schedule whose row
	// another unit holds, the claim reads once more, waiting for that row, instead of answering no job.
	// Here the domain's only due work is two occurrences of a multi-instance schedule, and the holder is
	// a peer's claim that starts the earlier one. The dedicated claim waits for the peer's unit, finds
	// the earlier occurrence taken (the waiting read returned it as it was before the wait; the claim
	// reads it again), and claims the later one. On SQLite the claim's first read waits for the holder's
	// whole unit in any case and then finds the later occurrence, with the same outcome.
	[Fact]
	public async Task AClaimWaitsForAHeldScheduleThatIsTheDomainsOnlyDueWork()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( -2 ), allowMultipleInstances: true );
		string later = ( await InsertOccurrencesAsync( schedule, Now.AddMinutes( -1 ) ) ).Single();

		RecordingLogger<ExecutionCoordinator> logger = new();
		ExecutionCoordinator coordinator = CreateCoordinator(
				"run-logged", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ), logger: logger );

		ClaimedJob? job = await AssertClaimWaitsAsync(
				await HoldRowAsync(
						async session =>
						{
							await session.GetScheduleAsync( schedule, RowLock.Wait );
							await RowHolder.StartAsPeerAsync( session, FirstOccurrence( schedule ), Now, LeaseDuration );
						} ),
				() => coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ) );

		Assert.Equal( later, job?.Context.Occurrence );

		// On Postgres the claim got there through its last resort; on SQLite its first read waited for the
		// holder's whole unit and found the later occurrence directly.
		Assert.Equal( LocksRows ? 1 : 0, logger.Entries.Count( entry => entry.Message.Contains( "last resort" ) ) );
	}

	// #26: the same for a single-instance schedule whose only due occurrence the holder (a peer's claim)
	// starts. The claim waits once, finds the occurrence taken, and answers no job, without an error
	// and without waiting a second time.
	[Fact]
	public async Task AClaimThatWaitedForAHeldScheduleAnswersNoJobWhenTheHolderStartedItsOccurrence()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( -1 ) );

		RecordingLogger<ExecutionCoordinator> logger = new();
		ExecutionCoordinator coordinator = CreateCoordinator(
				"run-logged", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ), logger: logger );

		ClaimedJob? job = await AssertClaimWaitsAsync(
				await HoldRowAsync(
						async session =>
						{
							await session.GetScheduleAsync( schedule, RowLock.Wait );
							await RowHolder.StartAsPeerAsync( session, FirstOccurrence( schedule ), Now, LeaseDuration );
						} ),
				() => coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ) );

		Assert.Null( job );
		Assert.DoesNotContain( logger.Entries, entry => entry.Level >= LogLevel.Warning );
		Assert.Single( logger.Entries, entry => entry.Message.Contains( "last resort" ) );
		Assert.Equal( "peer/1", ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Lease?.ClaimedBy );
	}

	// Runs a candidate read in a write unit of its own (a locking read needs one) and returns the
	// schedule of the occurrence it read, if any.
	private Task<string?> ReadCandidateScheduleAsync( Func<IDataSession, Task<OccurrenceInfo?>> read ) =>
		_scheduleDatabase.ApplicationData.WriteAsync(
				async ( session, context ) => ( await context( session ) )?.Schedule, read );

	// Checks one candidate read (read, given the lock mode) against a held schedule row. On Postgres:
	// while another unit holds held's row, RowLock.SkipLocked returns other's candidate at once, and
	// RowLock.Wait waits for the row and returns held's candidate once the holder's unit ends. SQLite
	// takes no row lock (its write unit waits for a holder's whole unit, which the claim tests cover),
	// so there both modes return held's candidate, the first in the read's order, with no holder.
	private async Task AssertCandidateReadSkipsOrWaitsAsync( string held, string other,
															Func<IDataSession, RowLock, Task<OccurrenceInfo?>> read )
	{
		if( !LocksRows )
		{
			Assert.Equal( held, await ReadCandidateScheduleAsync( session => read( session, RowLock.SkipLocked ) ) );
			Assert.Equal( held, await ReadCandidateScheduleAsync( session => read( session, RowLock.Wait ) ) );

			return;
		}

		(Task Unit, TaskCompletionSource Release) holder = await HoldScheduleRowAsync( held );
		Task<string?> waiting;

		try
		{
			Assert.Equal(
					other,
					await ReadCandidateScheduleAsync( session => read( session, RowLock.SkipLocked ) ).WaitAsync( NoWaitBound ) );

			waiting = Task.Run( () => ReadCandidateScheduleAsync( session => read( session, RowLock.Wait ) ) );

			await Task.Delay( ObservedWait );

			Assert.False( waiting.IsCompleted, "The waiting read should wait for the schedule's row." );
		}
		finally
		{
			holder.Release.TrySetResult();
		}

		await holder.Unit;

		Assert.Equal( held, await waiting.WaitAsync( NoWaitBound ) );
	}

	// #26, the store: the claim's two candidate reads lock the candidate's schedule row. A candidate
	// whose schedule row another unit holds is left out by a skipping read and waited for by a waiting
	// one (AssertCandidateReadSkipsOrWaitsAsync). The held schedule's candidate comes first in each
	// read's order: the older due occurrence, then, for the held candidate read, the reading worker's own.
	[Fact]
	public async Task TheCandidateReadsSkipOrWaitForAHeldScheduleRow()
	{
		string[] none = Array.Empty<string>();

		// RUN_ALL, so that the claims below start the late occurrences rather than skip them.
		string held = await InsertScheduleAsync( Now.AddMinutes( -10 ), MisfireHandlings.RunAll );
		string other = await InsertScheduleAsync( Now.AddMinutes( -5 ), MisfireHandlings.RunAll );

		DateTime now = Now;

		await AssertCandidateReadSkipsOrWaitsAsync(
				held, other,
				( session, rowLock ) => session.GetDueClaimCandidateAsync(
						_domain, now, _jobType, DomainSettings.DefaultMaximumInstances, applyExclusions: false, none, rowLock ) );

		// The held candidate read: worker 1 claims the held schedule's occurrence, worker 2 the other's,
		// and both claims lapse. Worker 1's own running occurrence comes first, then the lapsed one of
		// worker 2.
		await ClaimSingleAsync( held, worker: 1 );
		await ClaimSingleAsync( other, worker: 2 );
		LapseClaims();

		now = Now;

		await AssertCandidateReadSkipsOrWaitsAsync(
				held, other,
				( session, rowLock ) => session.GetHeldClaimCandidateAsync(
						_domain, now, $"{Claimant}/1", _jobType, applyExclusions: false, none, rowLock ) );
	}

	// #26: an outcome of ClaimRules.Decide excludes its occurrence alone, and the claim moves on to the
	// domain's next candidate, which may be of the same schedule. Here the schedule has two occurrences
	// later than its FIRE_ONCE misfire threshold (5 minutes): the claim skips the earlier one and, within
	// the same claim, claims the later one as a misfire.
	[Fact]
	public async Task AClaimSkipsAScheduleEarlierLateOccurrenceAndClaimsItsLaterOne()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( -20 ) );
		string later = ( await InsertOccurrencesAsync( schedule, Now.AddMinutes( -10 ) ) ).Single();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		Assert.Equal( later, job.Context.Occurrence );
		Assert.Equal( RunTriggers.Misfire, job.Context.Trigger );
		Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
	}

	// #26: a candidate ClaimRules.Decide passes over costs a claim no try. With ClaimCandidates = 1, the
	// claim passes over two candidates whose occurrence's job-type copy, which the candidate read selected
	// by, is out of step with their schedule's job type, and still claims the occurrence after them. The
	// mismatch is a defect, but the rule passes it over exactly as it passes over a peer's claim seen after
	// a wait (contention), which it cannot tell apart, so it is left uncounted like contention. A genuine
	// contention pass-over cannot be produced deterministically here: the skipping read returns rows
	// current, so it needs the last resort's wait, which happens once per domain.
	[Fact]
	public async Task AClaimPassesOverMoreRejectedCandidatesThanClaimCandidatesAndClaimsTheNext()
	{
		foreach( int minutesAgo in new[] { 3, 2 } )
		{
			string rejected = await InsertScheduleAsync( Now.AddMinutes( -minutesAgo ), jobType: _otherJobType );

			// A copy out of step with its schedule, as a definition update racing the read can leave it.
			await _scheduleDatabase.ExecuteSqlAsync(
					"update occurrence set jobType = @jobType where identifier = @identifier;",
					new { jobType = _jobType, identifier = FirstOccurrence( rejected ) } );
		}

		string next = await InsertDueScheduleAsync();

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = 1 } );

		await ClaimSingleAsync( next, coordinator: narrow );
	}

	// #26: failures still count. With ClaimCandidates = 2, two failed candidates end the claim before it
	// reaches a third broken one or the healthy occurrence behind them; every candidate it examined
	// failed, so it throws, and the healthy occurrence stays PENDING with no run.
	[Fact]
	public async Task ClaimCandidatesFailuresEndTheClaimBeforeALaterGoodCandidate()
	{
		for( int index = 0; index < 3; index++ )
			await InsertUnclaimableScheduleAsync();

		string healthy = await InsertDueScheduleAsync();

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = 2 } );

		await Assert.ThrowsAnyAsync<Exception>( () => narrow.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ) );

		Assert.Equal( OccurrenceStatuses.Pending, ( await GetOccurrenceAsync( FirstOccurrence( healthy ) ) ).Status );
		Assert.Empty( await GetRunsAsync( healthy ) );
	}

	// #26: one claim makes at most MaximumMisfireSkipsPerSchedule misfire SKIPs of one schedule (5 here).
	// The schedule has 7 late occurrences past its SKIP misfire threshold (the earlier ones hold its chain,
	// so a skip creates no next occurrence), and another schedule has a due occurrence behind them. The
	// claim skips 5, then ends its turn in the domain and answers no job, leaving 2 late occurrences and
	// the other schedule's occurrence PENDING.
	[Fact]
	public async Task AClaimStopsAtTheMisfireSkipLimitOfOneSchedule()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( -30 ), MisfireHandlings.Skip );
		await InsertOccurrencesAsync( schedule, Enumerable.Range( 1, 6 ).Select( minute => Now.AddMinutes( -30 + minute ) ).ToArray() );
		string other = await InsertDueScheduleAsync();

		ExecutionCoordinator limited = CreateCoordinator(
				"run-limited", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { MaximumMisfireSkipsPerSchedule = 5 } );

		Assert.Null( await limited.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ) );

		OccurrenceInfo[] occurrences = await GetOccurrencesAsync( schedule );

		Assert.Equal( 7, occurrences.Length );
		Assert.Equal( 5, occurrences.Count( occurrence => occurrence.Status == OccurrenceStatuses.Skipped ) );
		Assert.Equal( 2, occurrences.Count( occurrence => occurrence.Status == OccurrenceStatuses.Pending ) );
		Assert.Equal( 5, ( await GetRunsAsync( schedule ) ).Length );

		Assert.Equal( OccurrenceStatuses.Pending, ( await GetOccurrenceAsync( FirstOccurrence( other ) ) ).Status );
		Assert.Empty( await GetRunsAsync( other ) );
	}

	// #26: a candidate found inconsistent (PENDING although its schedule is paused: a defect the
	// management actions should have prevented) uses one of the claim's tries, like a failure. With
	// ClaimCandidates = 2, three such candidates ahead of a good one end the claim after two: it answers no
	// job (the candidates were handled, not failed, so nothing is thrown), and the good occurrence stays
	// PENDING with no run.
	[Fact]
	public async Task InconsistentCandidatesUseTriesAndEndTheClaim()
	{
		for( int index = 0; index < 3; index++ )
		{
			string inconsistent = await InsertScheduleAsync( Now.AddMinutes( -3 + index * 0.5 ) );

			// Paused without pausing its occurrence, which stays PENDING.
			await _scheduleDatabase.ApplicationData.WriteAsync(
					( session, context ) => session.SetPausedAsync( context, true, null ), inconsistent );
		}

		string good = await InsertDueScheduleAsync();

		ExecutionCoordinator narrow = CreateCoordinator(
				"run-narrow", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { ClaimCandidates = 2 } );

		Assert.Null( await narrow.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ) );

		Assert.Equal( OccurrenceStatuses.Pending, ( await GetOccurrenceAsync( FirstOccurrence( good ) ) ).Status );
		Assert.Empty( await GetRunsAsync( good ) );
	}

	// #26: each misfire SKIP limit is at least 1; the coordinator refuses a smaller one.
	[Fact]
	public void MisfireSkipLimitsBelowOneAreRefused()
	{
		foreach( ExecutionCoordinatorOptions options in new[]
				{
					new ExecutionCoordinatorOptions { MaximumMisfireSkipsPerSchedule = 0 },
					new ExecutionCoordinatorOptions { MaximumMisfireSkipsPerClaim = 0 }
				} )
			Assert.Equal(
					"options",
					Assert.Throws<ArgumentException>(
							() => CreateCoordinator( "rejected", SecurityManagerFactory.CreateWithoutPrincipal(), options ) ).ParamName );

		CreateCoordinator(
				"accepted", SecurityManagerFactory.CreateWithoutPrincipal(),
				new ExecutionCoordinatorOptions { MaximumMisfireSkipsPerSchedule = 1, MaximumMisfireSkipsPerClaim = 1 } );
	}

	// #26: one claim makes at most MaximumMisfireSkipsPerClaim misfire SKIPs (15 here). The domain holds
	// 20 late occurrences, one per schedule, each past its SKIP misfire threshold, ahead of a due one that
	// is not late. The first dedicated claim skips 15, then ends its turn in the domain and answers no
	// job, leaving the other 5 PENDING with no run; the next claim skips those 5 and claims the due one.
	[Fact]
	public async Task ADedicatedClaimStopsAtItsMisfireSkipLimitAndTheNextClaimGoesOn()
	{
		List<string> late = new();

		for( int index = 0; index < 20; index++ )
			late.Add( await InsertScheduleAsync( Now.AddMinutes( -30 ).AddSeconds( index ), MisfireHandlings.Skip ) );

		string due = await InsertDueScheduleAsync();

		ExecutionCoordinator limited = CreateCoordinator(
				"run-limited", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { MaximumMisfireSkipsPerClaim = 15 } );

		Assert.Null( await limited.ClaimDueJobAsync( Claimant, 1, _jobType, _domain ) );

		OccurrenceInfo[] heads = await Task.WhenAll( late.Select( schedule => GetOccurrenceAsync( FirstOccurrence( schedule ) ) ) );

		Assert.Equal( 15, heads.Count( head => head.Status == OccurrenceStatuses.Skipped ) );
		Assert.Equal( late.Skip( 15 ), heads.Where( head => head.Status == OccurrenceStatuses.Pending ).Select( head => head.Schedule ) );

		foreach( string schedule in late.Skip( 15 ) )
			Assert.Empty( await GetRunsAsync( schedule ) );

		Assert.Equal( due, ( await limited.ClaimDueJobAsync( Claimant, 2, _jobType, _domain ) )?.Context.Schedule );

		foreach( string schedule in late )
			Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
	}

	// Holds a row through holder while a claim runs (by default a shared claim of worker 1). On
	// Postgres the claim must get next's occurrence without waiting (whileHeld then checks what it left
	// alone, the row still held), and held's oldest occurrence is claimable once the row is released.
	// On SQLite the claim must wait for the holder's unit, then get held's oldest occurrence.
	private async Task AssertClaimPassesOverAsync( string held, string next, (Task Unit, TaskCompletionSource Release) holder,
													Func<Task<ClaimedJob?>>? claimAsync = null, Func<Task>? whileHeld = null )
	{
		Task<ClaimedJob?> claim;

		try
		{
			// Off the test's thread: SQLite's BEGIN IMMEDIATE waits for the write lock synchronously.
			claim = Task.Run( claimAsync ?? ( () => _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) ) );

			if( LocksRows )
			{
				Assert.Equal( next, ( await claim.WaitAsync( NoWaitBound ) )?.Context.Schedule );

				if( whileHeld is not null )
					await whileHeld();
			}
			else
			{
				await Task.Delay( ObservedWait );

				Assert.False( claim.IsCompleted, "On SQLite the claim should wait for the holder's unit." );
			}
		}
		finally
		{
			holder.Release.TrySetResult();
		}

		await holder.Unit;

		if( LocksRows )
			await ClaimSingleAsync( held, worker: 2 );
		else
			Assert.Equal( held, ( await claim.WaitAsync( NoWaitBound ) )?.Context.Schedule );
	}

	[Fact]
	public async Task JobTypeFilterClaimsOnlyThatType()
	{
		string ofThisType = await InsertScheduleAsync( Now.AddMinutes( -2 ) );
		string ofOtherType = await InsertScheduleAsync( Now.AddSeconds( -1 ), jobType: _otherJobType );

		// The other type's occurrence is due later, yet it is the one a claim for that type gets.
		ClaimedJob job = await ClaimSingleAsync( ofOtherType, jobType: _otherJobType );

		Assert.Equal( _otherJobType, job.Context.JobType );

		// Nothing else of that type is due, even though an occurrence of another type is.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _otherJobType, null ) );

		await ClaimSingleAsync( ofThisType, worker: 2 );
	}

	[Fact]
	public async Task ClaimWithoutJobTypeTakesAnyType()
	{
		string first = await InsertScheduleAsync( Now.AddDays( -2 ) );
		string second = await InsertScheduleAsync( Now.AddDays( -1 ), jobType: _otherJobType );

		const string anyType = "any-type-worker";

		// Dedicated claims in the test's own domain: a shared claim for any job type would be offered
		// the domains other tests of the class left work in.
		ClaimedJob? claimedFirst = await _coordinator.ClaimDueJobAsync( anyType, 1, null, _domain );
		ClaimedJob? claimedSecond = await _coordinator.ClaimDueJobAsync( anyType, 2, null, _domain );

		Assert.Equal( first, claimedFirst?.Context.Schedule );
		Assert.Equal( _jobType, claimedFirst?.Context.JobType );

		Assert.Equal( second, claimedSecond?.Context.Schedule );
		Assert.Equal( _otherJobType, claimedSecond?.Context.JobType );
	}

	// The rotation offers the first domain (in ordinal order) first. Its only due occurrence is skipped
	// by its misfire policy: the domain yields no job, so the same claim moves on to the next domain.
	// (The rotation itself: DomainPartitionedClaimsTests.)
	[Fact]
	public async Task AClaimMovesOnToTheNextDomainWhenOneYieldsNoJob()
	{
		string skipped = await InsertScheduleAsync( Now.AddMinutes( -10 ), MisfireHandlings.Skip, domain: $"{_domain}-a" );
		string due = await InsertScheduleAsync( Now.AddSeconds( -1 ), domain: $"{_domain}-b" );

		await ClaimSingleAsync( due );

		Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( FirstOccurrence( skipped ) ) ).Status );
	}

	// D23's isolation across domains: an occurrence whose claim always fails stays its domain's due
	// work (its unit rolls back), yet another domain's due work is still claimed. The two polls start
	// the rotation at each domain in turn, so one of them examines the broken domain first.
	[Fact]
	public async Task AFailingCandidateInOneDomainDoesNotBlockAnother()
	{
		string broken = await InsertUnclaimableScheduleAsync( $"{_domain}-broken" );
		string healthy = await InsertDueScheduleAsync();

		for( int poll = 1; poll <= 2; poll++ )
		{
			ClaimedJob job = await ClaimSingleAsync( healthy, worker: poll );

			// Released, so the next poll finds the same two candidates again.
			Assert.True( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, poll ) );
		}

		Assert.Equal( OccurrenceStatuses.Pending, ( await GetOccurrenceAsync( FirstOccurrence( broken ) ) ).Status );
	}

	[Fact]
	public async Task PausedSchedulesOccurrenceIsNotClaimedUntilResumed()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( -10 ) );

		await _scheduler.PauseAsync( schedule );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		await _scheduler.ResumeAsync( schedule );

		// Late beyond the misfire threshold and never claimed: FIRE_ONCE runs it as a misfire.
		Assert.Equal( RunTriggers.Misfire, ( await ClaimSingleAsync( schedule ) ).Context.Trigger );
	}

	[Fact]
	public async Task CallerIdentityIsValidated()
	{
		ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
				() => _coordinator.ClaimDueJobAsync( Claimant, 0, _jobType, null ) );

		Assert.Equal( "worker", exception.ParamName );

		// The separator of the composed lease holder is reserved.
		exception = await Assert.ThrowsAsync<ArgumentException>(
				() => _coordinator.ClaimDueJobAsync( "group/1", 1, _jobType, null ) );

		Assert.Equal( "claimant", exception.ParamName );

		exception = await Assert.ThrowsAsync<ArgumentException>(
				() => _coordinator.RenewClaimAsync( "run-1", Claimant, -1 ) );

		Assert.Equal( "worker", exception.ParamName );

		exception = await Assert.ThrowsAsync<ArgumentException>(
				() => _coordinator.ReportCompletionAsync(
						"run-1", "a/b", 1, RunResults.Succeeded, new JobOutcome { Successful = true } ) );

		Assert.Equal( "claimant", exception.ParamName );
	}

	// A due occurrence whose first claim cannot be recorded: a run of it at attempt 1 already exists,
	// so the claim's run insert fails on the unique (schedule, scheduledFor, attempt) index.
	private async Task<string> InsertUnclaimableScheduleAsync( string? domain = null )
	{
		DateTime occurrence = Now.AddMinutes( -2 );

		string schedule = await InsertScheduleAsync( occurrence, domain: domain );

		ScheduleRun conflicting = new()
		{
			Identifier = $"run-{Guid.NewGuid():N}",
			Schedule = schedule,
			Occurrence = FirstOccurrence( schedule ),
			Domain = domain ?? _domain,
			ScheduledFor = occurrence,
			Started = occurrence,
			Finished = occurrence,
			Attempt = 1,
			Trigger = RunTriggers.Schedule,
			Result = RunResults.Succeeded
		};

		await _scheduleDatabase.ApplicationData.WriteAsync( ( session, context ) => session.InsertRunAsync( context ), conflicting );

		return schedule;
	}

	// #7: an occurrence that cannot be claimed is logged and passed over; the rest of the domain's
	// work is still claimed.
	[Fact]
	public async Task FailingCandidateDoesNotBlockTheClaim()
	{
		string broken = await InsertUnclaimableScheduleAsync();
		string healthy = await InsertDueScheduleAsync();

		await ClaimSingleAsync( healthy );

		// The broken occurrence's failed claim rolled back whole: still PENDING, no second run.
		OccurrenceInfo occurrence = await GetOccurrenceAsync( FirstOccurrence( broken ) );

		Assert.Equal( OccurrenceStatuses.Pending, occurrence.Status );
		Assert.Equal( 0, occurrence.Attempt );
		Assert.Single( await GetRunsAsync( broken ) );
	}

	// A claim whose every candidate failed is a fault, not an idle poll: it throws rather than
	// reporting that no work is due.
	[Fact]
	public async Task ClaimOfOnlyFailingCandidatesThrows()
	{
		string broken = await InsertUnclaimableScheduleAsync();

		await Assert.ThrowsAnyAsync<Exception>( () => _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		Assert.Equal( OccurrenceStatuses.Pending, ( await GetOccurrenceAsync( FirstOccurrence( broken ) ) ).Status );
	}

	// == Re-take and put-back ==

	// D20: a restarted worker presents the same claimant and number while its predecessor's lease is
	// still live. It is the same holder, so it re-takes the occurrence at once instead of waiting the
	// lease out: a new run of the same occurrence, the interrupted one finished as ABORTED.
	[Fact]
	public async Task RestartedHolderReTakesItsLiveClaimAsANewRun()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob original = await ClaimSingleAsync( schedule, worker: 3 );

		_clock.Advance( TimeSpan.FromSeconds( 30 ) );

		ClaimedJob retaken = await ClaimSingleAsync( schedule, worker: 3 );

		Assert.NotEqual( original.Context.Run, retaken.Context.Run );
		Assert.Equal( original.Context.Occurrence, retaken.Context.Occurrence );
		Assert.Equal( original.Context.ScheduledFor, retaken.Context.ScheduledFor );
		Assert.Equal( 2, retaken.Context.Attempt );
		Assert.Equal( RunTriggers.Retry, retaken.Context.Trigger );
		Assert.Equal( Now + LeaseDuration, retaken.ClaimExpiry );

		ScheduleRun aborted = await GetRunAsync( original.Context.Run );

		Assert.Equal( RunResults.Aborted, aborted.Result );
		Assert.Equal( Now, aborted.Finished );
		Assert.Null( ( await GetRunAsync( retaken.Context.Run ) ).Finished );

		// Another worker of the same group is still excluded; the restarted one renews its new run,
		// never the interrupted one.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 4, _jobType, null ) );
		Assert.True( await _coordinator.RenewClaimAsync( retaken.Context.Run, Claimant, 3 ) );
		Assert.False( await _coordinator.RenewClaimAsync( original.Context.Run, Claimant, 3 ) );
	}

	// A crashed worker's occurrence is put back to PENDING once its lease lapses, and claimed again
	// as a new run that uses an attempt.
	[Fact]
	public async Task LapsedClaimIsPutBackAndClaimedAgainAsANewRun()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob original = await ClaimSingleAsync( schedule, worker: 1 );

		// A live claim is not taken by a peer; a lapsed one is.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

		LapseClaims();

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.NotEqual( original.Context.Run, again.Context.Run );
		Assert.Equal( original.Context.Occurrence, again.Context.Occurrence );
		Assert.Equal( original.Context.ScheduledFor, again.Context.ScheduledFor );
		Assert.Equal( 2, again.Context.Attempt );
		Assert.Equal( RunTriggers.Retry, again.Context.Trigger );
		Assert.Equal( Now + LeaseDuration, again.ClaimExpiry );

		ScheduleRun aborted = await GetRunAsync( original.Context.Run );

		Assert.Equal( RunResults.Aborted, aborted.Result );
		Assert.Equal( $"{Claimant}/1", aborted.ClaimedBy );
		Assert.Equal( $"{Claimant}/2", ( await GetRunAsync( again.Context.Run ) ).ClaimedBy );
		Assert.Equal( $"{Claimant}/2", ( await GetOccurrenceAsync( again.Context.Occurrence ) ).Lease?.ClaimedBy );
	}

	// #7: a SKIP schedule whose worker crashed mid-run, left unclaimed past the misfire threshold.
	// Its work already started, so the occurrence is claimed again, never skipped.
	[Fact]
	public async Task LapsedOccurrenceIsClaimedAgainNotSkipped()
	{
		string schedule = await InsertDueScheduleAsync( MisfireHandlings.Skip );

		ClaimedJob original = await ClaimSingleAsync( schedule, worker: 1 );

		_clock.Advance( TimeSpan.FromMinutes( 10 ) );

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.Equal( original.Context.ScheduledFor, again.Context.ScheduledFor );
		Assert.Equal( RunTriggers.Retry, again.Context.Trigger );
		Assert.DoesNotContain( await GetRunsAsync( schedule ), run => run.Result == RunResults.Skipped );
	}

	// A worker that keeps crashing while running a handler uses up the occurrence's attempts; the
	// occurrence then fails, and the schedule continues with its next occurrence.
	[Fact]
	public async Task CrashesUseUpTheAttemptsAndFailTheOccurrence()
	{
		string schedule = await InsertDueScheduleAsync( maximumAttempts: 2 );

		ClaimedJob first = await ClaimSingleAsync( schedule, worker: 1 );

		LapseClaims();

		ClaimedJob second = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.Equal( 2, second.Context.Attempt );

		LapseClaims();

		// No attempt left for a put-back: the occurrence fails, and the next one is not yet due.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, null ) );

		OccurrenceInfo failed = await GetOccurrenceAsync( first.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.Failed, failed.Status );
		Assert.Null( failed.Lease );
		Assert.All( await GetRunsAsync( schedule ), run => Assert.Equal( RunResults.Aborted, run.Result ) );

		OccurrenceInfo next = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( first.Context.ScheduledFor.AddHours( 1 ), next.ScheduledFor );
	}

	// The holder may re-take its occurrence once with no attempt left, so a restarted worker can
	// replay an unrecorded success (D29) or report a failure; that report is recorded.
	[Fact]
	public async Task HolderReTakesOnceBeyondTheLimitAndItsReportIsRecorded()
	{
		string schedule = await InsertDueScheduleAsync( maximumAttempts: 1 );

		await ClaimSingleAsync( schedule );

		ClaimedJob retaken = await ClaimSingleAsync( schedule );

		Assert.Equal( 2, retaken.Context.Attempt );

		await CompleteAsync( retaken );

		Assert.Equal( OccurrenceStatuses.Completed, ( await GetOccurrenceAsync( retaken.Context.Occurrence ) ).Status );
	}

	// A second re-take beyond the limit fails the occurrence instead.
	[Fact]
	public async Task SecondReTakeBeyondTheLimitFailsTheOccurrence()
	{
		string schedule = await InsertDueScheduleAsync( maximumAttempts: 1 );

		ClaimedJob first = await ClaimSingleAsync( schedule );

		await ClaimSingleAsync( schedule );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		Assert.Equal( OccurrenceStatuses.Failed, ( await GetOccurrenceAsync( first.Context.Occurrence ) ).Status );
		Assert.Equal( 2, ( await GetRunsAsync( schedule ) ).Count( run => run.Result == RunResults.Aborted ) );
		Assert.Equal( first.Context.ScheduledFor.AddHours( 1 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// == Complete ==

	[Fact]
	public async Task SuccessfulCompletionConcludesTheOccurrenceAndCreatesTheNext()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		JobOutcome outcome = new() { Successful = true, Details = /*lang=json*/ """{"artifact":"blob-1"}""" };

		await _coordinator.ReportCompletionAsync( job.Context.Run, Claimant, 1, RunResults.Succeeded, outcome );

		ScheduleRun run = Assert.Single( await GetRunsAsync( schedule ) );

		Assert.Equal( Now, run.Finished );
		Assert.Equal( RunResults.Succeeded, run.Result );
		Assert.True( run.Outcome!.Successful );

		OccurrenceInfo completed = await GetOccurrenceAsync( job.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.Completed, completed.Status );
		Assert.Equal( RunResults.Succeeded, completed.LastResult );
		Assert.Equal( outcome.Details, completed.LastOutcome?.Details );
		Assert.Null( completed.Lease );

		Assert.Equal( RunResults.Succeeded, ( await GetScheduleAsync( schedule ) ).State.LastRun!.Result );

		OccurrenceInfo next = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( OccurrenceStatuses.Pending, next.Status );
		Assert.Equal( job.Context.ScheduledFor.AddHours( 1 ), next.ScheduledFor );
		Assert.Equal( next.ScheduledFor, next.DueAt );
		Assert.Equal( RunTriggers.Schedule, next.Trigger );
		Assert.Equal( 0, next.Attempt );
	}

	// D12: interval mode is arithmetic from the previous occurrence, so completing late never
	// shifts the grid.
	[Fact]
	public async Task IntervalScheduleDoesNotDriftAcrossLateCompletions()
	{
		DateTime occurrence = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( occurrence );

		for( int run = 1; run <= 3; run++ )
		{
			ClaimedJob job = await ClaimSingleAsync( schedule );

			_clock.Advance( TimeSpan.FromMinutes( 17 ) );

			await CompleteAsync( job );

			occurrence = occurrence.AddHours( 1 );

			Assert.Equal( occurrence, Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );

			_clock.Advance( occurrence - Now + TimeSpan.FromSeconds( 1 ) );
		}
	}

	[Fact]
	public async Task FailureRetriesTheSameOccurrence()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob first = await ClaimSingleAsync( schedule );

		await CompleteAsync( first, result: RunResults.Failed );

		// First retry backs off by the base backoff (1 minute); the occurrence keeps its scheduled
		// time, the idempotency key.
		OccurrenceInfo retrying = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( first.Context.Occurrence, retrying.Identifier );
		Assert.Equal( OccurrenceStatuses.Pending, retrying.Status );
		Assert.Equal( 1, retrying.Attempt );
		Assert.Equal( first.Context.ScheduledFor, retrying.ScheduledFor );
		Assert.Equal( Now.AddMinutes( 1 ), retrying.DueAt );
		Assert.Equal( RunResults.Failed, retrying.LastResult );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		ClaimedJob retry = await ClaimSingleAsync( schedule );

		Assert.Equal( RunTriggers.Retry, retry.Context.Trigger );
		Assert.Equal( 2, retry.Context.Attempt );
		Assert.Equal( first.Context.Occurrence, retry.Context.Occurrence );
		Assert.Equal( first.Context.ScheduledFor, retry.Context.ScheduledFor );

		// Each claim clears the last report.
		Assert.Null( ( await GetOccurrenceAsync( retry.Context.Occurrence ) ).LastResult );
		Assert.Equal( 2, ( await GetRunsAsync( schedule ) ).Length );
	}

	[Fact]
	public async Task ExhaustedRetriesFailTheOccurrenceAndCreateTheNext()
	{
		string schedule = await InsertDueScheduleAsync( maximumAttempts: 2 );

		ClaimedJob first = await ClaimSingleAsync( schedule );

		await CompleteAsync( first, result: RunResults.Failed );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		await CompleteAsync( await ClaimSingleAsync( schedule ), result: RunResults.TimedOut );

		OccurrenceInfo failed = await GetOccurrenceAsync( first.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.Failed, failed.Status );
		Assert.Equal( RunResults.TimedOut, failed.LastResult );
		Assert.Equal( RunResults.TimedOut, ( await GetScheduleAsync( schedule ) ).State.LastRun!.Result );
		Assert.Equal( first.Context.ScheduledFor.AddHours( 1 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// RUN_ALL works a backlog through one occurrence at a time: each conclusion creates the next
	// occurrence after the concluded one, even in the past.
	[Fact]
	public async Task RunAllWorksItsBacklogOneOccurrenceAtATime()
	{
		DateTime backlog = Now.AddHours( -3 );

		string schedule = await InsertScheduleAsync( backlog, MisfireHandlings.RunAll );

		ClaimedJob first = await ClaimSingleAsync( schedule );

		Assert.Equal( RunTriggers.Misfire, first.Context.Trigger );

		await CompleteAsync( first );

		Assert.Equal( backlog.AddHours( 1 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );

		ClaimedJob second = await ClaimSingleAsync( schedule );

		Assert.Equal( RunTriggers.Misfire, second.Context.Trigger );
		Assert.Equal( backlog.AddHours( 1 ), second.Context.ScheduledFor );
	}

	[Fact]
	public async Task ReportingUnknownRunThrows()
	{
		await Assert.ThrowsAsync<UnknownRunException>(
				() => _coordinator.ReportCompletionAsync(
						"missing", Claimant, 1, RunResults.Succeeded, new JobOutcome { Successful = true } ) );
	}

	[Fact]
	public async Task CompletionFromAWorkerThatNeverClaimedTheRunIsRefused()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		await Assert.ThrowsAsync<ClaimNotHeldException>( () => CompleteAsync( job, worker: 2 ) );

		Assert.Null( Assert.Single( await GetRunsAsync( schedule ) ).Finished );
		Assert.Equal( $"{Claimant}/1", ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Lease?.ClaimedBy );
	}

	[Fact]
	public async Task SecondCompletionOfAFinishedRunIsRefusedWithoutChangingAnything()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await CompleteAsync( job );

		ScheduleInfo before = await GetScheduleAsync( schedule );
		OccurrenceInfo[] occurrences = await GetOccurrencesAsync( schedule );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		await Assert.ThrowsAsync<ClaimNotHeldException>( () => CompleteAsync( job, result: RunResults.Failed ) );

		Assert.Equal( before.State, ( await GetScheduleAsync( schedule ) ).State );
		Assert.Equal( occurrences, await GetOccurrencesAsync( schedule ) );
		Assert.Equal( RunResults.Succeeded, Assert.Single( await GetRunsAsync( schedule ) ).Result );
	}

	// == Misfire ==

	[Fact]
	public async Task MisfireSkipRecordsSkippedRunAndCreatesTheNext()
	{
		DateTime occurrence = Now.AddMinutes( -10 );
		string schedule = await InsertScheduleAsync( occurrence, MisfireHandlings.Skip );

		// The only due occurrence was disposed of without execution.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 5, _jobType, null ) );

		ScheduleRun run = Assert.Single( await GetRunsAsync( schedule ) );

		Assert.Equal( RunResults.Skipped, run.Result );
		Assert.Equal( RunTriggers.Misfire, run.Trigger );
		Assert.Equal( 0, run.Attempt );
		Assert.Equal( FirstOccurrence( schedule ), run.Occurrence );
		Assert.Equal( $"{Claimant}/5", run.ClaimedBy );
		Assert.Null( run.Outcome );

		Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.Equal( occurrence.AddHours( 1 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
		Assert.Equal( RunResults.Skipped, ( await GetScheduleAsync( schedule ) ).State.LastRun!.Result );
	}

	[Fact]
	public async Task LateOccurrenceBeyondTheThresholdRunsAsAMisfire()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( -10 ) );

		ClaimedJob job = await ClaimSingleAsync( schedule );

		// FIRE_ONCE: the occurrence executes now, flagged as a misfire catch-up.
		Assert.Equal( RunTriggers.Misfire, job.Context.Trigger );
	}

	// == Lease and renew ==

	[Fact]
	public async Task ClaimDurationIsTheConfiguredLeaseDuration()
	{
		TimeSpan lease = TimeSpan.FromSeconds( 45 );

		string schedule = await InsertDueScheduleAsync();

		ExecutionCoordinator coordinator = CreateCoordinator(
				$"lease-{Guid.NewGuid():N}", SecurityManagerFactory.CreateWithoutPrincipal(),
				new ExecutionCoordinatorOptions { LeaseDuration = lease } );

		ClaimedJob? job = await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null );

		Assert.Equal( schedule, job?.Context.Schedule );
		Assert.Equal( lease, job!.ClaimDuration );
		Assert.Equal( Now + lease, job.ClaimExpiry );
	}

	[Theory]
	[InlineData( 0 )]
	[InlineData( -1 )]
	[InlineData( 9_999 )]
	[InlineData( 4_294_967_295 )] // TimerBounds.Maximum + 1 ms
	public void LeaseDurationOutsideItsRangeIsRejected( long milliseconds )
	{
		ArgumentException exception = Assert.Throws<ArgumentException>(
				() => CreateCoordinator(
						"rejected", SecurityManagerFactory.CreateWithoutPrincipal(),
						new ExecutionCoordinatorOptions { LeaseDuration = TimeSpan.FromMilliseconds( milliseconds ) } ) );

		Assert.Equal( "options", exception.ParamName );
	}

	[Fact]
	public void LeaseDurationBoundsAreAccepted()
	{
		Assert.Equal( TimeSpan.FromSeconds( 10 ), ExecutionCoordinatorOptions.MinimumLeaseDuration );

		foreach( TimeSpan lease in new[] { ExecutionCoordinatorOptions.MinimumLeaseDuration, TimerBounds.Maximum } )
			CreateCoordinator(
					"accepted", SecurityManagerFactory.CreateWithoutPrincipal(),
					new ExecutionCoordinatorOptions { LeaseDuration = lease } );
	}

	[Fact]
	public async Task ClaimRenewalTracksLeaseLifecycle()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		_clock.Advance( TimeSpan.FromSeconds( 30 ) );

		Assert.True( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );
		Assert.Equal( Now + LeaseDuration, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Lease?.Expiry );

		// The claim is the worker's, not its group's.
		Assert.False( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 2 ) );

		await CompleteAsync( job );

		Assert.False( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );
	}

	[Fact]
	public async Task RenewAfterPutBackFails()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		LapseClaims();

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.False( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );
		// Not even its new holder renews the interrupted run: only the occurrence's current run counts.
		Assert.False( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 2 ) );
		Assert.True( await _coordinator.RenewClaimAsync( again.Context.Run, Claimant, 2 ) );
	}

	// Renewal waits for another unit holding the occurrence's row and then renews (#14): skipping the
	// row would read as "not held" and tell the worker to abandon a run it still holds.
	[Fact]
	public async Task RenewWaitsForAnOccurrenceRowAPeerHoldsThenRenews()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		_clock.Advance( TimeSpan.FromSeconds( 30 ) );

		(Task unit, TaskCompletionSource release) = await HoldOccurrenceRowAsync( job.Context.Occurrence );

		Task<bool> renewal;

		try
		{
			// Off the test's thread: SQLite's BEGIN IMMEDIATE waits for the write lock synchronously.
			renewal = Task.Run( () => _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );

			await Task.Delay( ObservedWait );

			Assert.False( renewal.IsCompleted, "The renewal should wait for the holder's unit." );
		}
		finally
		{
			release.TrySetResult();
		}

		await unit;

		Assert.True( await renewal.WaitAsync( NoWaitBound ) );
		Assert.Equal( Now + LeaseDuration, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Lease?.Expiry );
	}

	// A renewal locks only the occurrence's row: on Postgres a unit holding the schedule's row (a
	// management write, or a peer's claim or report of another occurrence) does not hold up the
	// heartbeat. On SQLite every write unit holds the database's write lock, so the renewal waits.
	[Fact]
	public async Task RenewDoesNotWaitForTheSchedulesRow()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		(Task unit, TaskCompletionSource release) = await HoldScheduleRowAsync( schedule );

		Task<bool> renewal;

		try
		{
			renewal = Task.Run( () => _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );

			if( LocksRows )
				Assert.True( await renewal.WaitAsync( NoWaitBound ) );
			else
			{
				await Task.Delay( ObservedWait );

				Assert.False( renewal.IsCompleted, "On SQLite the renewal should wait for the holder's unit." );
			}
		}
		finally
		{
			release.TrySetResult();
		}

		await unit;

		Assert.True( await renewal.WaitAsync( NoWaitBound ) );
	}

	// Completion waits for another unit holding the schedule's row and then completes (#14):
	// skipping the row would read as a missing schedule and refuse the holder's completion.
	[Fact]
	public async Task CompletionWaitsForAScheduleRowAPeerHoldsThenCompletes()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		(Task unit, TaskCompletionSource release) = await HoldScheduleRowAsync( schedule );

		Task completion;

		try
		{
			// Off the test's thread: SQLite's BEGIN IMMEDIATE waits for the write lock synchronously.
			completion = Task.Run( () => CompleteAsync( job ) );

			await Task.Delay( ObservedWait );

			Assert.False( completion.IsCompleted, "The completion should wait for the holder's unit." );
		}
		finally
		{
			release.TrySetResult();
		}

		await unit;

		await completion.WaitAsync( NoWaitBound );

		Assert.NotNull( Assert.Single( await GetRunsAsync( schedule ) ).Finished );
		Assert.Equal( OccurrenceStatuses.Completed, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
	}

	// Nobody reached the lapsed claim since, so it is still the holder's own: it renews and completes it.
	[Fact]
	public async Task LapsedClaimNotReachedStillBelongsToItsHolder()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		LapseClaims();

		Assert.True( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );

		LapseClaims();

		await CompleteAsync( job );

		ScheduleRun run = Assert.Single( await GetRunsAsync( schedule ) );

		Assert.NotNull( run.Finished );
		Assert.Equal( RunResults.Succeeded, run.Result );
	}

	[Fact]
	public async Task CompletionFromAWorkerThatLostTheClaimIsRefused()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		LapseClaims();

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		OccurrenceInfo before = await GetOccurrenceAsync( job.Context.Occurrence );

		ClaimNotHeldException exception =
			await Assert.ThrowsAsync<ClaimNotHeldException>( () => CompleteAsync( job, worker: 1 ) );

		Assert.Equal( job.Context.Run, exception.Run );
		Assert.Equal( before, await GetOccurrenceAsync( job.Context.Occurrence ) );

		// The new holder still holds the claim and completes it.
		await CompleteAsync( again, worker: 2 );

		Assert.Equal( OccurrenceStatuses.Completed, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
	}

	// == Abandon ==

	// D27: a worker shutting down releases its claim. The run is aborted and the occurrence due again
	// at once, with its attempt given back: the next claim uses attempt 1 again, though as a RETRY,
	// since the occurrence was claimed before.
	[Fact]
	public async Task AbandonedClaimIsClaimedAgainAtOnceWithItsAttemptGivenBack()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		// A live peer cannot take it before the release.
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

		Assert.True( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 1 ) );

		OccurrenceInfo released = await GetOccurrenceAsync( job.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.Pending, released.Status );
		Assert.Equal( 0, released.Attempt );
		Assert.Equal( Now, released.DueAt );
		Assert.Null( released.Lease );
		Assert.Equal( RunResults.Aborted, ( await GetRunAsync( job.Context.Run ) ).Result );

		// The schedule's last-run summary records the aborted run.
		Assert.Equal( RunResults.Aborted, ( await GetScheduleAsync( schedule ) ).State.LastRun?.Result );

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.Equal( job.Context.Occurrence, again.Context.Occurrence );
		Assert.Equal( job.Context.ScheduledFor, again.Context.ScheduledFor );
		Assert.Equal( 1, again.Context.Attempt );
		Assert.Equal( RunTriggers.Retry, again.Context.Trigger );
		Assert.Equal( 2, ( await GetRunsAsync( schedule ) ).Length );
	}

	// A released occurrence was claimed before, so even late beyond its misfire threshold under SKIP
	// it is run, as a RETRY, never skipped.
	[Fact]
	public async Task ReleasedLateOccurrenceIsRunNotSkipped()
	{
		string schedule = await InsertDueScheduleAsync( MisfireHandlings.Skip );

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		_clock.Advance( TimeSpan.FromMinutes( 10 ) );

		Assert.True( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 1 ) );

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.Equal( RunTriggers.Retry, again.Context.Trigger );
		Assert.Equal( job.Context.ScheduledFor, again.Context.ScheduledFor );
		Assert.DoesNotContain( await GetRunsAsync( schedule ), run => run.Result == RunResults.Skipped );
	}

	[Fact]
	public async Task AbandonByANonHolderChangesNothing()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		OccurrenceInfo before = await GetOccurrenceAsync( job.Context.Occurrence );

		Assert.False( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 2 ) );

		Assert.Equal( before, await GetOccurrenceAsync( job.Context.Occurrence ) );
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );
	}

	[Fact]
	public async Task AbandonOfAFinishedOrUnknownRunIsFalse()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await CompleteAsync( job );

		Assert.False( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 1 ) );
		Assert.False( await _coordinator.AbandonClaimAsync( "no-such-run", Claimant, 1 ) );
	}

	[Fact]
	public async Task AbandonAfterScheduleDeletionCancelsTheOccurrence()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.DeleteAsync( schedule );

		// The run was still the worker's (CANCELLING): released, it is aborted and the occurrence
		// cancelled, not due again.
		Assert.True( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 1 ) );
		Assert.Equal( OccurrenceStatuses.Cancelled, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.Equal( RunResults.Aborted, ( await GetRunAsync( job.Context.Run ) ).Result );
	}

	// The released claim is no longer the worker's: a late completion of it is refused.
	[Fact]
	public async Task CompletionAfterAbandonIsRefused()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		Assert.True( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 1 ) );

		await Assert.ThrowsAsync<ClaimNotHeldException>( () => CompleteAsync( job ) );
	}

	// == Manual runs ==

	[Fact]
	public async Task RunNowCreatesAManualOccurrenceThatConcludesWithoutANext()
	{
		DateTime nextRun = Now.AddHours( 1 );

		string schedule = await InsertScheduleAsync( nextRun );

		await _scheduler.RunNowAsync( schedule );

		OccurrenceInfo manual = Assert.Single(
				await GetLiveAsync( schedule ), occurrence => occurrence.Trigger == RunTriggers.Manual );

		Assert.Equal( Now, manual.ScheduledFor );
		Assert.Equal( Now, manual.DueAt );
		Assert.Equal( OccurrenceStatuses.Pending, manual.Status );

		ClaimedJob job = await ClaimSingleAsync( schedule );

		Assert.Equal( manual.Identifier, job.Context.Occurrence );
		Assert.Equal( RunTriggers.Manual, job.Context.Trigger );
		Assert.Equal( Now, job.Context.ScheduledFor );
		Assert.Equal( RunTriggers.Manual, Assert.Single( await GetRunsAsync( schedule ) ).Trigger );

		await CompleteAsync( job );

		// The manual occurrence created no next one, and the recurrence's own was left alone.
		OccurrenceInfo next = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( FirstOccurrence( schedule ), next.Identifier );
		Assert.Equal( nextRun, next.ScheduledFor );
	}

	// A manual occurrence's scheduled time is the clock's now. With a clock finer than the store (this
	// one gets 100 ns ticks; Postgres keeps microseconds), every claim of it must hand out the same
	// ScheduledFor, as stored: handlers key their side effects on it (#45).
	[Fact]
	public async Task AManualOccurrenceHandsOutTheSameScheduledTimeOnEveryClaim()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( 1 ) );

		_clock.Advance( TimeSpan.FromTicks( 7 ) );

		await _scheduler.RunNowAsync( schedule );

		ClaimedJob first = await ClaimSingleAsync( schedule, worker: 1 );

		LapseClaims();

		ClaimedJob again = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.Equal( first.Context.Occurrence, again.Context.Occurrence );
		Assert.Equal( first.Context.ScheduledFor, again.Context.ScheduledFor );
		Assert.All( await GetRunsAsync( schedule ), run => Assert.Equal( first.Context.ScheduledFor, run.ScheduledFor ) );
	}

	// Run-now is accepted while a run is in progress; the manual occurrence waits for that run, since
	// one run of a schedule executes at a time.
	[Fact]
	public async Task RunNowDuringARunWaitsForTheRun()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		await _scheduler.RunNowAsync( schedule );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

		await CompleteAsync( job );

		ClaimedJob manual = await ClaimSingleAsync( schedule, worker: 2 );

		Assert.Equal( RunTriggers.Manual, manual.Context.Trigger );

		await CompleteAsync( manual, worker: 2 );

		Assert.Equal( job.Context.ScheduledFor.AddHours( 1 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	[Fact]
	public async Task RunNowIsRefusedWhileAManualRunIsPendingOrWhilePaused()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( 1 ) );

		await _scheduler.RunNowAsync( schedule );

		RunNowRefusedException refusal =
			await Assert.ThrowsAsync<RunNowRefusedException>( () => _scheduler.RunNowAsync( schedule ) );

		Assert.Equal( schedule, refusal.Schedule );
		Assert.Equal( RunNowRefusals.ManualPending, refusal.Reason );

		await _scheduler.PauseAsync( schedule );

		refusal = await Assert.ThrowsAsync<RunNowRefusedException>( () => _scheduler.RunNowAsync( schedule ) );

		Assert.Equal( RunNowRefusals.Paused, refusal.Reason );
		Assert.Equal( 2, ( await GetLiveAsync( schedule ) ).Length );
	}

	// A manual occurrence is retried on failure like any occurrence; while its retry is pending, a
	// second manual run is refused.
	[Fact]
	public async Task ManualRunFailureIsRetried()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( 1 ) );

		await _scheduler.RunNowAsync( schedule );

		ClaimedJob manual = await ClaimSingleAsync( schedule );

		await CompleteAsync( manual, result: RunResults.Failed );

		OccurrenceInfo retrying = await GetOccurrenceAsync( manual.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.Pending, retrying.Status );
		Assert.Equal( Now.AddMinutes( 1 ), retrying.DueAt );

		await Assert.ThrowsAsync<RunNowRefusedException>( () => _scheduler.RunNowAsync( schedule ) );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		ClaimedJob retry = await ClaimSingleAsync( schedule );

		Assert.Equal( manual.Context.Occurrence, retry.Context.Occurrence );
		Assert.Equal( RunTriggers.Retry, retry.Context.Trigger );
		Assert.Equal( 2, retry.Context.Attempt );
	}

	// A run-now during a retry's backoff is an occurrence of its own, claimed while the retry waits.
	[Fact]
	public async Task RunNowDuringBackoffIsAnOccurrenceOfItsOwn()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob first = await ClaimSingleAsync( schedule );

		await CompleteAsync( first, result: RunResults.Failed );

		await _scheduler.RunNowAsync( schedule );

		ClaimedJob manual = await ClaimSingleAsync( schedule );

		Assert.NotEqual( first.Context.Occurrence, manual.Context.Occurrence );
		Assert.Equal( RunTriggers.Manual, manual.Context.Trigger );
		Assert.Equal( 1, manual.Context.Attempt );
		Assert.Equal( Now, manual.Context.ScheduledFor );
	}

	// Manual runs have no priority of their own: they are claimed by due time, so one requested
	// during a RUN_ALL backlog comes after the backlog's older occurrences.
	[Fact]
	public async Task ManualRunTakesItsTurnByDueTime()
	{
		DateTime backlog = Now.AddHours( -3 );

		string schedule = await InsertScheduleAsync( backlog, MisfireHandlings.RunAll );

		await _scheduler.RunNowAsync( schedule );

		ClaimedJob first = await ClaimSingleAsync( schedule );

		Assert.Equal( backlog, first.Context.ScheduledFor );

		await CompleteAsync( first );

		Assert.Equal( backlog.AddHours( 1 ), ( await ClaimSingleAsync( schedule ) ).Context.ScheduledFor );
	}

	// == Definition update ==

	// An unchanged recurrence keeps the next occurrence as it is.
	[Fact]
	public async Task UpdateWithUnchangedRecurrenceKeepsTheNextOccurrence()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( 40 ) );

		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( _jobType ) with { Name = "Renamed" } );

		OccurrenceInfo next = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( FirstOccurrence( schedule ), next.Identifier );
		Assert.Equal( Now.AddMinutes( 40 ), next.ScheduledFor );
	}

	// A changed recurrence replaces the future occurrence with the new recurrence's first.
	[Fact]
	public async Task UpdateWithChangedRecurrenceReplacesTheFutureOccurrence()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( 40 ) );

		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( _jobType, interval: TimeSpan.FromHours( 3 ) ) );

		OccurrenceInfo next = Assert.Single( await GetOccurrencesAsync( schedule ) );

		Assert.NotEqual( FirstOccurrence( schedule ), next.Identifier );
		Assert.Equal( Now.AddHours( 3 ), next.ScheduledFor );
	}

	// F3: a recurrence change while an occurrence runs keeps the running one and creates the new
	// recurrence's next occurrence; the running one's conclusion then creates none (one future
	// occurrence per schedule).
	[Fact]
	public async Task RecurrenceChangeDuringARunKeepsTheRunAndReplacesTheNext()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( _jobType, interval: TimeSpan.FromHours( 3 ) ) );

		DateTime replaced = Now.AddHours( 3 );

		Assert.Equal( 2, ( await GetLiveAsync( schedule ) ).Length );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		await CompleteAsync( job );

		Assert.Equal( replaced, Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// RUN_ALL, recurrence changed while an old occurrence is still owed: the change keeps the old one
	// and creates the new recurrence's first. Once that first is due too, the old one's conclusion
	// creates nothing (the new one heads the chain), and the chain carries on from the new one.
	[Fact]
	public async Task RecurrenceChangeDuringABacklogEndsTheOldChain()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( -6 ), MisfireHandlings.RunAll );

		await _scheduler.UpdateDefinitionAsync(
				schedule, NewDefinition( _jobType, MisfireHandlings.RunAll, interval: TimeSpan.FromHours( 3 ) ) );

		DateTime replaced = Now.AddHours( 3 );

		_clock.Advance( TimeSpan.FromHours( 4 ) );

		ClaimedJob old = await ClaimSingleAsync( schedule );

		Assert.Equal( FirstOccurrence( schedule ), old.Context.Occurrence );

		await CompleteAsync( old );

		Assert.Equal( replaced, Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );

		await CompleteAsync( await ClaimSingleAsync( schedule ) );

		Assert.Equal( replaced.AddHours( 3 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// The same, with the old occurrence waiting for a retry while the new recurrence's first runs and
	// concludes. The old one's conclusion then continues the chain after the latest occurrence, the
	// new one, rather than stepping from its own time: on the new grid from the old time (6 h before
	// the change, every 3 h), that would reach the new one's scheduled time again, which the unique
	// (schedule, scheduledFor) key refuses at every report.
	[Fact]
	public async Task AnOlderOccurrenceConcludingLastContinuesAfterTheLatest()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( -6 ), MisfireHandlings.RunAll );

		ClaimedJob old = await ClaimSingleAsync( schedule );

		// While the old one runs: a 3-hourly recurrence, and a backoff that outlasts its first time.
		ScheduleDefinition changed = NewDefinition( _jobType, MisfireHandlings.RunAll, interval: TimeSpan.FromHours( 3 ) );

		await _scheduler.UpdateDefinitionAsync(
				schedule, changed with { RetryPolicy = changed.RetryPolicy with { Backoff = TimeSpan.FromHours( 10 ) } } );

		DateTime replaced = Now.AddHours( 3 );

		await CompleteAsync( old, result: RunResults.Failed );

		_clock.Advance( TimeSpan.FromHours( 4 ) );

		ClaimedJob first = await ClaimSingleAsync( schedule );

		Assert.Equal( replaced, first.Context.ScheduledFor );

		await CompleteAsync( first );

		// The old one still owed its retry: it heads the chain, so nothing was created.
		Assert.Equal( old.Context.Occurrence, Assert.Single( await GetLiveAsync( schedule ) ).Identifier );

		_clock.Advance( TimeSpan.FromHours( 7 ) );

		ClaimedJob retry = await ClaimSingleAsync( schedule );

		Assert.Equal( old.Context.Occurrence, retry.Context.Occurrence );

		await CompleteAsync( retry );

		Assert.Equal( replaced.AddHours( 3 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// The claim selects by the job type copied onto each occurrence: a definition update rewrites the
	// copy on the live occurrences, so a due occurrence goes to the workers of its schedule's new job
	// type; a concluded one keeps the job type it ran under.
	[Fact]
	public async Task JobTypeChangeMovesDueOccurrencesToTheNewType()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob first = await ClaimSingleAsync( schedule );

		await CompleteAsync( first );

		// The next occurrence is due an hour later.
		_clock.Advance( TimeSpan.FromHours( 1 ) );

		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( _otherJobType ) );

		Assert.Equal( _jobType, ( await GetOccurrenceAsync( first.Context.Occurrence ) ).JobType );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		ClaimedJob job = await ClaimSingleAsync( schedule, jobType: _otherJobType );

		Assert.Equal( _otherJobType, job.Context.JobType );
		Assert.Equal( _otherJobType, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).JobType );
	}

	// NotAfter ends the schedule: a definition update that ends it before the next occurrence keeps
	// the due one, creates none after it, and the due one's conclusion creates none either.
	[Fact]
	public async Task NotAfterEndsTheSchedule()
	{
		string schedule = await InsertDueScheduleAsync();

		ScheduleDefinition ending = NewDefinition( _jobType );

		await _scheduler.UpdateDefinitionAsync(
				schedule, ending with { Recurrence = ending.Recurrence with { NotAfter = Now.AddMinutes( 30 ) } } );

		Assert.Equal( FirstOccurrence( schedule ), Assert.Single( await GetLiveAsync( schedule ) ).Identifier );

		await CompleteAsync( await ClaimSingleAsync( schedule ) );

		Assert.Empty( await GetLiveAsync( schedule ) );
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
	}

	// == Delete ==

	// A delete does not interrupt a run: its occurrence is CANCELLING, its renewals succeed, and its
	// report is recorded (COMPLETED on success, CANCELLED otherwise); nothing follows it.
	[Theory]
	[InlineData( RunResults.Succeeded, OccurrenceStatuses.Completed )]
	[InlineData( RunResults.Failed, OccurrenceStatuses.Cancelled )]
	public async Task ADeletedSchedulesRunFinishes( string result, string status )
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.DeleteAsync( schedule );

		Assert.Equal( OccurrenceStatuses.Cancelling, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.True( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );

		await CompleteAsync( job, result: result );

		Assert.Equal( status, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.Empty( await GetLiveAsync( schedule ) );
		Assert.Equal( result, ( await GetRunAsync( job.Context.Run ) ).Result );
	}

	// A deleted schedule stays readable but refuses every other action; a second delete changes
	// nothing.
	[Fact]
	public async Task ADeletedScheduleRefusesEveryOtherAction()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( 30 ) );

		await _scheduler.DeleteAsync( schedule );

		ScheduleInfo deleted = await _scheduler.GetScheduleAsync( schedule );

		Assert.Equal( Owner, deleted.State.Deleted?.Actor.Identifier );
		Assert.Equal( Now, deleted.State.Deleted?.Timestamp );
		Assert.Equal( OccurrenceStatuses.Cancelled, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.DoesNotContain( await _scheduler.GetSchedulesAsync( _domain ), listed => listed.Identifier == schedule );

		foreach( Func<Task> action in new Func<Task>[]
				{
					() => _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( _jobType ) ),
					() => _scheduler.PauseAsync( schedule ),
					() => _scheduler.ResumeAsync( schedule ),
					() => _scheduler.EnableAsync( schedule ),
					() => _scheduler.DisableAsync( schedule ),
					() => _scheduler.RunNowAsync( schedule )
				} )
			Assert.Equal( schedule, ( await Assert.ThrowsAsync<ScheduleDeletedException>( action ) ).Schedule );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		await _scheduler.DeleteAsync( schedule );

		Assert.Equal( deleted.State.Deleted?.Timestamp, ( await _scheduler.GetScheduleAsync( schedule ) ).State.Deleted?.Timestamp );
	}

	// == Pause, resume, disable, enable ==

	// A pause lets a run finish as PAUSING: its success concludes the occurrence, and the next one is
	// created PAUSED.
	[Fact]
	public async Task APausedRunThatSucceedsCreatesAPausedNextOccurrence()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.PauseAsync( schedule );

		Assert.Equal( OccurrenceStatuses.Pausing, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.True( await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 ) );

		await CompleteAsync( job );

		Assert.Equal( OccurrenceStatuses.Completed, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );

		OccurrenceInfo next = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( OccurrenceStatuses.Paused, next.Status );
		Assert.Equal( job.Context.ScheduledFor.AddHours( 1 ), next.ScheduledFor );
	}

	// A PAUSING run that fails waits out the pause as PAUSED, due after its backoff, and is retried
	// after resume.
	[Fact]
	public async Task APausedRunThatFailsIsRetriedAfterResume()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.PauseAsync( schedule );

		await CompleteAsync( job, result: RunResults.Failed );

		OccurrenceInfo paused = await GetOccurrenceAsync( job.Context.Occurrence );

		Assert.Equal( OccurrenceStatuses.Paused, paused.Status );
		Assert.Equal( Now.AddMinutes( 1 ), paused.DueAt );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		await _scheduler.ResumeAsync( schedule );

		ClaimedJob retry = await ClaimSingleAsync( schedule );

		Assert.Equal( RunTriggers.Retry, retry.Context.Trigger );
		Assert.Equal( 2, retry.Context.Attempt );
	}

	// Design section 6, rule 3: a PAUSING run whose lease lapsed is over; the claim that reaches it
	// makes the occurrence PAUSED (its run ABORTED) rather than running it.
	[Fact]
	public async Task ALapsedPausingRunEndsPaused()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule, worker: 1 );

		await _scheduler.PauseAsync( schedule );

		LapseClaims();

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

		Assert.Equal( OccurrenceStatuses.Paused, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.Equal( RunResults.Aborted, ( await GetRunAsync( job.Context.Run ) ).Result );
		Assert.Equal( RunResults.Aborted, ( await GetScheduleAsync( schedule ) ).State.LastRun?.Result );
	}

	// The same for a CANCELLING run whose holder claims again after a restart: CANCELLED.
	[Fact]
	public async Task AnOwnCancellingRunEndsCancelled()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.DisableAsync( schedule );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

		Assert.Equal( OccurrenceStatuses.Cancelled, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.Equal( RunResults.Aborted, ( await GetRunAsync( job.Context.Run ) ).Result );
	}

	// FIRE_ONCE: resume inserts nothing; the late occurrence runs once as a misfire, and the schedule
	// continues after now.
	[Fact]
	public async Task ResumeUnderFireOnceRunsTheLateOccurrenceOnce()
	{
		DateTime scheduledFor = Now.AddMinutes( 1 );
		string schedule = await InsertScheduleAsync( scheduledFor );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 3 ) );

		await _scheduler.ResumeAsync( schedule );

		Assert.Single( await GetLiveAsync( schedule ) );

		ClaimedJob job = await ClaimSingleAsync( schedule );

		Assert.Equal( RunTriggers.Misfire, job.Context.Trigger );
		Assert.Equal( scheduledFor, job.Context.ScheduledFor );

		await CompleteAsync( job );

		Assert.Equal( scheduledFor.AddHours( 3 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// SKIP: the late occurrence is skipped at its claim, and the schedule continues after now.
	[Fact]
	public async Task ResumeUnderSkipSkipsTheLateOccurrence()
	{
		DateTime scheduledFor = Now.AddMinutes( 1 );
		string schedule = await InsertScheduleAsync( scheduledFor, MisfireHandlings.Skip );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 3 ) );

		await _scheduler.ResumeAsync( schedule );

		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
		Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.Equal( scheduledFor.AddHours( 3 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// RUN_ALL: resume inserts the occurrences missed during the pause, after the latest existing one up
	// to now, and each runs.
	[Fact]
	public async Task ResumeUnderRunAllRunsEveryMissedOccurrence()
	{
		DateTime scheduledFor = Now.AddMinutes( 1 );
		string schedule = await InsertScheduleAsync( scheduledFor, MisfireHandlings.RunAll );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 3 ) );

		await _scheduler.ResumeAsync( schedule );

		OccurrenceInfo[] live = await GetLiveAsync( schedule );

		Assert.Equal(
				new[] { scheduledFor, scheduledFor.AddHours( 1 ), scheduledFor.AddHours( 2 ) },
				live.Select( occurrence => occurrence.ScheduledFor ) );
		Assert.All( live.Skip( 1 ), occurrence => Assert.Equal( RunTriggers.Misfire, occurrence.Trigger ) );

		for( int run = 0; run < 3; run++ )
		{
			ClaimedJob job = await ClaimSingleAsync( schedule );

			Assert.Equal( scheduledFor.AddHours( run ), job.Context.ScheduledFor );

			await CompleteAsync( job );
		}

		// The last conclusion continued after the latest occurrence, into the future.
		Assert.Equal( scheduledFor.AddHours( 3 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// Past the long-pause threshold a RUN_ALL resume needs a count: refused without one; with one,
	// only that many of the most recent missed occurrences run, and the head never claimed is skipped.
	[Fact]
	public async Task ResumeUnderRunAllAfterALongPauseNeedsACount()
	{
		string schedule = await InsertScheduleAsync( Now.AddMinutes( 1 ), MisfireHandlings.RunAll );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromDays( 8 ) );

		Assert.Equal(
				"occurrences",
				( await Assert.ThrowsAsync<ArgumentException>( () => _scheduler.ResumeAsync( schedule ) ) ).ParamName );
		Assert.True( ( await GetScheduleAsync( schedule ) ).State.Paused );

		await _scheduler.ResumeAsync( schedule, 2 );

		Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.Equal( 2, ( await GetLiveAsync( schedule ) ).Length );

		// The skipped head is recorded as the claim records a misfire skip: a SKIPPED run, attempt 0,
		// and the schedule's last run.
		ScheduleRun skipped = Assert.Single( await GetRunsAsync( schedule ) );

		Assert.Equal( FirstOccurrence( schedule ), skipped.Occurrence );
		Assert.Equal( RunResults.Skipped, skipped.Result );
		Assert.Equal( 0, skipped.Attempt );
		Assert.Equal( RunResults.Skipped, ( await GetScheduleAsync( schedule ) ).State.LastRun?.Result );
	}

	// Disable cancels pending work by default; nothing is claimed.
	[Fact]
	public async Task DisableCancelsPendingWork()
	{
		string schedule = await InsertDueScheduleAsync();

		await _scheduler.DisableAsync( schedule );

		Assert.False( ( await GetScheduleAsync( schedule ) ).State.Enabled );
		Assert.Equal( OccurrenceStatuses.Cancelled, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
	}

	// With keep, work already due stays and is claimed while the schedule is disabled; its conclusion
	// creates nothing.
	[Fact]
	public async Task DisableWithKeepLeavesDueWorkToRun()
	{
		string schedule = await InsertDueScheduleAsync();

		await _scheduler.DisableAsync( schedule, keep: true );

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await CompleteAsync( job );

		Assert.Empty( await GetLiveAsync( schedule ) );
	}

	// Enable creates the next occurrence after now on the recurrence's grid: the disabled period is
	// skipped.
	[Fact]
	public async Task EnableSkipsTheDisabledPeriod()
	{
		DateTime scheduledFor = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( scheduledFor );

		await _scheduler.DisableAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 3 ) );

		await _scheduler.EnableAsync( schedule );

		ScheduleInfo enabled = await GetScheduleAsync( schedule );

		Assert.True( enabled.State.Enabled );
		Assert.Equal( Now, enabled.State.LastEnabled?.Timestamp );
		Assert.Equal( scheduledFor.AddHours( 4 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// A run cancelled by a disable, enabled while paused, runs on as PAUSING: its success concludes it
	// and the next occurrence is PAUSED.
	[Fact]
	public async Task EnableWhilePausedRevivesACancelledRunAsPausing()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.DisableAsync( schedule );
		await _scheduler.PauseAsync( schedule );

		Assert.Equal( OccurrenceStatuses.Cancelling, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );

		await _scheduler.EnableAsync( schedule );

		Assert.Equal( OccurrenceStatuses.Pausing, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );

		await CompleteAsync( job );

		Assert.Equal( OccurrenceStatuses.Paused, Assert.Single( await GetLiveAsync( schedule ) ).Status );
	}

	// Enable revives the future occurrence the disable cancelled: an hourly schedule disabled at 10:30
	// and enabled at 10:40 still runs 11:00, and nothing else is created.
	[Fact]
	public async Task EnableRevivesTheFutureOccurrenceTheDisableCancelled()
	{
		DateTime scheduledFor = Now.AddMinutes( 30 );
		string schedule = await InsertScheduleAsync( scheduledFor );

		await _scheduler.DisableAsync( schedule );

		Assert.Equal( OccurrenceStatuses.Cancelled, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );

		_clock.Advance( TimeSpan.FromMinutes( 10 ) );

		await _scheduler.EnableAsync( schedule );

		Assert.Equal( FirstOccurrence( schedule ), Assert.Single( await GetLiveAsync( schedule ) ).Identifier );

		_clock.Advance( TimeSpan.FromMinutes( 20 ) );

		ClaimedJob job = await ClaimSingleAsync( schedule );

		Assert.Equal( scheduledFor, job.Context.ScheduledFor );
		Assert.Equal( RunTriggers.Schedule, job.Context.Trigger );
	}

	// Enabled once the cancelled occurrence's time has passed (at 11:30), the schedule leaves it
	// CANCELLED and continues on the grid after it (12:00).
	[Fact]
	public async Task EnableAfterTheCancelledTimePassedContinuesAfterIt()
	{
		DateTime scheduledFor = Now.AddMinutes( 30 );
		string schedule = await InsertScheduleAsync( scheduledFor );

		await _scheduler.DisableAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 1 ) );

		await _scheduler.EnableAsync( schedule );

		Assert.Equal( OccurrenceStatuses.Cancelled, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.Equal( scheduledFor.AddHours( 1 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// A recurrence change while disabled deletes the cancelled future occurrence: the enable then
	// creates the new recurrence's occurrence at the same time without breaking the unique (schedule,
	// scheduledFor) key, and revives nothing of the old recurrence.
	[Fact]
	public async Task DisableThenARecurrenceChangeKeepingTheTimeThenEnable()
	{
		DateTime scheduledFor = Now.AddMinutes( 30 );
		string schedule = await InsertScheduleAsync( scheduledFor );

		await _scheduler.DisableAsync( schedule );

		// The new grid, anchored at the old occurrence's time, has that time on it.
		ScheduleDefinition definition = ( await GetScheduleAsync( schedule ) ).Definition;

		await _scheduler.UpdateDefinitionAsync(
				schedule, definition with { Recurrence = definition.Recurrence with { NotBefore = scheduledFor } } );

		Assert.Empty( await GetOccurrencesAsync( schedule ) );

		await _scheduler.EnableAsync( schedule );

		OccurrenceInfo created = Assert.Single( await GetOccurrencesAsync( schedule ) );

		Assert.Equal( scheduledFor, created.ScheduledFor );
		Assert.Equal( OccurrenceStatuses.Pending, created.Status );
		Assert.NotEqual( FirstOccurrence( schedule ), created.Identifier );
	}

	// RUN_ALL: an occurrence a disable kept that concludes after the enable continues after the
	// enable's time, instead of backfilling the disabled period one occurrence at a time.
	[Fact]
	public async Task AKeptRunAllHeadConcludingAfterAnEnableDoesNotBackfill()
	{
		DateTime scheduledFor = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( scheduledFor, MisfireHandlings.RunAll );

		await _scheduler.DisableAsync( schedule, keep: true );

		// Nothing claimed it while disabled.
		_clock.Advance( TimeSpan.FromDays( 30 ) );

		await _scheduler.EnableAsync( schedule );

		Assert.Equal( FirstOccurrence( schedule ), Assert.Single( await GetLiveAsync( schedule ) ).Identifier );

		await CompleteAsync( await ClaimSingleAsync( schedule ) );

		// The first grid time after the enable (30 days, so 720 hours, after the kept one plus 1 s).
		Assert.Equal( scheduledFor.AddHours( 721 ), Assert.Single( await GetLiveAsync( schedule ) ).ScheduledFor );
	}

	// == Authorization ==

	[Fact]
	public async Task UngrantedClaimantIsRefusedEveryOperation()
	{
		string schedule = await InsertDueScheduleAsync();

		// Authorization belongs to the coordinator, not to any hosting surface: an in-process
		// worker is held to the same grants as one calling in over a transport.
		ExecutionCoordinator denied = CreateCoordinator(
				"run-denied", SecurityManagerFactory.CreateAlwaysDenied( "unauthorized-worker" ) );

		// A dedicated claim is refused; a shared one is never refused for missing grants: it gets no job.
		await Assert.ThrowsAsync<NotAuthorized>( () => denied.ClaimDueJobAsync( "unauthorized-worker", 1, _jobType, _domain ) );
		Assert.Null( await denied.ClaimDueJobAsync( "unauthorized-worker", 1, _jobType, null ) );

		// Neither claim may have taken the occurrence from a legitimate worker.
		ClaimedJob job = await ClaimSingleAsync( schedule );

		await Assert.ThrowsAsync<NotAuthorized>(
				() => denied.RenewClaimAsync( job.Context.Run, "unauthorized-worker", 1 ) );

		await Assert.ThrowsAsync<NotAuthorized>(
				() => denied.AbandonClaimAsync( job.Context.Run, "unauthorized-worker", 1 ) );

		await Assert.ThrowsAsync<NotAuthorized>(
				() => denied.ReportCompletionAsync(
						job.Context.Run, "unauthorized-worker", 1, RunResults.Succeeded,
						new JobOutcome { Successful = true } ) );
	}

	[Fact]
	public async Task InProcessCallerWithoutPrincipalIsNotChecked()
	{
		string schedule = await InsertDueScheduleAsync();

		// No principal identifies an in-process caller: endpoints reject unauthenticated requests
		// before dispatch, so a call arriving without one cannot have crossed a transport. An
		// in-process worker therefore needs no service identity, and holds no grants.
		ExecutionCoordinator inProcess =
			CreateCoordinator( "run-in-process", SecurityManagerFactory.CreateWithoutPrincipal() );

		ClaimedJob job = await ClaimSingleAsync( schedule, coordinator: inProcess, claimant: "in-process-worker" );

		Assert.True( await inProcess.RenewClaimAsync( job.Context.Run, "in-process-worker", 1 ) );
		Assert.True( await inProcess.AbandonClaimAsync( job.Context.Run, "in-process-worker", 1 ) );

		job = await ClaimSingleAsync( schedule, coordinator: inProcess, claimant: "in-process-worker" );

		await inProcess.ReportCompletionAsync(
				job.Context.Run, "in-process-worker", 1, RunResults.Succeeded,
				new JobOutcome { Successful = true } );

		Assert.Equal( RunResults.Succeeded, ( await GetRunAsync( job.Context.Run ) ).Result );
	}

	// == Races ==

	// A worker whose claim lapsed while its run was executing reports completion at the moment a
	// peer's claim reaches the lapsed occurrence and would put it back. Both lock the schedule's row,
	// then the occurrence's, so exactly one wins: the completion (the peer then finds
	// nothing due), or the put-back (the late completion is then refused, and the peer claims the
	// occurrence as a new run). The loser must never see a raw store failure instead — on Postgres,
	// a serialization failure (40001) — and a reported run must never be put back.
	//
	// After a put-back the claim never comes back empty (#26): when its skipping reads find the schedule
	// held by the completion that is about to be refused, its last resort waits for that unit and then
	// claims the occurrence. (Before #26 the claim locked the occurrence first and skipped it, so it
	// could return nothing.)
	//
	// This free race checks only that every outcome is one of these. Which ordering occurs is up to
	// the scheduler and the load, so requiring both made the test flaky; each ordering has a
	// deterministic test of its own (LapsedClaimNotReachedStillBelongsToItsHolder,
	// CompletionFromAWorkerThatLostTheClaimIsRefused and AClaimWaitsForALateCompletionInFlightAndThenFindsNothing).
	[Fact]
	public async Task LateCompletionRacingPutBackHasExactlyOneWinner()
	{
		const int iterations = 60;
		const string completer = "late-completer";
		const string claimer = "claimer";

		string completerHolder = $"{completer}/1";
		string claimerHolder = $"{claimer}/1";

		ExecutionCoordinator completing =
			CreateCoordinator( "run-completer", SecurityManagerFactory.CreateAlwaysAuthorized( completer ) );

		ExecutionCoordinator claiming =
			CreateCoordinator( "run-claimer", SecurityManagerFactory.CreateAlwaysAuthorized( claimer ) );

		List<string> failures = new();

		for( int iteration = 0; iteration < iterations; iteration++ )
		{
			string schedule = await InsertDueScheduleAsync();

			ClaimedJob job = await ClaimSingleAsync( schedule, coordinator: completing, claimant: completer );
			string run = job.Context.Run;

			// The completer's claim lapses while its run is still executing.
			LapseClaims();

			TimeSpan stagger = Stagger( iteration );

			(Exception? completionError, Exception? claimError, ClaimedJob? claimed) = await RaceAsync(
					stagger,
					() => completing.ReportCompletionAsync(
							run, completer, 1, RunResults.Succeeded, new JobOutcome { Successful = true } ),
					() => claiming.ClaimDueJobAsync( claimer, 1, _jobType, null ) );

			ScheduleRun[] runs = await GetRunsAsync( schedule );
			ScheduleRun? first = runs.SingleOrDefault( row => row.Identifier == run );
			OccurrenceInfo occurrence = await GetOccurrenceAsync( job.Context.Occurrence );

			bool completionWon =
				completionError is null && claimError is null && claimed is null && runs.Length == 1 &&
				first?.Result == RunResults.Succeeded && first.ClaimedBy == completerHolder &&
				occurrence.Status == OccurrenceStatuses.Completed;

			bool putBackWon =
				completionError is ClaimNotHeldException && claimError is null &&
				claimed?.Context.Occurrence == occurrence.Identifier && claimed.Context.Run != run &&
				runs.Length == 2 && first?.Result == RunResults.Aborted &&
				occurrence.Status == OccurrenceStatuses.InProgress && occurrence.Lease?.ClaimedBy == claimerHolder;

			if( !( completionWon || putBackWon ) )
				failures.Add(
						$"iteration {iteration} (stagger {stagger.TotalMilliseconds} ms): " +
						$"completion {Describe( completionError )}; " +
						$"claim {( claimError is null ? $"returned run {claimed?.Context.Run ?? "none"}" : Describe( claimError ) )}; " +
						$"occurrence {occurrence.Status} held by {occurrence.Lease?.ClaimedBy ?? "none"}; {runs.Length} run row(s): " +
						string.Join(
								", ",
								runs.Select( row => $"{row.Identifier} claimed by {row.ClaimedBy}, {row.Result ?? "unfinished"}" ) ) );

			await DeleteScheduleAsync( schedule );
		}

		Assert.True( failures.Count == 0, string.Join( Environment.NewLine, failures ) );
	}

	// #26: every kind of unit that locks rows, run concurrently for a few seconds on a few shared
	// schedules: shared and dedicated claims (with their last resorts), renewals, completion reports
	// (successes and failures), releases on shutdown, pauses, resumes and definition updates, over
	// single-instance and multi-instance schedules with several due occurrences each. Since #26 every
	// unit that waits takes the schedule's row before an occurrence's, so none may fail: a deadlock
	// (Postgres 40P01) or any other exception, thrown or logged by a coordinator, fails the test. The
	// interleaving is up to the scheduler, so only what must hold whatever it was is asserted: no
	// failure, and every schedule left consistent (its running occurrences within the instance limit,
	// each holding an unfinished run that is its current one, no other run unfinished, and the
	// occurrences' statuses in step with the paused flag). It is meaningful on Postgres, where units
	// lock rows; on SQLite every write unit holds the database's write lock, so the units run in turn.
	[Fact]
	public async Task ConcurrentTransitionsOnSharedSchedulesNeitherFailNorLeaveThemInconsistent()
	{
		const int schedulesOfEachKind = 3;
		const int dueOccurrences = 15;
		const int claimers = 6;

		// What bounds the test: every loop below runs until this time has passed, each step of it being
		// one call, so the test ends within the bound plus the longest call.
		TimeSpan duration = TimeSpan.FromSeconds( 3 );

		List<string> schedules = new();

		// RUN_ALL, so that no late occurrence is skipped as a misfire: each one is claimable.
		foreach( bool allowMultipleInstances in new[] { false, true } )
			for( int index = 0; index < schedulesOfEachKind; index++ )
			{
				string schedule = await InsertScheduleAsync(
						Now.AddMinutes( -60 ), MisfireHandlings.RunAll, allowMultipleInstances: allowMultipleInstances );

				await InsertOccurrencesAsync(
						schedule, Enumerable.Range( 1, dueOccurrences - 1 ).Select( minute => Now.AddMinutes( -60 + minute ) ).ToArray() );

				schedules.Add( schedule );
			}

		ConcurrentQueue<string> failures = new();
		RecordingLogger<ExecutionCoordinator> logger = new();
		int jobs = 0;
		Stopwatch elapsed = Stopwatch.StartNew();
		int nextWorker = 0;

		// A claimer: claims (shared or dedicated, by its index) with a fresh worker number each time, so
		// it never re-takes its own work, then renews or not, and reports success or failure, or releases
		// the claim as on shutdown (which makes the occurrence claimable again at once).
		async Task ClaimLoopAsync( int index )
		{
			ExecutionCoordinator coordinator = CreateCoordinator(
					$"run-stress-{index}", SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ), logger: logger );
			Random random = new( index );

			while( elapsed.Elapsed < duration )
			{
				int worker = Interlocked.Increment( ref nextWorker );

				try
				{
					ClaimedJob? job = await coordinator.ClaimDueJobAsync(
							Claimant, worker, _jobType, index % 2 == 0 ? null : _domain );

					if( job is null )
					{
						await Task.Delay( TimeSpan.FromMilliseconds( 5 ) );

						continue;
					}

					Interlocked.Increment( ref jobs );

					if( random.Next( 2 ) == 0 )
						await coordinator.RenewClaimAsync( job.Context.Run, Claimant, worker );

					switch( random.Next( 4 ) )
					{
						case 0:
							await coordinator.ReportCompletionAsync(
									job.Context.Run, Claimant, worker, RunResults.Succeeded, new JobOutcome { Successful = true } );
							break;

						case 1:
							await coordinator.ReportCompletionAsync(
									job.Context.Run, Claimant, worker, RunResults.Failed, new JobOutcome { Successful = false } );
							break;

						default:
							await coordinator.AbandonClaimAsync( job.Context.Run, Claimant, worker );
							break;
					}
				}
				catch( Exception exception )
				{
					failures.Enqueue( $"claimer {index}, worker {worker}: {Describe( exception )}" );
				}
			}
		}

		// The manager: pauses, resumes, and updates the definition (its timeout, which replaces no
		// occurrence) of a schedule picked at random.
		async Task ManageLoopAsync()
		{
			Random random = new( 1000 );

			while( elapsed.Elapsed < duration )
			{
				string schedule = schedules[random.Next( schedules.Count )];

				try
				{
					switch( random.Next( 3 ) )
					{
						case 0:
							await _scheduler.PauseAsync( schedule );
							break;

						case 1:
							await _scheduler.ResumeAsync( schedule );
							break;

						default:
							ScheduleDefinition definition = ( await _scheduler.GetScheduleAsync( schedule ) ).Definition;

							await _scheduler.UpdateDefinitionAsync(
									schedule,
									definition with
									{
										Timeout = definition.Timeout == TimeSpan.FromMinutes( 10 )
													? TimeSpan.FromMinutes( 11 )
													: TimeSpan.FromMinutes( 10 )
									} );
							break;
					}
				}
				catch( Exception exception )
				{
					failures.Enqueue( $"manager on {schedule}: {Describe( exception )}" );
				}
			}
		}

		await Task.WhenAll(
				Enumerable.Range( 0, claimers ).Select( index => Task.Run( () => ClaimLoopAsync( index ) ) )
						.Append( Task.Run( ManageLoopAsync ) ) );

		// A candidate that failed to claim is logged with its exception and passed over, not thrown.
		foreach( RecordingLogger<ExecutionCoordinator>.Entry entry in logger.Entries.Where(
					entry => entry.Level >= LogLevel.Warning || entry.Exception is not null ) )
			failures.Enqueue( $"logged {entry.Level}: {entry.Message} {Describe( entry.Exception )}" );

		foreach( string schedule in schedules )
		{
			ScheduleInfo info = await GetScheduleAsync( schedule );
			OccurrenceInfo[] occurrences = await GetOccurrencesAsync( schedule );
			ScheduleRun[] runs = await GetRunsAsync( schedule );
			OccurrenceInfo[] running = occurrences.Where( occurrence => OccurrenceStatuses.Running.Contains( occurrence.Status ) )
												.ToArray();

			int limit = info.Definition.AllowMultipleInstances ? DomainSettings.DefaultMaximumInstances : 1;

			if( running.Length > limit )
				failures.Enqueue( $"{schedule}: {running.Length} running, limit {limit}" );

			foreach( OccurrenceInfo occurrence in running )
				if( occurrence.Lease is null ||
					runs.SingleOrDefault( run => run.Identifier == occurrence.Run )?.Finished is not null )
					failures.Enqueue( $"{schedule}: running occurrence {occurrence.Identifier} without a lease or an unfinished run" );

			foreach( ScheduleRun run in runs.Where( run => run.Finished is null ) )
				if( !running.Any( occurrence => occurrence.Run == run.Identifier ) )
					failures.Enqueue( $"{schedule}: run {run.Identifier} unfinished, but no running occurrence's current run" );

			string[] forbidden = info.State.Paused
									? new[] { OccurrenceStatuses.Pending, OccurrenceStatuses.InProgress }
									: new[] { OccurrenceStatuses.Paused, OccurrenceStatuses.Pausing };

			foreach( OccurrenceInfo occurrence in occurrences.Where( occurrence => forbidden.Contains( occurrence.Status ) ) )
				failures.Enqueue(
						$"{schedule} ({( info.State.Paused ? "paused" : "not paused" )}): occurrence {occurrence.Identifier} " +
						$"is {occurrence.Status}" );
		}

		Assert.True( failures.IsEmpty, string.Join( Environment.NewLine, failures ) );
		// The test exercised the transitions at all: claims got jobs.
		Assert.True( jobs > 0, "No claim got a job." );
	}

	// Waits until a unit other than the caller's holds the schedule's row: a read that skips locked
	// rows then finds no schedule. Postgres only (SQLite skips nothing). The loop is bounded by
	// NoWaitBound: a unit that never takes the lock fails the test instead of hanging it.
	private async Task WaitUntilScheduleRowIsHeldAsync( string schedule )
	{
		using CancellationTokenSource bound = new( NoWaitBound );

		while( await _scheduleDatabase.ApplicationData.WriteAsync(
						( session, context ) => session.GetScheduleAsync( context, RowLock.SkipLocked ), schedule ) is not null )
			await Task.Delay( TimeSpan.FromMilliseconds( 10 ), bound.Token );
	}

	// A late completion caught in flight (it holds the schedule's row and waits for the occurrence's,
	// which a third unit holds) keeps a peer's claim from reaching the lapsed occurrence. The claim's
	// skipping reads pass the schedule over, and its last resort in the domain waits for the
	// completion's unit (#26). Released, the completion is recorded, the claim being still the
	// reporter's own, and the claim then finds the occurrence completed and answers no job. On SQLite
	// every write unit holds the database's write lock, so there is nothing to catch in flight: the
	// completion and then the claim run in turn.
	[Fact]
	public async Task AClaimWaitsForALateCompletionInFlightAndThenFindsNothing()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		LapseClaims();

		if( !LocksRows )
		{
			await CompleteAsync( job );

			Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );
			Assert.Equal( OccurrenceStatuses.Completed, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );

			return;
		}

		(Task unit, TaskCompletionSource release) = await HoldOccurrenceRowAsync( job.Context.Occurrence );
		Task completion;
		Task<ClaimedJob?> claim;

		try
		{
			completion = Task.Run( () => CompleteAsync( job ) );

			await WaitUntilScheduleRowIsHeldAsync( schedule );

			claim = Task.Run( () => _coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

			await Task.Delay( ObservedWait );

			Assert.False( claim.IsCompleted, "The claim's last resort should wait for the completion's unit." );
			Assert.False( completion.IsCompleted, "The completion should wait for the occurrence's row." );
		}
		finally
		{
			release.TrySetResult();
		}

		await unit;
		await completion.WaitAsync( NoWaitBound );

		Assert.Null( await claim.WaitAsync( NoWaitBound ) );

		Assert.Equal( RunResults.Succeeded, Assert.Single( await GetRunsAsync( schedule ) ).Result );
		Assert.Equal( OccurrenceStatuses.Completed, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
	}

	// The worker's renewal races its own completion of the run, which clears the occurrence's lease.
	// Whichever lands, the lease is gone afterwards: a renewal after the completion is refused
	// (false) rather than re-creating it, and one before it is simply overwritten by the report.
	[Fact]
	public async Task RenewRacingCompletionNeverResurrectsTheLease()
	{
		const int iterations = 60;

		List<string> failures = new();

		for( int iteration = 0; iteration < iterations; iteration++ )
		{
			string schedule = await InsertDueScheduleAsync();

			ClaimedJob job = await ClaimSingleAsync( schedule );

			bool renewed = false;
			TimeSpan stagger = Stagger( iteration );

			(Exception? completionError, Exception? renewError, _) = await RaceAsync(
					stagger, () => CompleteAsync( job ),
					async () =>
					{
						renewed = await _coordinator.RenewClaimAsync( job.Context.Run, Claimant, 1 );

						return (ClaimedJob?)null;
					} );

			OccurrenceInfo after = await GetOccurrenceAsync( job.Context.Occurrence );
			ScheduleRun[] runs = await GetRunsAsync( schedule );

			if( completionError is not null || renewError is not null || after.Lease is not null ||
				after.Status != OccurrenceStatuses.Completed || runs.Length != 1 || runs[0].Finished is null )
				failures.Add(
						$"iteration {iteration} (stagger {stagger.TotalMilliseconds} ms): " +
						$"completion {Describe( completionError )}; renewal {Describe( renewError )} (renewed {renewed}); " +
						$"occurrence {after.Status}, lease {after.Lease?.ClaimedBy ?? "none"}; {runs.Length} run row(s)" );

			await DeleteScheduleAsync( schedule );
		}

		Assert.True( failures.Count == 0, string.Join( Environment.NewLine, failures ) );
	}

	// The management facade locks the same schedule row the coordinator's report does: pausing,
	// requesting a run, or updating the definition while a run of the schedule is being reported.
	// Neither side may fail for the other's write — on Postgres, no serialization failure (40001) —
	// and both take effect: a run-now is accepted while the run is in progress.
	[Fact]
	public async Task ManagementWritesRacingACompletionNeitherFails()
	{
		const int iterations = 60;

		List<string> failures = new();

		for( int iteration = 0; iteration < iterations; iteration++ )
		{
			string schedule = await InsertDueScheduleAsync();

			ClaimedJob job = await ClaimSingleAsync( schedule );

			ScheduleDefinition renamed = NewDefinition( _jobType ) with { Name = $"Renamed {iteration}" };

			int operation = iteration % 3;

			Func<Task> manage = operation switch
			{
				0 => () => _scheduler.PauseAsync( schedule ),
				1 => () => _scheduler.RunNowAsync( schedule ),
				_ => () => _scheduler.UpdateDefinitionAsync( schedule, renamed )
			};

			TimeSpan stagger = Stagger( iteration / 3 );

			(Exception? completionError, Exception? managementError, _) = await RaceAsync(
					stagger, () => CompleteAsync( job ),
					async () =>
					{
						await manage();

						return (ClaimedJob?)null;
					} );

			ScheduleInfo after = await GetScheduleAsync( schedule );
			OccurrenceInfo[] live = await GetLiveAsync( schedule );
			ScheduleRun[] runs = await GetRunsAsync( schedule );

			// The completion applied: its run finished, the occurrence concluded, the next was created.
			bool completed = runs.Length == 1 && runs[0].Finished is not null &&
							after.State.LastRun?.Result == RunResults.Succeeded &&
							( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status == OccurrenceStatuses.Completed &&
							live.Any( occurrence => occurrence.Trigger == RunTriggers.Schedule &&
													occurrence.ScheduledFor == job.Context.ScheduledFor.AddHours( 1 ) );

			bool managed = managementError is null &&
							operation switch
							{
								0 => after.State.Paused,
								1 => live.Any( occurrence => occurrence.Trigger == RunTriggers.Manual ),
								_ => after.Definition.Name == renamed.Name
							};

			if( completionError is not null || !completed || !managed )
				failures.Add(
						$"iteration {iteration} ({( operation == 0 ? "pause" : operation == 1 ? "run now" : "update definition" )}, " +
						$"stagger {stagger.TotalMilliseconds} ms): completion {Describe( completionError )}; " +
						$"management {Describe( managementError )}; completion applied {completed}; " +
						$"management applied {managed}" );

			await DeleteScheduleAsync( schedule );
		}

		Assert.True( failures.Count == 0, string.Join( Environment.NewLine, failures ) );
	}

	// #8: a definition update reads the schedule before it writes. Whichever of the update and a
	// completion commits last, the schedule ends with exactly one future occurrence.
	[Fact]
	public Task UpdateDefinitionRacingCompletionKeepsOneNextOccurrence() =>
		DefinitionUpdatesRacingCompletionsAsync( TimeSpan.FromHours( 1 ) );

	// F3 under a race: whichever commits last, the next occurrence follows the new recurrence.
	[Fact]
	public Task RecurrenceChangeRacingCompletionAlwaysWins() =>
		DefinitionUpdatesRacingCompletionsAsync( TimeSpan.FromHours( 3 ) );

	// An unchanged recurrence keeps the next occurrence the completion creates, one interval after the
	// occurrence it ran. A changed one replaces it with the new recurrence's first after the update,
	// whether the completion created it before the update (the update deletes it as future) or after
	// (the completion then creates none, the update's being future).
	private async Task DefinitionUpdatesRacingCompletionsAsync( TimeSpan updatedInterval )
	{
		const int iterations = 60;

		List<string> failures = new();

		for( int iteration = 0; iteration < iterations; iteration++ )
		{
			string schedule = await InsertDueScheduleAsync();

			ClaimedJob job = await ClaimSingleAsync( schedule );

			ScheduleDefinition updated =
				NewDefinition( _jobType, interval: updatedInterval ) with { Name = $"Renamed {iteration}" };

			DateTime expected = updatedInterval == TimeSpan.FromHours( 1 )
									? job.Context.ScheduledFor + updatedInterval
									: Now + updatedInterval;

			TimeSpan stagger = Stagger( iteration );

			(Exception? completionError, Exception? updateError, _) = await RaceAsync(
					stagger, () => CompleteAsync( job ),
					async () =>
					{
						await _scheduler.UpdateDefinitionAsync( schedule, updated );

						return (ClaimedJob?)null;
					} );

			ScheduleInfo after = await GetScheduleAsync( schedule );
			OccurrenceInfo[] live = await GetLiveAsync( schedule );

			if( completionError is not null || updateError is not null || live.Length != 1 ||
				live[0].ScheduledFor != expected || after.Definition.Name != updated.Name )
				failures.Add(
						$"iteration {iteration} (stagger {stagger.TotalMilliseconds} ms): " +
						$"completion {Describe( completionError )}; update {Describe( updateError )}; " +
						$"live {string.Join( ", ", live.Select( occurrence => $"{occurrence.Status} at {occurrence.ScheduledFor:O}" ) )} " +
						$"(expected one at {expected:O}); name {after.Definition.Name}" );

			await DeleteScheduleAsync( schedule );
		}

		Assert.True( failures.Count == 0, string.Join( Environment.NewLine, failures ) );
	}

	// A claim and then a pause of the same schedule: the claimed run finishes as PAUSING.
	[Fact]
	public async Task AClaimBeforeAPauseEndsPausing()
	{
		string schedule = await InsertDueScheduleAsync();

		ClaimedJob job = await ClaimSingleAsync( schedule );

		await _scheduler.PauseAsync( schedule );

		Assert.Equal( FirstOccurrence( schedule ), job.Context.Occurrence );
		Assert.Equal( OccurrenceStatuses.Pausing, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
	}

	// A pause caught in flight holds the schedule's row: it locked the row and waits to write an
	// occurrence of the schedule (a future one, whose row a third unit holds). A claim meanwhile skips
	// the schedule, finds nothing else, and its last resort in the domain waits for the pause's unit
	// (#26); released, the pause makes the due occurrence PAUSED, and the claim, deciding on the
	// occurrence as the pause left it, claims nothing. On SQLite every write unit holds the database's
	// write lock, so there is nothing to catch in flight: the pause and then the claim run in turn.
	[Fact]
	public async Task AClaimDuringAPauseInFlightWaitsForItAndClaimsNothing()
	{
		string schedule = await InsertDueScheduleAsync();

		if( !LocksRows )
		{
			await _scheduler.PauseAsync( schedule );

			Assert.Null( await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
			Assert.Equal( OccurrenceStatuses.Paused, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );

			return;
		}

		// A future occurrence of the same schedule: the pause must write it too, and it is no claim
		// candidate (not due), so holding its row stalls the pause without touching the claim's reads.
		ScheduleInfo locked = await GetScheduleAsync( schedule );
		OccurrenceInfo future = OccurrenceRules.New(
				schedule, locked.Definition, $"{schedule}-future", Now.AddMinutes( 30 ), RunTriggers.Schedule,
				OccurrenceStatuses.Pending, Now );

		await _scheduleDatabase.ApplicationData.WriteAsync(
				( session, context ) => session.InsertOccurrenceAsync( context ), future );

		(Task unit, TaskCompletionSource release) = await HoldOccurrenceRowAsync( future.Identifier );
		Task pause;
		Task<ClaimedJob?> claim;

		try
		{
			pause = Task.Run( () => _scheduler.PauseAsync( schedule ) );

			await WaitUntilScheduleRowIsHeldAsync( schedule );

			claim = Task.Run( () => _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

			await Task.Delay( ObservedWait );

			Assert.False( claim.IsCompleted, "The claim's last resort should wait for the pause's unit." );
			Assert.False( pause.IsCompleted, "The pause should wait for the future occurrence's row." );
		}
		finally
		{
			release.TrySetResult();
		}

		await unit;
		await pause.WaitAsync( NoWaitBound );

		Assert.Null( await claim.WaitAsync( NoWaitBound ) );

		Assert.Equal( OccurrenceStatuses.Paused, ( await GetOccurrenceAsync( FirstOccurrence( schedule ) ) ).Status );
		Assert.Equal( OccurrenceStatuses.Paused, ( await GetOccurrenceAsync( future.Identifier ) ).Status );
		Assert.Empty( await GetRunsAsync( schedule ) );
	}

	// A claim racing a pause of the same schedule, run freely: both lock the schedule's row, so either
	// the claim wins (the pause then makes its run PAUSING) or the pause does (the occurrence is PAUSED
	// and the claim finds nothing). Neither fails. Only the outcome of each iteration is checked: which
	// ordering occurs is up to the scheduler and the load, and each has a deterministic test above.
	[Fact]
	public async Task AClaimRacingAPauseHasOneOfTwoOutcomes()
	{
		const int iterations = 60;

		List<string> failures = new();

		for( int iteration = 0; iteration < iterations; iteration++ )
		{
			string schedule = await InsertDueScheduleAsync();
			TimeSpan stagger = Stagger( iteration );

			(Exception? pauseError, Exception? claimError, ClaimedJob? claimed) = await RaceAsync(
					stagger, () => _scheduler.PauseAsync( schedule ),
					() => _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

			OccurrenceInfo occurrence = await GetOccurrenceAsync( FirstOccurrence( schedule ) );

			bool claimWon = claimed?.Context.Schedule == schedule && occurrence.Status == OccurrenceStatuses.Pausing;
			bool pauseWon = claimed is null && occurrence.Status == OccurrenceStatuses.Paused;

			if( pauseError is not null || claimError is not null || !( claimWon || pauseWon ) )
				failures.Add(
						$"iteration {iteration} (stagger {stagger.TotalMilliseconds} ms): pause {Describe( pauseError )}; " +
						$"claim {Describe( claimError )} ({claimed?.Context.Schedule ?? "nothing"}); occurrence {occurrence.Status}" );

			await DeleteScheduleAsync( schedule );
		}

		Assert.True( failures.Count == 0, string.Join( Environment.NewLine, failures ) );
	}

	// The start of one side is held back by a stagger swept across the iterations (positive: the
	// first waits, negative: the second waits), so the two land in both orders and, around zero,
	// while the other is in flight.
	private static TimeSpan Stagger( int iteration ) => TimeSpan.FromMilliseconds( ( iteration % 9 - 4 ) * 0.5 );

	private static async Task<(Exception? First, Exception? Second, ClaimedJob? Claimed)> RaceAsync(
		TimeSpan stagger, Func<Task> first, Func<Task<ClaimedJob?>> second )
	{
		TaskCompletionSource start = new( TaskCreationOptions.RunContinuationsAsynchronously );

		Task firstTask = Task.Run(
				async () =>
				{
					await start.Task;

					SpinFor( stagger );

					await first();
				} );

		Task<ClaimedJob?> secondTask = Task.Run(
				async () =>
				{
					await start.Task;

					SpinFor( -stagger );

					return await second();
				} );

		start.SetResult();

		Exception? firstError = await CaptureAsync( firstTask );
		Exception? secondError = await CaptureAsync( secondTask );

		return ( firstError, secondError, secondError is null ? await secondTask : null );
	}

	private static void SpinFor( TimeSpan duration )
	{
		if( duration <= TimeSpan.Zero )
			return;

		Stopwatch stopwatch = Stopwatch.StartNew();

		while( stopwatch.Elapsed < duration )
			Thread.SpinWait( 20 );
	}

	private static async Task<Exception?> CaptureAsync( Task task )
	{
		try
		{
			await task;

			return null;
		}
		catch( Exception exception )
		{
			return exception;
		}
	}

	private static string Describe( Exception? exception ) =>
		exception is null ? "succeeded" : $"threw {exception.GetType().Name}: {exception.Message}";
}

public sealed class SqliteExecutionCoordinatorTests
	: ExecutionCoordinatorTests<SqliteScheduleDatabaseFixture>, IClassFixture<SqliteScheduleDatabaseFixture>
{
	public SqliteExecutionCoordinatorTests( SqliteScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}

	protected override bool LocksRows => false;
}

[Trait( "Category", "Postgres" )]
public sealed class PostgresExecutionCoordinatorTests
	: ExecutionCoordinatorTests<PostgresScheduleDatabaseFixture>, IClassFixture<PostgresScheduleDatabaseFixture>
{
	public PostgresExecutionCoordinatorTests( PostgresScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}

	protected override bool LocksRows => true;
}
