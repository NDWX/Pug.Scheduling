using System.Collections.Generic;

namespace Pug.Scheduling.Models
{
	// Well-known values of OccurrenceInfo.Status (docs/design/occurrences.md, section 3). Stage 1 of
	// issue #53 uses these five; PAUSED, PAUSING, CANCELLING and CANCELLED arrive with the
	// management actions of stage 2.
	public static class OccurrenceStatuses
	{
		// Waiting to be claimed once its due time (OccurrenceInfo.DueAt) has passed. A retry waiting
		// out its backoff is PENDING with a later due time.
		public const string Pending = "PENDING";

		// Claimed by a worker, which holds its lease (OccurrenceInfo.Lease).
		public const string InProgress = "IN_PROGRESS";

		// Its last run succeeded. A conclusion: terminal.
		public const string Completed = "COMPLETED";

		// Its runs failed and no attempt is left. A conclusion: terminal.
		public const string Failed = "FAILED";

		// Passed over by the misfire policy without running. Terminal.
		public const string Skipped = "SKIPPED";

		// The statuses that are not terminal: an occurrence in one of them still owes work.
		public static IReadOnlyCollection<string> Live { get; } = new[] { Pending, InProgress };
	}
}
