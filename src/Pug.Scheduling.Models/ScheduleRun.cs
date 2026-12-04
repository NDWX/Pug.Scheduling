using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// Record of one claim of an occurrence (one execution attempt), or of an occurrence skipped by the
	// misfire policy: the execution audit trail. (Schedule, ScheduledFor, Attempt) is unique among the
	// runs that were not ABORTED, one run per claim: the at-least-once deduplication backstop. A run
	// released on shutdown (ABORTED) gives its attempt back, so the next claim may repeat it.
	[DataContract]
	public record ScheduleRun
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

		// Identifier of the schedule this run belongs to.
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

		// The occurrence this run executes (OccurrenceInfo.Identifier).
		[Required, DataMember( IsRequired = true )]
		public string Occurrence
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Denormalized from the schedule so run history remains domain-filterable on its own.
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

		// The occurrence this run executes (UTC): the planned fire time, not when execution
		// actually started. With Schedule it is the occurrence's idempotency key; with Attempt as well,
		// the run's.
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

		[Required, DataMember( IsRequired = true )]
		public DateTime Started
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Null while the run is still executing. A run that was interrupted is finished with the
		// result ABORTED (RunResults.Aborted) when its occurrence is claimed again or released.
		[DataMember]
		public DateTime? Finished
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Which claim of its occurrence this run is: 1 for the first, 2 for the second, … (a retry, or
		// a claim again after a crash). 0 for a SKIPPED run, which no claim made.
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

		// Well-known RunTriggers value: what initiated this run.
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

		// Well-known RunResults value — the worker's classification of the run (a timeout or a
		// quota/misfire skip is not the handler's report); null while the run is still executing.
		[DataMember]
		public string Result
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Outcome reported by the job handler; null while the run is still executing, and for
		// runs that never reached the handler (e.g. SKIPPED).
		[DataMember]
		public JobOutcome Outcome
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The worker ("{claimant}/{worker}") that claimed the run, or whose claim skipped it (SKIPPED).
		// An audit record only: the authority over who may renew or report the run is its
		// occurrence's lease (OccurrenceInfo.Lease).
		[DataMember]
		public string ClaimedBy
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
