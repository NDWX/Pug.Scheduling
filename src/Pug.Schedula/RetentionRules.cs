using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// What retention may remove (docs/design/occurrences.md, section 12, as resolved in section 17). Pure
	// functions of what the retention unit read under the schedule's lock, the cutoffs (now less a
	// retention period) and the time read after locking.
	internal static class RetentionRules
	{
		// The identifiers of the occurrences among ended that may be removed, with their runs. ended is
		// some of the schedule's occurrences that ended before cutoff (OccurrenceInfo.Ended); latest is the
		// latest scheduled time of the schedule's occurrences of the recurrence (null for none). An
		// occurrence is removed only when it is terminal and ended before cutoff, and it is neither
		// - the chain's latest occurrence (not MANUAL, scheduled at latest): every occurrence the
		//   schedule creates follows it (OccurrenceRules.NextAfter, a RUN_ALL resume, enable), so
		//   removing it would let the chain re-create, and run again, a scheduled time it already had;
		//   nor
		// - a future CANCELLED occurrence never claimed: an enable revives it (ManagementRules.Enable).
		// A live occurrence is never removed, whatever was read.
		public static IReadOnlyList<string> Removable( IReadOnlyCollection<OccurrenceInfo> ended, DateTime? latest,
														DateTime cutoff, DateTime now ) =>
			ended.Where(
						occurrence => OccurrenceStatuses.Terminal.Contains( occurrence.Status ) &&
									occurrence.Ended is not null && occurrence.Ended.Value < cutoff &&
									!( occurrence.Trigger != RunTriggers.Manual && occurrence.ScheduledFor == latest ) &&
									!OccurrenceRules.IsRevivable( occurrence, now ) )
				.Select( occurrence => occurrence.Identifier )
				.ToList();

		// Whether the deleted schedule may be removed for good, with its occurrences and runs: it was
		// deleted before cutoff, and nothing of it is live (live is its live occurrences; a run still
		// finishing as CANCELLING keeps it until that run ends, or until a claim finishes it after a
		// lapse). A schedule that is not deleted is never removed.
		public static bool ScheduleRemovable( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live,
											DateTime cutoff ) =>
			schedule.State.Deleted is not null && schedule.State.Deleted.Timestamp < cutoff && live.Count == 0;
	}
}
