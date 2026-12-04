using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Pug.Effable;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Abstractions
{
	// Management facade over the schedule store: configuration and observation only. This
	// interface never executes jobs — run-now merely records an occurrence for a worker to
	// claim. It is the single wire contract implemented by the in-process facade (and any future
	// HTTP client), so keep it the source of truth for the scheduler's capabilities.
	//
	// Authorization: every operation is checked against the schedule's domain. The schedule's
	// Owner principal may always create their own schedules and view, modify, and delete
	// schedules they own; other principals require the corresponding role-based ACL grant.
	public interface IScheduler
	{
		// Registers a new schedule and returns its identifier. owner is the principal on whose
		// behalf the job executes, defaulting to the current security principal when omitted;
		// registering a schedule for oneself requires no ACL grant, while registering on behalf
		// of another principal requires the CREATE_ON_BEHALF grant on that principal (the owner's
		// type and identifier) in the definition's domain. The definition is validated
		// (recurrence well-formed, known time zone, registered job type, payload accepted by the
		// job type's IJobPayloadValidator when registered); omitted policies and timeout are
		// assigned service-level defaults. The schedule starts enabled, with its first occurrence
		// (PENDING, at the recurrence's first time) stored with it; a recurrence already exhausted
		// (past NotAfter) gets none.
		Task<string> RegisterAsync( ScheduleDefinition definition, Reference owner = null );

		// Lists schedules within a domain, optionally filtered by owner principal and/or job
		// type. Results are always domain-scoped; there is no cross-domain listing.
		Task<IEnumerable<ScheduleInfo>> GetSchedulesAsync( string domain, Reference owner = null, string jobType = null );

		// Throws UnknownScheduleException when the schedule does not exist.
		Task<ScheduleInfo> GetScheduleAsync( string identifier );

		// Replaces the schedule's definition wholesale, re-validating as for registration. When the
		// recurrence changed, the schedule's future occurrences are deleted and its next occurrence
		// is created from the new recurrence, as at registration; an unchanged recurrence keeps them.
		// Occurrences already due, running or waiting for a retry are kept, and run with the new
		// definition: the job type, payload and timeout are read from the schedule at each claim.
		// Domain is immutable: a definition carrying a different value is rejected (the
		// schedule's Owner is not part of the definition and can never change). Updates the
		// schedule's LastUpdate. Throws UnknownScheduleException when the schedule does not exist.
		Task UpdateDefinitionAsync( string identifier, ScheduleDefinition definition );

		// Deletes the schedule, its occurrences and its run history. A run currently executing is not interrupted
		// directly, but the worker's next lease renewal answers false, so the worker cancels the
		// handler as a lost claim and the run's completion fails with UnknownRunException. Throws UnknownScheduleException when the
		// schedule does not exist.
		Task DeleteAsync( string identifier );

		// Suspends firing without losing the schedule: no occurrence of it is claimed while it is
		// paused, and occurrences that came due meanwhile are subject to the misfire policy upon
		// resume. A run already claimed continues to completion. Throws UnknownScheduleException when the schedule does not exist.
		Task PauseAsync( string identifier );

		// Lifts a pause. Only the pause flag is cleared; the occurrences are left as they are, so
		// the misfire policy applies at the next claim to an occurrence that came due while paused. Throws UnknownScheduleException when the schedule
		// does not exist.
		Task ResumeAsync( string identifier );

		// Requests an immediate run: creates a MANUAL occurrence of the schedule, scheduled for and
		// due at now, which a worker claims like any other due occurrence. It leaves the schedule's
		// other occurrences alone, and creates no next occurrence when it concludes. It is retried on
		// failure like any occurrence. While a run of the schedule is in progress, the manual
		// occurrence waits for that run to end (one run of a schedule at a time). Throws
		// RunNowRefusedException when the schedule is paused, or when an earlier manual occurrence of
		// it is still PENDING (not yet claimed, or waiting for a retry), and UnknownScheduleException
		// when the schedule does not exist.
		Task RunNowAsync( string identifier );

		// Returns the schedule's recorded runs, most recent first, optionally bounded by start
		// timestamp (inclusive). Throws UnknownScheduleException when the schedule does not exist.
		Task<IEnumerable<ScheduleRun>> GetRunsAsync( string identifier, DateTime? from = null, DateTime? to = null );
	}
}
