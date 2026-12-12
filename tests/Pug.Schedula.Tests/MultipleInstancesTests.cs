using Microsoft.Extensions.Logging.Abstractions;
using Pug.Effable;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

// Several instances of one schedule (ScheduleDefinition.AllowMultipleInstances; issue #53, stage 3)
// against a real schedule store of each provider: concurrent runs up to the domain's limit, a lowered
// limit, a RUN_ALL backlog drained concurrently, toggling the flag while a run is in progress, and
// the resume cap from the domain's settings.
//
// Every claim is made by one coordinator in sequence, each by a worker number of its own, so the
// outcome never depends on timing. Time is the test's own clock (a TimeProviderClock); leases last a
// day, so advancing the clock to the next occurrence never lapses a run the test keeps running. Each test
// claims within a job type and a domain of its own (the database is shared by the class), which also
// gives it domain settings of its own.
public abstract class MultipleInstancesTests<TScheduleDatabase>
	where TScheduleDatabase : class, IScheduleDatabaseFixture
{
	private const string Owner = "owner-1";
	private const string Claimant = "worker-1";

	private readonly string _jobType = $"test-{Guid.NewGuid():N}";
	private readonly string _otherJobType;
	private readonly string _domain = $"tenant-{Guid.NewGuid():N}";

	private readonly TScheduleDatabase _scheduleDatabase;

	// Whole milliseconds: Postgres keeps microseconds, so stored times then compare exactly.
	private readonly ManualTimeProvider _clock = new( DateTime.UnixEpoch.AddMilliseconds(
			Math.Floor( ( DateTime.UtcNow - DateTime.UnixEpoch ).TotalMilliseconds ) ) );

	private readonly ExecutionCoordinator _coordinator;
	private readonly Scheduler _scheduler;
	private readonly SchedulingAdministration _administration;

	protected MultipleInstancesTests( TScheduleDatabase scheduleDatabase )
	{
		_scheduleDatabase = scheduleDatabase;
		_otherJobType = $"{_jobType}-other";

		_coordinator = new ExecutionCoordinator(
				new SequentialIdGenerator( "run" ), _scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { LeaseDuration = TimeSpan.FromDays( 1 ) },
				new TimeProviderClock( _clock ), NullLogger<ExecutionCoordinator>.Instance );

		_scheduler = new Scheduler(
				new SequentialIdGenerator( "schedule-management" ), _scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Owner ), new FakeJobTypeRegistry( _jobType, _otherJobType ),
				new SchedulerOptions(), new TimeProviderClock( _clock ) );

		_administration = new SchedulingAdministration(
				_scheduleDatabase.ApplicationData, SecurityManagerFactory.CreateAlwaysAuthorized( "administrator-1" ),
				new TimeProviderClock( _clock ) );
	}

	private DateTime Now => _clock.GetUtcNow().UtcDateTime;

	private ScheduleDefinition NewDefinition( bool allowMultipleInstances, string misfireHandling, string? jobType = null,
											string? domain = null ) =>
		new()
		{
			Domain = domain ?? _domain,
			Name = "Instances test schedule",
			JobType = jobType ?? _jobType,
			Recurrence = new Recurrence { Interval = TimeSpan.FromHours( 1 ), TimeZone = "Etc/UTC" },
			MisfirePolicy = new MisfirePolicy { Handling = misfireHandling, Threshold = TimeSpan.FromMinutes( 5 ) },
			RetryPolicy = new RetryPolicy { MaximumAttempts = 3, Backoff = TimeSpan.FromMinutes( 1 ) },
			Timeout = TimeSpan.FromMinutes( 10 ),
			AllowMultipleInstances = allowMultipleInstances
		};

	// Inserts an hourly schedule and its first occurrence, PENDING at scheduledFor, never claimed.
	private async Task<string> InsertScheduleAsync( DateTime scheduledFor, bool allowMultipleInstances,
													string misfireHandling = MisfireHandlings.RunAll, string? domain = null )
	{
		ScheduleInfo schedule = new()
		{
			Identifier = $"schedule-{Guid.NewGuid():N}",
			Owner = new Reference { Type = "USER", Identifier = Owner },
			Definition = NewDefinition( allowMultipleInstances, misfireHandling, domain: domain ),
			State = new ScheduleState { Enabled = true, Paused = false },
			Registration = new ActionContext<Reference>
			{
				Actor = new Reference { Type = "USER", Identifier = Owner }, Timestamp = Now
			}
		};

		OccurrenceInfo occurrence = OccurrenceRules.New(
				schedule.Identifier, schedule.Definition, $"{schedule.Identifier}-first", scheduledFor, RunTriggers.Schedule,
				OccurrenceStatuses.Pending, Now );

		await _scheduleDatabase.ApplicationData.WriteAsync(
				async ( session, context ) =>
				{
					await session.InsertAsync( context.schedule );
					await session.InsertOccurrenceAsync( context.occurrence );
				},
				new { schedule, occurrence } );

		return schedule.Identifier;
	}

	private async Task<OccurrenceInfo[]> GetLiveAsync( string schedule ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetOccurrencesAsync( new[] { context }, OccurrenceStatuses.Live ), schedule ) )
		.ToArray();

	private async Task<OccurrenceInfo> GetOccurrenceAsync( string identifier ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetOccurrenceAsync( context ), identifier ) )!;

	private Task<ClaimedJob?> ClaimAsync( int worker, string? jobType = null ) =>
		_coordinator.ClaimDueJobAsync( Claimant, worker, jobType ?? _jobType, null );

	private Task CompleteAsync( ClaimedJob job, int worker ) =>
		_coordinator.ReportCompletionAsync(
				job.Context.Run, Claimant, worker, RunResults.Succeeded, new JobOutcome { Successful = true } );

	private Task SetMaximumInstancesAsync( int? maximumInstances ) =>
		_administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = maximumInstances } );

	// A RUN_ALL backlog of a multi-instance schedule: each first claim creates the next occurrence, so
	// up to the domain's default limit (3) run at once; the fourth claim finds nothing until one ends.
	[Fact]
	public async Task UpToTheLimitRunAtOnceThroughARunAllBacklog()
	{
		DateTime first = Now.AddHours( -5 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true );

		ClaimedJob?[] jobs = { await ClaimAsync( 1 ), await ClaimAsync( 2 ), await ClaimAsync( 3 ) };

		Assert.Equal(
				new[] { first, first.AddHours( 1 ), first.AddHours( 2 ) },
				jobs.Select( job => job!.Context.ScheduledFor ) );
		Assert.All( jobs, job => Assert.Equal( schedule, job!.Context.Schedule ) );

		// The fourth occurrence is already created and due, but three run.
		Assert.Contains( await GetLiveAsync( schedule ), occurrence => occurrence.ScheduledFor == first.AddHours( 3 ) );
		Assert.Null( await ClaimAsync( 4 ) );

		await CompleteAsync( jobs[0]!, 1 );

		Assert.Equal( first.AddHours( 3 ), ( await ClaimAsync( 4 ) )!.Context.ScheduledFor );
	}

	// Without the flag, one run of the schedule at a time, as before.
	[Fact]
	public async Task WithoutTheFlagOneRunsAtATime()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( -5 ), allowMultipleInstances: false );

		ClaimedJob job = ( await ClaimAsync( 1 ) )!;

		// Nothing else was created: the running occurrence holds the chain.
		Assert.Single( await GetLiveAsync( schedule ) );
		Assert.Null( await ClaimAsync( 2 ) );

		await CompleteAsync( job, 1 );

		Assert.NotNull( await ClaimAsync( 2 ) );
	}

	// The domain's own limit applies, and a lowered limit stops no run in progress: it only refuses new
	// starts until fewer run than it; the runs still renew and report.
	[Fact]
	public async Task ALoweredLimitRefusesNewStartsOnly()
	{
		await SetMaximumInstancesAsync( 2 );

		DateTime first = Now.AddHours( -5 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true );

		ClaimedJob a = ( await ClaimAsync( 1 ) )!;
		ClaimedJob b = ( await ClaimAsync( 2 ) )!;

		Assert.Null( await ClaimAsync( 3 ) );

		await SetMaximumInstancesAsync( 1 );

		Assert.True( await _coordinator.RenewClaimAsync( a.Context.Run, Claimant, 1 ) );
		Assert.True( await _coordinator.RenewClaimAsync( b.Context.Run, Claimant, 2 ) );

		await CompleteAsync( a, 1 );

		// Run b is still running, and the lowered limit of 1 allows no second run beside it.
		Assert.Null( await ClaimAsync( 3 ) );

		await CompleteAsync( b, 2 );

		ClaimedJob next = ( await ClaimAsync( 3 ) )!;

		Assert.Equal( first.AddHours( 2 ), next.Context.ScheduledFor );
		Assert.Equal( schedule, next.Context.Schedule );
	}

	// A RUN_ALL resume's missed occurrences run concurrently, up to the limit.
	[Fact]
	public async Task ARunAllResumeIsDrainedConcurrently()
	{
		DateTime first = Now.AddMinutes( 1 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 3 ) );

		await _scheduler.ResumeAsync( schedule );

		ClaimedJob?[] jobs = { await ClaimAsync( 1 ), await ClaimAsync( 2 ), await ClaimAsync( 3 ) };

		Assert.Equal(
				new[] { first, first.AddHours( 1 ), first.AddHours( 2 ) },
				jobs.Select( job => job!.Context.ScheduledFor ) );

		// The last first claim moved the chain on past the backlog, into the future.
		Assert.Contains(
				await GetLiveAsync( schedule ),
				occurrence => occurrence.ScheduledFor == first.AddHours( 3 ) && occurrence.Status == OccurrenceStatuses.Pending );
	}

	// The resume cap is the domain's setting: past it a count is needed, and may not exceed it.
	[Fact]
	public async Task TheResumeCapIsTheDomainsSetting()
	{
		await _administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumResumeOccurrences = 2 } );

		string schedule = await InsertScheduleAsync( Now.AddMinutes( 1 ), allowMultipleInstances: false );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromHours( 4 ) );

		Assert.Equal(
				"occurrences",
				( await Assert.ThrowsAsync<ArgumentException>( () => _scheduler.ResumeAsync( schedule ) ) ).ParamName );
		Assert.Equal(
				"occurrences",
				( await Assert.ThrowsAsync<ArgumentException>( () => _scheduler.ResumeAsync( schedule, 3 ) ) ).ParamName );

		await _scheduler.ResumeAsync( schedule, 2 );

		Assert.Equal( 2, ( await GetLiveAsync( schedule ) ).Length );
	}

	// Turning the flag on while the current occurrence runs creates its next one at once, which may
	// start beside it; the live occurrences take the new copy.
	[Fact]
	public async Task TurningTheFlagOnDuringARunLetsTheNextStartBesideIt()
	{
		DateTime first = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: false, MisfireHandlings.FireOnce );

		ClaimedJob running = ( await ClaimAsync( 1 ) )!;

		Assert.Single( await GetLiveAsync( schedule ) );

		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( true, MisfireHandlings.FireOnce ) );

		OccurrenceInfo[] live = await GetLiveAsync( schedule );

		Assert.Equal( new[] { first, first.AddHours( 1 ) }, live.Select( occurrence => occurrence.ScheduledFor ) );
		Assert.All( live, occurrence => Assert.True( occurrence.AllowMultipleInstances ) );

		_clock.Advance( TimeSpan.FromHours( 1 ) );

		ClaimedJob beside = ( await ClaimAsync( 2 ) )!;

		Assert.Equal( first.AddHours( 1 ), beside.Context.ScheduledFor );
		Assert.True( await _coordinator.RenewClaimAsync( running.Context.Run, Claimant, 1 ) );
	}

	// Turning the flag off stops no run; the next occurrence then waits until none runs, and the runs'
	// conclusions create nothing beside it.
	[Fact]
	public async Task TurningTheFlagOffDuringRunsMakesTheNextWaitForAll()
	{
		DateTime first = Now.AddHours( -5 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true );

		ClaimedJob a = ( await ClaimAsync( 1 ) )!;
		ClaimedJob b = ( await ClaimAsync( 2 ) )!;

		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( false, MisfireHandlings.RunAll ) );

		OccurrenceInfo waiting = Assert.Single(
				await GetLiveAsync( schedule ), occurrence => occurrence.Status == OccurrenceStatuses.Pending );

		Assert.Equal( first.AddHours( 2 ), waiting.ScheduledFor );
		Assert.False( waiting.AllowMultipleInstances );

		Assert.Null( await ClaimAsync( 3 ) );

		await CompleteAsync( a, 1 );

		Assert.Null( await ClaimAsync( 3 ) );

		await CompleteAsync( b, 2 );

		// Neither conclusion created anything beside the waiting occurrence, which runs now.
		Assert.Single( await GetLiveAsync( schedule ) );
		Assert.Equal( first.AddHours( 2 ), ( await ClaimAsync( 3 ) )!.Context.ScheduledFor );
	}

	// A future occurrence a disable cancelled takes a definition update's new copies, so the enable that
	// revives it hands it to the new job type's workers, and with the flag now on.
	[Fact]
	public async Task ARevivedOccurrenceCarriesTheCopiesOfAnUpdateMadeWhileDisabled()
	{
		DateTime scheduledFor = Now.AddMinutes( 30 );
		string schedule = await InsertScheduleAsync( scheduledFor, allowMultipleInstances: false, MisfireHandlings.FireOnce );

		await _scheduler.DisableAsync( schedule );
		await _scheduler.UpdateDefinitionAsync( schedule, NewDefinition( true, MisfireHandlings.FireOnce, _otherJobType ) );
		await _scheduler.EnableAsync( schedule );

		OccurrenceInfo revived = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( scheduledFor, revived.ScheduledFor );
		Assert.Equal( _otherJobType, revived.JobType );
		Assert.True( revived.AllowMultipleInstances );

		_clock.Advance( TimeSpan.FromMinutes( 31 ) );

		Assert.Null( await ClaimAsync( 1 ) );

		ClaimedJob job = ( await ClaimAsync( 1, _otherJobType ) )!;

		Assert.Equal( revived.Identifier, job.Context.Occurrence );
	}

	// The claim's pre-filter applies each domain's instance limit, so domains whose only due work is at
	// its limit are never chosen: a claim whose candidate budget is smaller than their number still
	// reaches the claimable work of another domain, although that work is younger.
	[Fact]
	public async Task DomainsAtTheirLimitDoNotStarveAClaimableDomain()
	{
		string[] blocked = Enumerable.Range( 1, 3 ).Select( index => $"{_domain}-blocked-{index}" ).ToArray();

		foreach( string domain in blocked )
		{
			await _administration.SetDomainSettingsAsync( new DomainSettings { Domain = domain, MaximumInstances = 1 } );
			await InsertScheduleAsync( Now.AddHours( -5 ), allowMultipleInstances: true, domain: domain );
		}

		// One run in each blocked domain; each first claim created a due next occurrence that the limit holds.
		ClaimedJob?[] running = { await ClaimAsync( 1 ), await ClaimAsync( 2 ), await ClaimAsync( 3 ) };

		Assert.Equal( blocked.OrderBy( domain => domain ), running.Select( job => job!.Context.Domain ).OrderBy( domain => domain ) );

		string claimable = await InsertScheduleAsync( Now.AddHours( -1 ), allowMultipleInstances: false );

		ExecutionCoordinator narrow = new(
				new SequentialIdGenerator( "narrow-run" ), _scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { LeaseDuration = TimeSpan.FromDays( 1 ), ClaimCandidates = 2 },
				new TimeProviderClock( _clock ), NullLogger<ExecutionCoordinator>.Instance );

		ClaimedJob? job = await narrow.ClaimDueJobAsync( Claimant, 4, _jobType, null );

		Assert.Equal( claimable, job?.Context.Schedule );
	}

	// A retry of an occurrence whose first claim moved the chain on does not move it again.
	[Fact]
	public async Task ARetryAfterAFirstClaimDoesNotAdvanceTheChainAgain()
	{
		DateTime first = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true, MisfireHandlings.FireOnce );

		ClaimedJob job = ( await ClaimAsync( 1 ) )!;

		await _coordinator.ReportCompletionAsync(
				job.Context.Run, Claimant, 1, RunResults.Failed, new JobOutcome { Successful = false } );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		ClaimedJob retry = ( await ClaimAsync( 1 ) )!;

		Assert.Equal( RunTriggers.Retry, retry.Context.Trigger );
		Assert.Equal( job.Context.Occurrence, retry.Context.Occurrence );
		Assert.Equal(
				new[] { first, first.AddHours( 1 ) },
				( await GetLiveAsync( schedule ) ).Select( occurrence => occurrence.ScheduledFor ) );
	}

	// A claim after a release on shutdown is a RETRY: the chain, moved on at the first claim, stays.
	[Fact]
	public async Task AClaimAfterAReleaseDoesNotAdvanceTheChainAgain()
	{
		DateTime first = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true, MisfireHandlings.FireOnce );

		ClaimedJob job = ( await ClaimAsync( 1 ) )!;

		Assert.True( await _coordinator.AbandonClaimAsync( job.Context.Run, Claimant, 1 ) );

		ClaimedJob again = ( await ClaimAsync( 1 ) )!;

		Assert.Equal( RunTriggers.Retry, again.Context.Trigger );
		Assert.Equal( job.Context.Occurrence, again.Context.Occurrence );
		Assert.Equal(
				new[] { first, first.AddHours( 1 ) },
				( await GetLiveAsync( schedule ) ).Select( occurrence => occurrence.ScheduledFor ) );
	}

	// A misfire SKIP with the flag on concludes the late occurrence and continues after now, once.
	[Fact]
	public async Task AMisfireSkipWithTheFlagOnContinuesAfterNow()
	{
		string schedule = await InsertScheduleAsync( Now.AddHours( -1 ).AddSeconds( -30 ), allowMultipleInstances: true,
													MisfireHandlings.Skip );

		Assert.Null( await ClaimAsync( 1 ) );

		Assert.Equal( OccurrenceStatuses.Skipped, ( await GetOccurrenceAsync( $"{schedule}-first" ) ).Status );

		OccurrenceInfo next = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( OccurrenceStatuses.Pending, next.Status );
		Assert.True( next.ScheduledFor > Now );
	}

	// Disable then enable with the flag on: the cancelled run runs on, the cancelled next occurrence is
	// revived and may start beside it, and its first claim moves the chain on.
	[Fact]
	public async Task DisableThenEnableWithTheFlagOnRestoresTheChain()
	{
		DateTime first = Now.AddSeconds( -1 );
		string schedule = await InsertScheduleAsync( first, allowMultipleInstances: true, MisfireHandlings.FireOnce );

		ClaimedJob running = ( await ClaimAsync( 1 ) )!;

		await _scheduler.DisableAsync( schedule );

		// The run finishes as CANCELLING; the next occurrence, created at its first claim, is CANCELLED.
		OccurrenceInfo cancelling = Assert.Single( await GetLiveAsync( schedule ) );

		Assert.Equal( running.Context.Occurrence, cancelling.Identifier );
		Assert.Equal( OccurrenceStatuses.Cancelling, cancelling.Status );

		await _scheduler.EnableAsync( schedule );

		OccurrenceInfo[] live = await GetLiveAsync( schedule );

		Assert.Equal( new[] { first, first.AddHours( 1 ) }, live.Select( occurrence => occurrence.ScheduledFor ) );
		Assert.Equal(
				new[] { OccurrenceStatuses.InProgress, OccurrenceStatuses.Pending },
				live.Select( occurrence => occurrence.Status ) );

		_clock.Advance( TimeSpan.FromHours( 1 ) );

		Assert.Equal( first.AddHours( 1 ), ( await ClaimAsync( 2 ) )!.Context.ScheduledFor );
		Assert.Contains( await GetLiveAsync( schedule ), occurrence => occurrence.ScheduledFor == first.AddHours( 2 ) );
	}
}

public sealed class SqliteMultipleInstancesTests
	: MultipleInstancesTests<SqliteScheduleDatabaseFixture>, IClassFixture<SqliteScheduleDatabaseFixture>
{
	public SqliteMultipleInstancesTests( SqliteScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}
}

[Trait( "Category", "Postgres" )]
public sealed class PostgresMultipleInstancesTests
	: MultipleInstancesTests<PostgresScheduleDatabaseFixture>, IClassFixture<PostgresScheduleDatabaseFixture>
{
	public PostgresMultipleInstancesTests( PostgresScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}
}
