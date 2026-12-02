using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// The rules every transition shares about one occurrence: who holds it, whether an attempt is
	// left, and which occurrence follows it (docs/design/occurrences.md, section 5). Pure functions of
	// the rows a transition has locked and the time it read after locking them.
	internal static class OccurrenceRules
	{
		// The triggers of the recurrence's own occurrences, the chain NextAfter continues: every
		// trigger but MANUAL.
		public static IReadOnlyCollection<string> ChainTriggers { get; } = new[] { RunTriggers.Schedule, RunTriggers.Misfire };

		// The status of an occurrence the schedule creates now: PAUSED while it is paused, so that it
		// waits for resume, otherwise PENDING. Registration, run-now, a recurrence change, enable,
		// resume and a conclusion all create occurrences with it.
		public static string StatusFor( ScheduleState state ) =>
			state.Paused ? OccurrenceStatuses.Paused : OccurrenceStatuses.Pending;

		// A new occurrence of the schedule with the given status, due at its scheduled time, never
		// claimed. Both the scheduler (registration, run-now, a recurrence change, enable, resume) and
		// the coordinator (the next occurrence after a conclusion) create occurrences this way. domain
		// and jobType are copied from the definition, so the claim can select by them without reading
		// the schedule.
		public static OccurrenceInfo New( string schedule, ScheduleDefinition definition, string identifier,
										DateTime scheduledFor, string trigger, string status, DateTime now ) =>
			new()
			{
				Identifier = identifier,
				Schedule = schedule,
				Domain = definition.Domain,
				JobType = definition.JobType,
				ScheduledFor = scheduledFor,
				DueAt = scheduledFor,
				Trigger = trigger,
				Status = status,
				Attempt = 0,
				Created = now
			};

		// Whether run is the running occurrence's current run and holder holds its claim: the condition
		// for renewing, releasing or reporting it. PAUSING and CANCELLING occurrences are running too:
		// their run finishes. A run of an earlier claim of the same occurrence (the
		// worker re-took it after a restart, or the claim lapsed and it was claimed again) is not.
		// The lease's expiry is not checked: a lapsed claim that no claim has reached since is still
		// the holder's own.
		public static bool IsHeldBy( OccurrenceInfo occurrence, string run, string holder ) =>
			OccurrenceStatuses.Running.Contains( occurrence.Status ) && occurrence.Run == run &&
			occurrence.Lease?.ClaimedBy == holder;

		// Whether the occurrence may be claimed again under the retry policy. Attempt counts the claims
		// made so far, so attempts are left while it is below MaximumAttempts.
		public static bool HasAttemptLeft( OccurrenceInfo occurrence, RetryPolicy retry ) =>
			occurrence.Attempt < retry.MaximumAttempts;

		// The scheduled time of the occurrence to create once ended concluded (COMPLETED or FAILED) or
		// was skipped by its misfire policy at now; null when none is created. live is the schedule's
		// live occurrences as read under its lock (ended among them or not); latest is the latest
		// scheduled time among all its non-MANUAL occurrences, concluded ones included (null for none).
		//
		// The recurrence's occurrences form one chain per schedule, with one live head at a time.
		// - A MANUAL occurrence is outside the chain: it creates nothing. Continuing the recurrence
		//   from its time would start a second chain beside the schedule's own, and shift an
		//   interval's grid.
		// - While another live non-MANUAL occurrence exists, that one is the chain's head, and nothing
		//   is created. This is what ends an old chain after a recurrence change created the new
		//   recurrence's first occurrence, whether that one is still in the future or already due.
		// - The chain continues after its latest occurrence, not only after ended: once a recurrence
		//   change's occurrence concluded before an older one (the older one waiting for a retry, say),
		//   stepping from the older one could produce a scheduled time the schedule already had, which
		//   the unique (schedule, scheduledFor) key would refuse at every report.
		// - RUN_ALL runs every missed occurrence, so it steps once from that latest scheduled time,
		//   which may still be in the past: a backlog is worked through one occurrence at a time. It
		//   never steps to a time at or before the schedule's last enable (LastEnabled): enable skips
		//   the disabled period, and an occurrence a disable kept that concludes after the enable must
		//   not backfill that period one occurrence at a time. Occurrences inserted by a RUN_ALL resume
		//   are explicit rows, untouched by this.
		//   FIRE_ONCE and SKIP continue with the first occurrence after now, keeping an interval's
		//   phase.
		// - Nothing is created for a disabled or a deleted schedule (design section 5, rule 2).
		// - Null as well when the recurrence is exhausted (past NotAfter): the schedule is finished.
		// The created occurrence's status is StatusFor's.
		public static DateTime? NextAfter( ScheduleInfo schedule, OccurrenceInfo ended,
											IReadOnlyCollection<OccurrenceInfo> live, DateTime? latest, DateTime now )
		{
			ScheduleDefinition definition = schedule.Definition;

			if( !schedule.State.Enabled || schedule.State.Deleted is not null || ended.Trigger == RunTriggers.Manual )
				return null;

			if( live.Any( occurrence => occurrence.Identifier != ended.Identifier && occurrence.Trigger != RunTriggers.Manual ) )
				return null;

			DateTime previous = latest is not null && latest.Value > ended.ScheduledFor ? latest.Value : ended.ScheduledFor;
			DateTime? enabled = schedule.State.LastEnabled?.Timestamp;
			DateTime after = definition.MisfirePolicy.Handling != MisfireHandlings.RunAll ? now
							: enabled is not null && enabled.Value > previous ? enabled.Value
							: previous;

			return RecurrenceCalculator.GetNextOccurrence( definition.Recurrence, previous, after );
		}
	}
}
