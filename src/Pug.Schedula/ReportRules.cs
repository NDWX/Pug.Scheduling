using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// What a worker's report does to the IN_PROGRESS occurrence it holds (docs/design/occurrences.md,
	// section 7). A pure function of the occurrence as locked, the schedule's retry policy, the
	// reported result and the time read after locking.
	internal static class ReportRules
	{
		// The occurrence's new status and due time, by its status at the report:
		//
		// | Status at report | Success   | Failure, attempt left        | Failure, none left        |
		// | IN_PROGRESS      | COMPLETED | PENDING, due now + backoff   | FAILED                    |
		// | PAUSING          | COMPLETED | PAUSED, due now + backoff    | PAUSED, due time unchanged |
		// | CANCELLING       | COMPLETED | CANCELLED                    | CANCELLED                 |
		//
		// COMPLETED and FAILED are conclusions. The backoff is Backoff * 2^(attempt - 1), where attempt
		// counts the claims made so far (1 after the first run, so the first retry waits Backoff); a
		// PAUSED retry keeps that due time through the pause. A PAUSED occurrence with no attempt left
		// fails at its first claim after resume (ClaimRules). TIMED_OUT is a failure. Otherwise the due
		// time is left as it was.
		public static (string Status, DateTime DueAt) Next( OccurrenceInfo occurrence, RetryPolicy retry, string result,
															DateTime now )
		{
			if( result == RunResults.Succeeded )
				return ( OccurrenceStatuses.Completed, occurrence.DueAt );

			if( occurrence.Status == OccurrenceStatuses.Cancelling )
				return ( OccurrenceStatuses.Cancelled, occurrence.DueAt );

			bool pausing = occurrence.Status == OccurrenceStatuses.Pausing;

			if( OccurrenceRules.HasAttemptLeft( occurrence, retry ) )
				return ( pausing ? OccurrenceStatuses.Paused : OccurrenceStatuses.Pending,
						now + retry.Backoff * Math.Pow( 2, Math.Max( occurrence.Attempt, 1 ) - 1 ) );

			return ( pausing ? OccurrenceStatuses.Paused : OccurrenceStatuses.Failed, occurrence.DueAt );
		}
	}
}
