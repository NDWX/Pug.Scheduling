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
		// the coordinator (the next occurrence after a conclusion or a first claim) create occurrences
		// this way. The domain, the job type and AllowMultipleInstances are copied from the definition,
		// so the claim can select by them without reading the schedule.
		public static OccurrenceInfo New( string schedule, ScheduleDefinition definition, string identifier,
										DateTime scheduledFor, string trigger, string status, DateTime now ) =>
			new()
			{
				Identifier = identifier,
				Schedule = schedule,
				Domain = definition.Domain,
				JobType = definition.JobType,
				AllowMultipleInstances = definition.AllowMultipleInstances,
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

		// When an occurrence that takes status at now ended (OccurrenceInfo.Ended): now for a terminal
		// status, null for a live one. Every write of an occurrence's status records it this way.
		public static DateTime? EndedAt( string status, DateTime now ) =>
			OccurrenceStatuses.Terminal.Contains( status ) ? now : null;

		// Whether an enable would revive the occurrence (ManagementRules.Enable): CANCELLED by a disable,
		// never claimed, and still scheduled after now. Such an occurrence ran nothing, so it is the one
		// terminal occurrence that can become live again. The definition update keeps its copies current
		// (DefinitionRules.Update) and retention keeps it (RetentionRules.Removable) for that reason.
		public static bool IsRevivable( OccurrenceInfo occurrence, DateTime now ) =>
			occurrence.Status == OccurrenceStatuses.Cancelled && occurrence.Run is null && occurrence.ScheduledFor > now;

		// Whether the occurrence holds the schedule's chain (see NextAfter) under definition: while one
		// does, nothing creates the chain's next occurrence. It holds it when it is live, of the
		// recurrence (not MANUAL), and either
		// - the schedule runs one instance at a time (AllowMultipleInstances off): then in any live
		//   status, running included, since the next occurrence is created only when it concludes; or
		// - the schedule allows multiple instances: then only while it was never claimed (Run null).
		//   Its first claim moved the chain on (ClaimDecision.AdvancesChain), so a claimed one, running
		//   or waiting for a retry, no longer holds it.
		// It is the one rule deciding who blocks the chain, for the coordinator (NextAfter) and the
		// scheduler (ManagementRules, DefinitionRules) alike.
		public static bool HoldsChain( OccurrenceInfo occurrence, ScheduleDefinition definition ) =>
			OccurrenceStatuses.Live.Contains( occurrence.Status ) && occurrence.Trigger != RunTriggers.Manual &&
			( !definition.AllowMultipleInstances || occurrence.Run is null );

		// Whether the occurrence may be claimed again under the retry policy. Attempt counts the claims
		// made so far, so attempts are left while it is below MaximumAttempts.
		public static bool HasAttemptLeft( OccurrenceInfo occurrence, RetryPolicy retry ) =>
			occurrence.Attempt < retry.MaximumAttempts;

		// The scheduled time of the occurrence to create when the chain moves on from current at now;
		// null when none is created. The chain moves on from its current occurrence when that one
		// concluded (COMPLETED or FAILED) or was skipped by its misfire policy, and, for a schedule that
		// allows multiple instances, when it was claimed for the first time
		// (ClaimDecision.AdvancesChain). current is null when the chain moves on without one: a
		// definition update turned AllowMultipleInstances on while the schedule's occurrence runs
		// (DefinitionRules.Update). live is the schedule's live occurrences as read under its lock
		// (current among them or not); latest is the latest scheduled time among all its
		// non-MANUAL occurrences, concluded ones included (null for none).
		//
		// The recurrence's occurrences form one chain per schedule. Its invariant: a next occurrence is
		// created only by a transition after which nothing holds the chain (HoldsChain), and always
		// after the chain's latest scheduled time.
		// - A MANUAL occurrence is outside the chain: it creates nothing. Continuing the recurrence
		//   from its time would start a second chain beside the schedule's own, and shift an
		//   interval's grid.
		// - While another occurrence holds the chain, that one is the chain's head, and nothing is
		//   created. This is what ends an old chain after a recurrence change created the new
		//   recurrence's first occurrence, whether that one is still in the future or already due.
		// - The chain continues after its latest occurrence, not only after current: once a recurrence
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
		public static DateTime? NextAfter( ScheduleInfo schedule, OccurrenceInfo current,
											IReadOnlyCollection<OccurrenceInfo> live, DateTime? latest, DateTime now )
		{
			ScheduleDefinition definition = schedule.Definition;

			if( !schedule.State.Enabled || schedule.State.Deleted is not null || current?.Trigger == RunTriggers.Manual )
				return null;

			if( live.Any( occurrence => occurrence.Identifier != current?.Identifier && HoldsChain( occurrence, definition ) ) )
				return null;

			DateTime? continued = current is null || ( latest is not null && latest.Value > current.ScheduledFor )
								? latest
								: current.ScheduledFor;

			// No occurrence of the recurrence ever existed: there is no chain to continue.
			if( continued is null )
				return null;

			DateTime previous = continued.Value;
			DateTime? enabled = schedule.State.LastEnabled?.Timestamp;
			DateTime after = definition.MisfirePolicy.Handling != MisfireHandlings.RunAll ? now
							: enabled is not null && enabled.Value > previous ? enabled.Value
							: previous;

			return RecurrenceCalculator.GetNextOccurrence( definition.Recurrence, previous, after );
		}
	}
}
