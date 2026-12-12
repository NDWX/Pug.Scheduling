using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// What a claim does with a candidate occurrence, as decided by ClaimRules.Decide.
	internal enum ClaimAction
	{
		// Nothing: the occurrence no longer qualifies (not due, not claimable in its status, its
		// schedule of another job type, the schedule's instance limit reached, a live claim held by
		// another worker, or, for a shared claim, excluded from shared claims).
		PassOver,

		// Claim again an IN_PROGRESS occurrence the claiming worker holds: the same claimant and
		// worker number after a restart (D20), even while the lease is live. Its previous run is
		// finished as ABORTED and a new run starts.
		Retake,

		// Return an IN_PROGRESS occurrence whose lease lapsed (its worker is taken to have crashed)
		// to PENDING, due now, finishing its run as ABORTED. It is then claimed like any other PENDING
		// occurrence, by this claim or a later one.
		PutBack,

		// Fail the occurrence: no attempt is left for the claim it would need. A conclusion, so the
		// schedule's next occurrence is created.
		Exhaust,

		// Claim the PENDING occurrence: a new run starts. With AdvancesChain, the schedule's next
		// occurrence is created too.
		Start,

		// End the run of a PAUSING or CANCELLING occurrence whose lease lapsed or that the claiming
		// worker holds (design section 6, rule 3): its run is over and no report will come, so the
		// occurrence becomes PAUSED or CANCELLED, its run finished as ABORTED. Not re-taken: the
		// schedule no longer wants it run.
		Finish,

		// The candidate breaks an invariant of the management actions: a PENDING occurrence of a
		// paused or deleted schedule. Passed over and logged at Error, never repaired here.
		Inconsistent,

		// Pass over the late occurrence without running it, as its misfire policy says (SKIPPED).
		Skip
	}

	// The decision, with the trigger of the run that a Retake or a Start records (a RunTriggers value).
	// AdvancesChain is true for one kind of Start only: the first claim of an occurrence that the
	// recurrence produced (not a MANUAL one), when the schedule allows multiple instances. For such a
	// schedule the chain moves on at the first claim rather than at the conclusion (design section 5,
	// rule 3). The claim therefore also creates the schedule's next occurrence, exactly as a conclusion
	// would (OccurrenceRules.NextAfter), so that the next occurrence can start while this one runs.
	internal readonly record struct ClaimDecision( ClaimAction Action, string RunTrigger = null, bool AdvancesChain = false );

	// The claim's rule (docs/design/occurrences.md, sections 6 and 9). A pure function of the
	// candidate occurrence and its schedule as locked, the schedule's live occurrences read under that
	// lock, the domain's instance limit and exclusions, and the time read after locking. The claim's SQL
	// (IDataSession.GetHeldClaimDomainsAsync, GetDueClaimDomainsAsync and the candidate reads) is a
	// coarse pre-filter mirroring it.
	internal static class ClaimRules
	{
		private static readonly ClaimDecision PassOver = new( ClaimAction.PassOver );

		// jobType is the claim's job-type filter (null for any); holder is the claiming worker,
		// "{claimant}/{worker}"; maximumInstances is the domain's effective
		// DomainSettings.MaximumInstances, which applies when the schedule allows multiple instances.
		// exclusions are the domain's DomainExclusions for a shared claim, and empty for a dedicated
		// one, which exclusions do not concern.
		public static ClaimDecision Decide( OccurrenceInfo candidate, ScheduleInfo schedule,
											IReadOnlyCollection<OccurrenceInfo> live, string jobType, string holder,
											int maximumInstances, IReadOnlyCollection<DomainExclusion> exclusions,
											DateTime now )
		{
			ScheduleDefinition definition = schedule.Definition;

			// Whether an occurrence may be claimed is its status, which every management action keeps in
			// step with the schedule's flags: a pause turns PENDING into PAUSED, a disable or a delete
			// cancels, and work kept by a disable stays PENDING and is claimed while the schedule is
			// disabled. The job type is the schedule's: the copy the candidate read selected by may
			// predate a definition update.
			if( jobType is not null && definition.JobType != jobType )
				return PassOver;

			ExecutionLease lease = candidate.Lease;

			// An exclusion leaves the domain's work of its job type (or of every job type) to the domain's
			// dedicated claims, judged by the schedule's job type as locked, like the filter above. The
			// caller's own running occurrence is the exception: it is re-taken or finished whatever the
			// exclusions, since the worker may hold an unrecorded success of it to replay (D29).
			bool ownHeld = OccurrenceStatuses.Running.Contains( candidate.Status ) && lease?.ClaimedBy == holder;

			if( !ownHeld && exclusions.Any( exclusion => exclusion.Domain == definition.Domain &&
														( exclusion.JobType is null || exclusion.JobType == definition.JobType ) ) )
				return PassOver;

			RetryPolicy retry = definition.RetryPolicy;

			if( candidate.Status == OccurrenceStatuses.InProgress )
			{
				if( lease?.ClaimedBy == holder )
					// One re-take beyond the limit (at Attempt == MaximumAttempts): the restarted worker
					// may hold an unrecorded success to replay (D29), or a failure to report. Any later
					// re-take fails the occurrence.
					return candidate.Attempt <= retry.MaximumAttempts
								? new ClaimDecision( ClaimAction.Retake, RunTriggers.Retry )
								: new ClaimDecision( ClaimAction.Exhaust );

				// A live claim of another worker is left alone.
				if( lease is not null && lease.Expiry > now )
					return PassOver;

				return OccurrenceRules.HasAttemptLeft( candidate, retry )
							? new ClaimDecision( ClaimAction.PutBack )
							: new ClaimDecision( ClaimAction.Exhaust );
			}

			if( candidate.Status == OccurrenceStatuses.Pausing || candidate.Status == OccurrenceStatuses.Cancelling )
			{
				// The holder restarted, or its claim lapsed: the run is over either way.
				return lease is null || lease.ClaimedBy == holder || lease.Expiry <= now
							? new ClaimDecision( ClaimAction.Finish )
							: PassOver;
			}

			if( candidate.Status != OccurrenceStatuses.Pending )
				return PassOver;

			// Paused ⇒ no PENDING occurrence, deleted ⇒ none (the management actions' invariants).
			if( schedule.State.Paused || schedule.State.Deleted is not null )
				return new ClaimDecision( ClaimAction.Inconsistent );

			if( candidate.DueAt > now )
				return PassOver;

			// The instance limit: one run of the schedule at a time, or the domain's maximum when the
			// schedule allows multiple instances. PAUSING and CANCELLING runs count, being still under way;
			// so do MANUAL ones. A limit lowered below what runs stops no run: it only refuses new starts
			// until fewer run than the limit.
			int limit = definition.AllowMultipleInstances ? maximumInstances : 1;

			if( live.Count( other => other.Identifier != candidate.Identifier &&
									OccurrenceStatuses.Running.Contains( other.Status ) ) >= limit )
				return PassOver;

			if( !OccurrenceRules.HasAttemptLeft( candidate, retry ) )
				return new ClaimDecision( ClaimAction.Exhaust );

			// Claimed before: a retry, or put back or released. Its work has already started, so it is
			// never classified as a misfire, and the run is a RETRY. The occurrence's Run tells, not its
			// Attempt: a release on shutdown gives the attempt back (down to 0), while every transition
			// after a claim (report, put-back, release) keeps Run, the last run.
			if( candidate.Run is not null )
				return new ClaimDecision( ClaimAction.Start, RunTriggers.Retry );

			// From here on the occurrence was never claimed: starting it is its first claim, which moves a
			// multi-instance schedule's chain on (a MANUAL occurrence is outside the chain).
			bool advancesChain = definition.AllowMultipleInstances && candidate.Trigger != RunTriggers.Manual;

			// A manual run is asked for now, whenever it is claimed: never a misfire either.
			if( candidate.Trigger == RunTriggers.Manual || !IsLate( candidate, definition, now ) )
				return new ClaimDecision( ClaimAction.Start, candidate.Trigger, advancesChain );

			return definition.MisfirePolicy.Handling switch
			{
				MisfireHandlings.Skip => new ClaimDecision( ClaimAction.Skip ),

				// FIRE_ONCE runs the latest of the late occurrences and skips the earlier ones. The
				// candidates are read oldest first, so an earlier one is skipped here and the next
				// attempt reaches the later one.
				MisfireHandlings.FireOnce when live.Any(
						other => other.Identifier != candidate.Identifier && other.Status == OccurrenceStatuses.Pending &&
								other.Run is null && other.Trigger != RunTriggers.Manual &&
								other.ScheduledFor > candidate.ScheduledFor && IsLate( other, definition, now ) ) =>
					new ClaimDecision( ClaimAction.Skip ),

				_ => new ClaimDecision( ClaimAction.Start, RunTriggers.Misfire, advancesChain )
			};
		}

		// Late beyond the misfire threshold.
		private static bool IsLate( OccurrenceInfo occurrence, ScheduleDefinition definition, DateTime now ) =>
			now - occurrence.ScheduledFor > definition.MisfirePolicy.Threshold;
	}
}
