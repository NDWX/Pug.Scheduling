using System;

namespace Pug.Scheduling.Abstractions
{
	public record ExecutionCoordinatorOptions
	{
		// The shortest LeaseDuration the coordinator accepts. Workers renew a third of the way into
		// their window (the lease less 0.5 s) at most, so a lease of seconds would leave a renewal's
		// round trip, a slow store or a clock step no margin, and claims would be lost and runs
		// executed again.
		public static readonly TimeSpan MinimumLeaseDuration = TimeSpan.FromSeconds( 10 );

		// Validity of each acquired execution lease. Deliberately short: the coordinator renews
		// leases on worker heartbeats rather than sizing them to job timeouts, so crashed
		// workers' claims lapse quickly. Workers must heartbeat comfortably within this duration.
		// Expiry is stamped and compared on the database's clock by default, so coordinator hosts'
		// clock skew does not bear on it; a host that opts into a host clock (TimeProviderClock)
		// makes the duration sensitive to that skew again. A forward step of the database server's
		// clock shortens every live lease by the size of the step, so the duration must still
		// comfortably exceed a renewal's round trip plus any such step. At least MinimumLeaseDuration
		// and within TimerBounds.Maximum (the coordinator rejects anything else). Handed to every
		// claim as ClaimedJob.ClaimDuration, which the worker times its claim by; a renewal restarts
		// the full ClaimDuration, so every coordinator instance on one store must share the same
		// LeaseDuration.
		public TimeSpan LeaseDuration { get; init; } = TimeSpan.FromMinutes( 2 );

		// The most tries one claim makes before it gives up and answers no job. A try is a candidate whose
		// unit of work failed (a broken occurrence), a candidate that showed a defect (a PENDING occurrence
		// of a paused or deleted schedule), or, for a shared claim, a window of domains read after the
		// first. Contention does not count (a candidate a peer took or that no longer qualifies once
		// locked, a domain that came up empty, the claim's one waiting read per domain), nor do settles (an
		// occurrence exhausted, finished or put back after a lapsed lease): each examined candidate is left
		// out of the claim's later reads, so the data bounds those. Misfire SKIPs have limits of their own
		// (MaximumMisfireSkipsPerSchedule, MaximumMisfireSkipsPerClaim). An occurrence whose row or
		// schedule row another unit holds costs no try: the claim's skipping reads leave it out, and only
		// its one waiting read per domain examines one (issue #26). Also the size of a shared claim's
		// window of domains. At least 1.
		public int ClaimCandidates { get; init; } = 10;

		// The most misfire SKIPs (SKIPPED runs, whatever misfire handling produced them) one claim makes
		// for a single schedule. At the limit, the claim leaves that schedule's next late occurrence as it
		// is and ends its turn in the domain (issue #26). At least 1.
		public int MaximumMisfireSkipsPerSchedule { get; init; } = 5;

		// The most misfire SKIPs one claim makes in all, across its domains, dedicated or shared. At the
		// limit, the claim leaves the next late occurrence as it is and ends its turn in the domain: a
		// shared claim goes on to its next domain, a dedicated claim answers no job (issue #26). At least 1.
		public int MaximumMisfireSkipsPerClaim { get; init; } = 15;
	}
}
