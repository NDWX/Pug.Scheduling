using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using Pug.Effable;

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

		// When the schedule was last paused, and by whom; null when it never was. Pausing an already
		// paused schedule changes nothing, so this is when the current pause began while Paused.
		[DataMember]
		public ActionContext<Reference> LastPaused
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// When the schedule was last enabled (registered enabled included), and by whom; null when it
		// never was.
		[DataMember]
		public ActionContext<Reference> LastEnabled
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// When the schedule was deleted, and by whom; null while it is not. A deleted schedule stays
		// readable by its identifier, with its runs, but appears in no list and refuses every other
		// action (ScheduleDeletedException).
		[DataMember]
		public ActionContext<Reference> Deleted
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
