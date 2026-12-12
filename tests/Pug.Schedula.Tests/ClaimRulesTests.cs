using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// ClaimRules.Decide: what a claim does with a locked candidate occurrence. A pure function, no store.
public class ClaimRulesTests
{
	private static ClaimDecision Decide( OccurrenceInfo candidate, ScheduleInfo? schedule = null,
										IReadOnlyCollection<OccurrenceInfo>? live = null, string? jobType = null,
										int maximumInstances = DomainSettings.DefaultMaximumInstances,
										IReadOnlyCollection<DomainExclusion>? exclusions = null ) =>
		ClaimRules.Decide( candidate, schedule ?? Schedule(), live ?? new[] { candidate }, jobType, Holder, maximumInstances,
							exclusions ?? Array.Empty<DomainExclusion>(), Now );

	// The action is an object: xunit needs public signatures, and ClaimAction is internal.
	[Theory]
	[InlineData( 10, ClaimAction.PassOver, null )] // not yet due
	[InlineData( 0, ClaimAction.Start, RunTriggers.Schedule )] // due right now
	[InlineData( -5 * 60, ClaimAction.Start, RunTriggers.Schedule )] // late by exactly the threshold
	[InlineData( -5 * 60 - 1, ClaimAction.Start, RunTriggers.Misfire )] // beyond it (FIRE_ONCE)
	public void PendingOccurrenceIsClaimedByItsDueTime( int dueInSeconds, object expected, string? trigger )
	{
		Assert.Equal( new ClaimDecision( (ClaimAction)expected, trigger ), Decide( Pending( Now.AddSeconds( dueInSeconds ) ) ) );
	}

	[Theory]
	[InlineData( MisfireHandlings.FireOnce, ClaimAction.Start, RunTriggers.Misfire )]
	[InlineData( MisfireHandlings.RunAll, ClaimAction.Start, RunTriggers.Misfire )]
	[InlineData( MisfireHandlings.Skip, ClaimAction.Skip, null )]
	public void LateNeverClaimedOccurrenceFollowsTheMisfirePolicy( string handling, object expected, string? trigger )
	{
		Assert.Equal(
				new ClaimDecision( (ClaimAction)expected, trigger ),
				Decide( Pending( Now.AddHours( -1 ) ), Schedule( handling ) ) );
	}

	// Its work has started: a retry, or an occurrence put back after a crash, is never a misfire.
	[Fact]
	public void LateOccurrenceClaimedBeforeIsARetryNotAMisfire()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Retry ),
				Decide( Pending( Now.AddHours( -1 ), attempt: 1, dueAt: Now ) with { Run = "run-1" }, Schedule( MisfireHandlings.Skip ) ) );
	}

	// A release on shutdown gives the attempt back (to 0), but the occurrence was claimed: its last
	// run tells, so it is still no misfire, and its next run is a RETRY.
	[Fact]
	public void ReleasedOccurrenceStillCountsAsClaimed()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Retry ),
				Decide( Pending( Now.AddHours( -1 ), dueAt: Now ) with { Run = "run-1" }, Schedule( MisfireHandlings.Skip ) ) );
	}

	// A manual run is asked for whenever it is claimed: never skipped, never a misfire.
	[Fact]
	public void LateManualOccurrenceIsNeverAMisfire()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Manual ),
				Decide( Pending( Now.AddHours( -1 ), trigger: RunTriggers.Manual ), Schedule( MisfireHandlings.Skip ) ) );
	}

	// FIRE_ONCE runs the latest late occurrence: an earlier one is skipped.
	[Fact]
	public void FireOnceSkipsALateOccurrenceWhenALaterOneIsLateToo()
	{
		OccurrenceInfo earlier = Pending( Now.AddHours( -2 ), identifier: "earlier" );
		OccurrenceInfo later = Pending( Now.AddHours( -1 ), identifier: "later" );

		Assert.Equal( new ClaimDecision( ClaimAction.Skip ), Decide( earlier, live: new[] { earlier, later } ) );
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Misfire ), Decide( later, live: new[] { earlier, later } ) );
	}

	[Fact]
	public void PendingOccurrenceWaitsWhileAnotherOccurrenceOfItsScheduleRuns()
	{
		OccurrenceInfo manual = Pending( Now, trigger: RunTriggers.Manual, identifier: "manual" );
		OccurrenceInfo running = Running( Now.AddHours( -1 ), "elsewhere/1", Now.AddMinutes( 1 ), identifier: "running" );

		Assert.Equal( new ClaimDecision( ClaimAction.PassOver ), Decide( manual, live: new[] { manual, running } ) );
	}

	// The schedule's job type changed since the candidate read selected by the occurrence's copy.
	[Fact]
	public void NothingOfAnotherJobTypeIsClaimed()
	{
		Assert.Equal( ClaimAction.PassOver, Decide( Pending( Now ), jobType: "other" ).Action );
		Assert.Equal( ClaimAction.PassOver, Decide( Running( Now, Holder, Now.AddMinutes( 1 ) ), jobType: "other" ).Action );
	}

	// Whether an occurrence is claimable is its status: work a disable kept is PENDING, and runs while
	// the schedule is disabled.
	[Fact]
	public void KeptWorkOfADisabledScheduleIsClaimed()
	{
		Assert.Equal( ClaimAction.Start, Decide( Pending( Now ), Schedule( enabled: false ) ).Action );
	}

	// A PENDING occurrence of a paused or deleted schedule breaks the management actions' invariants:
	// passed over (and logged), never claimed.
	[Fact]
	public void PendingOccurrenceOfAPausedOrDeletedScheduleIsInconsistent()
	{
		ScheduleInfo deleted = Schedule() with
		{
			State = Schedule().State with
			{
				Deleted = new Pug.Effable.ActionContext<Pug.Effable.Reference>
				{
					Actor = new Pug.Effable.Reference { Type = "USER", Identifier = "owner-1" }, Timestamp = Now
				}
			}
		};

		Assert.Equal( ClaimAction.Inconsistent, Decide( Pending( Now ), Schedule( paused: true ) ).Action );
		Assert.Equal( ClaimAction.Inconsistent, Decide( Pending( Now ), deleted ).Action );
	}

	// Design section 6, rule 3: a PAUSING or CANCELLING run that lapsed, or whose holder claims again
	// after a restart, is over; another worker's live one is left alone.
	[Theory]
	[InlineData( OccurrenceStatuses.Pausing )]
	[InlineData( OccurrenceStatuses.Cancelling )]
	public void AnEndedPausingOrCancellingRunIsFinished( string status )
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Finish ),
				Decide( Running( Now, "elsewhere/1", Now ) with { Status = status } ) );
		Assert.Equal(
				new ClaimDecision( ClaimAction.Finish ),
				Decide( Running( Now, Holder, Now.AddMinutes( 1 ) ) with { Status = status } ) );
		Assert.Equal(
				new ClaimDecision( ClaimAction.PassOver ),
				Decide( Running( Now, "elsewhere/1", Now.AddMinutes( 1 ) ) with { Status = status } ) );
	}

	// One run of a schedule at a time: PAUSING and CANCELLING runs are still under way.
	[Theory]
	[InlineData( OccurrenceStatuses.Pausing )]
	[InlineData( OccurrenceStatuses.Cancelling )]
	public void APausingOrCancellingSiblingHoldsThePendingOccurrence( string status )
	{
		OccurrenceInfo manual = Pending( Now, trigger: RunTriggers.Manual, identifier: "manual" );
		OccurrenceInfo running = Running( Now.AddHours( -1 ), "elsewhere/1", Now.AddMinutes( 1 ), identifier: "running" ) with
		{
			Status = status
		};

		Assert.Equal( new ClaimDecision( ClaimAction.PassOver ), Decide( manual, live: new[] { manual, running } ) );
	}

	[Fact]
	public void TheJobTypeFilterMatchesTheSchedulesJobType()
	{
		Assert.Equal( ClaimAction.Start, Decide( Pending( Now ), jobType: "test" ).Action );
	}

	// D20: a worker restarted under the same claimant and number re-takes its own claim at once.
	[Fact]
	public void OwnLiveClaimIsReTaken()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Retake, RunTriggers.Retry ),
				Decide( Running( Now.AddMinutes( -1 ), Holder, Now.AddMinutes( 1 ) ) ) );
	}

	[Fact]
	public void AnotherWorkersLiveClaimIsLeftAlone()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.PassOver ),
				Decide( Running( Now.AddMinutes( -1 ), "elsewhere/1", Now.AddSeconds( 1 ) ) ) );
	}

	[Fact]
	public void LapsedClaimIsPutBack()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.PutBack ),
				Decide( Running( Now.AddMinutes( -5 ), "elsewhere/1", Now ) ) );
	}

	// A crash uses the claim's attempt: with none left, a lapsed occurrence fails.
	[Fact]
	public void LapsedClaimWithNoAttemptLeftFails()
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Exhaust ),
				Decide( Running( Now.AddMinutes( -5 ), "elsewhere/1", Now, attempt: 3 ) ) );
	}

	// The holder may re-take once beyond the limit (to replay an unrecorded success or report a
	// failure), never twice.
	[Theory]
	[InlineData( 3, ClaimAction.Retake )]
	[InlineData( 4, ClaimAction.Exhaust )]
	public void OwnClaimIsReTakenOnceBeyondTheLimit( int attempt, object expected )
	{
		Assert.Equal(
				(ClaimAction)expected,
				Decide( Running( Now.AddMinutes( -1 ), Holder, Now.AddMinutes( 1 ), attempt ) ).Action );
	}

	// A PENDING occurrence that used every attempt (a release after the re-take beyond the limit, or
	// a lowered MaximumAttempts) fails instead of being claimed again.
	[Fact]
	public void PendingOccurrenceWithNoAttemptLeftFails()
	{
		Assert.Equal( new ClaimDecision( ClaimAction.Exhaust ), Decide( Pending( Now.AddMinutes( -1 ), attempt: 3 ) ) );
	}

	[Fact]
	public void ConcludedOccurrenceIsPassedOver()
	{
		Assert.Equal(
				ClaimAction.PassOver,
				Decide( Pending( Now.AddMinutes( -1 ) ) with { Status = OccurrenceStatuses.Completed } ).Action );
	}

	// == Exclusions (issue #54) ==

	// The domain's exclusion of the schedule's job type, of every job type, or of another job type.
	private static DomainExclusion[] Excluding( string? jobType, string domain = "tenant-1" ) =>
		new[] { new DomainExclusion { Domain = domain, JobType = jobType } };

	// A shared claim passes over work an exclusion covers: of the schedule's job type, or of every one.
	[Theory]
	[InlineData( "test" )]
	[InlineData( null )]
	public void ExcludedPendingWorkIsPassedOver( string? excludedJobType )
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.PassOver ),
				Decide( Pending( Now.AddMinutes( -1 ) ), exclusions: Excluding( excludedJobType ) ) );
	}

	// Another job type's exclusion, or another domain's, does not concern the occurrence.
	[Theory]
	[InlineData( "other", "tenant-1" )]
	[InlineData( "test", "tenant-2" )]
	public void AnExclusionThatDoesNotCoverTheWorkChangesNothing( string excludedJobType, string domain )
	{
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Schedule ),
				Decide( Pending( Now.AddMinutes( -1 ) ), exclusions: Excluding( excludedJobType, domain ) ) );
	}

	// Judged by the schedule's job type as locked, not by the occurrence's copy: a definition update
	// may have changed it since the candidate read selected the occurrence.
	[Fact]
	public void TheExclusionIsJudgedByTheSchedulesJobType()
	{
		OccurrenceInfo copyOfTheOldType = Pending( Now.AddMinutes( -1 ) ) with { JobType = "old" };

		Assert.Equal(
				ClaimAction.PassOver,
				Decide( copyOfTheOldType, exclusions: Excluding( "test" ) ).Action );
		Assert.Equal(
				ClaimAction.Start,
				Decide( copyOfTheOldType, exclusions: Excluding( "old" ) ).Action );
	}

	// A lapsed claim of another worker in an excluded domain is left to the domain's dedicated claims:
	// a shared claim neither puts it back nor finishes it.
	[Fact]
	public void ExcludedLapsedWorkOfAnotherWorkerIsPassedOver()
	{
		OccurrenceInfo lapsed = Running( Now.AddMinutes( -10 ), "elsewhere/1", Now.AddMinutes( -1 ) );

		Assert.Equal( ClaimAction.PassOver, Decide( lapsed, exclusions: Excluding( null ) ).Action );
		Assert.Equal(
				ClaimAction.PassOver,
				Decide( lapsed with { Status = OccurrenceStatuses.Cancelling }, exclusions: Excluding( null ) ).Action );
	}

	// The worker's own running occurrence is re-taken (or finished) whatever the exclusions: it may
	// hold an unrecorded success of it to replay.
	[Fact]
	public void OwnHeldWorkIsReTakenDespiteAnExclusion()
	{
		OccurrenceInfo own = Running( Now.AddMinutes( -10 ), Holder, Now.AddMinutes( 1 ) );

		Assert.Equal(
				new ClaimDecision( ClaimAction.Retake, RunTriggers.Retry ),
				Decide( own, exclusions: Excluding( null ) ) );
		Assert.Equal(
				ClaimAction.Finish,
				Decide( own with { Status = OccurrenceStatuses.Pausing }, exclusions: Excluding( null ) ).Action );
	}
}
