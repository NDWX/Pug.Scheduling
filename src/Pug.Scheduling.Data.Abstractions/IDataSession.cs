using Pug.Application.Data;
using Pug.Effable;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Data.Abstractions
{
	// Storage contract for the schedule store, consumed only by the core Scheduler facade and
	// ExecutionCoordinator implementation — never by workers (they go through
	// IExecutionCoordinator) and never by API consumers (they go through IScheduler).
	//
	// Storage primitives only: sessions read, lock and write by identifier, and no member encodes
	// a rule. Due-ness, the claim, misfire, retry, creating the next occurrence and run-now refusal
	// are all decided by the callers, which compose primitives into units of work (UnitsOfWork):
	// every provider makes a unit one local transaction. A unit that acts on what it read locks the
	// rows first (RowLock), decides, and writes the decided values.
	//
	// A schedule's position is its occurrence rows (docs/design/occurrences.md); each occurrence
	// holds its own status, attempts, lease and last report, written only by the scheduler's and the
	// execution coordinator's transitions. A transition that waits for locks takes the schedule's
	// row before any of its occurrences' rows, so no two transitions wait on each other in a cycle.
	public interface IDataSession : IApplicationDataSession
	{
		// == Clock ==

		// The database's current time, UTC, read anew on every call: the actual time, not the start
		// of the unit's transaction, so a unit that waited on a row lock reads the time after the
		// wait. It is the one clock every coordinator host sharing the store agrees on. SQLite runs
		// in its host's process, so its clock is that host's clock: a SQLite store is single-host in
		// practice.
		Task<DateTime> GetCurrentTimeAsync();

		// == Schema ==

		// The names of the provider's schema releases, oldest first: the releases of its manifest
		// (ScheduleStoreSchema, in the provider's package). The last one is the release this package needs
		// the database to hold, and the list is empty before the package's first release. It is a constant
		// of the package, not read from the database. It is on the session, although it belongs to the
		// package rather than to a unit, because the session is what every consumer of the store already
		// reaches through IApplicationData<IDataSession>: the start-up check (SchemaReleaseCheckService in
		// Pug.Scheduling.Services) then needs no reference to a provider, and the host registers nothing
		// for it.
		IReadOnlyList<string> SchemaReleases { get; }

		// The schema release the database records: the release column of the schedulingSchema table's one
		// row, which the closing marker step of each release writes. Null when the database records none:
		// the table is missing (the database was never migrated) or holds no row (it was migrated only
		// with plans that no release has shipped yet). The catalog is read before the table, so a missing
		// table reads as null rather than failing; a database that cannot be reached fails as any read
		// does. A plain read.
		Task<string?> GetSchemaReleaseAsync();

		// == Schedules ==

		// Inserts the schedule row. ScheduleInfo.Occurrences is not stored: occurrences are inserted
		// with InsertOccurrenceAsync.
		Task InsertAsync( ScheduleInfo schedule );

		// The schedule (ScheduleInfo.Occurrences null), or null when there is none - or, with
		// RowLock.SkipLocked, when another unit holds its row. rowLock other than None holds the
		// row's lock until the unit of work ends, so the unit can act on what it read (a write unit
		// only). SQLite takes no row lock in any mode: its write unit holds the database write lock
		// from its first statement.
		Task<ScheduleInfo?> GetScheduleAsync( string identifier, RowLock rowLock = RowLock.None );

		// Lists the schedules within a domain that are not deleted (ScheduleInfo.Occurrences null),
		// optionally filtered by owner principal (type and identifier) and/or job type. Never crosses
		// domains.
		Task<IEnumerable<ScheduleInfo>> GetSchedulesAsync( string domain, Reference? owner = null, string? jobType = null );

		// Replaces the schedule's definition columns and the row's lastUpdate stamp (reserved for
		// definition updates). The occurrences' copies of the job type and of AllowMultipleInstances are
		// written separately (SetOccurrenceCopiesAsync), for the occurrences the caller chooses.
		Task UpdateDefinitionAsync( string schedule, ScheduleDefinition definition, ActionContext<Reference> lastUpdate );

		// Sets the schedule's paused flag and the record of its last pause, as given.
		Task SetPausedAsync( string schedule, bool paused, ActionContext<Reference>? lastPaused );

		// Sets the schedule's enabled flag and the record of its last enable, as given.
		Task SetEnabledAsync( string schedule, bool enabled, ActionContext<Reference>? lastEnabled );

		// Marks the schedule deleted, recording who and when.
		Task SetDeletedAsync( string schedule, ActionContext<Reference> deleted );

		// Sets the schedule's summary of its last finished or skipped run (ScheduleState.LastRun).
		Task SetLastRunAsync( string schedule, RunSummary lastRun );

		// Removes the schedule's run history, then its occurrences, then the schedule, for good. Not a
		// management action (IScheduler.DeleteAsync marks the schedule deleted instead): retention
		// removes a deleted schedule this way once its retention period passed, and tests use it.
		Task DeleteAsync( string schedule );

		// Up to limit deleted schedules (ScheduleState.Deleted set) whose identifier sorts after after,
		// in identifier order (ScheduleInfo.Occurrences null): a page of retention's candidates. A plain
		// read; how long ago each was deleted is the caller's to judge, from ScheduleState.Deleted.
		Task<IEnumerable<ScheduleInfo>> GetDeletedSchedulesAsync( string after, int limit );

		// == Occurrences ==

		Task InsertOccurrenceAsync( OccurrenceInfo occurrence );

		// The occurrence, or null when there is none - or, with RowLock.SkipLocked, when another unit
		// holds its row. rowLock as for GetScheduleAsync.
		Task<OccurrenceInfo?> GetOccurrenceAsync( string identifier, RowLock rowLock = RowLock.None );

		// The occurrences of the given schedules whose status is one of statuses, each schedule's in
		// scheduled-time order. No lock: a unit that decides on them holds their schedule's row lock,
		// which every status change and every occurrence insert holds too. Any number of schedules:
		// the session reads them in batches, within the providers' limits on parameters.
		Task<IEnumerable<OccurrenceInfo>> GetOccurrencesAsync( IReadOnlyCollection<string> schedules,
																IReadOnlyCollection<string> statuses );

		// The schedule's occurrences scheduled after after, whatever their status (terminal ones
		// included), in scheduled-time order. No lock, as for GetOccurrencesAsync.
		Task<IEnumerable<OccurrenceInfo>> GetOccurrencesAfterAsync( string schedule, DateTime after );

		// The latest scheduled time among the schedule's occurrences of one of triggers, whatever
		// their status (concluded ones included), or null when it has none. No lock, as for
		// GetOccurrencesAsync.
		Task<DateTime?> GetLatestScheduledForAsync( string schedule, IReadOnlyCollection<string> triggers );

		// The domains of the running occurrences (OccurrenceStatuses.Running) that holder holds or whose
		// lease lapsed at now (of jobType, when not null), each once, with whether holder holds one there
		// (ClaimDomain.OwnHeld). With applyExclusions (a shared claim), a lapsed occurrence a
		// DomainExclusion covers is left out; one holder holds never is. A plain read of the running
		// statuses' small index, the first read of a shared claim: its own held work comes first, and
		// another worker's lapsed claim is put back by whichever claim reaches its domain.
		//
		// The claim's queries (this one, GetDueClaimDomainsAsync and the two candidate reads below) are a
		// pre-filter mirroring ClaimRules.Decide in Pug.Scheduling, for index use only. They read the
		// occurrence table, never the schedule's flags: whether an occurrence may be claimed is its status,
		// which every management action keeps in step with those flags. A PENDING occurrence is considered
		// only while fewer occurrences of its schedule are running than its instance limit: one when it does
		// not allow multiple instances; when it does, its domain's stored DomainSettings.MaximumInstances, or
		// defaultMaximumInstances when the domain stored none. The store holds no default of its own, so the
		// caller passes DomainSettings.DefaultMaximumInstances. An exclusion covers an occurrence of its
		// domain whose job type (the occurrence's copy) is the exclusion's, or any when the exclusion's is
		// null. The reads may return an occurrence that no longer qualifies by the time it is locked; the
		// caller decides on the locked rows.
		//
		// The candidate reads' ordering is the claim's priority rule within a domain, which lives here
		// rather than in C# because it decides which row is read and locked: the held candidates before
		// the due ones; among the held, the claiming worker's own claim first, then the oldest lapse (by
		// its expiry); due ones by due time.
		Task<IEnumerable<ClaimDomain>> GetHeldClaimDomainsAsync( DateTime now, string holder, string? jobType,
																bool applyExclusions );

		// A window of a shared claim's rotation: up to limit domains that have a PENDING occurrence (of
		// jobType, when not null) due at now and below its instance limit, none a DomainExclusion covers when
		// applyExclusions is set (see GetHeldClaimDomainsAsync for the pre-filter). First the domains after
		// after (from the first domain when null), in the store's collation and in that order; then, with
		// wrap and after not null, when those end before the limit, the domains from the first domain on,
		// in the same order, each with FromFirst set (they may reach after and the domains after it again).
		// Fewer than limit rows means the scan reached the last domain (again, after wrapping). A plain read
		// that visits the domains with PENDING work one at a time and stops at the limit-th that qualifies;
		// the caller reads the next window from the last domain returned.
		Task<IEnumerable<(string Domain, bool FromFirst)>> GetDueClaimDomainsAsync(
			DateTime now, string? jobType, int defaultMaximumInstances, bool applyExclusions, string? after, bool wrap,
			int limit );

		// One running occurrence (IN_PROGRESS, PAUSING or CANCELLING) of the domain (of jobType, when
		// not null) that holder holds or whose lease lapsed at now, the held one first, then the oldest
		// expiry; none of the occurrences in excluded (a list of identifiers, possibly empty). With
		// applyExclusions, a lapsed one a DomainExclusion covers is left out (see
		// GetHeldClaimDomainsAsync); one holder holds never is.
		// rowLock, held until the unit ends:
		// - RowLock.SkipLocked locks the candidate occurrence's row and its schedule's row, and leaves out
		//   a candidate when another unit holds either. It never waits. A row that changed after the read
		//   began is read again as committed before it is returned, so the occurrence returned is current.
		//   It can keep the locks it took on both rows of a candidate it then left out (the occurrence and
		//   its schedule) until the unit ends; a caller that never waits afterwards in the unit cannot be
		//   part of a cycle through them.
		// - RowLock.Wait locks and waits for the schedule's row only, never the occurrence's, so the unit
		//   holds no occurrence while it waits for a schedule. The occurrence is returned as the read first
		//   saw it, which a wait can leave stale (a database refreshes only the rows it locked): the caller
		//   must read it again, under its own lock, before deciding on it.
		// Null when there is none - or, with RowLock.SkipLocked, when another unit holds the occurrence's
		// row or its schedule's row for every such occurrence.
		Task<OccurrenceInfo?> GetHeldClaimCandidateAsync( string domain, DateTime now, string holder, string? jobType,
														bool applyExclusions, IReadOnlyCollection<string> excluded,
														RowLock rowLock );

		// One PENDING occurrence of the domain (of jobType, when not null) due at now, below its instance
		// limit (see GetHeldClaimDomainsAsync, defaultMaximumInstances included), the oldest due time first;
		// none of the occurrences in excluded and, with applyExclusions, none a DomainExclusion covers.
		// rowLock (which rows it locks, and when the occurrence returned can be stale) and null are as for
		// GetHeldClaimCandidateAsync.
		Task<OccurrenceInfo?> GetDueClaimCandidateAsync( string domain, DateTime now, string? jobType,
														int defaultMaximumInstances, bool applyExclusions,
														IReadOnlyCollection<string> excluded, RowLock rowLock );

		// Writes the occurrence's changeable columns as given: status, due time, attempt, run, lease
		// (holder and expiry), claim time, last report (result and outcome) and end time.
		Task UpdateOccurrenceAsync( OccurrenceInfo occurrence );

		// Sets only the expiry of the occurrence's lease: the heartbeat's write. No index covers the
		// column, so on Postgres the update stays a heap-only tuple (HOT) update.
		Task SetLeaseExpiryAsync( string occurrence, DateTime expiry );

		Task DeleteOccurrencesAsync( IReadOnlyCollection<string> identifiers );

		// Sets the status and the end time (OccurrenceInfo.Ended; null for a live status) of the given
		// occurrences, and nothing else.
		Task SetOccurrenceStatusAsync( IReadOnlyCollection<string> occurrences, string status, DateTime? ended );

		// Sets the copies of the schedule's definition (OccurrenceInfo.JobType and
		// AllowMultipleInstances) on the given occurrences.
		Task SetOccurrenceCopiesAsync( IReadOnlyCollection<string> occurrences, string jobType, bool allowMultipleInstances );

		// Up to limit schedule identifiers, sorting after after, in identifier order, of the schedules
		// that have an occurrence that ended (OccurrenceInfo.Ended) before endedBefore: a page of
		// retention's candidates. A plain read.
		Task<IEnumerable<string>> GetSchedulesWithEndedOccurrencesAsync( DateTime endedBefore, string after, int limit );

		// Up to limit of the schedule's occurrences that ended before endedBefore, none of excluded, the
		// earliest ended first. No lock, as for GetOccurrencesAsync.
		Task<IEnumerable<OccurrenceInfo>> GetEndedOccurrencesAsync( string schedule, DateTime endedBefore,
																	IReadOnlyCollection<string> excluded, int limit );

		// == Runs ==

		Task InsertRunAsync( ScheduleRun run );

		Task<ScheduleRun?> GetRunAsync( string identifier );

		// Recorded runs of the schedule, most recent first, optionally bounded (inclusive) by
		// start timestamp.
		Task<IEnumerable<ScheduleRun>> GetRunsAsync( string schedule, DateTime? from = null, DateTime? to = null );

		// Records the run's terminal state: finished timestamp, result, handler outcome.
		Task FinishRunAsync( string run, DateTime finished, string result, JobOutcome? outcome );

		// Removes the runs of the given occurrences, for good (retention).
		Task DeleteRunsAsync( IReadOnlyCollection<string> occurrences );

		// == Domain settings ==

		// The domain's settings as stored, or null when the domain was never configured. A plain read,
		// never locked: a claim reads it in its unit without waiting for an administrator's write.
		Task<DomainSettings?> GetDomainSettingsAsync( string domain );

		// Stores the domain's settings as given (settings.Domain names the domain), inserting the row or
		// replacing it.
		Task SetDomainSettingsAsync( DomainSettings settings );

		// == Domain exclusions ==

		// The exclusions of the domain, or of every domain when domain is null, in domain order and, within
		// a domain, the exclusion of every job type (a null JobType) first. A plain read, never locked: a
		// claim reads its domain's exclusions in its unit without waiting for an administrator's write.
		// With dueBy, each exclusion's OldestDue is the due time of the oldest PENDING occurrence it covers
		// that is due at dueBy (null when none is); without, OldestDue is null and the occurrences are not
		// read. That subquery is the store's second query mirroring a rule, beside the claim's reads: it
		// states the exclusion's coverage (its domain, and its job type or every one, against the
		// occurrence's copy of the job type), which ClaimRules.Decide in Pug.Scheduling decides for the
		// claim. It decides nothing itself: the value is shown to an administrator.
		Task<IEnumerable<DomainExclusion>> GetDomainExclusionsAsync( string? domain, DateTime? dueBy );

		// Stores the exclusion (its Domain, JobType and Added) unless the domain already has one for the
		// same job type (or for every job type, when JobType is null), in which case nothing changes.
		Task InsertDomainExclusionAsync( DomainExclusion exclusion );

		// Removes the domain's exclusion of jobType (of every job type when jobType is null), if there
		// is one. An exclusion of every job type and one of a single job type are different exclusions:
		// removing one leaves the other.
		Task DeleteDomainExclusionAsync( string domain, string? jobType );
	}
}
