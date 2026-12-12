using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pug.Effable;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

// Retention (IScheduleRetention) against a real schedule store of each provider: ended occurrences
// removed in batches with their runs, what is kept (the chain's latest occurrence, a future cancelled
// one an enable revives, everything live), a resume after retention re-creating no removed time, and
// the removal of deleted schedules.
//
// The retention runs with a batch of 2, so a handful of rows exercises its batching. A sweep covers
// the whole database, which the class shares: each test checks only its own schedules, claimed
// within a job type and a domain of its own. Time is the test's own clock (a TimeProviderClock),
// advanced past the retention periods (30 and 90 days by default).
public abstract class ScheduleRetentionTests<TScheduleDatabase>
	where TScheduleDatabase : class, IScheduleDatabaseFixture
{
	private const string Owner = "owner-1";
	private const string Claimant = "worker-1";

	private static readonly string[] AllStatuses =
	{
		OccurrenceStatuses.Pending, OccurrenceStatuses.Paused, OccurrenceStatuses.InProgress, OccurrenceStatuses.Pausing,
		OccurrenceStatuses.Cancelling, OccurrenceStatuses.Completed, OccurrenceStatuses.Failed, OccurrenceStatuses.Cancelled,
		OccurrenceStatuses.Skipped
	};

	private readonly string _jobType = $"test-{Guid.NewGuid():N}";
	private readonly string _domain = $"tenant-{Guid.NewGuid():N}";

	private readonly TScheduleDatabase _scheduleDatabase;

	// Whole milliseconds: Postgres keeps microseconds, so stored times then compare exactly.
	private readonly ManualTimeProvider _clock = new( DateTime.UnixEpoch.AddMilliseconds(
			Math.Floor( ( DateTime.UtcNow - DateTime.UnixEpoch ).TotalMilliseconds ) ) );

	private readonly ExecutionCoordinator _coordinator;
	private readonly Scheduler _scheduler;
	private readonly ScheduleRetention _retention;
	private readonly RecordingLogger<ScheduleRetention> _retentionLog = new();

	protected ScheduleRetentionTests( TScheduleDatabase scheduleDatabase )
	{
		_scheduleDatabase = scheduleDatabase;

		_coordinator = new ExecutionCoordinator(
				new SequentialIdGenerator( "run" ), _scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ), new ExecutionCoordinatorOptions(),
				new TimeProviderClock( _clock ), NullLogger<ExecutionCoordinator>.Instance );

		_scheduler = new Scheduler(
				new SequentialIdGenerator( "schedule-management" ), _scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Owner ), new FakeJobTypeRegistry( _jobType ),
				new SchedulerOptions(), new TimeProviderClock( _clock ) );

		_retention = new ScheduleRetention(
				_scheduleDatabase.ApplicationData, new ScheduleRetentionOptions(), new TimeProviderClock( _clock ),
				_retentionLog, batchSize: 2 );
	}

	// True when the store locks single rows (Postgres); false when a write unit holds the whole
	// database's write lock instead (SQLite's BEGIN IMMEDIATE), so a held row cannot be told apart from
	// a held database.
	protected abstract bool LocksRows { get; }

	// Bounds a sweep that must not wait for a held row. A sweep that did wait would wait until the
	// holder is released, which the test does only after the bound, so the bound never decides a pass.
	private static readonly TimeSpan NoWaitBound = TimeSpan.FromSeconds( 10 );

	private DateTime Now => _clock.GetUtcNow().UtcDateTime;

	// Inserts a schedule and its first occurrence, PENDING at scheduledFor, never claimed.
	// Inserts a schedule and, unless scheduledFor is null, its first occurrence (identifier
	// "{schedule}-first"), PENDING at scheduledFor, never claimed.
	private async Task<string> InsertScheduleAsync( DateTime? scheduledFor, string misfireHandling = MisfireHandlings.RunAll,
													TimeSpan? interval = null, DateTime? notAfter = null,
													bool allowMultipleInstances = false, bool enabled = true )
	{
		ScheduleInfo schedule = new()
		{
			Identifier = $"schedule-{Guid.NewGuid():N}",
			Owner = new Reference { Type = "USER", Identifier = Owner },
			Definition = new ScheduleDefinition
			{
				Domain = _domain,
				Name = "Retention test schedule",
				JobType = _jobType,
				Recurrence = new Recurrence
				{
					Interval = interval ?? TimeSpan.FromHours( 1 ), TimeZone = "Etc/UTC", NotAfter = notAfter
				},
				MisfirePolicy = new MisfirePolicy { Handling = misfireHandling, Threshold = TimeSpan.FromMinutes( 5 ) },
				RetryPolicy = new RetryPolicy { MaximumAttempts = 3, Backoff = TimeSpan.FromMinutes( 1 ) },
				Timeout = TimeSpan.FromMinutes( 10 ),
				AllowMultipleInstances = allowMultipleInstances
			},
			State = new ScheduleState { Enabled = enabled, Paused = false },
			Registration = new ActionContext<Reference>
			{
				Actor = new Reference { Type = "USER", Identifier = Owner }, Timestamp = Now
			}
		};

		OccurrenceInfo? occurrence =
			scheduledFor is null
				? null
				: OccurrenceRules.New(
						schedule.Identifier, schedule.Definition, $"{schedule.Identifier}-first", scheduledFor.Value,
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

	// Inserts an occurrence of the schedule that ended now in status, as the store would hold it: for
	// arrangements the API reaches only by a long path, or never (each use says why).
	private async Task<string> InsertEndedOccurrenceAsync( string schedule, DateTime scheduledFor, string status,
															string? run = null )
	{
		string identifier = $"{schedule}-{Guid.NewGuid():N}";

		OccurrenceInfo occurrence = new()
		{
			Identifier = identifier,
			Schedule = schedule,
			Domain = _domain,
			JobType = _jobType,
			ScheduledFor = scheduledFor,
			DueAt = scheduledFor,
			Trigger = RunTriggers.Schedule,
			Status = status,
			Attempt = run is null ? 0 : 1,
			Run = run,
			Ended = Now,
			Created = Now
		};

		await _scheduleDatabase.ApplicationData.WriteAsync(
				( session, context ) => session.InsertOccurrenceAsync( context ), occurrence );

		return identifier;
	}

	private async Task<OccurrenceInfo[]> GetOccurrencesAsync( string schedule, IReadOnlyCollection<string>? statuses = null ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetOccurrencesAsync( new[] { context.schedule }, context.statuses ),
				new { schedule, statuses = statuses ?? AllStatuses } ) ).ToArray();

	private async Task<ScheduleRun[]> GetRunsAsync( string schedule ) =>
		( await _scheduleDatabase.ApplicationData.ReadAsync(
				( session, context ) => session.GetRunsAsync( context ), schedule ) ).ToArray();

	private Task<ScheduleInfo?> GetScheduleAsync( string schedule ) =>
		_scheduleDatabase.ApplicationData.ReadAsync( ( session, context ) => session.GetScheduleAsync( context ), schedule );

	private async Task<ClaimedJob> ClaimAsync( string schedule )
	{
		ClaimedJob? job = await _coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null );

		Assert.NotNull( job );
		Assert.Equal( schedule, job.Context.Schedule );

		return job;
	}

	private Task ReportAsync( ClaimedJob job, string result = RunResults.Succeeded ) =>
		_coordinator.ReportCompletionAsync(
				job.Context.Run, Claimant, 1, result, new JobOutcome { Successful = result == RunResults.Succeeded } );

	// Runs the schedule's due occurrences one after another, each to success.
	private async Task RunAsync( string schedule, int occurrences )
	{
		for( int index = 0; index < occurrences; index++ )
			await ReportAsync( await ClaimAsync( schedule ) );
	}

	// Ended occurrences go in batches with their runs, retried ones' runs included; the chain's latest
	// occurrence stays however old, so an enable afterwards continues after it and re-creates no time
	// the schedule already had.
	[Fact]
	public async Task EndedOccurrencesAreRemovedInBatchesWithTheirRunsAndTheLatestIsKept()
	{
		DateTime first = Now.AddHours( -5 );
		string schedule = await InsertScheduleAsync( first );

		// The first occurrence fails once, then succeeds: two runs of one occurrence.
		await ReportAsync( await ClaimAsync( schedule ), RunResults.Failed );
		_clock.Advance( TimeSpan.FromMinutes( 1 ) );
		await RunAsync( schedule, 5 );

		// The schedule's next occurrence, the chain's latest, is cancelled: it ends too.
		await _scheduler.DisableAsync( schedule );

		OccurrenceInfo[] before = await GetOccurrencesAsync( schedule );
		OccurrenceInfo latest = before.Single( occurrence => occurrence.Status == OccurrenceStatuses.Cancelled );

		Assert.Equal( 6, before.Length );
		Assert.All( before, occurrence => Assert.NotNull( occurrence.Ended ) );
		Assert.Equal( 6, ( await GetRunsAsync( schedule ) ).Length );

		// Within the retention period nothing goes.
		_clock.Advance( TimeSpan.FromDays( 29 ) );
		await _retention.RemoveExpiredAsync();

		Assert.Equal( 6, ( await GetOccurrencesAsync( schedule ) ).Length );

		_clock.Advance( TimeSpan.FromDays( 2 ) );
		await _retention.RemoveExpiredAsync();

		Assert.Equal( latest.Identifier, Assert.Single( await GetOccurrencesAsync( schedule ) ).Identifier );
		Assert.Empty( await GetRunsAsync( schedule ) );
		Assert.NotNull( await GetScheduleAsync( schedule ) );

		// The schedule still knows where its chain stands.
		await _scheduler.EnableAsync( schedule );

		OccurrenceInfo next = Assert.Single( await GetOccurrencesAsync( schedule, OccurrenceStatuses.Live ) );

		Assert.True( next.ScheduledFor > Now );
		Assert.Equal( TimeSpan.Zero, TimeSpan.FromTicks( ( next.ScheduledFor - first ).Ticks % TimeSpan.TicksPerHour ) );
	}

	// The chain's latest occurrence is kept although it ended long enough ago to expire, and only because
	// it is the latest: an older occurrence ended later and is not expired. Removed, the latest would let
	// a RUN_ALL resume re-insert its scheduled time and run it again.
	//
	// The arrangement: a multi-instance RUN_ALL schedule whose recurrence ends (NotAfter) at its second
	// occurrence, so nothing follows it and no live occurrence remains. The second occurrence completes
	// at once; the first runs 20 days longer (a lease of 30 days lets it), so it ends later.
	[Fact]
	public async Task AResumeAfterRetentionReCreatesNoRemovedTime()
	{
		DateTime first = Now.AddHours( -2 );
		DateTime second = Now.AddHours( -1 );
		string schedule = await InsertScheduleAsync(
				first, MisfireHandlings.RunAll, notAfter: second, allowMultipleInstances: true );

		ExecutionCoordinator coordinator = new(
				new SequentialIdGenerator( "long-run" ), _scheduleDatabase.ApplicationData,
				SecurityManagerFactory.CreateAlwaysAuthorized( Claimant ),
				new ExecutionCoordinatorOptions { LeaseDuration = TimeSpan.FromDays( 30 ) },
				new TimeProviderClock( _clock ), NullLogger<ExecutionCoordinator>.Instance );

		ClaimedJob early = ( await coordinator.ClaimDueJobAsync( Claimant, 1, _jobType, null ) )!;
		ClaimedJob late = ( await coordinator.ClaimDueJobAsync( Claimant, 2, _jobType, null ) )!;

		Assert.Equal( new[] { first, second }, new[] { early.Context.ScheduledFor, late.Context.ScheduledFor } );

		await coordinator.ReportCompletionAsync(
				late.Context.Run, Claimant, 2, RunResults.Succeeded, new JobOutcome { Successful = true } );

		_clock.Advance( TimeSpan.FromDays( 20 ) );

		await coordinator.ReportCompletionAsync(
				early.Context.Run, Claimant, 1, RunResults.Succeeded, new JobOutcome { Successful = true } );

		await _scheduler.PauseAsync( schedule );

		_clock.Advance( TimeSpan.FromDays( 11 ) );
		await _retention.RemoveExpiredAsync();

		// The second ended 31 days ago, the first 11: only keeping the latest keeps the second.
		Assert.Equal(
				new[] { first, second },
				( await GetOccurrencesAsync( schedule ) ).Select( occurrence => occurrence.ScheduledFor ) );

		// A count, needed had anything been missed after a pause this long; nothing was.
		await _scheduler.ResumeAsync( schedule, 1 );

		OccurrenceInfo[] occurrences = await GetOccurrencesAsync( schedule );

		Assert.Equal( new[] { first, second }, occurrences.Select( occurrence => occurrence.ScheduledFor ) );
		Assert.All( occurrences, occurrence => Assert.Equal( OccurrenceStatuses.Completed, occurrence.Status ) );
	}

	// A future CANCELLED occurrence never claimed is kept however long ago it was cancelled, and only
	// because an enable revives it: it is not the chain's latest. The API keeps such an occurrence as the
	// chain's latest, which would hide the clause under test, so the store is arranged directly: a later,
	// claimed CANCELLED occurrence is the latest. Enable then revives the kept one, its end cleared.
	[Fact]
	public async Task AFutureCancelledOccurrenceIsKeptForAnEnableToRevive()
	{
		string schedule = await InsertScheduleAsync( null, MisfireHandlings.FireOnce, TimeSpan.FromDays( 10 ), enabled: false );

		string revivable = await InsertEndedOccurrenceAsync( schedule, Now.AddDays( 50 ), OccurrenceStatuses.Cancelled );
		string latest = await InsertEndedOccurrenceAsync( schedule, Now.AddDays( 60 ), OccurrenceStatuses.Cancelled, "run-latest" );
		string past = await InsertEndedOccurrenceAsync( schedule, Now.AddDays( -1 ), OccurrenceStatuses.Cancelled );

		_clock.Advance( TimeSpan.FromDays( 31 ) );
		await _retention.RemoveExpiredAsync();

		Assert.Equal(
				new[] { revivable, latest },
				( await GetOccurrencesAsync( schedule ) ).Select( occurrence => occurrence.Identifier ) );
		Assert.DoesNotContain( past, ( await GetOccurrencesAsync( schedule ) ).Select( occurrence => occurrence.Identifier ) );

		await _scheduler.EnableAsync( schedule );

		OccurrenceInfo revived = Assert.Single( await GetOccurrencesAsync( schedule, OccurrenceStatuses.Live ) );

		Assert.Equal( revivable, revived.Identifier );
		Assert.Equal( OccurrenceStatuses.Pending, revived.Status );
		Assert.Null( revived.Ended );
	}

	// A schedule whose only old row is kept (its chain's latest occurrence) is decided on a plain read
	// and never locked: a sweep finishes while another unit holds the schedule's row.
	[Fact]
	public async Task ASweepLocksNoScheduleWithNothingToRemove()
	{
		string schedule = await InsertScheduleAsync( null, enabled: false );
		string latest = await InsertEndedOccurrenceAsync( schedule, Now.AddHours( -1 ), OccurrenceStatuses.Completed, "run-1" );

		_clock.Advance( TimeSpan.FromDays( 31 ) );

		if( LocksRows )
		{
			TaskCompletionSource locked = new( TaskCreationOptions.RunContinuationsAsynchronously );
			TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );

			Task holder = Task.Run(
					() => _scheduleDatabase.ApplicationData.WriteAsync(
							async ( session, context ) =>
							{
								await session.GetScheduleAsync( context, RowLock.Wait );

								locked.SetResult();

								await release.Task;
							},
							schedule ) );

			await Task.WhenAny( locked.Task, holder ).WaitAsync( NoWaitBound );

			try
			{
				await _retention.RemoveExpiredAsync().WaitAsync( NoWaitBound );
			}
			finally
			{
				release.SetResult();
				await holder;
			}
		}
		else
			await _retention.RemoveExpiredAsync();

		Assert.Equal( latest, Assert.Single( await GetOccurrencesAsync( schedule ) ).Identifier );
	}

	// One schedule's failure (here a corrupt row its read cannot parse) is logged at Error with the
	// schedule, and the sweep goes on to remove the other schedules' expired rows.
	[Fact]
	public async Task OneSchedulesFailureDoesNotStopTheSweep()
	{
		string broken = await InsertScheduleAsync( null, enabled: false );
		string brokenOld = await InsertEndedOccurrenceAsync( broken, Now.AddHours( -2 ), OccurrenceStatuses.Completed, "run-1" );
		await InsertEndedOccurrenceAsync( broken, Now.AddHours( -1 ), OccurrenceStatuses.Completed, "run-2" );

		string healthy = await InsertScheduleAsync( null, enabled: false );
		string healthyOld = await InsertEndedOccurrenceAsync( healthy, Now.AddHours( -2 ), OccurrenceStatuses.Completed, "run-3" );
		string healthyLatest = await InsertEndedOccurrenceAsync( healthy, Now.AddHours( -1 ), OccurrenceStatuses.Completed, "run-4" );

		Assert.Equal(
				1,
				await _scheduleDatabase.ExecuteSqlAsync(
						"update occurrence set lastOutcome = '{not json' where identifier = @identifier;",
						new { identifier = brokenOld } ) );

		_clock.Advance( TimeSpan.FromDays( 31 ) );

		try
		{
			await _retention.RemoveExpiredAsync();

			Assert.Equal( healthyLatest, Assert.Single( await GetOccurrencesAsync( healthy ) ).Identifier );
			Assert.DoesNotContain( healthyOld, ( await GetOccurrencesAsync( healthy ) ).Select( occurrence => occurrence.Identifier ) );

			Assert.Contains(
					_retentionLog.Entries,
					entry => entry.Level == LogLevel.Error && entry.Message.Contains( broken ) && entry.Exception is not null );
		}
		finally
		{
			// The corrupt row is still there, untouched: repaired here, so later sweeps of the class's
			// database do not trip on it.
			Assert.Equal(
					1,
					await _scheduleDatabase.ExecuteSqlAsync(
							"update occurrence set lastOutcome = null where identifier = @identifier;",
							new { identifier = brokenOld } ) );
		}
	}

	// A deleted schedule goes, with its occurrences and runs, once its own retention period passed and
	// nothing of it is live; one deleted too recently, or whose run still finishes as CANCELLING, stays.
	[Fact]
	public async Task DeletedSchedulesAreRemovedOnceExpiredWithNothingLive()
	{
		string expired = await InsertScheduleAsync( Now.AddSeconds( -1 ), MisfireHandlings.FireOnce );

		await RunAsync( expired, 1 );
		await _scheduler.DeleteAsync( expired );

		string running = await InsertScheduleAsync( Now.AddSeconds( -1 ), MisfireHandlings.FireOnce );

		await ClaimAsync( running );
		await _scheduler.DeleteAsync( running );

		_clock.Advance( TimeSpan.FromDays( 60 ) );

		string recent = await InsertScheduleAsync( Now.AddSeconds( -1 ), MisfireHandlings.FireOnce );

		await _scheduler.DeleteAsync( recent );

		_clock.Advance( TimeSpan.FromDays( 31 ) );
		await _retention.RemoveExpiredAsync();

		Assert.Null( await GetScheduleAsync( expired ) );
		Assert.Empty( await GetOccurrencesAsync( expired ) );
		Assert.Empty( await GetRunsAsync( expired ) );

		Assert.NotNull( await GetScheduleAsync( running ) );
		Assert.Equal(
				OccurrenceStatuses.Cancelling,
				Assert.Single( await GetOccurrencesAsync( running, OccurrenceStatuses.Live ) ).Status );

		Assert.NotNull( await GetScheduleAsync( recent ) );
	}

	// A sweep stops between its units when cancelled.
	[Fact]
	public async Task ACancelledSweepStops()
	{
		using CancellationTokenSource cancelled = new();

		cancelled.Cancel();

		await Assert.ThrowsAnyAsync<OperationCanceledException>( () => _retention.RemoveExpiredAsync( cancelled.Token ) );
	}
}

public sealed class SqliteScheduleRetentionTests
	: ScheduleRetentionTests<SqliteScheduleDatabaseFixture>, IClassFixture<SqliteScheduleDatabaseFixture>
{
	public SqliteScheduleRetentionTests( SqliteScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}

	protected override bool LocksRows => false;
}

[Trait( "Category", "Postgres" )]
public sealed class PostgresScheduleRetentionTests
	: ScheduleRetentionTests<PostgresScheduleDatabaseFixture>, IClassFixture<PostgresScheduleDatabaseFixture>
{
	public PostgresScheduleRetentionTests( PostgresScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}

	protected override bool LocksRows => true;
}
