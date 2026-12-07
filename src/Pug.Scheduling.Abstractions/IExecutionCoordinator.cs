using System.Threading.Tasks;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Abstractions
{
	// Execution-side facade between workers and the scheduler: workers poll and claim due
	// occurrences, heartbeat their claims, and report outcomes exclusively through this surface —
	// never against the data backend directly, regardless of where the worker is hosted. What
	// makes an occurrence 'due', claim/lease semantics, misfire handling, retry scheduling, and
	// next-occurrence computation are all implemented behind this facade; workers know nothing of
	// them. An in-process worker binds this interface to the scheduler's own implementation; an
	// externally hosted worker binds it to a transport client (e.g. HTTP) of the same contract.
	//
	// Every call identifies its caller by claimant and worker. claimant is the worker group's
	// identity — the one grants are qualified by — and must not contain '/'. worker is the
	// worker's number within that group (1 or greater). Claims are held per worker
	// ("claimant/worker"), so two workers of one group never share a claim, while a restarted
	// worker presenting the same claimant and number re-takes the claims its predecessor held.
	//
	// SECURITY: the scheduler's implementation checks CoordinatorSecurityOperations only when
	// ISecurityManager reports a principal; a call without one is trusted as in-process (D16). Each
	// grant is qualified by the domain as well as by the claimant: the claim's domain (each domain a
	// shared claim tries), or the run's domain for a renewal, release or report. A run that does not
	// exist has no domain, and is answered as not held (or UnknownRunException) without a check.
	// MapExecutionCoordinatorEndpoints never lets a call through without a principal. Any other
	// transport bound to this interface on the scheduler side — a host's own controller, a gRPC
	// service, a message consumer — must establish the caller's principal before calling it, or
	// every coordinator grant is skipped for its callers.
	//
	// FAILURES, as a worker must read them (D29). Three kinds, and only the first is about the caller:
	// - Refused: NotAuthorized (Pug.Application.Security; 403 over HTTP). The caller's claimant lacks
	//   the operation's CoordinatorSecurityOperations grant — or the security provider is failing
	//   closed while its backend is down, which reads the same. It concerns the caller, not the run.
	//   SchedulerWorker therefore treats a refused renewal or report as unconfirmed (retried within
	//   the lease), and a refused claim as a reason to poll more slowly; it never pauses itself.
	// - Not held: RenewClaimAsync/AbandonClaimAsync answering false, ClaimNotHeldException,
	//   UnknownRunException. The claim is gone (lapsed and put back, re-taken, finished, deleted); normal at run
	//   level, and nothing the caller does will bring it back.
	// - Unconfirmed: anything else — AuthenticationException (401: a token may refresh), a server or
	//   transport failure, a timeout, ArgumentException or InvalidOperationException (one schedule's
	//   bad stored data must not be read as the caller's fault). The call may or may not have taken
	//   effect; the claim stands until its lease lapses.
	//
	// TIMEOUTS. A worker bounds its renewals by its claim's deadline, but not a single completion
	// report: an implementation must keep every call finite — an HTTP transport by its client's
	// timeout (HttpClient's default is 100 s), a database by its command and lock timeouts (Npgsql's
	// command timeout, 30 s by default; SQLite's busy timeout). A hung call holds its worker, and
	// a host's shutdown budget must allow for one report attempt in flight.
	public interface IExecutionCoordinator
	{
		// Atomically claims one due occurrence for the calling worker and returns it with its
		// execution parameters, or null when nothing is due. jobType restricts the claim to that
		// job type; null claims any type. Every claim records a new run and uses one of the
		// occurrence's attempts. A claimed occurrence is excluded from other workers until its lease
		// expires or its completion is reported. The claim stands for ClaimedJob.ClaimDuration from
		// the call unless renewed; an occurrence the caller already holds is claimed again by it
		// (re-taken, as a new run, the previous one finished as ABORTED) even while its lease is live,
		// so a worker must not poll again while it still holds a claim it means to keep or report.
		//
		// domain partitions the claim (docs/design/domain-partitioned-claims.md):
		// - A dedicated claim names a domain and takes work only from it, exclusions notwithstanding. It
		//   needs CLAIM_JOBS in that domain, and is refused (NotAuthorized) without it.
		// - A shared claim (domain null) is offered the domains with claimable work in turn, a rotation
		//   per job type kept by the coordinator; the domains where the caller holds a running occurrence
		//   come first, so it re-takes its own work. Work a DomainExclusion covers is left to the
		//   domain's dedicated claims, unless the caller holds it. A domain whose CLAIM_JOBS grant the
		//   caller lacks is skipped and logged at Error once per claimant and domain; a shared claim is
		//   never refused for missing grants, so a claimant granted nowhere only ever gets null. A domain
		//   that yields no job is left for the next one, so the claim returns null only when no domain it
		//   may claim in had a job for it (a domain whose turn ended at a misfire SKIP limit included), or
		//   its ClaimCandidates tries (failed candidates and extra windows of domains) ran out.
		// A blank domain is an ArgumentException.
		Task<ClaimedJob> ClaimDueJobAsync( string claimant, int worker, string jobType, string domain );

		// Extends the lease of a claimed run during long executions, to ClaimedJob.ClaimDuration
		// from the call. Returns false when the claim is no longer held by the worker (it lapsed and
		// its occurrence was put back or claimed again); the worker must then abandon the run without
		// reporting completion.
		Task<bool> RenewClaimAsync( string run, string claimant, int worker );

		// Releases a claim the worker is giving up on a graceful shutdown, so a peer can claim the
		// occurrence at once without waiting for the lease to lapse: the run is finished as ABORTED,
		// and its attempt given back (the run did not count). The occurrence returns to PENDING, due
		// now; to PAUSED when the schedule was paused meanwhile (PAUSING); to CANCELLED when it was
		// disabled or deleted (CANCELLING). Returns true when the caller held the claim and it was
		// released; false when it is not held (put back or claimed again after a lapse, the run
		// finished, or the run is unknown). Never throws ClaimNotHeldException: abandoning is best
		// effort.
		Task<bool> AbandonClaimAsync( string run, string claimant, int worker );

		// Reports the terminal state of a claimed run: records run history, releases the claim, and
		// concludes the occurrence (COMPLETED, or FAILED with no attempt left, then creating the
		// schedule's next occurrence) or returns it to PENDING for a retry under the schedule's
		// RetryPolicy. result is SUCCEEDED, FAILED or TIMED_OUT (RunResults) — the worker's
		// classification of the run; outcome is the job handler's report, null for runs that never
		// reached the handler. Throws ClaimNotHeldException, writing nothing, when the reporter cannot
		// be verified to hold the claim on the run (its occurrence was put back or claimed again, it
		// was never claimed by this worker, or it has already finished).
		Task ReportCompletionAsync( string run, string claimant, int worker, string result, JobOutcome outcome );
	}
}
