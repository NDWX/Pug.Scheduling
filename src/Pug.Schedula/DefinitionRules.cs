using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// How a definition update affects the schedule's occurrences (docs/design/occurrences.md, section
	// 8.6, as amended by issue #53). A pure function of the schedule's current definition, the new
	// one, its live occurrences as read under its lock, and the time read after locking.
	internal static class DefinitionRules
	{
		// The occurrences to delete, the scheduled time of the occurrence to create, and the
		// occurrences whose copies of the definition (job type, AllowMultipleInstances) to rewrite. live
		// is the schedule's live occurrences, future every occurrence of it scheduled after now, whatever
		// its status, and latest the latest scheduled time of its occurrences of the recurrence
		// (concluded ones included; null for none); all are read under the schedule's lock.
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
		// AllowMultipleInstances turned on with the recurrence unchanged: a running occurrence of the
		// recurrence held the chain until it concluded, and now no longer does (OccurrenceRules.HoldsChain
		// under the new definition). When nothing else holds it, the chain moves on at once, exactly as
		// at a first claim (OccurrenceRules.NextAfter, without a current occurrence), so the next
		// occurrence may start beside the running one rather than only after it (issue #53, stage 3). Turned
		// off, nothing is created: the next occurrence, if any, already exists and now waits until no
		// run of the schedule is left, and running ones are not stopped.
		//
		// A changed job type or AllowMultipleInstances is copied onto the occurrences that are kept and
		// can still run, which the claim selects by; concluded ones keep the job type they ran under. The
		// invariant: every occurrence that can become live carries the definition's current copies. That
		// is the live occurrences, and also the future CANCELLED ones an enable would revive
		// (OccurrenceRules.IsRevivable): revived with an old job type, an occurrence would never be read by
		// the new job type's workers, and the chain would stall behind it. The created occurrence gets the
		// new copies.
		public static (IReadOnlyList<string> Delete, DateTime? Create, IReadOnlyList<string> Recopy) Update(
			ScheduleInfo schedule, ScheduleDefinition definition, IReadOnlyCollection<OccurrenceInfo> live,
			IReadOnlyCollection<OccurrenceInfo> future, DateTime? latest, DateTime now )
		{
			ScheduleDefinition current = schedule.Definition;

			List<string> delete =
				definition.Recurrence == current.Recurrence
					? new List<string>()
					: future.Where( occurrence => occurrence.ScheduledFor > now && occurrence.Run is null )
						.Select( occurrence => occurrence.Identifier )
						.ToList();

			DateTime? create =
				!schedule.State.Enabled ? null
				: definition.Recurrence != current.Recurrence ? RecurrenceCalculator.GetFirstOccurrence( definition.Recurrence, now )
				: definition.AllowMultipleInstances && !current.AllowMultipleInstances
					? OccurrenceRules.NextAfter( schedule with { Definition = definition }, null, live, latest, now )
				: null;

			List<string> recopy =
				definition.JobType == current.JobType && definition.AllowMultipleInstances == current.AllowMultipleInstances
					? new List<string>()
					: live.Concat( future.Where( occurrence => OccurrenceRules.IsRevivable( occurrence, now ) ) )
						.Select( occurrence => occurrence.Identifier )
						.Distinct()
						.Except( delete )
						.ToList();

			return ( delete, create, recopy );
		}
	}
}
