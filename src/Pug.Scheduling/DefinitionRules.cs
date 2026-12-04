using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// How a definition update affects the schedule's occurrences (docs/design/occurrences.md, section
	// 8.6, as amended by issue #53). A pure function of the schedule's current definition, the new
	// one, its live occurrences as read under its lock, and the time read after locking.
	internal static class DefinitionRules
	{
		// The occurrences to delete, the scheduled time of the occurrence to create, and the
		// occurrences whose copy of the job type to rewrite. live is the schedule's live occurrences, and
		// future every occurrence of it scheduled after now, whatever its status; both are read under
		// the schedule's lock.
		//
		// When the recurrence changed, every future occurrence that was never claimed (its Run is null)
		// is deleted, whatever its status: it came from the old recurrence and should never have
		// existed. That includes one a disable cancelled (CANCELLED). Left in place, it would be revived
		// by an enable (ManagementRules.Enable) although the old recurrence produced it, and an
		// occurrence of the new recurrence at the same time would break the unique (schedule,
		// scheduledFor) key. The next occurrence is then computed from the new recurrence as at
		// registration (null when exhausted).
		//
		// An unchanged recurrence keeps every occurrence: recomputing would move an interval schedule's
		// next run to now plus the interval on any edit, a payload change for instance.
		//
		// Occurrences already due, running or waiting for a retry are kept either way; they run with
		// the new definition, read from the schedule at each claim. A running one that concludes
		// creates no next occurrence while the new one exists (OccurrenceRules.NextAfter). A disabled
		// schedule gets no new occurrence (enable creates it); the caller gives a created one
		// OccurrenceRules.StatusFor's status (PAUSED while paused).
		//
		// A changed job type is copied onto the live occurrences that are kept, which the claim selects
		// by; concluded ones keep the job type they ran under. The created occurrence gets the new one.
		public static (IReadOnlyList<string> Delete, DateTime? Create, IReadOnlyList<string> Retype) Update(
			ScheduleInfo schedule, ScheduleDefinition definition, IReadOnlyCollection<OccurrenceInfo> live,
			IReadOnlyCollection<OccurrenceInfo> future, DateTime now )
		{
			ScheduleDefinition current = schedule.Definition;

			List<string> delete =
				definition.Recurrence == current.Recurrence
					? new List<string>()
					: future.Where( occurrence => occurrence.ScheduledFor > now && occurrence.Run is null )
						.Select( occurrence => occurrence.Identifier )
						.ToList();

			DateTime? create = definition.Recurrence == current.Recurrence || !schedule.State.Enabled
									? null
									: RecurrenceCalculator.GetFirstOccurrence( definition.Recurrence, now );

			List<string> retype =
				definition.JobType == current.JobType
					? new List<string>()
					: live.Select( occurrence => occurrence.Identifier ).Except( delete ).ToList();

			return ( delete, create, retype );
		}
	}
}
