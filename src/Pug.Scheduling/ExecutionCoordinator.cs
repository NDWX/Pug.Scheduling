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
	// Lock order: a transition that waits for locks takes the schedule's row before any of its
	// occurrences' rows (release and report), or only an occurrence's row (renewal). The claim waits
	// for nothing: it locks its candidate occurrence and then the schedule with 'skip locked', and
	// passes the candidate over when either is held. So no two transitions can wait on each other in a
	// cycle. When the schedule's row is the one held, the claim passes over the whole schedule for the
	// rest of the claim, since none of its occurrences can be claimed while another unit holds that row
	// (issue #26). Every status change and every occurrence insert holds the schedule's lock, which is
	// what makes a decision on the schedule's other occurrences (the instance limit, the chain's one
	// head) safe without locking them. The domain's settings (the instance limit) are a plain read.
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

		// What the later attempts of one claim (its ClaimCandidates attempts, each examining one candidate
		// occurrence) must leave out after an attempt: nothing, the candidate occurrence alone, or every
		// occurrence of the candidate's schedule.
		private enum CandidateExclusion
		{
			// Nothing: the candidate was put back, PENDING and due again, or no candidate was read.
			None,

			// The candidate occurrence alone: claimed, passed over by ClaimRules.Decide, settled, or failed. A
			// pass-over by ClaimRules.Decide may concern this occurrence only (a live peer's lease on one
			// occurrence of a multi-instance schedule, say), so the schedule's other occurrences stay candidates.
			Occurrence,

			// Every occurrence of the candidate's schedule: another unit holds the schedule's row (or the
			// schedule was removed), so this claim can claim none of them (issue #26).
			Schedule
		}

		// What one attempt of a claim came to. Candidate is the occurrence it examined, null when the
		// domain had none left (or the attempt failed before reading one); CandidateSchedule is that
		// occurrence's schedule, null when no candidate was read or the attempt failed. Exclude says what
		// the later attempts of the same claim must not read again.
		private readonly record struct CandidateOutcome( string Candidate, string CandidateSchedule, ClaimedJob Job,
														CandidateExclusion Exclude, Exception Failure );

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

		// One attempt of a claim, in one write unit: lock a candidate occurrence of the domain and its
		// schedule, decide (ClaimRules.Decide), and write. applyExclusions is true for a shared claim,
		// which leaves work a DomainExclusion covers to the domain's dedicated claims. excluded and
		// excludedSchedules are the occurrences and the schedules that the claim's earlier attempts left
		// out. examining receives the candidate's identifier as soon as it is read, so a caller whose unit
		// then fails still knows which one failed.
		private async Task<CandidateOutcome> ClaimCandidateAsync( IDataSession session, string domain, string jobType,
																bool applyExclusions, IReadOnlyCollection<string> excluded,
																IReadOnlyCollection<string> excludedSchedules,
																Caller caller, Action<string> examining )
		{
			// The candidate reads are a pre-filter, so their time needs no lock; the decision below is
			// made at a time read again after the locks.
			DateTime due = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );

			// The two locking reads that skip instead of waiting (#14, #26), like the schedule's lock
			// below; every other transition waits. Concurrent claims run the same reads, so each one
			// skips the rows a peer has locked and lands on a different occurrence. Passing over a held
			// row is safe for a claim alone: nothing is decided on it, and an occurrence still due after
			// its holder commits is claimed at a later attempt or poll. Within the domain the held
			// candidates are read first: the worker's own claim is re-taken at once, and a lapsed one is
			// put back, due now, so it is then claimed in due-time order like any PENDING occurrence
			// (behind work due before it; user decision). SQLite skips nothing: its
			// write unit holds the database's write lock, so a peer's whole unit is waited for instead.
			OccurrenceInfo candidate =
				await session.GetHeldClaimCandidateAsync(
								domain, due, caller.Holder, jobType, applyExclusions, excluded, excludedSchedules,
								RowLock.SkipLocked )
							.ConfigureAwait( false ) ??
				await session.GetDueClaimCandidateAsync(
								domain, due, jobType, DomainSettings.DefaultMaximumInstances, applyExclusions, excluded,
								excludedSchedules, RowLock.SkipLocked )
							.ConfigureAwait( false );

			if( candidate is null )
				return new CandidateOutcome( null, null, null, CandidateExclusion.None, null );

			examining( candidate.Identifier );

			ScheduleInfo schedule =
				await session.GetScheduleAsync( candidate.Schedule, RowLock.SkipLocked ).ConfigureAwait( false );

			// The schedule's row is held by another unit, or the schedule was removed: either way no
			// occurrence of it can be claimed now. So the claim's later attempts leave out the whole
			// schedule, rather than reading its other due occurrences one by one, each failing the same way
			// and using an attempt (issue #26). On SQLite nothing is skipped, so null means removed only.
			//
			// The claim does not come back to the schedule once its holder's unit ends (user decision,
			// #26): a domain whose only due work is a schedule whose row another unit holds therefore
			// answers no job at once, and the worker claims again after its PollInterval. That delay is why
			// a schedule's misfire threshold must exceed the workers' PollInterval
			// (SchedulerOptions.MinimumMisfireThreshold).
			if( schedule is null )
			{
				_logger.LogDebug(
						"Schedule {Schedule} and all its occurrences passed over for the rest of this claim by claimant " +
						"{Claimant} worker {Worker} (found at occurrence {Occurrence}): another unit holds the schedule's " +
						"row (a peer claiming or reporting, or a management write), or the schedule was removed for good.",
						candidate.Schedule, caller.Claimant, caller.Worker, candidate.Identifier );

				return new CandidateOutcome( candidate.Identifier, candidate.Schedule, null, CandidateExclusion.Schedule, null );
			}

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

					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, job, CandidateExclusion.Occurrence, null );
				}

				case ClaimAction.Retake:
					await AbortRunAsync( session, candidate, now ).ConfigureAwait( false );

					_logger.LogInformation(
							"Claimant {Claimant} worker {Worker} re-took occurrence {Occurrence} of schedule {Schedule} it " +
							"held (run {Run} aborted).",
							caller.Claimant, caller.Worker, candidate.Identifier, schedule.Identifier, candidate.Run );

					return new CandidateOutcome(
							candidate.Identifier, schedule.Identifier,
							await StartRunAsync( session, schedule, candidate, decision.RunTrigger, caller, now )
								.ConfigureAwait( false ),
							CandidateExclusion.Occurrence, null );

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

					// Not excluded: now PENDING and due, it may be claimed by the next attempt.
					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, null, CandidateExclusion.None, null );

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

					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, null, CandidateExclusion.Occurrence, null );
				}

				case ClaimAction.Skip:
				{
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

					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, null, CandidateExclusion.Occurrence, null );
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

					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, null, CandidateExclusion.Occurrence, null );
				}

				case ClaimAction.Inconsistent:
					_logger.LogError(
							"Occurrence {Occurrence} of schedule {Schedule} is PENDING although the schedule is {State}; " +
							"passed over. The management actions should have paused or cancelled it.",
							candidate.Identifier, schedule.Identifier,
							schedule.State.Deleted is not null ? "deleted" : "paused" );

					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, null, CandidateExclusion.Occurrence, null );

				default:
					_logger.LogDebug(
							"Occurrence {Occurrence} of schedule {Schedule} no longer qualifies for claimant {Claimant} " +
							"worker {Worker}: claimed by a peer, not due, its schedule's job type changed, the " +
							"schedule's instance limit reached, or excluded from shared claims.",
							candidate.Identifier, schedule.Identifier, caller.Claimant, caller.Worker );

					return new CandidateOutcome( candidate.Identifier, schedule.Identifier, null, CandidateExclusion.Occurrence, null );
			}
		}

		// A candidate that fails to claim is logged and passed over: one broken occurrence must not
		// keep the rest of the domain's work from being claimed. Its unit rolled back, so it stays as
		// it was. Only the occurrence is left out: the failure says nothing about its schedule's others.
		private async Task<CandidateOutcome> TryClaimCandidateAsync( string domain, string jobType, bool applyExclusions,
																	IReadOnlyCollection<string> excluded,
																	IReadOnlyCollection<string> excludedSchedules, Caller caller )
		{
			string candidate = null;

			try
			{
				return await InUnitAsync(
								session => ClaimCandidateAsync(
										session, domain, jobType, applyExclusions, excluded, excludedSchedules, caller,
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

				return new CandidateOutcome( candidate, null, null, CandidateExclusion.Occurrence, exception );
			}
		}

		// What a claim's attempts came to so far, across the domains it tried. One instance per claim,
		// used by one claim's sequential steps only.
		private sealed class ClaimProgress
		{
			// Candidates examined (each in a unit of its own) and, for a shared claim, windows of domains read
			// after the first: at most ClaimCandidates together. A candidate read that found nothing uses
			// none: the domains offered bound the claim instead.
			public int Attempts;

			// The occurrences later attempts must not read again: claimed, passed over or failed.
			public readonly List<string> Excluded = new();

			// The schedules whose every occurrence later attempts must not read: their row was found held by
			// another unit (or the schedule was removed) at an attempt of this claim. Kept across the domains
			// of a shared claim, as Excluded is.
			public readonly List<string> ExcludedSchedules = new();

			// The last candidate's failure, rethrown when nothing was handled (see ClaimDueJobAsync).
			public Exception LastFailure;

			// Whether any examined candidate was handled (passed over, put back, skipped…) rather than failed.
			public bool AnyCandidateHandled;
		}

		// Claims in one domain: each attempt is a unit of its own that examines one candidate of the
		// domain, so a candidate passed over, skipped, put back or failed moves the claim on to the next
		// instead of returning nothing while other work is due. A candidate whose schedule's row another
		// unit holds leaves out its whole schedule, so a schedule with many due occurrences uses one attempt
		// while it is held, not one per occurrence (issue #26). Returns null once the domain has no
		// candidate left, or once the claim used its ClaimCandidates attempts; each attempt either
		// examines a candidate (counted) or finds none (and ends the loop), so it ends.
		private async Task<ClaimedJob> ClaimInDomainAsync( string domain, string jobType, bool applyExclusions,
															Caller caller, ClaimProgress progress )
		{
			while( progress.Attempts < _options.ClaimCandidates )
			{
				CandidateOutcome outcome =
					await TryClaimCandidateAsync(
							domain, jobType, applyExclusions, progress.Excluded, progress.ExcludedSchedules, caller )
						.ConfigureAwait( false );

				if( outcome.Job is not null )
					return outcome.Job;

				if( outcome.Candidate is not null || outcome.Failure is not null )
					progress.Attempts++;

				if( outcome.Failure is not null )
					progress.LastFailure = outcome.Failure;
				else if( outcome.Candidate is not null )
					progress.AnyCandidateHandled = true;

				// No candidate read: the domain has nothing left (or the read itself failed).
				if( outcome.Candidate is null )
					return null;

				if( outcome.Exclude == CandidateExclusion.Occurrence )
					progress.Excluded.Add( outcome.Candidate );
				else if( outcome.Exclude == CandidateExclusion.Schedule )
					progress.ExcludedSchedules.Add( outcome.CandidateSchedule );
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
		// cursor on, wrapping round to the first domain if the end comes first (GetDueClaimDomainsAsync). It then tries the domains it knows in the order
		// RotationRules.Next gives (its own held work first, then the rotation from the cursor). When every
		// known domain was tried, it reads the next window from where the last one ended, wrapping round to
		// the first domain when it reaches the end, until it has gone round once. So a claim never reads
		// every tenant at once, yet does not return nothing while a domain further on has work it may claim,
		// unless its attempts ran out.
		//
		// What bounds it: ClaimCandidates attempts. A candidate examined uses one, and so does every window
		// read after the first, so a claim that finds no work it may take (a caller granted nowhere, or a run
		// of refused domains) still reads a bounded number of windows. A domain the caller lacks CLAIM_JOBS in
		// is skipped (it misses its turn, uses no attempt, and is logged by LogMissingGrant). A shared claim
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

			while( progress.Attempts < _options.ClaimCandidates )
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

					// Every known domain was tried without a job: the next window, which uses an attempt.
					progress.Attempts++;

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
			// it is not reported as "no work" — the worker sees the failure. A candidate passed over
			// because a peer holds its schedule is handled, not failed.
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
