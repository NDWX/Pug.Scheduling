using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// ClaimRules.Decide: what a claim does with a locked candidate occurrence. A pure function, no store.
public class ClaimRulesTests
{
	private static ClaimDecision Decide( OccurrenceInfo candidate, ScheduleInfo? schedule = null,
										IReadOnlyCollection<OccurrenceInfo>? live = null, string? jobType = null ) =>
		ClaimRules.Decide( candidate, schedule ?? Schedule(), live ?? new[] { candidate }, jobType, Holder, Now );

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

	[Theory]
	[InlineData( false, true, null )] // disabled
	[InlineData( true, false, null )] // paused (the holder's own claim included, below)
	[InlineData( true, true, "other" )] // the schedule's job type changed since the candidate read
	public void NothingOfAnUnclaimableScheduleIsClaimed( bool enabled, bool unpaused, string? jobType )
	{
		ScheduleInfo schedule = Schedule( enabled: enabled, paused: !unpaused );

		Assert.Equal( ClaimAction.PassOver, Decide( Pending( Now ), schedule, jobType: jobType ).Action );
		Assert.Equal(
				ClaimAction.PassOver,
				Decide( Running( Now, Holder, Now.AddMinutes( 1 ) ), schedule, jobType: jobType ).Action );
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
}
