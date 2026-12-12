using Pug.Effable;
using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// RetentionRules: what retention may remove. Pure functions, no store.
public class RetentionRulesTests
{
	private static readonly DateTime Cutoff = Now.AddDays( -30 );

	private static OccurrenceInfo Ended( DateTime scheduledFor, string status, DateTime ended, string identifier,
										string trigger = RunTriggers.Schedule, string? run = "run-1" ) =>
		Pending( scheduledFor, trigger: trigger, identifier: identifier ) with { Status = status, Ended = ended, Run = run };

	// Terminal occurrences that ended before the cutoff go; one that ended later, or is live, stays.
	[Fact]
	public void OccurrencesThatEndedBeforeTheCutoffAreRemoved()
	{
		OccurrenceInfo[] ended =
		{
			Ended( Now.AddDays( -40 ), OccurrenceStatuses.Completed, Now.AddDays( -40 ), "completed" ),
			Ended( Now.AddDays( -39 ), OccurrenceStatuses.Failed, Now.AddDays( -39 ), "failed" ),
			Ended( Now.AddDays( -38 ), OccurrenceStatuses.Skipped, Now.AddDays( -38 ), "skipped", run: null ),
			Ended( Now.AddDays( -37 ), OccurrenceStatuses.Cancelled, Now.AddDays( -37 ), "cancelled", run: null ),
			Ended( Now.AddDays( -20 ), OccurrenceStatuses.Completed, Now.AddDays( -20 ), "recent" ),
			Pending( Now.AddDays( -36 ), identifier: "live" ) with { Ended = Now.AddDays( -36 ) }
		};

		Assert.Equal(
				new[] { "completed", "failed", "skipped", "cancelled" },
				RetentionRules.Removable( ended, Now.AddHours( 1 ), Cutoff, Now ) );
	}

	// The chain's latest occurrence stays, however old: a resume or the next conclusion continues after
	// it, and would re-create a removed time. A MANUAL occurrence at the same time is not the chain's.
	[Fact]
	public void TheChainsLatestOccurrenceIsKept()
	{
		OccurrenceInfo latest = Ended( Now.AddDays( -40 ), OccurrenceStatuses.Completed, Now.AddDays( -40 ), "latest" );
		OccurrenceInfo manual = Ended( Now.AddDays( -40 ), OccurrenceStatuses.Completed, Now.AddDays( -40 ), "manual",
										RunTriggers.Manual );

		Assert.Equal( new[] { "manual" }, RetentionRules.Removable( new[] { latest, manual }, latest.ScheduledFor, Cutoff, Now ) );
	}

	// A future CANCELLED occurrence never claimed stays (an enable revives it); a past one, or one
	// claimed before, goes.
	[Fact]
	public void AFutureCancelledOccurrenceNeverClaimedIsKept()
	{
		OccurrenceInfo future = Ended( Now.AddDays( 300 ), OccurrenceStatuses.Cancelled, Now.AddDays( -40 ), "future", run: null );
		OccurrenceInfo claimed = Ended( Now.AddDays( 301 ), OccurrenceStatuses.Cancelled, Now.AddDays( -40 ), "claimed" );
		OccurrenceInfo past = Ended( Now.AddDays( -50 ), OccurrenceStatuses.Cancelled, Now.AddDays( -40 ), "past", run: null );

		Assert.Equal(
				new[] { "claimed", "past" },
				RetentionRules.Removable( new[] { future, claimed, past }, Now.AddDays( 400 ), Cutoff, Now ) );
	}

	// A deleted schedule goes once its delete is older than the cutoff and nothing of it is live.
	[Fact]
	public void ADeletedScheduleIsRemovedOnlyOnceExpiredWithNothingLive()
	{
		ScheduleInfo Deleted( DateTime at ) =>
			Schedule() with
			{
				State = Schedule().State with
				{
					Deleted = new ActionContext<Reference>
					{
						Actor = new Reference { Type = "USER", Identifier = "owner-1" }, Timestamp = at
					}
				}
			};

		OccurrenceInfo[] none = Array.Empty<OccurrenceInfo>();
		OccurrenceInfo cancelling = Running( Now, Holder, Now ) with { Status = OccurrenceStatuses.Cancelling };

		Assert.True( RetentionRules.ScheduleRemovable( Deleted( Cutoff.AddSeconds( -1 ) ), none, Cutoff ) );
		Assert.False( RetentionRules.ScheduleRemovable( Deleted( Cutoff.AddSeconds( 1 ) ), none, Cutoff ) );
		Assert.False( RetentionRules.ScheduleRemovable( Deleted( Cutoff.AddSeconds( -1 ) ), new[] { cancelling }, Cutoff ) );
		Assert.False( RetentionRules.ScheduleRemovable( Schedule(), none, Cutoff ) );
	}
}
