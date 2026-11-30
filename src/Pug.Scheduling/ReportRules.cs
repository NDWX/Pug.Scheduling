using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// What a worker's report does to the IN_PROGRESS occurrence it holds (docs/design/occurrences.md,
	// section 7). A pure function of the occurrence as locked, the schedule's retry policy, the
	// reported result and the time read after locking.
	internal static class ReportRules
	{
		// The occurrence's new status and due time:
		// - success: COMPLETED, a conclusion;
		// - failure with an attempt left: PENDING again, due after the exponential backoff
		//   Backoff * 2^(attempt - 1) from now, where attempt counts the claims made so far (1 after
		//   the first run, so the first retry waits Backoff);
		// - failure with no attempt left: FAILED, a conclusion.
		// TIMED_OUT is a failure. The due time of a conclusion is left as it was.
		public static (string Status, DateTime DueAt) Next( OccurrenceInfo occurrence, RetryPolicy retry, string result,
															DateTime now )
		{
			if( result == RunResults.Succeeded )
				return ( OccurrenceStatuses.Completed, occurrence.DueAt );

			if( OccurrenceRules.HasAttemptLeft( occurrence, retry ) )
				return ( OccurrenceStatuses.Pending,
						now + retry.Backoff * Math.Pow( 2, Math.Max( occurrence.Attempt, 1 ) - 1 ) );

			return ( OccurrenceStatuses.Failed, occurrence.DueAt );
		}
	}
}
