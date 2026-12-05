using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// Runtime status snapshot of a worker instance, for management/diagnostics surfaces. Lives
	// with the models (rather than the worker implementation) so management surfaces — the
	// WebApi and its client — can report worker status without depending on the worker host.
	[DataContract]
	public record WorkerInfo
	{
		// Identity the worker claims jobs under (its group's); also the identifier its management
		// ACLs are qualified by.
		[Required, DataMember( IsRequired = true )]
		public string Claimant
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The worker's number, unique within its host (1 or greater); the coordinator holds its
		// claims as "Claimant/Worker", and management endpoints address it by this number.
		[Required, DataMember( IsRequired = true )]
		public int Worker
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The only job type the worker claims; null when it claims any type.
		[DataMember]
		public string JobType
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The only domain the worker claims in (a dedicated worker group); null when it makes shared
		// claims, in every domain the coordinator's rotation offers it.
		[DataMember]
		public string Domain
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Whether an operator paused the worker's claiming. A worker never pauses itself.
		[Required, DataMember( IsRequired = true )]
		public bool Paused
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Why the coordinator is refusing the worker (a WorkerFaults value); null when it is not.
		// Independent of Paused: the worker keeps retrying, and the fault clears by itself once the
		// coordinator answers again. It reflects the last claim answered or refused, dated by
		// LastPoll, so it may stay set while the worker is paused or at its detached limit and not
		// polling.
		[DataMember]
		public string Fault
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Null until the worker's first poll.
		[DataMember]
		public DateTime? LastPoll
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Jobs the worker is attending (executing, heartbeating and awaiting). Handlers it detached
		// are not counted here but in DetachedJobs.
		[Required, DataMember( IsRequired = true )]
		public int ActiveJobs
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Handlers the worker detached because they did not stop within its cancellation grace,
		// still running unattended. At its limit the worker stops claiming.
		[Required, DataMember( IsRequired = true )]
		public int DetachedJobs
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
