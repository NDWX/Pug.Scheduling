using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// The scheduler's rules: DefinitionRules.Update and ManualRunRules.Refusal. Pure functions, no store.
public class ManagementRulesTests
{
	private static readonly ScheduleDefinition Hourly = Schedule().Definition;

	private static readonly ScheduleDefinition EveryTwoHours =
		Hourly with { Recurrence = Hourly.Recurrence with { Interval = TimeSpan.FromHours( 2 ) } };

	// An unchanged recurrence (a payload edit) keeps every occurrence: no interval schedule moves.
	[Fact]
	public void UpdateWithUnchangedRecurrenceKeepsEveryOccurrence()
	{
		OccurrenceInfo future = Pending( Now.AddHours( 1 ) );

		( IReadOnlyList<string> delete, DateTime? create, IReadOnlyList<string> recopy ) =
			DefinitionRules.Update( Schedule(), Hourly with { Payload = "{}" }, new[] { future }, new[] { future }, null, Now );

		Assert.Empty( delete );
		Assert.Null( create );
		Assert.Empty( recopy );
	}

	// A changed recurrence replaces the future occurrence; past, running and retried ones are kept.
	[Fact]
	public void UpdateWithChangedRecurrenceReplacesOnlyTheFutureOccurrence()
	{
		OccurrenceInfo future = Pending( Now.AddHours( 1 ), identifier: "future" );
		OccurrenceInfo backlog = Pending( Now.AddHours( -2 ), identifier: "backlog" );
		OccurrenceInfo retry = Pending( Now.AddHours( -1 ), attempt: 1, dueAt: Now.AddHours( 1 ), identifier: "retry" );
		OccurrenceInfo running = Running( Now.AddHours( -3 ), Holder, Now.AddMinutes( 1 ), identifier: "running" );

		( IReadOnlyList<string> delete, DateTime? create, _ ) =
			DefinitionRules.Update( Schedule(), EveryTwoHours, new[] { future, backlog, retry, running }, new[] { future }, null, Now );

		Assert.Equal( new[] { "future" }, delete );

		// The new interval's grid is anchored at NotBefore (midnight), so now (noon) is on it.
		Assert.Equal( Now, create );
	}

	// A changed recurrence also deletes a future occurrence a disable cancelled (CANCELLED, never
	// claimed): an enable must not revive an occurrence of the old recurrence, and the new one's
	// occurrence at the same time would break the unique (schedule, scheduledFor) key.
	[Fact]
	public void UpdateWithChangedRecurrenceDeletesACancelledFutureOccurrence()
	{
		OccurrenceInfo cancelled = Pending( Now.AddHours( 2 ), identifier: "cancelled" ) with
		{
			Status = OccurrenceStatuses.Cancelled
		};

		( IReadOnlyList<string> delete, DateTime? create, _ ) =
			DefinitionRules.Update(
					Schedule(), EveryTwoHours, Array.Empty<OccurrenceInfo>(), new[] { cancelled }, null, Now );

		Assert.Equal( new[] { "cancelled" }, delete );
		Assert.Equal( Now, create );
	}

	// A changed job type is copied onto the live occurrences that are kept, not onto deleted ones.
	[Fact]
	public void UpdateWithChangedJobTypeRecopiesTheKeptOccurrences()
	{
		OccurrenceInfo future = Pending( Now.AddHours( 1 ), identifier: "future" );
		OccurrenceInfo backlog = Pending( Now.AddHours( -2 ), identifier: "backlog" );

		( _, _, IReadOnlyList<string> recopy ) =
			DefinitionRules.Update( Schedule(), Hourly with { JobType = "other" }, new[] { future, backlog }, new[] { future }, null, Now );

		Assert.Equal( new[] { "future", "backlog" }, recopy );

		( _, _, recopy ) =
			DefinitionRules.Update(
					Schedule(), EveryTwoHours with { JobType = "other" }, new[] { future, backlog }, new[] { future }, null, Now );

		Assert.Equal( new[] { "backlog" }, recopy );
	}

	[Fact]
	public void RunNowIsAcceptedWhileARunIsInProgress()
	{
		Assert.Null(
				ManualRunRules.Refusal( Schedule(), new[] { Running( Now.AddMinutes( -1 ), Holder, Now.AddMinutes( 1 ) ) } ) );
	}

	[Fact]
	public void RunNowIsRefusedWhilePausedOrDisabled()
	{
		Assert.Equal( RunNowRefusals.Paused, ManualRunRules.Refusal( Schedule( paused: true ), Array.Empty<OccurrenceInfo>() ) );
		Assert.Equal( RunNowRefusals.Disabled, ManualRunRules.Refusal( Schedule( enabled: false ), Array.Empty<OccurrenceInfo>() ) );
	}

	// A pending manual occurrence refuses another; a running one (no longer PENDING) does not.
	[Fact]
	public void RunNowIsRefusedWhileAManualOccurrenceIsPending()
	{
		OccurrenceInfo manual = Pending( Now.AddMinutes( -1 ), trigger: RunTriggers.Manual );

		Assert.Equal( RunNowRefusals.ManualPending, ManualRunRules.Refusal( Schedule(), new[] { manual } ) );
		Assert.Null(
				ManualRunRules.Refusal(
						Schedule(),
						new[] { manual with { Status = OccurrenceStatuses.InProgress, Lease = Running( Now, Holder, Now ).Lease } } ) );
	}

	// == Pause, resume, disable, enable, delete ==

	private static readonly TimeSpan Threshold = TimeSpan.FromDays( 7 );

	private static ManagementChange? Resume( ScheduleInfo schedule, OccurrenceInfo[] live, DateTime? latest, int? count = null,
											int maximum = 1000 ) =>
		ManagementRules.Resume( schedule, live, latest, Now, count, Threshold, maximum );

	private static string StatusOf( ManagementChange change, string occurrence ) =>
		change.Transitions.TryGetValue( occurrence, out string? status ) ? status : "unchanged";

	// Pause always pauses: PENDING becomes PAUSED, work kept by a disable included; a run finishes as
	// PAUSING; CANCELLING stays.
	[Theory]
	[InlineData( true )]
	[InlineData( false )]
	public void PausePausesPendingWorkAndLetsRunsFinish( bool enabled )
	{
		OccurrenceInfo pending = Pending( Now.AddMinutes( -1 ), identifier: "pending" );
		OccurrenceInfo running = Running( Now.AddHours( -1 ), Holder, Now.AddMinutes( 1 ), identifier: "running" );
		OccurrenceInfo cancelling = running with { Identifier = "cancelling", Status = OccurrenceStatuses.Cancelling };

		ManagementChange change = ManagementRules.Pause( Schedule( enabled: enabled ), new[] { pending, running, cancelling } )!;

		Assert.Equal( OccurrenceStatuses.Paused, StatusOf( change, "pending" ) );
		Assert.Equal( OccurrenceStatuses.Pausing, StatusOf( change, "running" ) );
		Assert.Equal( "unchanged", StatusOf( change, "cancelling" ) );
		Assert.Empty( change.Creations );
	}

	// Each action changes nothing when its flag is already set, so the schedule's record of it stays.
	[Fact]
	public void ActionsAlreadyInEffectChangeNothing()
	{
		Assert.Null( ManagementRules.Pause( Schedule( paused: true ), Array.Empty<OccurrenceInfo>() ) );
		Assert.Null( Resume( Schedule(), Array.Empty<OccurrenceInfo>(), null ) );
		Assert.Null( ManagementRules.Disable( Schedule( enabled: false ), Array.Empty<OccurrenceInfo>(), false, Now ) );
		Assert.Null( ManagementRules.Enable( Schedule(), Array.Empty<OccurrenceInfo>(), Array.Empty<OccurrenceInfo>(), null, Now ) );
	}

	// FIRE_ONCE and SKIP: resume releases what the pause held and inserts nothing; the claim then
	// applies the misfire policy to the late occurrence.
	[Theory]
	[InlineData( MisfireHandlings.FireOnce )]
	[InlineData( MisfireHandlings.Skip )]
	public void ResumeReleasesWithoutInsertingUnderFireOnceAndSkip( string handling )
	{
		OccurrenceInfo paused = PausedOccurrence( Now.AddDays( -30 ), "paused" );
		OccurrenceInfo pausing = Running( Now.AddDays( -30 ), Holder, Now.AddMinutes( 1 ), identifier: "pausing" ) with
		{
			Status = OccurrenceStatuses.Pausing
		};

		ManagementChange change =
			Resume( PausedSince( Schedule( handling ), Now.AddDays( -30 ) ), new[] { paused, pausing }, paused.ScheduledFor )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "paused" ) );
		Assert.Equal( OccurrenceStatuses.InProgress, StatusOf( change, "pausing" ) );
		Assert.Empty( change.Creations );
	}

	// RUN_ALL: the occurrences missed after the latest one, up to now, are inserted as MISFIRE ones.
	[Fact]
	public void ResumeInsertsTheMissedOccurrencesUnderRunAll()
	{
		OccurrenceInfo head = PausedOccurrence( Now.AddHours( -3 ), "head" );

		ManagementChange change =
			Resume( PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddHours( -3 ) ), new[] { head }, head.ScheduledFor )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "head" ) );
		Assert.Equal(
				new[] { Now.AddHours( -2 ), Now.AddHours( -1 ), Now },
				change.Creations.Select( creation => creation.ScheduledFor ) );
		Assert.All(
				change.Creations,
				creation =>
				{
					Assert.Equal( RunTriggers.Misfire, creation.Trigger );
					Assert.Equal( OccurrenceStatuses.Pending, creation.Status );
				} );
	}

	// Past the long-pause threshold a count is needed: refused without one (400, with the reasons);
	// with one, only that many of the most recent missed occurrences run, and the paused head never
	// claimed is skipped.
	[Fact]
	public void ResumeAfterALongPauseNeedsACount()
	{
		ScheduleInfo schedule = PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddDays( -8 ) );
		OccurrenceInfo head = PausedOccurrence( Now.AddDays( -8 ), "head" );

		ArgumentException refusal =
			Assert.Throws<ArgumentException>( () => Resume( schedule, new[] { head }, head.ScheduledFor ) );

		Assert.Equal( "occurrences", refusal.ParamName );
		Assert.Contains( "8.00:00:00", refusal.Message );
		Assert.Contains( "7.00:00:00", refusal.Message );
		Assert.Contains( "1000", refusal.Message );

		ManagementChange change = Resume( schedule, new[] { head }, head.ScheduledFor, 2 )!;

		Assert.Equal( OccurrenceStatuses.Skipped, StatusOf( change, "head" ) );
		Assert.Equal( "head", Assert.Single( change.Skipped ).Identifier );
		Assert.Equal( new[] { Now.AddHours( -1 ), Now }, change.Creations.Select( creation => creation.ScheduledFor ) );
	}

	// A paused head that was claimed before still runs under a count: its work has started.
	[Fact]
	public void AClaimedHeadStillRunsUnderACount()
	{
		OccurrenceInfo head = PausedOccurrence( Now.AddDays( -8 ), "head", run: "run-1" );

		ManagementChange change = Resume(
				PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddDays( -8 ) ), new[] { head }, head.ScheduledFor, 0 )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "head" ) );
		Assert.Empty( change.Creations );
	}

	// More missed than the cap needs a count too, however short the pause.
	[Fact]
	public void ResumeMissingMoreThanTheCapNeedsACount()
	{
		ScheduleInfo schedule = PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddHours( -3 ) );
		OccurrenceInfo head = PausedOccurrence( Now.AddHours( -3 ), "head" );

		Assert.Throws<ArgumentException>( () => Resume( schedule, new[] { head }, head.ScheduledFor, maximum: 2 ) );
		Assert.Equal( 2, Resume( schedule, new[] { head }, head.ScheduledFor, 2, maximum: 2 )!.Creations.Count );
	}

	[Theory]
	[InlineData( -1 )]
	[InlineData( 1001 )]
	public void ANegativeOrTooLargeCountIsRefused( int count )
	{
		OccurrenceInfo head = PausedOccurrence( Now.AddDays( -8 ), "head" );

		Assert.Throws<ArgumentException>(
				() => Resume(
						PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddDays( -8 ) ), new[] { head }, head.ScheduledFor,
						count ) );
	}

	// A count of 0 skips the head and inserts nothing: the schedule continues after now.
	[Fact]
	public void ACountOfZeroContinuesAfterNow()
	{
		OccurrenceInfo head = PausedOccurrence( Now.AddDays( -8 ), "head" );

		ManagementChange change = Resume(
				PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddDays( -8 ) ), new[] { head }, head.ScheduledFor, 0 )!;

		Assert.Equal( OccurrenceStatuses.Skipped, StatusOf( change, "head" ) );
		Assert.Equal( Now.AddHours( 1 ), Assert.Single( change.Creations ).ScheduledFor );
	}

	// A weekly RUN_ALL schedule at 09:00, paused at pausedAt, whose head is 7 December 2026.
	private static readonly DateTime WeeklyHead = new( 2026, 12, 7, 9, 0, 0, DateTimeKind.Utc );

	private static ScheduleInfo Weekly( DateTime pausedAt )
	{
		ScheduleInfo schedule = Schedule( MisfireHandlings.RunAll );

		return PausedSince(
				schedule with
				{
					Definition = schedule.Definition with
					{
						Recurrence = schedule.Definition.Recurrence with
						{
							Interval = TimeSpan.FromDays( 7 ), NotBefore = WeeklyHead.AddDays( -7 )
						}
					}
				},
				pausedAt );
	}

	// The count covers every missed occurrence, the head included, most recent first. Paused on 6
	// December and resumed on 15 December, 7 and 14 December were missed: a count of 1 runs 14 December
	// only (the head is skipped, recorded as a skipped run), a count of 2 runs both.
	[Fact]
	public void TheCountCoversTheHeadAsTheOldestMissedOccurrence()
	{
		ScheduleInfo schedule = Weekly( new DateTime( 2026, 12, 6, 12, 0, 0, DateTimeKind.Utc ) );
		DateTime resumedAt = new( 2026, 12, 15, 12, 0, 0, DateTimeKind.Utc );
		OccurrenceInfo head = PausedOccurrence( WeeklyHead, "head" );

		ManagementChange one =
			ManagementRules.Resume( schedule, new[] { head }, WeeklyHead, resumedAt, 1, Threshold, 1000 )!;

		Assert.Equal( OccurrenceStatuses.Skipped, StatusOf( one, "head" ) );
		Assert.Equal( "head", Assert.Single( one.Skipped ).Identifier );
		Assert.Equal( WeeklyHead.AddDays( 7 ), Assert.Single( one.Creations ).ScheduledFor );

		ManagementChange two =
			ManagementRules.Resume( schedule, new[] { head }, WeeklyHead, resumedAt, 2, Threshold, 1000 )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( two, "head" ) );
		Assert.Empty( two.Skipped );
		Assert.Equal( WeeklyHead.AddDays( 7 ), Assert.Single( two.Creations ).ScheduledFor );
	}

	// Resumed on 14 December at 08:00, only the head (7 December) was missed: a count is needed (the
	// pause is past the threshold), and a count of 1 runs the head.
	[Fact]
	public void ACountOfOneRunsTheOnlyMissedHead()
	{
		ScheduleInfo schedule = Weekly( new DateTime( 2026, 12, 6, 0, 0, 0, DateTimeKind.Utc ) );
		DateTime resumedAt = new( 2026, 12, 14, 8, 0, 0, DateTimeKind.Utc );
		OccurrenceInfo head = PausedOccurrence( WeeklyHead, "head" );

		Assert.Throws<ArgumentException>(
				() => ManagementRules.Resume( schedule, new[] { head }, WeeklyHead, resumedAt, null, Threshold, 1000 ) );

		ManagementChange change =
			ManagementRules.Resume( schedule, new[] { head }, WeeklyHead, resumedAt, 1, Threshold, 1000 )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "head" ) );
		Assert.Empty( change.Skipped );
		Assert.Empty( change.Creations );
	}

	// A head scheduled after now was never missed: a long pause that missed nothing needs no count, a
	// count given is ignored, and the head is never skipped.
	[Theory]
	[InlineData( null )]
	[InlineData( 0 )]
	[InlineData( 5 )]
	public void AFutureHeadIsNeverSkipped( int? count )
	{
		OccurrenceInfo head = PausedOccurrence( Now.AddMinutes( 30 ), "head" );

		ManagementChange change =
			Resume( PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddDays( -8 ) ), new[] { head }, head.ScheduledFor, count )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "head" ) );
		Assert.Empty( change.Skipped );
		Assert.Empty( change.Creations );
	}

	// A count above the number missed runs every missed occurrence.
	[Fact]
	public void ACountAboveTheNumberMissedRunsThemAll()
	{
		OccurrenceInfo head = PausedOccurrence( Now.AddHours( -3 ), "head" );

		ManagementChange change =
			Resume( PausedSince( Schedule( MisfireHandlings.RunAll ), Now.AddHours( -3 ) ), new[] { head }, head.ScheduledFor, 10 )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "head" ) );
		Assert.Empty( change.Skipped );
		Assert.Equal(
				new[] { Now.AddHours( -2 ), Now.AddHours( -1 ), Now },
				change.Creations.Select( creation => creation.ScheduledFor ) );
	}

	// While disabled, resume only releases what the pause held: no insertion, no count needed.
	[Fact]
	public void ResumeWhileDisabledOnlyReleases()
	{
		OccurrenceInfo kept = PausedOccurrence( Now.AddDays( -8 ), "kept" );

		ManagementChange change = Resume(
				PausedSince( Schedule( MisfireHandlings.RunAll, enabled: false ), Now.AddDays( -8 ) ), new[] { kept },
				kept.ScheduledFor )!;

		Assert.Equal( OccurrenceStatuses.Pending, StatusOf( change, "kept" ) );
		Assert.Empty( change.Creations );
	}

	[Fact]
	public void DisableCancelsPendingWorkAndLetsRunsFinish()
	{
		OccurrenceInfo past = Pending( Now.AddMinutes( -1 ), identifier: "past" );
		OccurrenceInfo future = Pending( Now.AddHours( 1 ), identifier: "future" );
		OccurrenceInfo running = Running( Now.AddHours( -1 ), Holder, Now.AddMinutes( 1 ), identifier: "running" );
		OccurrenceInfo[] live = { past, future, running };

		ManagementChange cancel = ManagementRules.Disable( Schedule(), live, false, Now )!;

		Assert.Equal( OccurrenceStatuses.Cancelled, StatusOf( cancel, "past" ) );
		Assert.Equal( OccurrenceStatuses.Cancelled, StatusOf( cancel, "future" ) );
		Assert.Equal( OccurrenceStatuses.Cancelling, StatusOf( cancel, "running" ) );

		// Keep cancels only what is scheduled after now.
		ManagementChange keep = ManagementRules.Disable( Schedule(), live, true, Now )!;

		Assert.Equal( "unchanged", StatusOf( keep, "past" ) );
		Assert.Equal( OccurrenceStatuses.Cancelled, StatusOf( keep, "future" ) );
		Assert.Equal( "unchanged", StatusOf( keep, "running" ) );
	}

	// Enable creates the next occurrence after now on the grid, skipping the disabled period; a run the
	// disable cancelled runs on.
	[Fact]
	public void EnableCreatesTheNextOccurrenceAfterNow()
	{
		ManagementChange change =
			ManagementRules.Enable(
					Schedule( enabled: false ), Array.Empty<OccurrenceInfo>(), Array.Empty<OccurrenceInfo>(), Now.AddDays( -3 ), Now )!;

		OccurrenceCreation next = Assert.Single( change.Creations );

		Assert.Equal( Now.AddHours( 1 ), next.ScheduledFor );
		Assert.Equal( OccurrenceStatuses.Pending, next.Status );
	}

	// While paused, enable creates the next occurrence PAUSED and turns CANCELLING into PAUSING; a
	// live occurrence of the recurrence (the cancelled run) is the chain's head, so nothing is created.
	[Fact]
	public void EnableWhilePausedPausesWhatItRevives()
	{
		OccurrenceInfo cancelling = Running( Now.AddHours( -1 ), Holder, Now.AddMinutes( 1 ), identifier: "cancelling" ) with
		{
			Status = OccurrenceStatuses.Cancelling
		};

		ScheduleInfo schedule = Schedule( enabled: false, paused: true );

		OccurrenceInfo[] none = Array.Empty<OccurrenceInfo>();

		ManagementChange revived = ManagementRules.Enable( schedule, new[] { cancelling }, none, cancelling.ScheduledFor, Now )!;

		Assert.Equal( OccurrenceStatuses.Pausing, StatusOf( revived, "cancelling" ) );
		Assert.Empty( revived.Creations );

		Assert.Equal(
				OccurrenceStatuses.Paused,
				Assert.Single( ManagementRules.Enable( schedule, none, none, Now.AddDays( -1 ), Now )!.Creations ).Status );
		Assert.Equal(
				OccurrenceStatuses.InProgress,
				StatusOf( ManagementRules.Enable( Schedule( enabled: false ), new[] { cancelling }, none, null, Now )!, "cancelling" ) );
	}

	// Work a disable kept is the chain's head: enable creates nothing beside it.
	[Fact]
	public void EnableKeepsTheKeptHead()
	{
		OccurrenceInfo kept = Pending( Now.AddMinutes( -1 ), identifier: "kept" );

		Assert.Empty(
				ManagementRules.Enable( Schedule( enabled: false ), new[] { kept }, Array.Empty<OccurrenceInfo>(), kept.ScheduledFor, Now )!
					.Creations );
	}

	// Enable revives a future occurrence the disable cancelled and that was never claimed (PENDING, or
	// PAUSED while paused) and creates nothing beside it. One claimed before stays CANCELLED.
	[Theory]
	[InlineData( false, OccurrenceStatuses.Pending )]
	[InlineData( true, OccurrenceStatuses.Paused )]
	public void EnableRevivesAFutureCancelledOccurrence( bool paused, string status )
	{
		OccurrenceInfo cancelled = Pending( Now.AddMinutes( 20 ), identifier: "cancelled" ) with
		{
			Status = OccurrenceStatuses.Cancelled
		};

		OccurrenceInfo claimed = cancelled with { Identifier = "claimed", ScheduledFor = Now.AddMinutes( 30 ), Run = "run-1" };

		ManagementChange change = ManagementRules.Enable(
				Schedule( enabled: false, paused: paused ), Array.Empty<OccurrenceInfo>(), new[] { cancelled, claimed },
				claimed.ScheduledFor, Now )!;

		Assert.Equal( status, StatusOf( change, "cancelled" ) );
		Assert.Equal( "unchanged", StatusOf( change, "claimed" ) );
		Assert.Empty( change.Creations );
	}

	// A cancelled occurrence whose time passed while disabled is not revived (the disabled period is
	// skipped): enable creates the next one after both it and now. An hourly schedule disabled at 10:30
	// and enabled at 11:30 leaves 11:00 CANCELLED and creates 12:00.
	[Fact]
	public void EnableSkipsACancelledOccurrenceWhoseTimePassed()
	{
		// Disabled at 11:30, cancelling 12:00 (Now); enabled at 12:30.
		OccurrenceInfo cancelled = Pending( Now, identifier: "cancelled" ) with { Status = OccurrenceStatuses.Cancelled };

		ManagementChange change = ManagementRules.Enable(
				Schedule( enabled: false ), Array.Empty<OccurrenceInfo>(), Array.Empty<OccurrenceInfo>(), cancelled.ScheduledFor,
				Now.AddMinutes( 30 ) )!;

		Assert.Empty( change.Transitions );
		Assert.Equal( Now.AddHours( 1 ), Assert.Single( change.Creations ).ScheduledFor );
	}

	[Fact]
	public void DeleteCancelsAndLetsRunsFinish()
	{
		OccurrenceInfo paused = PausedOccurrence( Now.AddMinutes( -1 ), "paused" );
		OccurrenceInfo running = Running( Now.AddHours( -1 ), Holder, Now.AddMinutes( 1 ), identifier: "running" );

		ManagementChange change = ManagementRules.Delete( Schedule(), new[] { paused, running } )!;

		Assert.Equal( OccurrenceStatuses.Cancelled, StatusOf( change, "paused" ) );
		Assert.Equal( OccurrenceStatuses.Cancelling, StatusOf( change, "running" ) );
		Assert.Empty( change.Creations );
	}

	// Registration's first occurrence: the chosen time, not before now less 2 seconds; none when
	// disabled.
	[Fact]
	public void TheFirstOccurrenceIsTheChosenTime()
	{
		ScheduleDefinition definition = Schedule().Definition;

		Assert.Equal(
				Now.AddSeconds( -2 ),
				ManagementRules.FirstOccurrence( definition, new ScheduleStateRequirement { NextRun = Now.AddSeconds( -2 ) }, Now ) );
		Assert.Throws<ArgumentException>(
				() => ManagementRules.FirstOccurrence(
						definition, new ScheduleStateRequirement { NextRun = Now.AddSeconds( -3 ) }, Now ) );
		Assert.Null( ManagementRules.FirstOccurrence( definition, new ScheduleStateRequirement { Enabled = false }, Now ) );
		// Without one, the recurrence's first time: on the grid NotBefore anchors, now itself.
		Assert.Equal( Now, ManagementRules.FirstOccurrence( definition, new ScheduleStateRequirement(), Now ) );
	}

	// A chosen first run time is refused unless it is UTC and a whole second (like every duration and
	// grid time), within NotBefore and NotAfter, and for an enabled schedule.
	[Fact]
	public void AFirstRunTimeMustBeAWholeUtcSecondWithinTheRecurrence()
	{
		Recurrence recurrence = Schedule( notAfter: Now.AddDays( 1 ) ).Definition.Recurrence;

		ManagementRules.ValidateState( new ScheduleStateRequirement { NextRun = Now.AddHours( 1 ) }, recurrence );

		foreach( ScheduleStateRequirement refused in new[]
				{
					new ScheduleStateRequirement { NextRun = Now.AddHours( 1 ).AddMilliseconds( 500 ) },
					new ScheduleStateRequirement { NextRun = DateTime.SpecifyKind( Now.AddHours( 1 ), DateTimeKind.Unspecified ) },
					new ScheduleStateRequirement { NextRun = Now.AddDays( 2 ) },
					new ScheduleStateRequirement { Enabled = false, NextRun = Now.AddHours( 1 ) }
				} )
			Assert.Equal(
					"state",
					Assert.Throws<ArgumentException>( () => ManagementRules.ValidateState( refused, recurrence ) ).ParamName );
	}
}
