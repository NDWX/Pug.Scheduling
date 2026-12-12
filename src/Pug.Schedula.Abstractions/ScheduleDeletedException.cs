using System;

namespace Pug.Scheduling.Abstractions
{
	// Thrown by an IScheduler action on a deleted schedule (409 over HTTP): updating its definition,
	// pausing, resuming, enabling, disabling or running it now. A deleted schedule stays readable by
	// its identifier, with its run history; deleting it again changes nothing.
	public class ScheduleDeletedException : Exception
	{
		public string Schedule { get; }

		public ScheduleDeletedException( string schedule )
			: base( $"Schedule '{schedule}' is deleted" )
		{
			Schedule = schedule;
		}
	}
}
