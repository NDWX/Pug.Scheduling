using Pug.Scheduling.Models;
using static Pug.Scheduling.Tests.RuleFixtures;

namespace Pug.Scheduling.Tests;

// ReportRules.Next: the occurrence's status and due time after its worker's report (the IN_PROGRESS
// row of the design's report table). A pure function, no store.
public class ReportRulesTests
{
	private static readonly RetryPolicy Retry = new() { MaximumAttempts = 3, Backoff = TimeSpan.FromMinutes( 1 ) };

	private static OccurrenceInfo Reported( int attempt ) =>
		Running( Now.AddHours( -1 ), Holder, Now.AddMinutes( 1 ), attempt );

	[Fact]
	public void SuccessCompletesTheOccurrence()
	{
		Assert.Equal(
				( OccurrenceStatuses.Completed, Now.AddHours( -1 ) ),
				ReportRules.Next( Reported( 1 ), Retry, RunResults.Succeeded, Now ) );
	}

	// Backoff * 2^(attempt - 1) from now: 1 min after the first run, 2 min after the second.
	[Theory]
	[InlineData( RunResults.Failed, 1, 1 )]
	[InlineData( RunResults.TimedOut, 2, 2 )]
	public void FailureWithAnAttemptLeftIsRetriedWithExponentialBackoff( string result, int attempt, int backoffMinutes )
	{
		Assert.Equal(
				( OccurrenceStatuses.Pending, Now.AddMinutes( backoffMinutes ) ),
				ReportRules.Next( Reported( attempt ), Retry, result, Now ) );
	}

	// PAUSING: success concludes; any failure waits out the pause as PAUSED, due after the backoff
	// when an attempt is left (it fails at its first claim after resume otherwise).
	[Fact]
	public void PausingOccurrenceIsCompletedOrPaused()
	{
		OccurrenceInfo pausing( int attempt ) => Reported( attempt ) with { Status = OccurrenceStatuses.Pausing };

		Assert.Equal(
				( OccurrenceStatuses.Completed, Now.AddHours( -1 ) ),
				ReportRules.Next( pausing( 1 ), Retry, RunResults.Succeeded, Now ) );
		Assert.Equal(
				( OccurrenceStatuses.Paused, Now.AddMinutes( 1 ) ), ReportRules.Next( pausing( 1 ), Retry, RunResults.Failed, Now ) );
		Assert.Equal(
				( OccurrenceStatuses.Paused, Now.AddHours( -1 ) ), ReportRules.Next( pausing( 3 ), Retry, RunResults.TimedOut, Now ) );
	}

	// CANCELLING: success concludes; any failure cancels.
	[Fact]
	public void CancellingOccurrenceIsCompletedOrCancelled()
	{
		OccurrenceInfo cancelling( int attempt ) => Reported( attempt ) with { Status = OccurrenceStatuses.Cancelling };

		Assert.Equal(
				( OccurrenceStatuses.Completed, Now.AddHours( -1 ) ),
				ReportRules.Next( cancelling( 1 ), Retry, RunResults.Succeeded, Now ) );
		Assert.Equal(
				( OccurrenceStatuses.Cancelled, Now.AddHours( -1 ) ),
				ReportRules.Next( cancelling( 1 ), Retry, RunResults.Failed, Now ) );
		Assert.Equal(
				( OccurrenceStatuses.Cancelled, Now.AddHours( -1 ) ),
				ReportRules.Next( cancelling( 3 ), Retry, RunResults.Failed, Now ) );
	}

	// The re-take beyond the limit (attempt 4 of 3) fails just the same.
	[Theory]
	[InlineData( 3 )]
	[InlineData( 4 )]
	public void FailureWithNoAttemptLeftFailsTheOccurrence( int attempt )
	{
		Assert.Equal(
				( OccurrenceStatuses.Failed, Now.AddHours( -1 ) ),
				ReportRules.Next( Reported( attempt ), Retry, RunResults.Failed, Now ) );
	}
}
