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

		( IReadOnlyList<string> delete, DateTime? create, IReadOnlyList<string> retype ) =
			DefinitionRules.Update( Hourly, Hourly with { Payload = "{}" }, new[] { future }, Now );

		Assert.Empty( delete );
		Assert.Null( create );
		Assert.Empty( retype );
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
			DefinitionRules.Update( Hourly, EveryTwoHours, new[] { future, backlog, retry, running }, Now );

		Assert.Equal( new[] { "future" }, delete );

		// The new interval's grid is anchored at NotBefore (midnight), so now (noon) is on it.
		Assert.Equal( Now, create );
	}

	// A changed job type is copied onto the live occurrences that are kept, not onto deleted ones.
	[Fact]
	public void UpdateWithChangedJobTypeRetypesTheKeptLiveOccurrences()
	{
		OccurrenceInfo future = Pending( Now.AddHours( 1 ), identifier: "future" );
		OccurrenceInfo backlog = Pending( Now.AddHours( -2 ), identifier: "backlog" );

		( _, _, IReadOnlyList<string> retype ) =
			DefinitionRules.Update( Hourly, Hourly with { JobType = "other" }, new[] { future, backlog }, Now );

		Assert.Equal( new[] { "future", "backlog" }, retype );

		( _, _, retype ) =
			DefinitionRules.Update( Hourly, EveryTwoHours with { JobType = "other" }, new[] { future, backlog }, Now );

		Assert.Equal( new[] { "backlog" }, retype );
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
}
