using System.Collections.Generic;

namespace Pug.Scheduling.Models
{
	// Well-known values of OccurrenceInfo.Status (docs/design/occurrences.md, section 3).
	public static class OccurrenceStatuses
	{
		// Waiting to be claimed once its due time (OccurrenceInfo.DueAt) has passed. A retry waiting
		// out its backoff is PENDING with a later due time.
		public const string Pending = "PENDING";

		// Held because the schedule is paused. Not claimable; resume makes it PENDING again.
		public const string Paused = "PAUSED";

		// Claimed by a worker, which holds its lease (OccurrenceInfo.Lease).
		public const string InProgress = "IN_PROGRESS";

		// Running, but the schedule was paused. Its run finishes; then it is COMPLETED on success,
		// PAUSED otherwise. Resume makes it IN_PROGRESS again.
		public const string Pausing = "PAUSING";

		// Running, but the schedule was disabled with cancel, or deleted. Its run finishes; then it is
		// COMPLETED on success, CANCELLED otherwise. Enable makes it IN_PROGRESS (or PAUSING) again.
		public const string Cancelling = "CANCELLING";

		// Its last run succeeded. A conclusion: terminal.
		public const string Completed = "COMPLETED";

		// Its runs failed and no attempt is left. A conclusion: terminal.
		public const string Failed = "FAILED";

		// Cancelled by a disable or a delete. Terminal.
		public const string Cancelled = "CANCELLED";

		// Passed over by the misfire policy without running. Terminal.
		public const string Skipped = "SKIPPED";

		// The statuses that are not terminal: an occurrence in one of them still owes work.
		public static IReadOnlyCollection<string> Live { get; } = new[] { Pending, Paused, InProgress, Pausing, Cancelling };

		// The terminal statuses: the occurrence owes no more work, and its status never changes again (but
		// for enable's revival of a future, never-claimed CANCELLED occurrence). Entering one records
		// OccurrenceInfo.Ended, from which retention measures the occurrence's age.
		public static IReadOnlyCollection<string> Terminal { get; } = new[] { Completed, Failed, Cancelled, Skipped };

		// The statuses of an occurrence whose run is under way: it holds a lease, its run can be
		// renewed and reported, and it counts toward the schedule's instance limit (one run at a time, or
		// the domain's DomainSettings.MaximumInstances when the schedule allows multiple instances).
		public static IReadOnlyCollection<string> Running { get; } = new[] { InProgress, Pausing, Cancelling };
	}
}
