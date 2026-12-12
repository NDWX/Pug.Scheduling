using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// Claim held by a worker on an occurrence's current run (OccurrenceInfo.Lease). Stored on the
	// occurrence row and written only by the execution coordinator's transitions: set when the
	// occurrence is claimed, renewed by the worker's heartbeat, and cleared when the run is reported or
	// the claim is released. Expiry is what makes crashed workers recoverable: once it passes, the next
	// claim that reaches the occurrence puts it back to PENDING (finishing the interrupted run as
	// ABORTED), and it is claimed again as a new run, yielding at-least-once execution. A lapsed lease
	// stays on the occurrence until then, and its holder's report is still accepted until then.
	[DataContract]
	public record ExecutionLease
	{
		// The occurrence's current run: the run the claim is on.
		[Required, DataMember( IsRequired = true )]
		public string Run
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The worker holding the claim, as "{claimant}/{worker}".
		[Required, DataMember( IsRequired = true )]
		public string ClaimedBy
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// UTC time after which the claim no longer excludes other workers.
		[Required, DataMember( IsRequired = true )]
		public DateTime Expiry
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
