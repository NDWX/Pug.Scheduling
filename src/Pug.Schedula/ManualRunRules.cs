using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// Whether run-now may create a MANUAL occurrence (docs/design/occurrences.md, section 8.5). A pure
	// function of the schedule as locked and its live occurrences read under that lock.
	internal static class ManualRunRules
	{
		// The RunNowRefusals reason the request is refused for, or null when it is accepted. A run in
		// progress does not refuse it: the manual occurrence waits for the run to end. A deleted
		// schedule never gets here (ScheduleDeletedException).
		public static string Refusal( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live )
		{
			if( !schedule.State.Enabled )
				return RunNowRefusals.Disabled;

			if( schedule.State.Paused )
				return RunNowRefusals.Paused;

			return live.Any( occurrence => occurrence.Trigger == RunTriggers.Manual &&
											( occurrence.Status == OccurrenceStatuses.Pending ||
											occurrence.Status == OccurrenceStatuses.Paused ) )
						? RunNowRefusals.ManualPending
						: null;
		}
	}
}
