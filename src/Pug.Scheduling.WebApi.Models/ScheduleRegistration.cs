using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.WebApi.Models
{
	// The body of POST {schedules}: the schedule's definition and, optionally, the state it is
	// registered in (IScheduler.RegisterAsync; issue #17). Shared by the endpoint and the client.
	[DataContract]
	public record ScheduleRegistration
	{
		[Required, DataMember( IsRequired = true )]
		public ScheduleDefinition Definition
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Omitted: enabled, not paused, first occurrence at the recurrence's first time.
		[DataMember]
		public ScheduleStateRequirement State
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
