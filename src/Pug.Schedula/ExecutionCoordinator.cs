using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// Execution-side facade behind which all due-ness, misfire, retry, and next-occurrence
	// policy lives. Workers only see IExecutionCoordinator.
	//
	// A schedule's position is its occurrence rows (docs/design/occurrences.md). Every transition
	// (claim, renew, release, report) is one unit of work that locks the rows it acts on, decides in
	// C# on what it locked (ClaimRules, ReportRules, OccurrenceRules), and writes the decided values.
	// The execution lease lives on the occurrence row (its current run, holder and expiry), so the
	// occurrence's lock is what makes a claim exclusive. The store decides nothing.
	//
	// Lock order (issue #26). Every unit that WAITS for a row lock takes the schedule's row before any of
	// its occurrences' rows (release, report, the Scheduler's management actions, retention, the claim's
	// last resort), or waits only for an occurrence's row while holding no schedule row (renewal). So no
	// unit holds an occurrence's row while it waits for a schedule's row. The claim's two kinds of
	// candidate read keep to that:
	// - The skipping read (its pick) locks the candidate occurrence's row and its schedule's row, both
	//   with 'skip locked', and leaves out a candidate when another unit holds either; so concurrent
	//   claims land on different schedules rather than queuing behind the oldest candidate's holder (the
	//   convoy of issue #14, D23). It never waits, and nothing the claim's unit does afterwards waits
	//   either (it locks again only the two rows it already holds, then writes), so the unit cannot be
	//   part of a cycle, whatever order the database takes the two locks in. It can keep the locks it
	//   took on both rows of a candidate it then left out (its occurrence and its schedule: a peer's
	//   commit can make a row it had locked fail the read's conditions) until the unit ends; since the
	//   unit never waits afterwards, that only delays other units wanting those rows, and makes no cycle.
	// - The waiting read (its last resort in a domain, ClaimInDomainAsync) runs in a unit of its own
	//   that holds nothing yet, locks and waits for the schedule's row only, then locks the occurrence.
	//   That last lock can wait only for a unit holding the occurrence without its schedule: a renewal,
	//   or a skipping read's leftover lock, neither of which waits for anything.
	// So no two units can wait on each other in a cycle. Every status change and every occurrence
	// insert holds the schedule's lock, which is what makes a decision on the schedule's other
	// occurrences (the instance limit, the chain's one head) safe without locking them. The domain's
	// settings (the instance limit) are a plain read.
	//
	// Every transition reads "now" from the ISchedulingClock inside its unit, after the row lock
	// is held: a wait for a peer's lock must not leave it stale. With the default DatabaseClock all
	// coordinator hosts judge due-ness, misfires and lease expiry by the database's one clock, so
	// skew between their own clocks cannot let one put back a live claim early.
	//
	// Claims are partitioned by domain (issue #54, docs/design/domain-partitioned-claims.md). A
	// dedicated claim names its domain and claims there only. A shared claim names none: it reads the
	// domains with claimable work once, then tries them in the order RotationRules gives, its own held
	// work first, then a rotation from a cursor this instance keeps per job-type filter, so one
	// tenant's backlog cannot hold every claim and a burst of concurrent claims spreads over the
	// domains. Exclusions (DomainExclusion) leave a domain's work to its dedicated claims.
	//
	// Authorization lives here rather than in any hosting surface, so every transport is held to
	// the same grants. Every call carrying a security principal requires the corresponding
	// CoordinatorSecurityOperations grant on the claimant identity being acted as, in the domain of
	// the work, which is what keeps one worker from claiming, renewing, or completing runs as
	// another, and a tenant's worker host from touching another tenant's work. The security provider
	// is never called inside a unit of work, so no grant check holds a row lock. A call with no
	// principal at all is taken for an in-process one and trusted (D16). That trust is only as
	// good as the transport in front: MapExecutionCoordinatorEndpoints never lets a call through
	// without a principal, but any other transport a host binds the coordinator to (its own
	// controller, gRPC, a message consumer) must establish one itself, or every grant is skipped.
	//
	// Leases are held per worker, as "claimant/worker": grants belong to the group (claimant),
	// exclusivity to the individual worker. A worker restarted under the same claimant and
	// number presents the same holder, so it re-takes its predecessor's occurrence even while the
	// lease is live, rather than waiting the lease out.
	public class ExecutionCoordinator : IExecutionCoordinator
	{
		// The worker a call acts as: its group's identity (qualifying grants), its number, and the
		// lease holder they compose.
		private readonly record struct Caller( string Claimant, int Worker, string Holder );

		private readonly IdentifierGenerator _identifierGenerator;
		private readonly IApplicationData<IDataSession> _applicationDataProvider;
		private readonly ISecurityManager _securityManager;
		private readonly ExecutionCoordinatorOptions _options;
		private readonly ISchedulingClock _clock;
		private readonly ILogger<ExecutionCoordinator> _logger;

		// The rotation's cursors: per job-type filter of shared claims (the empty string for any job
		// type), the last domain the rotation offered on this instance (RotationRules.Next). Concurrent
		// shared claims read and move a cursor, so every access holds _cursorLock, around a pure
		// computation only: no store read, grant check or await happens under it. A cursor is moved when
		// its domain is offered, before the claim tries it, so concurrent claims are offered different
		// domains. The cursors live as long as the instance (a singleton); a restart starts the rotation
		// afresh, and each instance rotates on its own (issue #54: fair enough at the current scale).
		private readonly Dictionary<string, string> _cursors = new();
		private readonly object _cursorLock = new();

		// The most (claimant, domain) pairs _missingGrants holds. The claimant is the caller's to name, so
		// without a cap a remote caller naming ever new claimants would grow the dictionary without bound.
		// 10,000 pairs is far more than the claimants times the domains of a real deployment, and small in
		// memory.
		public const int MissingGrantLogCapacity = 10000;

		// The (claimant, domain) pairs whose missing CLAIM_JOBS grant a shared claim logged at Error:
		// each is logged once at Error, then at Debug while the grant stays missing, and at Information
		// when a claim finds it granted again (the entry is then removed). Shared claims of any thread
		// add and remove entries, hence the concurrent dictionary. Its size is capped at
		// _missingGrantLogCapacity (MissingGrantLogCapacity); concurrent claims may each add one entry
		// after the count was checked, so it may exceed the cap by at most the number of claims in flight.
		// Once full, a further missing grant is logged at Debug only, after one Error saying so
		// (_missingGrantLogFull: 1 once that Error was logged, back to 0 when an entry is removed).
		private readonly ConcurrentDictionary<(string Claimant, string Domain), bool> _missingGrants = new();
		private readonly int _missingGrantLogCapacity;
		private int _missingGrantLogFull;

		public ExecutionCoordinator( IdentifierGenerator identifierGenerator,
									IApplicationData<IDataSession> applicationDataProvider,
									ISecurityManager securityManager,
									ExecutionCoordinatorOptions options,
									ISchedulingClock clock,
									ILogger<ExecutionCoordinator> logger )
			: this( identifierGenerator, applicationDataProvider, securityManager, options, clock, logger,
					MissingGrantLogCapacity )
		{
		}

		// missingGrantLogCapacity: the cap of _missingGrants; tests pass a small one.
		internal ExecutionCoordinator( IdentifierGenerator identifierGenerator,
										IApplicationData<IDataSession> applicationDataProvider,
										ISecurityManager securityManager,
										ExecutionCoordinatorOptions options,
										ISchedulingClock clock,
										ILogger<ExecutionCoordinator> logger,
										int missingGrantLogCapacity )
		{
			if( missingGrantLogCapacity < 1 )
				throw new ArgumentOutOfRangeException( nameof(missingGrantLogCapacity), missingGrantLogCapacity, null );

			_missingGrantLogCapacity = missingGrantLogCapacity;

			_identifierGenerator = identifierGenerator ??
									throw new ArgumentNullException( nameof(identifierGenerator) );

			_applicationDataProvider = applicationDataProvider ??
										throw new ArgumentNullException( nameof(applicationDataProvider) );

			_securityManager = securityManager ?? throw new ArgumentNullException( nameof(securityManager) );

			_options = options ?? throw new ArgumentNullException( nameof(options) );

			if( _options.ClaimCandidates < 1 )
				throw new ArgumentException( "At least one claim candidate is required.", nameof(options) );

			if( _options.MaximumMisfireSkipsPerSchedule < 1 || _options.MaximumMisfireSkipsPerClaim < 1 )
				throw new ArgumentException( "The misfire SKIP limits must each be at least 1.", nameof(options) );

			// Every claim hands this to its worker as ClaimDuration, which the worker times its claim by
			// and waits on, so it must be long enough to renew within and short enough for a timer.
			if( _options.LeaseDuration < ExecutionCoordinatorOptions.MinimumLeaseDuration ||
				_options.LeaseDuration > TimerBounds.Maximum )
				throw new ArgumentException(
						$"Lease duration must be from {ExecutionCoordinatorOptions.MinimumLeaseDuration} to {TimerBounds.Maximum}.",
						nameof(options) );

			_clock = clock ?? throw new ArgumentNullException( nameof(clock) );

			_logger = logger ?? throw new ArgumentNullException( nameof(logger) );
		}

		// claimant is the worker group's identity, qualifying its grants; the lease holder is the
		// individual worker within it, composed as "claimant/worker". The separator is reserved
		// so no two (claimant, worker) pairs compose to the same holder.
		private static Caller ValidateCaller( string claimant, int worker )
		{
			if( string.IsNullOrWhiteSpace( claimant ) )
				throw new ArgumentException( "Value cannot be null or whitespace.", nameof(claimant) );

			if( claimant.Contains( '/' ) )
				throw new ArgumentException( "Claimant must not contain '/'.", nameof(claimant) );

			if( worker < 1 )
				throw new ArgumentException( "Worker number must be 1 or greater.", nameof(worker) );

			return new Caller( claimant, worker, $"{claimant}/{worker}" );
		}

		private static void ValidateRun( string run )
		{
			if( string.IsNullOrWhiteSpace( run ) )
				throw new ArgumentException( "Value cannot be null or whitespace.", nameof(run) );
		}

		// Grants are qualified by the claimant identity being acted as, in the domain of the work
		// (ResourceQualifiers.ExecutionCoordinator); there is no owner rule here: execution is an
		// operator concern, not the schedule owner's. Never called inside a unit of work.
		//
		// The absence of a principal identifies an in-process caller and is trusted. Under no
		// supported configuration does a call through MapExecutionCoordinatorEndpoints arrive
		// without one: their endpoint filter refuses a caller without authentication or without a
		// principal, whatever the policies admit and even under AllowAnonymous() (D16, D28). Such a
		// call is therefore always checked. A transport of the host's own in front of the
		// coordinator gets no such guarantee (see the class comment). A worker hosted in-process
		// needs no service identity.
		private async Task<bool> IsAuthorizedAsync( string operation, Caller caller, string domain )
		{
			if( _securityManager.CurrentPrincipal is null )
				return true;

			return await _securityManager.CurrentPrincipal
										.IsAuthorizedAsync(
												new Dictionary<string, string>( 0 ),
												operation,
												ResourceQualifiers.ExecutionCoordinator( caller.Claimant, domain ),
												string.Empty
											)
										.ConfigureAwait( false );
		}

		private async Task CheckAuthorizationAsync( string operation, Caller caller, string domain )
		{
			if( await IsAuthorizedAsync( operation, caller, domain ).ConfigureAwait( false ) )
				return;

			_logger.LogWarning(
					"Authorization denied: {Operation} as claimant {Claimant} (worker {Worker}) in domain {Domain}.",
					operation, caller.Claimant, caller.Worker, domain );

			throw new NotAuthorized();
		}

		// Checks the grant for an operation on a run (renew, release, report) in the run's domain. The
		// domain is read in a read unit of its own, before the transition's write unit, because the
		// security provider must not be called inside a unit of work or under a row lock. Reading it
		// outside the transition's lock is safe: a run's domain is its schedule's, which never changes.
		// A run that does not exist has no domain to check in; the transition then answers as it always
		// did (not held, or UnknownRunException). An in-process caller (no principal) is not checked,
		// so it pays no extra read.
		private async Task CheckRunAuthorizationAsync( string operation, Caller caller, string run )
		{
			if( _securityManager.CurrentPrincipal is null )
				return;

			string domain = await _applicationDataProvider.ReadAsync(
										async ( session, context ) =>
											( await session.GetRunAsync( context ).ConfigureAwait( false ) )?.Domain,
										context: run
									).ConfigureAwait( false );

			if( domain is not null )
				await CheckAuthorizationAsync( operation, caller, domain ).ConfigureAwait( false );
		}

		// One transition: a write unit in which it locks the rows, decides, and writes. An exception
		// rolls the whole unit back.
		private Task<T> InUnitAsync<T>( Func<IDataSession, Task<T>> transition ) =>
			_applicationDataProvider.WriteAsync( ( session, apply ) => apply( session ), transition );

		// A run of the occurrence, its attempt-th claim, started now by the caller.
		private ScheduleRun NewRun( OccurrenceInfo occurrence, int attempt, string trigger, Caller caller, DateTime now ) =>
			new()
			{
				Identifier = _identifierGenerator.GetNext(),
				Schedule = occurrence.Schedule,
				Occurrence = occurrence.Identifier,
				Domain = occurrence.Domain,
				ScheduledFor = occurrence.ScheduledFor,
				Started = now,
				Attempt = attempt,
				Trigger = trigger,
				ClaimedBy = caller.Holder
			};

		// Finishes the running occurrence's current run as ABORTED: the run was interrupted and will
		// not be reported, because the occurrence is re-taken, put back after a lapse, released,
		// finished (a PAUSING or CANCELLING one), or failed for want of an attempt. A null Finished keeps meaning "still running". The
		// schedule's last-run summary records it, as the latest run to finish; the run started when the
		// occurrence was claimed. The caller holds the schedule's row lock.
		private static async Task AbortRunAsync( IDataSession session, OccurrenceInfo occurrence, DateTime now )
		{
			if( !OccurrenceStatuses.Running.Contains( occurrence.Status ) || occurrence.Run is null )
				return;

			await session.FinishRunAsync( occurrence.Run, now, RunResults.Aborted, null ).ConfigureAwait( false );
			await session.SetLastRunAsync(
							occurrence.Schedule,
							new RunSummary { Started = occurrence.ClaimedAt ?? now, Finished = now, Result = RunResults.Aborted } )
						.ConfigureAwait( false );
		}

		// Moves the schedule's chain on from current: creates the schedule's next occurrence when
		// OccurrenceRules.NextAfter calls for one. Shared by a conclusion (ConcludeAsync) and by the first
		// claim of an occurrence of a schedule that allows multiple instances (ClaimDecision.AdvancesChain).
		// The caller holds the schedule's row lock, under which live was read. Returns the next
		// occurrence's scheduled time, if any.
		private async Task<DateTime?> AdvanceChainAsync( IDataSession session, ScheduleInfo schedule,
														OccurrenceInfo current, IReadOnlyCollection<OccurrenceInfo> live,
														DateTime now )
		{
			DateTime? latest = await session.GetLatestScheduledForAsync( schedule.Identifier, OccurrenceRules.ChainTriggers )
											.ConfigureAwait( false );

			DateTime? next = OccurrenceRules.NextAfter( schedule, current, live, latest, now );

			if( next is not null )
				await session.InsertOccurrenceAsync(
								OccurrenceRules.New(
										schedule.Identifier, schedule.Definition, _identifierGenerator.GetNext(), next.Value,
										RunTriggers.Schedule, OccurrenceRules.StatusFor( schedule.State ), now ) )
							.ConfigureAwait( false );

			return next;
		}

		// Writes an occurrence that ended (COMPLETED, FAILED or SKIPPED; its Ended set) and moves the
		// schedule's chain on from it (AdvanceChainAsync). The caller holds the schedule's row lock,
		// under which live was read. Returns the next occurrence's scheduled time, if any.
		private async Task<DateTime?> ConcludeAsync( IDataSession session, ScheduleInfo schedule, OccurrenceInfo ended,
													IReadOnlyCollection<OccurrenceInfo> live, DateTime now )
		{
			await session.UpdateOccurrenceAsync( ended ).ConfigureAwait( false );

			return await AdvanceChainAsync( session, schedule, ended, live, now ).ConfigureAwait( false );
		}

		private static async Task<IReadOnlyCollection<OccurrenceInfo>> GetLiveOccurrencesAsync( IDataSession session,
																							string schedule ) =>
			( await session.GetOccurrencesAsync( new[] { schedule }, OccurrenceStatuses.Live ).ConfigureAwait( false ) )
			.ToList();

		// == Claim ==

		// What one unit of a claim (a candidate read, and what the claim then did with the candidate) came
		// to. Candidate is the occurrence it examined, null when the domain had none left (or the unit
		// failed before reading one). Exclude: the claim's later reads must not return the candidate again.
		// CountsAsTry: the candidate showed a defect (a PENDING occurrence of a paused or deleted schedule,
		// ClaimAction.Inconsistent), which uses one of the claim's tries like a failure. SkippedSchedule:
		// the schedule whose occurrence the unit skipped as a misfire (a SKIPPED run inserted), null
		// otherwise. SkipLimitReached: the candidate was to be skipped, but the claim had reached one of its
		// SKIP limits, so the unit wrote nothing and the claim's turn in the domain ends.
		private readonly record struct CandidateOutcome( string Candidate, ClaimedJob Job, bool Exclude, Exception Failure,
														string SkippedSchedule = null, bool SkipLimitReached = false,
														bool CountsAsTry = false );

		// Both a claim and a re-take hand out a fresh lease of LeaseDuration, which is the
		// ClaimDuration the worker times its claim by; a renewal restarts the same duration.
		private ClaimedJob ToClaimedJob( ScheduleInfo schedule, OccurrenceInfo claimed, string trigger ) =>
			new()
			{
				Context = new ScheduledJobContext
				{
					Schedule = schedule.Identifier,
					Run = claimed.Run,
					Occurrence = claimed.Identifier,
					Domain = schedule.Definition.Domain,
					Owner = schedule.Owner,
					JobType = schedule.Definition.JobType,
					Payload = schedule.Definition.Payload,
					// As stored: handlers key their side effects on (Schedule, ScheduledFor), and every
					// claim of the occurrence reads the same stored value (#45).
					ScheduledFor = claimed.ScheduledFor,
					Attempt = claimed.Attempt,
					Trigger = trigger
				},
				Timeout = schedule.Definition.Timeout,
				ClaimExpiry = claimed.Lease.Expiry,
				ClaimDuration = _options.LeaseDuration
			};

		// Starts a new run of the occurrence: its next attempt, recorded as a run, with the lease
		// taken by the caller and the last report cleared. The job type, payload and timeout come from
		// the schedule as locked now, not from when the occurrence was created.
		private async Task<ClaimedJob> StartRunAsync( IDataSession session, ScheduleInfo schedule, OccurrenceInfo candidate,
													string trigger, Caller caller, DateTime now )
		{
			ScheduleRun run = NewRun( candidate, candidate.Attempt + 1, trigger, caller, now );

			OccurrenceInfo claimed = candidate with
			{
				Status = OccurrenceStatuses.InProgress,
				Attempt = run.Attempt,
				Run = run.Identifier,
				Lease = new ExecutionLease
				{
					Run = run.Identifier, ClaimedBy = caller.Holder, Expiry = now + _options.LeaseDuration
				},
				ClaimedAt = now,
				LastResult = null,
				LastOutcome = null
			};

			await session.InsertRunAsync( run ).ConfigureAwait( false );
			await session.UpdateOccurrenceAsync( claimed ).ConfigureAwait( false );

			_logger.LogInformation(
					"Claimant {Claimant} worker {Worker} claimed run {Run} of schedule {Schedule} " +
					"(occurrence {Occurrence} at {ScheduledFor}, attempt {Attempt}, trigger {Trigger}).",
					caller.Claimant, caller.Worker, run.Identifier, schedule.Identifier, claimed.Identifier,
					claimed.ScheduledFor, claimed.Attempt, trigger );

			return ToClaimedJob( schedule, claimed, trigger );
		}

		// What a claim's units came to so far, across the domains it tried. One instance per claim, used
		// by one claim's sequential steps only; the units read it, never change it.
		private sealed class ClaimProgress
		{
			// The claim's tries, at most ClaimCandidates: candidates whose unit failed, candidates that showed
			// a defect (ClaimAction.Inconsistent), and, for a shared claim, windows of domains read after the
			// first (user decision, #26). Contention is not counted (a skipping read that found nothing, the
			// last-resort read, a candidate ClaimRules.Decide passed over), nor are settles (an occurrence
			// exhausted, finished or put back), nor misfire SKIPs, which their own limits bound (Skips). The
			// data bounds those (see ClaimInDomainAsync); the tries bound faults.
			public int Tries;

			// The occurrences the claim's later reads must not return again: claimed, passed over or failed.
			public readonly List<string> Excluded = new();

			// The misfire SKIPs this claim made (SKIPPED runs inserted), in all and per schedule, against
			// ExecutionCoordinatorOptions.MaximumMisfireSkipsPerClaim and MaximumMisfireSkipsPerSchedule.
			public int Skips;
			public readonly Dictionary<string, int> SkipsBySchedule = new();

			// The last candidate's failure, rethrown when nothing was handled (see ClaimDueJobAsync).
			public Exception LastFailure;

			// Whether any examined candidate was handled (passed over, put back, skipped…) rather than failed.
			public bool AnyCandidateHandled;
		}

		// One unit of a claim, a write unit: read and lock a candidate of the domain, decide
		// (ClaimRules.Decide), and write. applyExclusions is true for a shared claim, which leaves work a
		// DomainExclusion covers to the domain's dedicated claims. progress is read only: the occurrences
		// the claim's earlier units left out, and the claim's misfire SKIPs so far, against its SKIP limits.
		// candidateLock is how the candidate read locks rows: RowLock.SkipLocked for the claim's pick (the
		// occurrence's row and its schedule's row, leaving out a candidate when either is held),
		// RowLock.Wait for its last resort in the domain (the schedule's row only, waiting for it; see
		// ClaimInDomainAsync). examining receives the candidate's identifier as soon as it is read, so a
		// caller whose unit then fails still knows which one failed.
		private async Task<CandidateOutcome> ClaimCandidateAsync( IDataSession session, string domain, string jobType,
																bool applyExclusions, ClaimProgress progress,
																RowLock candidateLock, Caller caller,
																Action<string> examining )
		{
			// The candidate reads are a pre-filter, so their time needs no lock; the decision below is
			// made at a time read again after the locks.
			DateTime due = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );

			// The candidate reads lock rows as candidateLock says (see the class comment). With
			// RowLock.SkipLocked (#14, #26, D23) they lock the candidate occurrence and its schedule, and leave
			// out every occurrence whose own row or schedule row another unit holds (a peer's claim, renewal or
			// report, a management write, retention), so concurrent claims land on different schedules
			// instead of queuing, and a held schedule costs the claim no try however many due occurrences it
			// has. Passing over a held row is safe for a claim alone: nothing is decided on it, and an
			// occurrence still due after its holder commits is claimed by a later read or poll. With
			// RowLock.Wait (the last resort) they lock and wait for the schedule's row only. Within the
			// domain the held candidates are read first: the worker's own claim is re-taken at once, and a
			// lapsed one is put back, due now, so it is then claimed in due-time order like any PENDING
			// occurrence (behind work due before it; user decision). SQLite takes no row lock: its write unit
			// holds the database's write lock, so a peer's whole unit is waited for instead.
			OccurrenceInfo candidate =
				await session.GetHeldClaimCandidateAsync(
								domain, due, caller.Holder, jobType, applyExclusions, progress.Excluded, candidateLock )
							.ConfigureAwait( false ) ??
				await session.GetDueClaimCandidateAsync(
								domain, due, jobType, DomainSettings.DefaultMaximumInstances, applyExclusions,
								progress.Excluded, candidateLock )
							.ConfigureAwait( false );

			if( candidate is null )
				return new CandidateOutcome( null, null, false, null );

			examining( candidate.Identifier );

			// The unit already holds the schedule's row (the candidate read locked it), so this returns at
			// once. After a skipping read the occurrence is used as the read returned it: the read locked it
			// too, and Postgres returns a locked row as committed (rechecked against the read's conditions);
			// on SQLite the write unit has held the database's write lock since before the read. After the
			// waiting read (the last resort) the candidate was returned as first read, before the wait, and
			// may be stale: a peer may have claimed it meanwhile. So only then is it read again, under its own
			// lock, which can wait only for a unit holding the occurrence without its schedule (a renewal, or
			// a skipping read's leftover lock), which waits for nothing, so the wait cannot be part of a cycle.
			// The decision below is made on a current row either way.
			ScheduleInfo schedule =
				await session.GetScheduleAsync( candidate.Schedule, RowLock.Wait ).ConfigureAwait( false );
			OccurrenceInfo locked =
				schedule is null ? null
				: candidateLock == RowLock.Wait
					? await session.GetOccurrenceAsync( candidate.Identifier, RowLock.Wait ).ConfigureAwait( false )
					: candidate;

			// The schedule cannot be missing: the candidate read joined it and locked it, and a schedule
			// removed for good (retention) is removed while its row is held, so a read that waited for that
			// row finds it gone and returns another candidate, or none. Passed over, as a defect, if it is.
			if( schedule is null )
			{
				_logger.LogWarning(
						"Occurrence {Occurrence} passed over by claimant {Claimant} worker {Worker}: its schedule " +
						"{Schedule} was missing once locked.",
						candidate.Identifier, caller.Claimant, caller.Worker, candidate.Schedule );

				return new CandidateOutcome( candidate.Identifier, null, true, null );
			}

			// The occurrence can be missing after the waiting read only: a recurrence change (or retention)
			// deleted it while the claim waited for its schedule's row, and the waiting read returned it as
			// first read. That is a normal race, so it is logged at Debug, and passed over.
			if( locked is null )
			{
				_logger.LogDebug(
						"Occurrence {Occurrence} of schedule {Schedule} passed over by claimant {Claimant} worker {Worker}: " +
						"it was deleted while the claim waited for the schedule's row.",
						candidate.Identifier, candidate.Schedule, caller.Claimant, caller.Worker );

				return new CandidateOutcome( candidate.Identifier, null, true, null );
			}

			candidate = locked;

			// After the locks: the decision is made on the rows as locked, at the time they were locked.
			DateTime now = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );
			IReadOnlyCollection<OccurrenceInfo> live =
				await GetLiveOccurrencesAsync( session, schedule.Identifier ).ConfigureAwait( false );

			// The domain's instance limit, for the decision; the candidate read applied the same limit as a
			// pre-filter. A plain read, never locked or skipped: an administrator changing it neither
			// blocks the claim nor is blocked by it, and the claim acts on the value committed when it read it.
			int maximumInstances =
				DomainSettingsRules.Effective( await session.GetDomainSettingsAsync( domain ).ConfigureAwait( false ), domain )
									.MaximumInstances.Value;

			// The domain's exclusions, for a shared claim: a plain read like the settings, so an
			// administrator adding or removing one neither blocks the claim nor is blocked by it. The
			// candidate reads applied them as a pre-filter, by the occurrence's copy of the job type; the
			// rule decides by the schedule's job type as locked.
			IReadOnlyCollection<DomainExclusion> exclusions =
				applyExclusions
					? ( await session.GetDomainExclusionsAsync( domain, null ).ConfigureAwait( false ) ).ToList()
					: Array.Empty<DomainExclusion>();

			ClaimDecision decision =
				ClaimRules.Decide( candidate, schedule, live, jobType, caller.Holder, maximumInstances, exclusions, now );

			switch( decision.Action )
			{
				case ClaimAction.Start:
				{
					ClaimedJob job = await StartRunAsync( session, schedule, candidate, decision.RunTrigger, caller, now )
											.ConfigureAwait( false );

					// The first claim of a multi-instance schedule's occurrence moves its chain on now, so the
					// next occurrence can start while this one runs.
					if( decision.AdvancesChain )
					{
						DateTime? next = await AdvanceChainAsync( session, schedule, candidate, live, now ).ConfigureAwait( false );

						_logger.LogDebug(
								"Schedule {Schedule} allows multiple instances: the first claim of occurrence {Occurrence} " +
								"created its next occurrence {NextOccurrence}.",
								schedule.Identifier, candidate.Identifier, next );
					}

					return new CandidateOutcome( candidate.Identifier, job, true, null );
				}

				case ClaimAction.Retake:
					await AbortRunAsync( session, candidate, now ).ConfigureAwait( false );

					_logger.LogInformation(
							"Claimant {Claimant} worker {Worker} re-took occurrence {Occurrence} of schedule {Schedule} it " +
							"held (run {Run} aborted).",
							caller.Claimant, caller.Worker, candidate.Identifier, schedule.Identifier, candidate.Run );

					return new CandidateOutcome(
							candidate.Identifier,
							await StartRunAsync( session, schedule, candidate, decision.RunTrigger, caller, now )
								.ConfigureAwait( false ),
							true, null );

				case ClaimAction.PutBack:
					await AbortRunAsync( session, candidate, now ).ConfigureAwait( false );

					await session.UpdateOccurrenceAsync(
									candidate with { Status = OccurrenceStatuses.Pending, DueAt = now, Lease = null } )
								.ConfigureAwait( false );

					_logger.LogInformation(
							"Occurrence {Occurrence} of schedule {Schedule} put back by claimant {Claimant} worker {Worker}: " +
							"the claim of {PreviousHolder} lapsed at {PreviousExpiry} (run {Run} aborted).",
							candidate.Identifier, schedule.Identifier, caller.Claimant, caller.Worker,
							candidate.Lease?.ClaimedBy, candidate.Lease?.Expiry, candidate.Run );

					// Not excluded: now PENDING and due, it may be claimed by the claim's next read.
					return new CandidateOutcome( candidate.Identifier, null, false, null );

				case ClaimAction.Exhaust:
				{
					await AbortRunAsync( session, candidate, now ).ConfigureAwait( false );

					DateTime? next = await ConcludeAsync(
											session, schedule,
											candidate with { Status = OccurrenceStatuses.Failed, Lease = null, Ended = now }, live, now )
										.ConfigureAwait( false );

					_logger.LogWarning(
							"Occurrence {Occurrence} of schedule {Schedule} failed: no attempt left after {Attempt} claims " +
							"(its worker crashed or released it); next occurrence {NextOccurrence}.",
							candidate.Identifier, schedule.Identifier, candidate.Attempt, next );

					return new CandidateOutcome( candidate.Identifier, null, true, null );
				}

				case ClaimAction.Skip:
				{
					// The claim's SKIP limits (issue #26): a claim inserts at most MaximumMisfireSkipsPerSchedule
					// SKIPPED runs for one schedule, and MaximumMisfireSkipsPerClaim in all, whatever misfire
					// handling produced them. They are a budget of the claim, not a rule about the occurrence,
					// so they are checked here rather than in ClaimRules. At either limit the unit writes nothing
					// (nothing was written before this point), the occurrence stays as it is for a later claim,
					// and the claim's turn in the domain ends (ClaimInDomainAsync).
					int schedulesSkips = progress.SkipsBySchedule.GetValueOrDefault( schedule.Identifier );

					if( schedulesSkips >= _options.MaximumMisfireSkipsPerSchedule ||
						progress.Skips >= _options.MaximumMisfireSkipsPerClaim )
					{
						_logger.LogDebug(
								"SKIP limit reached in domain {Domain} (schedule {Schedule}: {PerSchedule} of " +
								"{MaximumPerSchedule}; claim: {PerClaim} of {MaximumPerClaim}); the domain's turn ends.",
								domain, schedule.Identifier, schedulesSkips, _options.MaximumMisfireSkipsPerSchedule,
								progress.Skips, _options.MaximumMisfireSkipsPerClaim );

						return new CandidateOutcome( candidate.Identifier, null, false, null, SkipLimitReached: true );
					}

					// Misfire SKIP disposes of the late occurrence without running it: a SKIPPED run for
					// the audit trail, no claim (attempt 0), and the next occurrence.
					ScheduleRun skipped = NewRun( candidate, 0, RunTriggers.Misfire, caller, now ) with
					{
						Finished = now, Result = RunResults.Skipped
					};

					await session.InsertRunAsync( skipped ).ConfigureAwait( false );
					await session.SetLastRunAsync(
									schedule.Identifier,
									new RunSummary { Started = now, Finished = now, Result = RunResults.Skipped } )
								.ConfigureAwait( false );

					DateTime? next = await ConcludeAsync(
											session, schedule, candidate with { Status = OccurrenceStatuses.Skipped, Ended = now }, live, now )
										.ConfigureAwait( false );

					_logger.LogInformation(
							"Skipped occurrence {Occurrence} at {ScheduledFor} of schedule {Schedule} per its misfire policy; " +
							"next occurrence {NextOccurrence}.",
							candidate.Identifier, candidate.ScheduledFor, schedule.Identifier, next );

					return new CandidateOutcome( candidate.Identifier, null, true, null, SkippedSchedule: schedule.Identifier );
				}

				case ClaimAction.Finish:
				{
					// The run of a PAUSING or CANCELLING occurrence is over (its worker crashed or
					// restarted) and no report will come: the occurrence settles where the pause or the
					// cancellation wanted it. The attempt stays used.
					string status = candidate.Status == OccurrenceStatuses.Pausing
										? OccurrenceStatuses.Paused
										: OccurrenceStatuses.Cancelled;

					await AbortRunAsync( session, candidate, now ).ConfigureAwait( false );
					await session.UpdateOccurrenceAsync(
									candidate with { Status = status, Lease = null, Ended = OccurrenceRules.EndedAt( status, now ) } )
								.ConfigureAwait( false );

					_logger.LogInformation(
							"Occurrence {Occurrence} of schedule {Schedule} is {Status}: its run {Run}, held by " +
							"{PreviousHolder}, ended without a report while the occurrence was {PreviousStatus} (run aborted).",
							candidate.Identifier, schedule.Identifier, status, candidate.Run, candidate.Lease?.ClaimedBy,
							candidate.Status );

					return new CandidateOutcome( candidate.Identifier, null, true, null );
				}

				case ClaimAction.Inconsistent:
					_logger.LogError(
							"Occurrence {Occurrence} of schedule {Schedule} is PENDING although the schedule is {State}; " +
							"passed over. The management actions should have paused or cancelled it.",
							candidate.Identifier, schedule.Identifier,
							schedule.State.Deleted is not null ? "deleted" : "paused" );

					// A defect, not contention: it uses one of the claim's tries, like a failure (#26).
					return new CandidateOutcome( candidate.Identifier, null, true, null, CountsAsTry: true );

				default:
					_logger.LogDebug(
							"Occurrence {Occurrence} of schedule {Schedule} no longer qualifies for claimant {Claimant} " +
							"worker {Worker}: claimed by a peer, not due, its schedule's job type changed, the " +
							"schedule's instance limit reached, or excluded from shared claims.",
							candidate.Identifier, schedule.Identifier, caller.Claimant, caller.Worker );

					return new CandidateOutcome( candidate.Identifier, null, true, null );
			}
		}

		// A candidate that fails to claim is logged and passed over: one broken occurrence must not
		// keep the rest of the domain's work from being claimed. Its unit rolled back, so it stays as
		// it was.
		private async Task<CandidateOutcome> TryClaimCandidateAsync( string domain, string jobType, bool applyExclusions,
																	ClaimProgress progress, RowLock candidateLock, Caller caller )
		{
			string candidate = null;

			try
			{
				return await InUnitAsync(
								session => ClaimCandidateAsync(
										session, domain, jobType, applyExclusions, progress, candidateLock, caller,
										identifier => candidate = identifier ) )
							.ConfigureAwait( false );
			}
			catch( Exception exception )
			{
				_logger.LogError(
						exception,
						"Claimant {Claimant} worker {Worker} failed to claim occurrence {Occurrence} in domain {Domain}; " +
						"moving to the next candidate.",
						caller.Claimant, caller.Worker, candidate ?? "(none read)", domain );

				return new CandidateOutcome( candidate, null, true, exception );
			}
		}

		// Claims in one domain: each candidate is examined in a unit of its own, so a candidate passed
		// over, skipped, put back or failed moves the claim on to the domain's next candidate in due order,
		// whatever its schedule, instead of returning nothing while other work is due. The skipping
		// candidate reads leave out every occurrence whose own row or schedule row another unit holds, so a
		// held schedule costs no try (issue #26); only the last-resort read, which waits for such a row,
		// examines one.
		//
		// What counts as a try of the claim (progress.Tries, at most ClaimCandidates with the shared claim's
		// extra windows; user decision, #26): a candidate whose unit failed, and a candidate that showed a
		// defect (ClaimAction.Inconsistent: PENDING although its schedule is paused or deleted). Contention
		// is not counted: a skipping read that found nothing, the last-resort read, a candidate
		// ClaimRules.Decide passed over (a peer's claim seen after the last resort's wait, say; the rule
		// cannot tell such a pass-over from a defect such as a job-type copy out of step, so neither is
		// counted). Nor are settles (exhausted, finished, put back). Misfire SKIPs have limits of their own:
		// when the claim has reached one, the unit writes nothing (SkipLimitReached) and the claim's turn
		// in the domain ends; a shared claim goes on to its next domain, a dedicated claim answers no job.
		//
		// The last resort, once per domain: when a skipping read finds no candidate, the domain's due work
		// (if any is left) all belongs to rows other units hold right now. Rather than answer no job while
		// that work may still be claimable, the claim reads once more, waiting for the first such schedule
		// row (RowLock.Wait). The wait lasts the holder's unit (usually a peer's claim or report,
		// milliseconds; at worst a management write such as a RUN_ALL resume, or a retention batch), plus
		// the units of any earlier waiters for the same row, which take it first: at the end of a busy
		// domain, claims queue there. No lock_timeout bounds it (user decision, #26). Its candidate is
		// decided as usual (a peer's claim of it, now committed, makes it a pass-over), and the claim then
		// goes back to skipping reads.
		//
		// The waiting read runs in a unit of its own, never in the unit of the skipping read before it: a
		// skipping read over the join can keep the locks it took on both rows of a candidate it then left
		// out (its occurrence and its schedule). A waiting read in the same unit would hold that occurrence
		// while waiting for a schedule, possibly that occurrence's own schedule, whose holder (a management
		// write) may be waiting for the occurrence: a deadlock. In a unit of its own it holds nothing while
		// it waits (see the class comment).
		//
		// What bounds it. The loop ends at a job; at a read that finds no candidate after the last resort,
		// or that fails before reading one; at a SKIP limit; or once ClaimCandidates tries are used. Every
		// other unit leaves its candidate out of the claim's later reads, except a put-back one. New
		// candidates can still appear, but only a bounded number: a put-back makes its occurrence PENDING
		// and due once (its next examination starts it, passes it over or skips it, none of which puts it
		// back again); a skip can create its schedule's next occurrence, already due when the schedule is far
		// behind, but the SKIP limits bound the skips; an exhaust can too, but that occurrence is new, so it
		// has attempts left and is never exhausted in turn. Work that peers add meanwhile extends this claim
		// as it would any other.
		private async Task<ClaimedJob> ClaimInDomainAsync( string domain, string jobType, bool applyExclusions,
															Caller caller, ClaimProgress progress )
		{
			// Whether the domain's last resort (its one waiting read) has run.
			bool lastResortUsed = false;
			RowLock candidateLock = RowLock.SkipLocked;

			while( progress.Tries < _options.ClaimCandidates )
			{
				bool lastResort = candidateLock == RowLock.Wait;

				CandidateOutcome outcome =
					await TryClaimCandidateAsync( domain, jobType, applyExclusions, progress, candidateLock, caller )
						.ConfigureAwait( false );

				if( lastResort )
					_logger.LogDebug(
							"Claimant {Claimant} worker {Worker} read once more, waiting for any held schedule row (last " +
							"resort in domain {Domain}); it read candidate {Occurrence}.",
							caller.Claimant, caller.Worker, domain, outcome.Candidate ?? "(none)" );

				if( outcome.Job is not null )
					return outcome.Job;

				// Only a failure or a defect is a try (see above).
				if( outcome.Failure is not null || outcome.CountsAsTry )
					progress.Tries++;

				if( outcome.Failure is not null )
					progress.LastFailure = outcome.Failure;
				else if( outcome.Candidate is not null )
					progress.AnyCandidateHandled = true;

				// Counted once the unit committed, so a skip that rolled back is not counted.
				if( outcome.SkippedSchedule is not null )
				{
					progress.Skips++;
					progress.SkipsBySchedule[outcome.SkippedSchedule] =
						progress.SkipsBySchedule.GetValueOrDefault( outcome.SkippedSchedule ) + 1;
				}

				if( outcome.SkipLimitReached )
					return null;

				// No candidate read. A skipping read's turns to the last resort, unless the domain used it
				// already; the last resort's, or a read that failed, means the domain has nothing left for
				// this claim.
				if( outcome.Candidate is null )
				{
					if( lastResort || lastResortUsed || outcome.Failure is not null )
						return null;

					lastResortUsed = true;
					candidateLock = RowLock.Wait;

					continue;
				}

				if( outcome.Exclude )
					progress.Excluded.Add( outcome.Candidate );

				candidateLock = RowLock.SkipLocked;
			}

			return null;
		}

		// A shared claim found the caller without CLAIM_JOBS in the domain: logged at Error once per
		// claimant and domain, then at Debug (a busy shared group would otherwise log it at every poll),
		// within the cap of _missingGrants.
		private void LogMissingGrant( Caller caller, string domain )
		{
			(string Claimant, string Domain) key = ( caller.Claimant, domain );

			if( !_missingGrants.ContainsKey( key ) )
			{
				if( _missingGrants.Count >= _missingGrantLogCapacity )
				{
					if( Interlocked.Exchange( ref _missingGrantLogFull, 1 ) == 0 )
						_logger.LogError(
								"{Count} claimant and domain pairs without {Operation} are already logged, the most this " +
								"coordinator keeps; further missing grants are logged at Debug only, until a claimant is " +
								"granted in one of them.",
								_missingGrants.Count, CoordinatorSecurityOperations.ClaimJobs );
				}
				else if( _missingGrants.TryAdd( key, true ) )
				{
					_logger.LogError(
							"Claimant {Claimant} is not granted {Operation} in domain {Domain}: its shared claims skip the " +
							"domain, whose work waits for another worker group. Grant the operation on the execution " +
							"coordinator to the claimant in that domain (or in every domain), or exclude the domain's " +
							"work from shared claims.",
							caller.Claimant, CoordinatorSecurityOperations.ClaimJobs, domain );

					return;
				}
			}

			_logger.LogDebug(
					"Claimant {Claimant} worker {Worker} skipped domain {Domain}: not granted {Operation}.",
					caller.Claimant, caller.Worker, domain, CoordinatorSecurityOperations.ClaimJobs );
		}

		// A shared claim found the caller granted CLAIM_JOBS in the domain: a missing grant logged before
		// is reported as fixed, and its entry removed, which makes room under the cap again.
		private void LogGrantPresent( Caller caller, string domain )
		{
			if( !_missingGrants.TryRemove( ( caller.Claimant, domain ), out _ ) )
				return;

			Volatile.Write( ref _missingGrantLogFull, 0 );

			_logger.LogInformation(
					"Claimant {Claimant} is now granted {Operation} in domain {Domain}; its shared claims serve the domain " +
					"again.",
					caller.Claimant, CoordinatorSecurityOperations.ClaimJobs, domain );
		}

		// A shared claim. It reads, in one read unit at the clock's "now", the domains of the running
		// occurrences the caller holds or whose lease lapsed (GetHeldClaimDomainsAsync, a small index), and
		// the first window of the domains with due work: at most ClaimCandidates of them, from the rotation's
		// cursor on, wrapping round to the first domain if the end comes first (GetDueClaimDomainsAsync).
		// It then tries the domains it knows in the order RotationRules.Next gives (its own held work first,
		// then the rotation from the cursor). When every known domain was tried, it reads the next window
		// from where the last one ended, wrapping round to the first domain when it reaches the end, until
		// it has gone round once. So a claim never reads every tenant at once, yet does not return nothing
		// while a domain further on has work it may claim, unless its tries ran out. A domain whose turn
		// ended at a SKIP limit (ClaimInDomainAsync) is left for the next one, like a domain with no job.
		//
		// What bounds it: the round, which ends once the scan has gone round the domains once, and the
		// claim's tries, ClaimCandidates: every window read after the first uses one, and so does each
		// candidate whose unit failed (ClaimInDomainAsync; contention and settles use none). So a claim that
		// finds no work it may take (a caller granted nowhere, or a run of refused domains) still reads a
		// bounded number of windows. A domain's last resort waits for a held schedule row (the holder's
		// unit, plus earlier waiters for the same row), and that wait delays the claim's turns in the
		// domains after it: a shared claim whose first domains are all held reaches a later domain's work
		// only after each of their waits. A domain the caller lacks CLAIM_JOBS in
		// is skipped (it misses its turn, uses no try, and is logged by LogMissingGrant). A shared claim
		// is never refused for missing grants (user decision): it answers no job, and a claimant granted
		// nowhere shows only through those Errors.
		private async Task<ClaimedJob> ClaimSharedAsync( string jobType, Caller caller, ClaimProgress progress )
		{
			string cursorKey = jobType ?? string.Empty;
			string start;

			lock( _cursorLock )
				_cursors.TryGetValue( cursorKey, out start );

			int window = _options.ClaimCandidates;

			// The first window wraps round within its own read: when the domains after the cursor end before
			// the window is full, the store continues from the first domain. Otherwise a claim whose cursor
			// sits on the last domain with work, the usual case with one busy tenant, would need a second
			// read on every poll.
			( List<ClaimDomain> held, List<(string Domain, bool FromFirst)> firstWindow ) =
				await _applicationDataProvider.ReadAsync(
							async ( session, context ) =>
							{
								DateTime now = await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false );

								return ( ( await session.GetHeldClaimDomainsAsync(
														now, context.holder, context.jobType, applyExclusions: true )
													.ConfigureAwait( false ) ).ToList(),
										( await session.GetDueClaimDomainsAsync(
														now, context.jobType, DomainSettings.DefaultMaximumInstances,
														applyExclusions: true, context.start, wrap: true, context.window )
													.ConfigureAwait( false ) ).ToList() );
							},
							context: new { clock = _clock, holder = caller.Holder, jobType, start, window }
						).ConfigureAwait( false );

			List<ClaimDomain> domains = held;
			HashSet<string> known = held.Select( claimDomain => claimDomain.Domain ).ToHashSet();

			// The scan's position. windowed: the domains a window returned so far. after: where the next
			// window starts (null: at the first domain). wrapped: the scan went round to the first domain
			// (a scan that started there has nothing to wrap to). scanned: the scan went round once,
			// having reached the end after wrapping or met again a domain it read before.
			HashSet<string> windowed = new();
			string after = start;
			bool wrapped = start is null;
			bool scanned = false;

			// Takes a window in: its new domains join the ones the rotation chooses from, and the scan moves
			// on. A row from the first domain (FromFirst) means the store wrapped round; meeting a domain
			// read before means the round is complete. A full window continues after its last domain; a
			// shorter one reached the end: round to the first domain, or, once wrapped, the end of the scan.
			void Advance( List<(string Domain, bool FromFirst)> read )
			{
				foreach( ( string domain, bool fromFirst ) in read )
				{
					wrapped |= fromFirst;

					if( !windowed.Add( domain ) )
					{
						scanned = true;

						return;
					}

					if( known.Add( domain ) )
						domains.Add( new ClaimDomain( domain, false ) );
				}

				if( read.Count == window )
					after = read[^1].Domain;
				else if( wrapped )
					scanned = true;
				else
				{
					wrapped = true;
					after = null;
				}
			}

			Advance( firstWindow );

			HashSet<string> tried = new();

			while( progress.Tries < _options.ClaimCandidates )
			{
				ClaimDomain next;

				// The cursor is read and moved in one step, so two concurrent claims are offered different
				// domains. An own-held domain is no turn of the rotation, so it leaves the cursor alone.
				lock( _cursorLock )
				{
					_cursors.TryGetValue( cursorKey, out string cursor );

					next = RotationRules.Next( domains, cursor, tried );

					if( next is { OwnHeld: false } )
						_cursors[cursorKey] = next.Domain;
				}

				if( next is null )
				{
					if( scanned )
						break;

					// Every known domain was tried without a job: the next window, which uses a try.
					progress.Tries++;

					Advance(
						await _applicationDataProvider.ReadAsync(
									async ( session, context ) =>
										( await session.GetDueClaimDomainsAsync(
														await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false ),
														context.jobType, DomainSettings.DefaultMaximumInstances, applyExclusions: true,
														context.after, context.wrap, context.window )
													.ConfigureAwait( false ) ).ToList(),
									context: new { clock = _clock, jobType, after, wrap = !wrapped, window }
								).ConfigureAwait( false ) );

					continue;
				}

				tried.Add( next.Domain );

				if( !await IsAuthorizedAsync( CoordinatorSecurityOperations.ClaimJobs, caller, next.Domain )
						.ConfigureAwait( false ) )
				{
					LogMissingGrant( caller, next.Domain );

					continue;
				}

				LogGrantPresent( caller, next.Domain );

				ClaimedJob job = await ClaimInDomainAsync( next.Domain, jobType, applyExclusions: true, caller, progress )
										.ConfigureAwait( false );

				if( job is not null )
					return job;
			}

			return null;
		}

		public async Task<ClaimedJob> ClaimDueJobAsync( string claimant, int worker, string jobType, string domain )
		{
			Caller caller = ValidateCaller( claimant, worker );

			if( jobType is not null && string.IsNullOrWhiteSpace( jobType ) )
				throw new ArgumentException( "Value cannot be whitespace; pass null for any job type.", nameof(jobType) );

			if( domain is not null && string.IsNullOrWhiteSpace( domain ) )
				throw new ArgumentException( "Value cannot be whitespace; pass null for a shared claim.", nameof(domain) );

			ClaimProgress progress = new();
			ClaimedJob job;

			if( domain is null )
				job = await ClaimSharedAsync( jobType, caller, progress ).ConfigureAwait( false );
			else
			{
				// A dedicated claim: its domain only, no rotation and no exclusions (they concern shared
				// claims alone), and refused without the domain's grant.
				await CheckAuthorizationAsync( CoordinatorSecurityOperations.ClaimJobs, caller, domain ).ConfigureAwait( false );

				job = await ClaimInDomainAsync( domain, jobType, applyExclusions: false, caller, progress ).ConfigureAwait( false );
			}

			if( job is not null )
				return job;

			// Every candidate examined, in every domain, failed: that is a fault, not an idle poll, so
			// it is not reported as "no work" — the worker sees the failure. A candidate passed over by
			// ClaimRules.Decide, found inconsistent, or left as it was at a SKIP limit, is handled, not
			// failed; one whose row or schedule row another unit holds is not examined by a skipping read
			// (only a last-resort read, which waits for it, examines one).
			if( progress.LastFailure is not null && !progress.AnyCandidateHandled )
				ExceptionDispatchInfo.Capture( progress.LastFailure ).Throw();

			_logger.LogDebug(
					"No due work for claimant {Claimant} worker {Worker} (job type {JobType}, domain {Domain}).",
					caller.Claimant, caller.Worker, jobType ?? "any", domain ?? "shared" );

			return null;
		}

		// == Renew ==

		// Extends the lease to LeaseDuration from now while the caller holds the run's occurrence
		// (OccurrenceRules.IsHeldBy). Locks only the occurrence's row: a renewal changes no status, so
		// it needs no schedule lock, and the heartbeat never contends with the schedule's other
		// transitions. False tells the worker to abandon the run.
		private async Task<bool> RenewAsync( IDataSession session, string run, Caller caller )
		{
			ScheduleRun record = await session.GetRunAsync( run ).ConfigureAwait( false );

			// Waits for a concurrent holder of the row, never skips it: a held row would read as
			// missing, and the worker would abandon a run it still owns.
			OccurrenceInfo occurrence = record is null
											? null
											: await session.GetOccurrenceAsync( record.Occurrence, RowLock.Wait )
														.ConfigureAwait( false );

			if( occurrence is null || !OccurrenceRules.IsHeldBy( occurrence, run, caller.Holder ) )
			{
				_logger.LogWarning(
						"Refused renewal of run {Run}: claimant {Claimant} worker {Worker} no longer holds it " +
						"(its occurrence is {OccurrenceState}).",
						run, caller.Claimant, caller.Worker,
						occurrence is null ? "gone" : $"{occurrence.Status}, run {occurrence.Run}, held by {occurrence.Lease?.ClaimedBy}" );

				return false;
			}

			DateTime now = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );

			await session.SetLeaseExpiryAsync( occurrence.Identifier, now + _options.LeaseDuration ).ConfigureAwait( false );

			return true;
		}

		public async Task<bool> RenewClaimAsync( string run, string claimant, int worker )
		{
			Caller caller = ValidateCaller( claimant, worker );

			ValidateRun( run );

			await CheckRunAuthorizationAsync( CoordinatorSecurityOperations.RenewClaim, caller, run ).ConfigureAwait( false );

			return await InUnitAsync( session => RenewAsync( session, run, caller ) ).ConfigureAwait( false );
		}

		// == Abandon ==

		// Releases the claim (D27): the run is finished as ABORTED, and the attempt is given back, since
		// the worker stopped the handler and the run did not count. The occurrence goes where its status
		// says the schedule wants it: IN_PROGRESS returns to PENDING, due now; PAUSING to PAUSED;
		// CANCELLING to CANCELLED. Locks the schedule, then the occurrence, as a status change must.
		// False when the caller does not hold the run.
		private async Task<bool> AbandonAsync( IDataSession session, string run, Caller caller )
		{
			ScheduleRun record = await session.GetRunAsync( run ).ConfigureAwait( false );

			ScheduleInfo schedule = record is null
										? null
										: await session.GetScheduleAsync( record.Schedule, RowLock.Wait ).ConfigureAwait( false );

			OccurrenceInfo occurrence = schedule is null
											? null
											: await session.GetOccurrenceAsync( record.Occurrence, RowLock.Wait )
														.ConfigureAwait( false );

			if( occurrence is null || !OccurrenceRules.IsHeldBy( occurrence, run, caller.Holder ) )
			{
				_logger.LogWarning(
						"Refused release of run {Run}: claimant {Claimant} worker {Worker} does not hold it.",
						run, caller.Claimant, caller.Worker );

				return false;
			}

			DateTime now = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );

			await AbortRunAsync( session, occurrence, now ).ConfigureAwait( false );

			string status = occurrence.Status == OccurrenceStatuses.Pausing ? OccurrenceStatuses.Paused
							: occurrence.Status == OccurrenceStatuses.Cancelling ? OccurrenceStatuses.Cancelled
							: OccurrenceStatuses.Pending;

			await session.UpdateOccurrenceAsync(
							occurrence with
							{
								Status = status,
								DueAt = now,
								Attempt = Math.Max( occurrence.Attempt - 1, 0 ),
								Lease = null,
								Ended = OccurrenceRules.EndedAt( status, now )
							} )
						.ConfigureAwait( false );

			return true;
		}

		public async Task<bool> AbandonClaimAsync( string run, string claimant, int worker )
		{
			Caller caller = ValidateCaller( claimant, worker );

			ValidateRun( run );

			await CheckRunAuthorizationAsync( CoordinatorSecurityOperations.AbandonClaim, caller, run ).ConfigureAwait( false );

			bool abandoned = await InUnitAsync( session => AbandonAsync( session, run, caller ) ).ConfigureAwait( false );

			if( abandoned )
				_logger.LogInformation(
						"Claimant {Claimant} worker {Worker} released run {Run}; its occurrence is due again now.",
						caller.Claimant, caller.Worker, run );

			return abandoned;
		}

		// == Complete ==

		// What a completion recorded, for the caller's log.
		private readonly record struct Completion( string Schedule, OccurrenceInfo Occurrence, DateTime? NextOccurrence );

		// Records the report of a run the caller holds: finishes the run, applies ReportRules.Next to its
		// occurrence, and on a conclusion creates the schedule's next occurrence. The run must exist
		// (UnknownRunException otherwise) and its occurrence must be
		// held by the reporter with this run current (ClaimNotHeldException otherwise: already reported,
		// put back after a lapse, re-taken, or never the reporter's). A lapsed claim that no claim has
		// reached since is still the reporter's own and is accepted.
		private async Task<Completion> CompleteAsync( IDataSession session, string run, Caller caller, string result,
													JobOutcome outcome )
		{
			ScheduleRun record = await session.GetRunAsync( run ).ConfigureAwait( false ) ??
								throw new UnknownRunException( run );

			// Both wait for a concurrent holder of the row, never skip it: a held row would read as
			// missing, and a report the reporter is entitled to would be refused.
			ScheduleInfo schedule = await session.GetScheduleAsync( record.Schedule, RowLock.Wait ).ConfigureAwait( false ) ??
									throw new UnknownRunException( run );

			OccurrenceInfo occurrence =
				await session.GetOccurrenceAsync( record.Occurrence, RowLock.Wait ).ConfigureAwait( false );

			if( occurrence is null || record.Finished is not null ||
				!OccurrenceRules.IsHeldBy( occurrence, run, caller.Holder ) )
			{
				_logger.LogWarning(
						"Refused completion of run {Run} of schedule {Schedule} reported by claimant {Claimant} " +
						"worker {Worker}: the run is {RunState}.",
						run, record.Schedule, caller.Claimant, caller.Worker,
						record.Finished is not null
							? $"finished ({record.Result})"
							: $"not its occurrence's current claim ({occurrence?.Status}, run {occurrence?.Run}, " +
							$"held by {occurrence?.Lease?.ClaimedBy})" );

				throw new ClaimNotHeldException( run );
			}

			// Read once the rows are locked: it stamps the run's finish and anchors a retry's due time
			// and the next occurrence.
			DateTime now = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );

			if( occurrence.Lease.Expiry <= now )
				_logger.LogWarning(
						"Claimant {Claimant} worker {Worker} reported completion of run {Run} of schedule {Schedule} " +
						"after its claim had lapsed; accepted because no claim has reached the occurrence since.",
						caller.Claimant, caller.Worker, run, schedule.Identifier );

			( string status, DateTime dueAt ) = ReportRules.Next( occurrence, schedule.Definition.RetryPolicy, result, now );

			OccurrenceInfo reported = occurrence with
			{
				Status = status, DueAt = dueAt, Lease = null, LastResult = result, LastOutcome = outcome,
				Ended = OccurrenceRules.EndedAt( status, now )
			};

			await session.FinishRunAsync( run, now, result, outcome ).ConfigureAwait( false );
			await session.SetLastRunAsync(
							schedule.Identifier, new RunSummary { Started = record.Started, Finished = now, Result = result } )
						.ConfigureAwait( false );

			// Only a conclusion (COMPLETED or FAILED) may create the next occurrence. A retry (PENDING or
			// PAUSED) waits, and a cancelled occurrence belongs to a disabled or deleted schedule, which
			// gets none.
			if( status != OccurrenceStatuses.Completed && status != OccurrenceStatuses.Failed )
			{
				await session.UpdateOccurrenceAsync( reported ).ConfigureAwait( false );

				return new Completion( schedule.Identifier, reported, null );
			}

			IReadOnlyCollection<OccurrenceInfo> live =
				await GetLiveOccurrencesAsync( session, schedule.Identifier ).ConfigureAwait( false );

			DateTime? next = await ConcludeAsync( session, schedule, reported, live, now ).ConfigureAwait( false );

			return new Completion( schedule.Identifier, reported, next );
		}

		public async Task ReportCompletionAsync( string run, string claimant, int worker, string result, JobOutcome outcome )
		{
			Caller caller = ValidateCaller( claimant, worker );

			ValidateRun( run );

			// SKIPPED and ABORTED are the coordinator's own classifications; workers report executed runs.
			if( result != RunResults.Succeeded && result != RunResults.Failed && result != RunResults.TimedOut )
				throw new ArgumentException( $"Unknown or non-reportable run result '{result}'.", nameof(result) );

			await CheckRunAuthorizationAsync( CoordinatorSecurityOperations.ReportCompletion, caller, run )
				.ConfigureAwait( false );

			Completion completion =
				await InUnitAsync( session => CompleteAsync( session, run, caller, result, outcome ) ).ConfigureAwait( false );

			OccurrenceInfo occurrence = completion.Occurrence;

			if( occurrence.Status == OccurrenceStatuses.Pending )
				_logger.LogInformation(
						"Recorded completion of run {Run} of schedule {Schedule} by claimant {Claimant} worker {Worker}: " +
						"{Result}; retry of occurrence {Occurrence} at {ScheduledFor} due at {DueAt} (after attempt {Attempt}).",
						run, completion.Schedule, caller.Claimant, caller.Worker, result, occurrence.Identifier,
						occurrence.ScheduledFor, occurrence.DueAt, occurrence.Attempt );
			else
				_logger.LogInformation(
						"Recorded completion of run {Run} of schedule {Schedule} by claimant {Claimant} worker {Worker}: " +
						"{Result}; occurrence {Occurrence} {Status}; next occurrence {NextOccurrence}.",
						run, completion.Schedule, caller.Claimant, caller.Worker, result, occurrence.Identifier,
						occurrence.Status, completion.NextOccurrence );
		}
	}
}
