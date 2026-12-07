using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pug.Application.Security;
using Pug.Effable;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

// Claims partitioned by domain (issue #54) against a real schedule store of each provider: dedicated
// claims, the shared claims' rotation and its cursor per job type, concurrent shared claims spreading
// over the domains, exclusions (of every job type, of one job type, and a worker's own held work in an
// excluded domain), grants qualified by domain (a skipped domain logged once, a claimant granted no
// domain, and renew, release and report checked in the run's domain).
//
// The database is shared by the class, so each test claims within job types of its own (a shared
// claim filtered by them sees no other test's work) and in domains of its own, named by a prefix
// unique to the test and a suffix that fixes their ordinal order (-a, -b, -c…). Each test creates its
// own coordinators, so its rotation starts afresh. Time is the test's own clock (a TimeProviderClock).
public abstract class DomainPartitionedClaimsTests<TScheduleDatabase>
	where TScheduleDatabase : class, IScheduleDatabaseFixture
{
	private const string Owner = "owner-1";
	private const string Claimant = "worker-1";

	private readonly string _jobType = $"test-{Guid.NewGuid():N}";
	private readonly string _otherJobType;
	private readonly string _domains = $"tenant-{Guid.NewGuid():N}";

	private readonly TScheduleDatabase _scheduleDatabase;

	// Whole milliseconds: Postgres keeps microseconds, so stored times then compare exactly.
	private readonly ManualTimeProvider _clock = new( DateTime.UnixEpoch.AddMilliseconds(
			Math.Floor( ( DateTime.UtcNow - DateTime.UnixEpoch ).TotalMilliseconds ) ) );

	private readonly SchedulingAdministration _administration;

	protected DomainPartitionedClaimsTests( TScheduleDatabase scheduleDatabase )
	{
		_scheduleDatabase = scheduleDatabase;
		_otherJobType = $"{_jobType}-other";

		_administration = new SchedulingAdministration(
				_scheduleDatabase.ApplicationData, SecurityManagerFactory.CreateAlwaysAuthorized( "administrator-1" ),
				new TimeProviderClock( _clock ) );
	}

	private DateTime Now => _clock.GetUtcNow().UtcDateTime;

	// Bounds a wait the test expects to end: it only turns a hang into a failure.
	private static readonly TimeSpan NoWaitBound = TimeSpan.FromSeconds( 5 );

	// How long a claim that must wait is observed still waiting before its holder is released.
	private static readonly TimeSpan ObservedWait = TimeSpan.FromMilliseconds( 300 );

	// The test's domain with the given suffix; suffixes order the domains ordinally (-a before -b).
	private string Domain( string suffix ) => $"{_domains}-{suffix}";

	private ExecutionCoordinator CreateCoordinator( ISecurityManager? securityManager = null,
													ILogger<ExecutionCoordinator>? logger = null,
													ExecutionCoordinatorOptions? options = null,
													int missingGrantLogCapacity = ExecutionCoordinator.MissingGrantLogCapacity ) =>
		new(
				new SequentialIdGenerator( $"run-{Guid.NewGuid():N}" ),
				_scheduleDatabase.ApplicationData,
				securityManager ?? SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				options ?? new ExecutionCoordinatorOptions(),
				new TimeProviderClock( _clock ),
				logger ?? NullLogger<ExecutionCoordinator>.Instance,
				missingGrantLogCapacity );

	// A security manager granting the claimant every coordinator operation in the domains granted
	// says, and nothing else; it records every qualifier it was asked about.
	private static ISecurityManager GrantingIn( Func<string?, bool> granted, List<NounQualifier>? asked = null ) =>
		SecurityManagerFactory.CreateContextual(
				() => Claimant,
				( _, _, resource ) =>
				{
					// Concurrent claims may ask at once.
					if( asked is not null )
						lock( asked )
							asked.Add( resource );

					return resource.Type == SecurityObjectTypes.ExecutionCoordinator && resource.Identifier == Claimant &&
							granted( resource.Domain );
				} );

	// Inserts an hourly schedule in the domain and its first occurrence, PENDING and due at scheduledFor,
	// never claimed, followed by dueOccurrences - 1 more like it, one minute apart (as a RUN_ALL resume
	// inserts the times a pause missed). Returns the schedule's identifier.
	private async Task<string> InsertScheduleAsync( string domain, DateTime scheduledFor, string? jobType = null,
													int dueOccurrences = 1, string misfireHandling = MisfireHandlings.FireOnce )
	{
		ScheduleInfo schedule = new()
		{
			Identifier = $"schedule-{Guid.NewGuid():N}",
			Owner = new Reference { Type = "USER", Identifier = Owner },
			Definition = new ScheduleDefinition
			{
				Domain = domain,
				Name = "Partitioned claims test schedule",
				JobType = jobType ?? _jobType,
				Recurrence = new Recurrence { Interval = TimeSpan.FromHours( 1 ), TimeZone = "Etc/UTC" },
				MisfirePolicy = new MisfirePolicy { Handling = misfireHandling, Threshold = TimeSpan.FromHours( 1 ) },
				RetryPolicy = new RetryPolicy { MaximumAttempts = 3, Backoff = TimeSpan.FromMinutes( 1 ) },
				Timeout = TimeSpan.FromMinutes( 10 )
			},
			State = new ScheduleState { Enabled = true, Paused = false },
			Registration = new ActionContext<Reference>
			{
				Actor = new Reference { Type = "USER", Identifier = Owner }, Timestamp = Now
			}
		};

		OccurrenceInfo[] occurrences =
			Enumerable.Range( 0, dueOccurrences )
					.Select(
							index => OccurrenceRules.New(
									schedule.Identifier, schedule.Definition,
									index == 0 ? $"{schedule.Identifier}-first" : $"{schedule.Identifier}-{index}",
									scheduledFor.AddMinutes( index ), RunTriggers.Schedule, OccurrenceStatuses.Pending, Now ) )
					.ToArray();

		await _scheduleDatabase.ApplicationData.WriteAsync(
				async ( session, context ) =>
				{
					await session.InsertAsync( context.schedule );

					foreach( OccurrenceInfo occurrence in context.occurrences )
						await session.InsertOccurrenceAsync( occurrence );
				},
				new { schedule, occurrences } );

		return schedule.Identifier;
	}

	private async Task<OccurrenceInfo> GetOccurrenceAsync( string identifier ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetOccurrenceAsync( context ), identifier ) )!;

	private async Task<ScheduleRun> GetRunAsync( string run ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync( ( session, context ) => session.GetRunAsync( context ), run ) )!;

	// == Dedicated claims ==

	// A dedicated claim takes work of its domain only: not the older work of another domain, and
	// nothing when its own domain has none.
	[Fact]
	public async Task ADedicatedClaimTakesOnlyItsDomain()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		string older = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -10 ) );
		string newer = await InsertScheduleAsync( Domain( "b" ), Now.AddSeconds( -1 ) );

		Assert.Equal( newer, ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, Domain( "b" ) ) )?.Context.Schedule );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, Domain( "b" ) ) );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, Domain( "c" ) ) );
		Assert.Equal( older, ( await coordinator.ClaimDueJobAsync( Claimant, 4, _jobType, Domain( "a" ) ) )?.Context.Schedule );
	}

	[Fact]
	public async Task ABlankDomainIsRefused()
	{
		ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
				() => CreateCoordinator().ClaimDueJobAsync( Claimant, 1, _jobType, " " ) );

		Assert.Equal( "domain", exception.ParamName );
	}

	// == The rotation ==

	// Successive shared claims take the domains in turn, whatever their backlogs and due times: the
	// domain with the oldest and largest backlog (a) does not hold every claim, and once a domain has no
	// work left the rotation wraps round the others.
	[Fact]
	public async Task SharedClaimsTakeTheDomainsInTurn()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		for( int backlog = 0; backlog < 3; backlog++ )
			await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -30 + backlog ) );

		for( int backlog = 0; backlog < 2; backlog++ )
			await InsertScheduleAsync( Domain( "b" ), Now.AddMinutes( -10 + backlog ) );

		await InsertScheduleAsync( Domain( "c" ), Now.AddSeconds( -1 ) );

		List<string> served = new();

		// Each claim by a worker of its own: a worker's next claim would re-take its own occurrence.
		for( int worker = 1; worker <= 6; worker++ )
			served.Add( ( await coordinator.ClaimDueJobAsync( Claimant, worker, _jobType, null ) )!.Context.Domain );

		Assert.Equal( new[] { "a", "b", "c", "a", "b", "a" }.Select( Domain ), served );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 7, _jobType, null ) );
	}

	// One cursor per job-type filter: one group's claims do not move another group's rotation.
	[Fact]
	public async Task EachJobTypeHasARotationOfItsOwn()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		foreach( string domain in new[] { Domain( "a" ), Domain( "b" ) } )
		{
			await InsertScheduleAsync( domain, Now.AddMinutes( -1 ) );
			await InsertScheduleAsync( domain, Now.AddMinutes( -1 ), _otherJobType );
		}

		Assert.Equal( Domain( "a" ), ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )?.Context.Domain );
		Assert.Equal( Domain( "a" ), ( await coordinator.ClaimDueJobAsync( Claimant, 2, _otherJobType, null ) )?.Context.Domain );
		Assert.Equal( Domain( "b" ), ( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, null ) )?.Context.Domain );
		Assert.Equal( Domain( "b" ), ( await coordinator.ClaimDueJobAsync( Claimant, 4, _otherJobType, null ) )?.Context.Domain );
	}

	// A dedicated claim neither reads nor moves the shared rotation.
	[Fact]
	public async Task ADedicatedClaimDoesNotMoveTheRotation()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		foreach( string domain in new[] { Domain( "a" ), Domain( "a" ), Domain( "b" ) } )
			await InsertScheduleAsync( domain, Now.AddMinutes( -1 ) );

		Assert.Equal( Domain( "a" ), ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, Domain( "a" ) ) )?.Context.Domain );
		Assert.Equal( Domain( "a" ), ( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) )?.Context.Domain );
		Assert.Equal( Domain( "b" ), ( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, null ) )?.Context.Domain );
	}

	// As many concurrent shared claims as domains with one due occurrence each: every claim gets a job
	// (none returns empty while work is due, issue #26), because the cursor offers each claim a
	// different domain first. The claims run concurrently, but the outcome asserted does not depend on
	// their interleaving: a claim's first domain is one no other claim is offered first, so it is never
	// taken from under it.
	[Fact]
	public async Task ConcurrentSharedClaimsSpreadOverTheDomains()
	{
		const int Domains = 6;

		ExecutionCoordinator coordinator = CreateCoordinator();

		for( int domain = 0; domain < Domains; domain++ )
			await InsertScheduleAsync( Domain( ( (char)( 'a' + domain ) ).ToString() ), Now.AddMinutes( -1 ) );

		ClaimedJob?[] jobs = await Task.WhenAll(
				Enumerable.Range( 1, Domains )
						.Select( worker => Task.Run( () => coordinator.ClaimDueJobAsync( Claimant, worker, _jobType, null ) ) ) );

		Assert.All( jobs, Assert.NotNull );
		Assert.Equal( Domains, jobs.Select( job => job!.Context.Domain ).Distinct().Count() );
	}

	// #26: a shared claim reaches the next domain past a held schedule that fills the first. Domain a's
	// due work is one single-instance schedule with three due occurrences, more than the claim may
	// examine (ClaimCandidates = 2), and a peer's claim holds the schedule's row while it starts the
	// earliest. The shared claim, offered a first, finds no candidate there whose schedule row is free,
	// so its last resort in a waits for the peer's unit; it then finds the occurrence taken (the others
	// wait for it, one instance at a time), and claims b's work. On SQLite the claim waits for the
	// holder's whole unit in any case, with the same outcome.
	[Fact]
	public async Task ASharedClaimReachesTheNextDomainPastAHeldScheduleFillingTheFirst()
	{
		ExecutionCoordinator coordinator = CreateCoordinator( options: new ExecutionCoordinatorOptions { ClaimCandidates = 2 } );

		string held = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -10 ), dueOccurrences: 3 );
		string next = await InsertScheduleAsync( Domain( "b" ), Now.AddMinutes( -1 ) );

		(Task unit, TaskCompletionSource release) = await RowHolder.HoldAsync(
				_scheduleDatabase.ApplicationData,
				async session =>
				{
					await session.GetScheduleAsync( held, RowLock.Wait );
					await RowHolder.StartAsPeerAsync(
							session, $"{held}-first", Now, new ExecutionCoordinatorOptions().LeaseDuration );
				},
				NoWaitBound );

		Task<ClaimedJob?> claim;

		try
		{
			// Off the test's thread: SQLite's BEGIN IMMEDIATE waits for the write lock synchronously.
			claim = Task.Run( () => coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );

			// On Postgres a unit is seen waiting for the schedule's row (SQLite cannot show it).
			await _scheduleDatabase.WaitUntilAUnitWaitsForALockAsync( NoWaitBound );

			await Task.Delay( ObservedWait );

			Assert.False( claim.IsCompleted, "The claim should wait for the holder's unit." );
		}
		finally
		{
			release.TrySetResult();
		}

		await unit;

		Assert.Equal( next, ( await claim.WaitAsync( NoWaitBound ) )?.Context.Schedule );
		Assert.Equal( "peer/1", ( await GetOccurrenceAsync( $"{held}-first" ) ).Lease?.ClaimedBy );
	}

	// #26: a shared claim that reaches its misfire SKIP limit in one domain goes on to the next. Domain a
	// holds 20 late occurrences, one per schedule, each past its SKIP misfire threshold (1 hour); domain b
	// holds one due occurrence. The claim, offered a first, skips 15 there (MaximumMisfireSkipsPerClaim),
	// ends its turn in a, and claims b's occurrence; a keeps 5 PENDING.
	[Fact]
	public async Task ASharedClaimMovesOnFromADomainAtTheSkipLimit()
	{
		ExecutionCoordinator coordinator = CreateCoordinator(
				options: new ExecutionCoordinatorOptions { MaximumMisfireSkipsPerClaim = 15 } );

		List<string> late = new();

		for( int index = 0; index < 20; index++ )
			late.Add( await InsertScheduleAsync(
					Domain( "a" ), Now.AddHours( -2 ).AddSeconds( index ), misfireHandling: MisfireHandlings.Skip ) );

		string next = await InsertScheduleAsync( Domain( "b" ), Now.AddMinutes( -1 ) );

		Assert.Equal( next, ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )?.Context.Schedule );

		OccurrenceInfo[] heads = await Task.WhenAll( late.Select( schedule => GetOccurrenceAsync( $"{schedule}-first" ) ) );

		Assert.Equal( 15, heads.Count( head => head.Status == OccurrenceStatuses.Skipped ) );
		Assert.Equal( 5, heads.Count( head => head.Status == OccurrenceStatuses.Pending ) );
	}

	// == Exclusions ==

	// Excluded work is left to the domain's dedicated claims: shared claims take other domains' work,
	// then return nothing although the excluded domain has work due.
	[Fact]
	public async Task ExcludedWorkIsLeftToTheDomainsDedicatedClaims()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		string excluded = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -10 ) );
		string served = await InsertScheduleAsync( Domain( "b" ), Now.AddSeconds( -1 ) );

		await _administration.AddDomainExclusionAsync( Domain( "a" ), null );

		Assert.Equal( served, ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )?.Context.Schedule );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );
		Assert.Equal( excluded, ( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, Domain( "a" ) ) )?.Context.Schedule );
	}

	// An exclusion of one job type leaves the domain's other job types to shared claims.
	[Fact]
	public async Task AnExclusionOfOneJobTypeLeavesTheOthers()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		string ofExcludedType = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -10 ) );
		string ofOtherType = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -10 ), _otherJobType );

		await _administration.AddDomainExclusionAsync( Domain( "a" ), _jobType );

		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
		Assert.Equal( ofOtherType, ( await coordinator.ClaimDueJobAsync( Claimant, 2, _otherJobType, null ) )?.Context.Schedule );
		Assert.Equal(
				ofExcludedType, ( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, Domain( "a" ) ) )?.Context.Schedule );

		// Removed, the exclusion no longer holds shared claims back.
		await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -1 ) );
		await _administration.RemoveDomainExclusionAsync( Domain( "a" ), _jobType );

		Assert.NotNull( await coordinator.ClaimDueJobAsync( Claimant, 4, _jobType, null ) );
	}

	// A shared worker re-takes its own held occurrence in an excluded domain (it may hold an unrecorded
	// success of it to replay, D29); a lapsed claim there is left to the domain's dedicated claims.
	[Fact]
	public async Task AWorkerReTakesItsOwnOccurrenceInAnExcludedDomain()
	{
		ExecutionCoordinator coordinator = CreateCoordinator();

		string schedule = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -1 ) );

		ClaimedJob first = ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )!;

		await _administration.AddDomainExclusionAsync( Domain( "a" ), null );

		ClaimedJob? retaken = await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null );

		Assert.Equal( first.Context.Occurrence, retaken?.Context.Occurrence );
		Assert.Equal( 2, retaken!.Context.Attempt );
		Assert.Equal( RunTriggers.Retry, retaken.Context.Trigger );
		Assert.Equal( RunResults.Aborted, ( await GetRunAsync( first.Context.Run ) ).Result );

		// Lapsed: another shared worker leaves it alone; the domain's dedicated claim puts it back and
		// claims it.
		_clock.Advance( new ExecutionCoordinatorOptions().LeaseDuration + TimeSpan.FromSeconds( 1 ) );

		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );
		Assert.Equal( OccurrenceStatuses.InProgress, ( await GetOccurrenceAsync( first.Context.Occurrence ) ).Status );

		ClaimedJob? dedicated = await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, Domain( "a" ) );

		Assert.Equal( schedule, dedicated?.Context.Schedule );
		Assert.Equal( 3, dedicated!.Context.Attempt );
	}

	// == Grants ==

	// A shared claim skips a domain its claimant is not granted (the domain misses its turn) and takes
	// another's work. The missing grant is logged at Error once per claimant and domain, then at Debug,
	// and at Information once the grant appears.
	[Fact]
	public async Task AnUngrantedDomainIsSkippedAndLoggedOnce()
	{
		bool aGranted = false;
		List<NounQualifier> asked = new();
		RecordingLogger<ExecutionCoordinator> logger = new();

		ExecutionCoordinator coordinator =
			CreateCoordinator( GrantingIn( domain => domain != Domain( "a" ) || aGranted, asked ), logger );

		for( int backlog = 0; backlog < 2; backlog++ )
		{
			await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -10 ) );
			await InsertScheduleAsync( Domain( "b" ), Now.AddMinutes( -1 ) );
		}

		// The rotation offers a first (skipped), then b; the next claim is offered a again (the cursor
		// moved past the skipped domain to b, then wraps), and skips it again.
		Assert.Equal( Domain( "b" ), ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )?.Context.Domain );
		Assert.Equal( Domain( "b" ), ( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) )?.Context.Domain );

		Assert.Single( logger.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains( Domain( "a" ) ) );
		Assert.Contains( logger.Entries, entry => entry.Level == LogLevel.Debug && entry.Message.Contains( Domain( "a" ) ) );

		// Each check is qualified by the domain and the claimant.
		Assert.Contains(
				asked,
				qualifier => qualifier.Domain == Domain( "a" ) && qualifier.Type == SecurityObjectTypes.ExecutionCoordinator &&
							qualifier.Identifier == Claimant );

		aGranted = true;

		Assert.Equal( Domain( "a" ), ( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, null ) )?.Context.Domain );
		Assert.Single( logger.Entries, entry => entry.Level == LogLevel.Error && entry.Message.Contains( Domain( "a" ) ) );
		Assert.Contains( logger.Entries, entry => entry.Level == LogLevel.Information && entry.Message.Contains( "now granted" ) );
	}

	// A shared claim is never refused for missing grants (user decision): a claimant granted no domain
	// with work gets no job, claims nothing, and shows only through the missing-grant Errors. A dedicated
	// claim without its domain's grant is refused.
	[Fact]
	public async Task ASharedClaimantGrantedNoDomainGetsNoJobAndADedicatedOneIsRefused()
	{
		RecordingLogger<ExecutionCoordinator> logger = new();
		ExecutionCoordinator coordinator = CreateCoordinator( GrantingIn( _ => false ), logger );

		string a = await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -1 ) );
		await InsertScheduleAsync( Domain( "b" ), Now.AddMinutes( -1 ) );

		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
		Assert.Equal( 2, logger.Entries.Count( entry => entry.Level == LogLevel.Error ) );

		await Assert.ThrowsAsync<NotAuthorized>( () => coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, Domain( "a" ) ) );

		Assert.Equal( OccurrenceStatuses.Pending, ( await GetOccurrenceAsync( $"{a}-first" ) ).Status );
	}

	// The missing-grant log is capped (a remote caller names its claimant, so it could otherwise grow it
	// without bound): past the cap, one Error says further missing grants go to Debug, and a grant that
	// appears makes room again.
	[Fact]
	public async Task TheMissingGrantLogIsCapped()
	{
		bool aGranted = false;
		RecordingLogger<ExecutionCoordinator> logger = new();

		ExecutionCoordinator coordinator = CreateCoordinator(
				GrantingIn( domain => domain == Domain( "a" ) && aGranted ), logger, missingGrantLogCapacity: 2 );

		foreach( string suffix in new[] { "a", "b", "c", "d" } )
			await InsertScheduleAsync( Domain( suffix ), Now.AddMinutes( -1 ) );

		IEnumerable<string> Errors() =>
			logger.Entries.Where( entry => entry.Level == LogLevel.Error ).Select( entry => entry.Message );

		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) );

		// Two pairs logged (a and b, in the rotation's order), then the cap's one Error; c and d at Debug.
		Assert.Equal( 3, Errors().Count() );
		Assert.Single( Errors(), message => message.Contains( "Debug only" ) );
		Assert.DoesNotContain( Errors(), message => message.Contains( Domain( "c" ) ) || message.Contains( Domain( "d" ) ) );
		Assert.Contains( logger.Entries, entry => entry.Level == LogLevel.Debug && entry.Message.Contains( Domain( "d" ) ) );

		aGranted = true;

		Assert.Equal( Domain( "a" ), ( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, null ) )?.Context.Domain );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 4, _jobType, null ) );

		// a's entry was removed, so c (the next pair met) is logged at Error, and the log is full again.
		Assert.Contains( Errors(), message => message.Contains( Domain( "c" ) ) );
		Assert.Equal( 2, Errors().Count( message => message.Contains( "Debug only" ) ) );
	}

	// == Windows of the rotation ==

	// More domains with due work than one window holds (ClaimCandidates = 2), with domains holding only
	// future work between them: a and c, due but not granted, fill the first window; the claim reads the
	// next window and claims e's work. With the cursor then at e, the last domain, new work in b is
	// reached by wrapping round to the first domain.
	[Fact]
	public async Task ASharedClaimReachesWorkBeyondTheFirstWindow()
	{
		ExecutionCoordinator coordinator = CreateCoordinator(
				GrantingIn( domain => domain == Domain( "b" ) || domain == Domain( "e" ) ),
				options: new ExecutionCoordinatorOptions { ClaimCandidates = 2 } );

		await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -1 ) );
		await InsertScheduleAsync( Domain( "b" ), Now.AddHours( 1 ) );
		await InsertScheduleAsync( Domain( "c" ), Now.AddMinutes( -1 ) );
		await InsertScheduleAsync( Domain( "d" ), Now.AddHours( 1 ) );
		string e = await InsertScheduleAsync( Domain( "e" ), Now.AddMinutes( -1 ) );

		Assert.Equal( e, ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )?.Context.Schedule );

		string b = await InsertScheduleAsync( Domain( "b" ), Now.AddMinutes( -1 ) );

		Assert.Equal( b, ( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) )?.Context.Schedule );
		Assert.Null( await coordinator.ClaimDueJobAsync( Claimant, 3, _jobType, null ) );
	}

	// Renewal, release and report are checked in the run's domain: a claimant granted elsewhere only is
	// refused, and nothing changes; granted in the run's domain, it renews and reports. A run that does
	// not exist has no domain and answers as before: not held, or unknown.
	[Fact]
	public async Task RenewReleaseAndReportNeedTheRunsDomainGrant()
	{
		await InsertScheduleAsync( Domain( "a" ), Now.AddMinutes( -1 ) );

		ClaimedJob job = ( await CreateCoordinator().ClaimDueJobAsync( Claimant, 1, _jobType, Domain( "a" ) ) )!;
		string run = job.Context.Run;

		ExecutionCoordinator elsewhere = CreateCoordinator( GrantingIn( domain => domain == Domain( "b" ) ) );

		await Assert.ThrowsAsync<NotAuthorized>( () => elsewhere.RenewClaimAsync( run, Claimant, 1 ) );
		await Assert.ThrowsAsync<NotAuthorized>( () => elsewhere.AbandonClaimAsync( run, Claimant, 1 ) );
		await Assert.ThrowsAsync<NotAuthorized>(
				() => elsewhere.ReportCompletionAsync( run, Claimant, 1, RunResults.Succeeded, new JobOutcome { Successful = true } ) );

		Assert.Equal( OccurrenceStatuses.InProgress, ( await GetOccurrenceAsync( job.Context.Occurrence ) ).Status );
		Assert.Null( ( await GetRunAsync( run ) ).Finished );

		List<NounQualifier> asked = new();
		ExecutionCoordinator granted = CreateCoordinator( GrantingIn( domain => domain == Domain( "a" ), asked ) );

		Assert.True( await granted.RenewClaimAsync( run, Claimant, 1 ) );

		await granted.ReportCompletionAsync( run, Claimant, 1, RunResults.Succeeded, new JobOutcome { Successful = true } );

		Assert.Equal( RunResults.Succeeded, ( await GetRunAsync( run ) ).Result );
		Assert.All( asked, qualifier => Assert.Equal( Domain( "a" ), qualifier.Domain ) );

		ExecutionCoordinator nowhere = CreateCoordinator( GrantingIn( _ => false ) );

		Assert.False( await nowhere.RenewClaimAsync( "no-such-run", Claimant, 1 ) );
		Assert.False( await nowhere.AbandonClaimAsync( "no-such-run", Claimant, 1 ) );
		await Assert.ThrowsAsync<UnknownRunException>(
				() => nowhere.ReportCompletionAsync(
						"no-such-run", Claimant, 1, RunResults.Succeeded, new JobOutcome { Successful = true } ) );
	}
}

public sealed class SqliteDomainPartitionedClaimsTests
	: DomainPartitionedClaimsTests<SqliteScheduleDatabaseFixture>, IClassFixture<SqliteScheduleDatabaseFixture>
{
	public SqliteDomainPartitionedClaimsTests( SqliteScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}
}

[Trait( "Category", "Postgres" )]
public sealed class PostgresDomainPartitionedClaimsTests
	: DomainPartitionedClaimsTests<PostgresScheduleDatabaseFixture>, IClassFixture<PostgresScheduleDatabaseFixture>
{
	public PostgresDomainPartitionedClaimsTests( PostgresScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}
}
