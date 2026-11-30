using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// Runtime scheduling state, maintained exclusively by the scheduler and the execution
	// coordinator — never authored by users. Lives alongside the definition on the same schedule row
	// but is modelled separately so definition edits and execution progress cannot be conflated.
	// What the schedule still owes, and when, is its occurrences (ScheduleInfo.Occurrences).
	[DataContract]
	public record ScheduleState
	{
		[Required, DataMember( IsRequired = true )]
		public bool Enabled
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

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

		// Nullable: a schedule has no run summary until its first execution.
		[DataMember]
		public RunSummary LastRun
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
