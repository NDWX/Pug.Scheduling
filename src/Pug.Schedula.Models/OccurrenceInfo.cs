using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// One occurrence of a schedule: a record that the schedule must run at a given time, with its own
	// status, attempts, lease and last report (docs/design/occurrences.md). Maintained only by the
	// scheduler and the execution coordinator.
	[DataContract]
	public record OccurrenceInfo
	{
		[Required, DataMember( IsRequired = true )]
		public string Identifier
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The schedule the occurrence belongs to.
		[Required, DataMember( IsRequired = true )]
		public string Schedule
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The schedule's domain, copied onto the occurrence so the claim can select by domain without
		// reading the schedule. The domain of a schedule never changes.
		[Required, DataMember( IsRequired = true )]
		public string Domain
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The schedule's job type, copied for the same reason and rewritten when the schedule's
		// definition changes it. The job type a run executes is read from the schedule at claim.
		[Required, DataMember( IsRequired = true )]
		public string JobType
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The schedule's ScheduleDefinition.AllowMultipleInstances, copied for the same reason (the
		// claim's pre-filter counts running siblings only for occurrences that allow several) and
		// rewritten on the live occurrences when a definition update changes it.
		[DataMember]
		public bool AllowMultipleInstances
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The time the recurrence produced for the occurrence (UTC), or the time run-now was requested
		// for a MANUAL one. With Schedule it is the idempotency key handlers use, and it never changes.
		[Required, DataMember( IsRequired = true )]
		public DateTime ScheduledFor
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// When the occurrence may next be claimed (UTC): ScheduledFor, except while a retry waits out
		// its backoff, or after the occurrence was put back or released (then the time of that).
		[Required, DataMember( IsRequired = true )]
		public DateTime DueAt
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Well-known RunTriggers value: how the occurrence arose. SCHEDULE (the recurrence) or MANUAL
		// (run-now). Never changes; the trigger of each run is on the run (ScheduleRun.Trigger).
		[Required, DataMember( IsRequired = true )]
		public string Trigger
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Well-known OccurrenceStatuses value.
		[Required, DataMember( IsRequired = true )]
		public string Status
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The number of claims so far: 0 until the first claim, then 1, 2, … Each claim increments it,
		// including the re-take or put-back of a run whose worker crashed; releasing a claim on
		// shutdown (IExecutionCoordinator.AbandonClaimAsync) gives the attempt back.
		[Required, DataMember( IsRequired = true )]
		public int Attempt
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The occurrence's current or last run (ScheduleRun.Identifier); null until its first claim.
		// The authority on which run may renew or report: a run of an earlier claim of the occurrence
		// is refused.
		[DataMember]
		public string Run
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The current claim: set only while the occurrence is IN_PROGRESS. Expiry in the past means
		// the claim lapsed; the next claim that reaches the occurrence puts it back to PENDING.
		[DataMember]
		public ExecutionLease Lease
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// When the current or last claim was made (UTC); null until the first claim.
		[DataMember]
		public DateTime? ClaimedAt
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Well-known RunResults value of the last report; null until reported, and cleared by each claim.
		[DataMember]
		public string LastResult
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The handler's outcome in the last report; null until reported, and cleared by each claim.
		[DataMember]
		public JobOutcome LastOutcome
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// When the occurrence reached a terminal status (OccurrenceStatuses.Terminal: COMPLETED, FAILED,
		// CANCELLED or SKIPPED), UTC; null while it is live. Retention measures an occurrence's age
		// from it (IScheduleRetention). Cleared when an enable revives a CANCELLED occurrence.
		[DataMember]
		public DateTime? Ended
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// When the occurrence was created (UTC).
		[Required, DataMember( IsRequired = true )]
		public DateTime Created
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}
	}
}
