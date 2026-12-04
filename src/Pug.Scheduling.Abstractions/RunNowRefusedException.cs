using System;

namespace Pug.Scheduling.Abstractions
{
	// Thrown by IScheduler.RunNowAsync when the schedule cannot take a manual run now (409 over
	// HTTP). Nothing is recorded. Reason is a RunNowRefusals value saying why.
	public class RunNowRefusedException : Exception
	{
		public string Schedule { get; }

		public string Reason { get; }

		public RunNowRefusedException( string schedule, string reason )
			: base( $"A manual run of schedule '{schedule}' was refused: {reason}" )
		{
			Schedule = schedule;
			Reason = reason;
		}
	}
}
