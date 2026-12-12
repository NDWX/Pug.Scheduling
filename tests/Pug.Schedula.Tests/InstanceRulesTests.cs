using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// Several instances of one schedule (issue #53, stage 3): who holds the chain
// (OccurrenceRules.HoldsChain), the instance limit and the chain's advance at a first claim
// (ClaimRules.Decide), what follows (OccurrenceRules.NextAfter), toggling the flag
// (DefinitionRules.Update) and the management actions' chain head. Pure functions, no store.
public class InstanceRulesTests
{
	private static readonly ScheduleInfo Multiple = Schedule( allowMultipleInstances: true );

	private static OccurrenceInfo RunningOther( DateTime scheduledFor, string identifier, string status = OccurrenceStatuses.InProgress ) =>
		Running( scheduledFor, "elsewhere/1", Now.AddMinutes( 1 ), identifier: identifier ) with { Status = status };

	private static ClaimDecision Decide( OccurrenceInfo candidate, ScheduleInfo schedule, IEnumerable<OccurrenceInfo> others,
										int maximumInstances = DomainSettings.DefaultMaximumInstances ) =>
		ClaimRules.Decide( candidate, schedule, others.Append( candidate ).ToList(), null, Holder, maximumInstances,
							Array.Empty<DomainExclusion>(), Now );

	// == HoldsChain ==

	// Off, any live occurrence of the recurrence holds the chain, running ones included; on, only one
	// never claimed. MANUAL and terminal occurrences never do.
	[Fact]
	public void WhoHoldsTheChainDependsOnTheFlag()
	{
		ScheduleDefinition single = Schedule().Definition;
		ScheduleDefinition multiple = Multiple.Definition;

		OccurrenceInfo pending = Pending( Now );
		OccurrenceInfo retrying = Pending( Now, attempt: 1 ) with { Run = "run-1" };
		OccurrenceInfo running = Running( Now, Holder, Now.AddMinutes( 1 ) );
		OccurrenceInfo paused = PausedOccurrence( Now );
		OccurrenceInfo manual = Pending( Now, trigger: RunTriggers.Manual );
		OccurrenceInfo completed = pending with { Status = OccurrenceStatuses.Completed };

		Assert.True( OccurrenceRules.HoldsChain( pending, single ) );
		Assert.True( OccurrenceRules.HoldsChain( retrying, single ) );
		Assert.True( OccurrenceRules.HoldsChain( running, single ) );

		Assert.True( OccurrenceRules.HoldsChain( pending, multiple ) );
		Assert.True( OccurrenceRules.HoldsChain( paused, multiple ) );
		Assert.False( OccurrenceRules.HoldsChain( retrying, multiple ) );
		Assert.False( OccurrenceRules.HoldsChain( running, multiple ) );

		Assert.False( OccurrenceRules.HoldsChain( manual, single ) );
		Assert.False( OccurrenceRules.HoldsChain( completed, single ) );
	}

	// == The instance limit ==

	// One run at a time without the flag; up to the domain's limit with it.
	[Theory]
	[InlineData( false, 1, ClaimAction.PassOver )]
	[InlineData( true, 1, ClaimAction.Start )]
	[InlineData( true, 2, ClaimAction.Start )]
	[InlineData( true, 3, ClaimAction.PassOver )]
	public void RunningOccurrencesCountAgainstTheLimit( bool allowMultipleInstances, int running, object expected )
	{
		OccurrenceInfo candidate = Pending( Now, identifier: "candidate" );

		IEnumerable<OccurrenceInfo> others =
			Enumerable.Range( 1, running ).Select( index => RunningOther( Now.AddHours( -index ), $"running-{index}" ) );

		Assert.Equal(
				(ClaimAction)expected,
				Decide( candidate, Schedule( allowMultipleInstances: allowMultipleInstances ), others ).Action );
	}

	// PAUSING, CANCELLING and MANUAL runs are still running, so they count.
	[Fact]
	public void PausingCancellingAndManualRunsCount()
	{
		OccurrenceInfo candidate = Pending( Now, identifier: "candidate" );

		OccurrenceInfo[] others =
		{
			RunningOther( Now.AddHours( -1 ), "pausing", OccurrenceStatuses.Pausing ),
			RunningOther( Now.AddHours( -2 ), "cancelling", OccurrenceStatuses.Cancelling ),
			RunningOther( Now.AddHours( -3 ), "manual" ) with { Trigger = RunTriggers.Manual }
		};

		Assert.Equal( ClaimAction.PassOver, Decide( candidate, Multiple, others ).Action );
		Assert.Equal( ClaimAction.Start, Decide( candidate, Multiple, others, maximumInstances: 4 ).Action );
	}

	// A lowered limit stops nothing already running: it only refuses new starts while as many run.
	[Fact]
	public void ALoweredLimitRefusesNewStartsOnly()
	{
		OccurrenceInfo candidate = Pending( Now, identifier: "candidate" );
		OccurrenceInfo[] others = { RunningOther( Now.AddHours( -1 ), "a" ), RunningOther( Now.AddHours( -2 ), "b" ) };

		Assert.Equal( ClaimAction.PassOver, Decide( candidate, Multiple, others, maximumInstances: 1 ).Action );

		// A running occurrence is not passed over by the limit: its own holder re-takes it.
		OccurrenceInfo own = Running( Now.AddHours( -3 ), Holder, Now.AddMinutes( 1 ), identifier: "own" );

		Assert.Equal( ClaimAction.Retake, Decide( own, Multiple, others, maximumInstances: 1 ).Action );
	}

	// == AdvancesChain ==

	// The first claim of a multi-instance schedule's occurrence of the recurrence moves the chain on;
	// late ones too (MISFIRE). Not a retry, not a MANUAL occurrence, not a single-instance schedule.
	[Fact]
	public void TheFirstClaimOfAMultiInstanceOccurrenceAdvancesTheChain()
	{
		OccurrenceInfo[] none = Array.Empty<OccurrenceInfo>();

		Assert.Equal( new ClaimDecision( ClaimAction.Start, RunTriggers.Schedule, true ), Decide( Pending( Now ), Multiple, none ) );
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Misfire, true ),
				Decide( Pending( Now.AddHours( -1 ) ), Multiple, none ) );

		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Retry ),
				Decide( Pending( Now, attempt: 1 ) with { Run = "run-1" }, Multiple, none ) );
		Assert.Equal(
				new ClaimDecision( ClaimAction.Start, RunTriggers.Manual ),
				Decide( Pending( Now, trigger: RunTriggers.Manual ), Multiple, none ) );
		Assert.Equal( new ClaimDecision( ClaimAction.Start, RunTriggers.Schedule ), Decide( Pending( Now ), Schedule(), none ) );
	}

	// == NextAfter ==

	// At the first claim, the claimed occurrence and the other running ones no longer hold the chain:
	// the next occurrence follows the latest. A never-claimed one does hold it.
	[Fact]
	public void NextAfterAFirstClaimIgnoresRunningOccurrences()
	{
		OccurrenceInfo claimed = Pending( Now, identifier: "claimed" );
		OccurrenceInfo running = RunningOther( Now.AddHours( -1 ), "running" );

		Assert.Equal(
				Now.AddHours( 1 ),
				OccurrenceRules.NextAfter( Multiple, claimed, new[] { claimed, running }, Now, Now ) );

		OccurrenceInfo waiting = Pending( Now.AddHours( 1 ), identifier: "waiting" );

		Assert.Null( OccurrenceRules.NextAfter( Multiple, claimed, new[] { claimed, waiting }, waiting.ScheduledFor, Now ) );
	}

	// A RUN_ALL backlog moves on one occurrence per first claim, possibly still in the past: the next
	// one is claimable while the earlier one runs.
	[Fact]
	public void RunAllBacklogAdvancesFromTheClaimedOccurrence()
	{
		ScheduleInfo schedule = Schedule( MisfireHandlings.RunAll, allowMultipleInstances: true );
		OccurrenceInfo claimed = Pending( Now.AddHours( -3 ) );

		Assert.Equal( Now.AddHours( -2 ), OccurrenceRules.NextAfter( schedule, claimed, new[] { claimed }, claimed.ScheduledFor, Now ) );
	}

	// Without a current occurrence (the flag turned on), the chain continues after its latest time;
	// with no occurrence ever, there is nothing to continue.
	[Fact]
	public void NextAfterWithoutACurrentOccurrenceContinuesAfterTheLatest()
	{
		OccurrenceInfo running = RunningOther( Now.AddMinutes( -10 ), "running" );

		Assert.Equal(
				Now.AddMinutes( 50 ),
				OccurrenceRules.NextAfter( Multiple, null, new[] { running }, running.ScheduledFor, Now ) );
		Assert.Null( OccurrenceRules.NextAfter( Multiple, null, Array.Empty<OccurrenceInfo>(), null, Now ) );
	}

	// == DefinitionRules.Update: toggling the flag ==

	// Turned on while the current occurrence runs: the chain moves on at once, so the next occurrence
	// may start beside it; the live occurrences take the new copy.
	[Fact]
	public void TurningTheFlagOnWhileARunIsInProgressCreatesTheNext()
	{
		OccurrenceInfo running = RunningOther( Now.AddMinutes( -10 ), "running" );

		( IReadOnlyList<string> delete, DateTime? create, IReadOnlyList<string> recopy ) =
			DefinitionRules.Update(
					Schedule(), Multiple.Definition, new[] { running }, Array.Empty<OccurrenceInfo>(), running.ScheduledFor, Now );

		Assert.Empty( delete );
		Assert.Equal( Now.AddMinutes( 50 ), create );
		Assert.Equal( new[] { "running" }, recopy );
	}

	// Turned on while a never-claimed occurrence waits (it holds the chain), or while disabled: nothing
	// is created.
	[Fact]
	public void TurningTheFlagOnCreatesNothingWhileTheChainIsHeld()
	{
		OccurrenceInfo running = RunningOther( Now.AddMinutes( -10 ), "running" );
		OccurrenceInfo waiting = Pending( Now.AddMinutes( 50 ), identifier: "waiting" );

		Assert.Null(
				DefinitionRules.Update(
						Schedule(), Multiple.Definition, new[] { running, waiting }, new[] { waiting }, waiting.ScheduledFor, Now )
					.Create );
		Assert.Null(
				DefinitionRules.Update(
						Schedule( enabled: false ), Multiple.Definition, new[] { running }, Array.Empty<OccurrenceInfo>(),
						running.ScheduledFor, Now )
					.Create );
	}

	// Turned off: nothing is created and nothing stopped; the live occurrences take the new copy.
	[Fact]
	public void TurningTheFlagOffCreatesNothing()
	{
		OccurrenceInfo running = RunningOther( Now.AddMinutes( -10 ), "running" );

		( _, DateTime? create, IReadOnlyList<string> recopy ) =
			DefinitionRules.Update(
					Multiple, Schedule().Definition, new[] { running }, Array.Empty<OccurrenceInfo>(), running.ScheduledFor, Now );

		Assert.Null( create );
		Assert.Equal( new[] { "running" }, recopy );
	}

	// Every occurrence that can become live takes the new copies: the live ones, and a future CANCELLED
	// one never claimed, which an enable revives. A past or claimed CANCELLED one, which stays
	// cancelled, keeps the copies it had.
	[Fact]
	public void TheCopiesReachEveryOccurrenceThatCanBecomeLive()
	{
		OccurrenceInfo Cancelled( DateTime scheduledFor, string identifier, string? run = null ) =>
			Pending( scheduledFor, identifier: identifier ) with { Status = OccurrenceStatuses.Cancelled, Run = run };

		OccurrenceInfo revivable = Cancelled( Now.AddHours( 1 ), "revivable" );
		OccurrenceInfo claimed = Cancelled( Now.AddHours( 2 ), "claimed", "run-1" );
		OccurrenceInfo kept = Pending( Now.AddHours( -1 ), identifier: "kept" );

		( _, _, IReadOnlyList<string> recopy ) =
			DefinitionRules.Update(
					Schedule( enabled: false ), Schedule( jobType: "other", allowMultipleInstances: true ).Definition,
					new[] { kept }, new[] { revivable, claimed }, revivable.ScheduledFor, Now );

		Assert.Equal( new[] { "kept", "revivable" }, recopy );
	}

	// == Management actions ==

	// With the flag on, a running occurrence is no head: enable creates the next one beside the run the
	// disable cancelled, where without it the run would have been the head.
	[Fact]
	public void EnableCreatesTheNextBesideARunningMultiInstanceOccurrence()
	{
		OccurrenceInfo cancelling = RunningOther( Now.AddMinutes( -10 ), "cancelling", OccurrenceStatuses.Cancelling );

		ManagementChange multiple = ManagementRules.Enable(
				Multiple with { State = Multiple.State with { Enabled = false } }, new[] { cancelling },
				Array.Empty<OccurrenceInfo>(), cancelling.ScheduledFor, Now )!;

		Assert.Equal( Now.AddMinutes( 50 ), Assert.Single( multiple.Creations ).ScheduledFor );

		Assert.Empty(
				ManagementRules.Enable(
						Schedule( enabled: false ), new[] { cancelling }, Array.Empty<OccurrenceInfo>(), cancelling.ScheduledFor, Now )!
					.Creations );
	}
}
