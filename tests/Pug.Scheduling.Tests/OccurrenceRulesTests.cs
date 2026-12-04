using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// OccurrenceRules: who holds an occurrence, and which occurrence follows a conclusion. Pure
// functions, no store.
public class OccurrenceRulesTests
{
	// latest defaults to ended's own scheduled time: ended was the chain's latest occurrence.
	private static DateTime? NextAfter( OccurrenceInfo ended, ScheduleInfo? schedule = null, DateTime? latest = null,
										params OccurrenceInfo[] others ) =>
		OccurrenceRules.NextAfter(
				schedule ?? Schedule(), ended, others.Append( ended ).ToList(), latest ?? ended.ScheduledFor, Now );

	[Fact]
	public void NewOccurrenceIsPendingDueAtItsScheduledTimeWithTheDefinitionsCopies()
	{
		ScheduleDefinition definition = Schedule().Definition;

		OccurrenceInfo occurrence =
			OccurrenceRules.New( "schedule-1", definition, "occurrence-9", Now.AddHours( 1 ), RunTriggers.Manual, OccurrenceStatuses.Pending, Now );

		Assert.Equal(
				Pending( Now.AddHours( 1 ), trigger: RunTriggers.Manual, identifier: "occurrence-9" ) with { Created = Now },
				occurrence );
	}

	[Fact]
	public void OnlyTheCurrentRunOfTheHolderHoldsTheOccurrence()
	{
		OccurrenceInfo running = Running( Now, Holder, Now.AddMinutes( 1 ) );

		Assert.True( OccurrenceRules.IsHeldBy( running, "run-1", Holder ) );
		// A lapsed claim nobody reached since is still the holder's own.
		Assert.True( OccurrenceRules.IsHeldBy( running with { Lease = running.Lease with { Expiry = Now.AddDays( -1 ) } },
												"run-1", Holder ) );
		Assert.False( OccurrenceRules.IsHeldBy( running, "run-0", Holder ) ); // an earlier claim's run
		Assert.False( OccurrenceRules.IsHeldBy( running, "run-1", "elsewhere/1" ) );
		Assert.False( OccurrenceRules.IsHeldBy( running with { Status = OccurrenceStatuses.Pending, Lease = null },
												"run-1", Holder ) );
	}

	// FIRE_ONCE and SKIP continue with the first occurrence after now, on the interval's grid.
	[Theory]
	[InlineData( MisfireHandlings.FireOnce )]
	[InlineData( MisfireHandlings.Skip )]
	public void ConclusionContinuesAfterNowOnTheGrid( string handling )
	{
		Assert.Equal( Now.AddHours( 1 ), NextAfter( Pending( Now.AddHours( -3 ) ), Schedule( handling ) ) );
	}

	// RUN_ALL works a backlog through one occurrence at a time, even in the past.
	[Fact]
	public void RunAllConclusionStepsOnceFromTheConcludedOccurrence()
	{
		Assert.Equal(
				Now.AddHours( -2 ),
				NextAfter( Pending( Now.AddHours( -3 ) ), Schedule( MisfireHandlings.RunAll ) ) );
	}

	// ... but never into a disabled period: an occurrence a disable kept that concludes after the
	// enable continues after the enable's time, not one occurrence at a time through the disabled
	// period.
	[Fact]
	public void RunAllConclusionNeverStepsAtOrBeforeTheLastEnable()
	{
		ScheduleInfo schedule = Schedule( MisfireHandlings.RunAll );

		ScheduleInfo enabledLater = schedule with
		{
			State = schedule.State with
			{
				LastEnabled = new Pug.Effable.ActionContext<Pug.Effable.Reference>
				{
					Actor = new Pug.Effable.Reference { Type = "USER", Identifier = "owner-1" },
					Timestamp = Now.AddMinutes( -30 )
				}
			}
		};

		Assert.Equal( Now, NextAfter( Pending( Now.AddDays( -30 ) ), enabledLater ) );
	}

	[Fact]
	public void ManualConclusionCreatesNothing()
	{
		Assert.Null( NextAfter( Pending( Now.AddMinutes( -1 ), trigger: RunTriggers.Manual ) ) );
	}

	// At most one future occurrence per schedule.
	[Fact]
	public void NothingIsCreatedWhileAFutureOccurrenceExists()
	{
		Assert.Null( NextAfter( Pending( Now.AddHours( -1 ) ), null, null, Pending( Now.AddMinutes( 30 ), identifier: "future" ) ) );
	}

	// Another live occurrence of the recurrence is the chain's head even once it is due: after a
	// recurrence change, the old chain ends at its last occurrence.
	[Fact]
	public void NothingIsCreatedWhileAnotherLiveOccurrenceOfTheRecurrenceExists()
	{
		Assert.Null(
				NextAfter(
						Pending( Now.AddHours( -5 ), identifier: "old" ), Schedule( MisfireHandlings.RunAll ), Now.AddMinutes( -10 ),
						Pending( Now.AddMinutes( -10 ), identifier: "new" ) ) );
	}

	// The chain continues after its latest occurrence, concluded ones included: an older occurrence
	// concluding after a newer one never steps back onto a scheduled time the schedule already had.
	[Fact]
	public void TheChainContinuesAfterItsLatestOccurrence()
	{
		Assert.Equal(
				Now.AddHours( -1 ),
				NextAfter( Pending( Now.AddHours( -5 ) ), Schedule( MisfireHandlings.RunAll ), latest: Now.AddHours( -2 ) ) );
	}

	// A past live occurrence (a manual one, say) does not stop the recurrence.
	[Fact]
	public void APastLiveOccurrenceDoesNotStopTheNext()
	{
		Assert.Equal(
				Now.AddHours( 1 ),
				NextAfter( Pending( Now.AddHours( -1 ) ), null, null,
							Pending( Now.AddMinutes( -1 ), trigger: RunTriggers.Manual, identifier: "manual" ) ) );
	}

	// Design section 5, rule 2: a disabled or deleted schedule gets no next occurrence.
	[Fact]
	public void NothingIsCreatedForADisabledOrDeletedSchedule()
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

		Assert.Null( NextAfter( Pending( Now.AddHours( -1 ) ), Schedule( enabled: false ) ) );
		Assert.Null( NextAfter( Pending( Now.AddHours( -1 ) ), deleted ) );
	}

	[Fact]
	public void CreatedOccurrencesArePausedWhileTheScheduleIsPaused()
	{
		Assert.Equal( OccurrenceStatuses.Paused, OccurrenceRules.StatusFor( Schedule( paused: true ).State ) );
		Assert.Equal( OccurrenceStatuses.Pending, OccurrenceRules.StatusFor( Schedule().State ) );
	}

	[Fact]
	public void NothingIsCreatedPastNotAfter()
	{
		Assert.Null( NextAfter( Pending( Now.AddHours( -1 ) ), Schedule( notAfter: Now.AddMinutes( 30 ) ) ) );
	}
}
