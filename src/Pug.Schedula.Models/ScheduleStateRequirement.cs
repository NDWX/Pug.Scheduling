using System;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// The state a schedule is registered in (IScheduler.RegisterAsync, issue #17). Omitted, a
	// schedule is registered enabled, not paused, with its first occurrence at the recurrence's first
	// time.
	[DataContract]
	public record ScheduleStateRequirement
	{
		[DataMember]
		public bool Enabled
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		} = true;

		[DataMember]
		public bool Paused
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The first occurrence's scheduled time (UTC), instead of the recurrence's first. Any time,
		// not necessarily one the recurrence would produce: an interval recurrence then continues on
		// the grid this time starts. It must be a whole second, within the recurrence's NotBefore and
		// NotAfter, and not earlier than now less 2 seconds; a disabled schedule takes none.
		[DataMember]
		public DateTime? NextRun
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
