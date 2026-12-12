using System.Collections.Generic;

namespace Pug.Scheduling.Worker
{
	// The workers hosted in this process, addressed by their host-wide worker number. Management
	// surfaces reach individual IScheduleWorker instances through it; like IScheduleWorker it
	// performs no authorization.
	public interface IScheduleWorkerRegistry
	{
		// Every hosted worker, in worker-number order.
		IReadOnlyCollection<IScheduleWorker> Workers { get; }

		// The worker with the given number, or null when this host has none.
		IScheduleWorker Find( int worker );
	}
}
