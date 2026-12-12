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
		// assigned service-level defaults.
		//
		// state chooses the initial state (issue #17); omitted, the schedule starts enabled and not
		// paused. An enabled schedule's first occurrence is stored with it: at state.NextRun when
		// given, otherwise at the recurrence's first time (none when the recurrence is already
		// exhausted), PAUSED when registered paused. A disabled schedule gets none until it is
		// enabled. Choosing the state needs no grant beyond registering. ArgumentException (400) when
		// NextRun is not UTC, is not a whole second, is outside NotBefore and NotAfter, is earlier than now less 2 seconds
		// on the scheduling clock, or is given for a disabled schedule.
		Task<string> RegisterAsync( ScheduleDefinition definition, Reference owner = null,
									ScheduleStateRequirement state = null );

		// Lists schedules within a domain, optionally filtered by owner principal and/or job
		// type. Results are always domain-scoped; there is no cross-domain listing. Deleted schedules
		// are not listed.
		Task<IEnumerable<ScheduleInfo>> GetSchedulesAsync( string domain, Reference owner = null, string jobType = null );

		// The schedule, with its live occurrences; a deleted one too (ScheduleState.Deleted). Throws
		// UnknownScheduleException when the schedule does not exist.
		Task<ScheduleInfo> GetScheduleAsync( string identifier );

		// Every action below throws UnknownScheduleException when the schedule does not exist, and
		// ScheduleDeletedException (409) when it was deleted (DeleteAsync excepted).

		// Replaces the schedule's definition wholesale, re-validating as for registration. When the
		// recurrence changed, the schedule's future occurrences are deleted and its next occurrence
		// is created from the new recurrence, as at registration (PAUSED while paused; none while
		// disabled); an unchanged recurrence keeps them. Occurrences already due, running or waiting
		// for a retry are kept, and run with the new definition: the job type, payload and timeout
		// are read from the schedule at each claim. Turning AllowMultipleInstances on while the
		// schedule's current occurrence runs creates its next occurrence at once, which may then start
		// beside it; turning it off stops no run, and new starts wait until none runs. Domain is immutable: a definition carrying a
		// different value is rejected (the schedule's Owner is not part of the definition and can
		// never change). Updates the schedule's LastUpdate.
		Task UpdateDefinitionAsync( string identifier, ScheduleDefinition definition );

		// Deletes the schedule: it is marked deleted (who and when, ScheduleState.Deleted), stays
		// readable by its identifier with its run history, appears in no list, and refuses every other
		// action. Its pending and paused occurrences are cancelled, and no occurrence is created for it
		// again. A run in progress is not interrupted: its occurrence becomes CANCELLING, its renewals
		// still succeed, and its report records it COMPLETED on success, CANCELLED otherwise. Deleting a
		// deleted schedule changes nothing.
		Task DeleteAsync( string identifier );

		// Suspends the schedule: its PENDING occurrences become PAUSED (work kept by a disable
		// included), and a run in progress finishes as PAUSING, then is COMPLETED on success or
		// PAUSED otherwise. Records LastPaused. Pausing a paused schedule changes nothing.
		Task PauseAsync( string identifier );

		// Lifts a pause: PAUSED occurrences become PENDING and PAUSING ones IN_PROGRESS, even while
		// the schedule is disabled. The misfire policy then applies to what the pause held back:
		// FIRE_ONCE runs the late occurrence once, SKIP skips it and continues after now. RUN_ALL also
		// runs the occurrences missed during the pause: the paused occurrence that came due (never
		// claimed), then the recurrence's times after the latest existing occurrence up to now, inserted
		// as PENDING occurrences (trigger MISFIRE). occurrences, the count, is how many of the missed
		// ones run, most recent first; a paused one it does not reach is skipped (a SKIPPED run), a time
		// it does not reach is not inserted. A paused occurrence claimed before always runs and does not
		// use up the count. The count is needed when the pause was longer than
		// SchedulerOptions.LongPauseThreshold and anything was missed, or when more occurrences were
		// missed than the domain's cap (DomainSettings.MaximumResumeOccurrences, 1,000 by default), which
		// it may not exceed; it is ignored when nothing was missed.
		// A missing (when needed), negative or too large count is an ArgumentException (400) stating the
		// pause's length, the threshold and the cap. While disabled, a resume only releases what the
		// pause held, and needs no count. Resuming a schedule that is not paused changes nothing.
		Task ResumeAsync( string identifier, int? occurrences = null );

		// Enables a disabled schedule. The occurrences the disable cancelled that are still in the
		// future (and were never claimed) wait again, PAUSED while paused; one whose time passed while
		// disabled stays cancelled, so the disabled period is skipped. When none is revived and no live
		// occurrence of the recurrence still exists (work a disable kept), it creates the next
		// occurrence after now on the recurrence's grid. A run cancelled by the disable but still
		// running is IN_PROGRESS again (PAUSING while paused). Records LastEnabled. Enabling an enabled
		// schedule changes nothing.
		Task EnableAsync( string identifier );

		// Disables the schedule; no occurrence is created for it until it is enabled. By default
		// (keep false) its pending and paused work is cancelled, and a run in progress finishes as
		// CANCELLING, then is COMPLETED on success or CANCELLED otherwise. With keep, only its
		// occurrences scheduled after now are cancelled: earlier work still runs, and creates no next
		// occurrence. Disabling a disabled schedule changes nothing, whatever keep says.
		Task DisableAsync( string identifier, bool keep = false );

		// Requests an immediate run: creates a MANUAL occurrence of the schedule, scheduled for and
		// due at now, which a worker claims like any other due occurrence. It leaves the schedule's
		// other occurrences alone, and creates no next occurrence when it concludes. It is retried on
		// failure like any occurrence. While a run of the schedule is in progress, the manual
		// occurrence waits for that run to end (one run of a schedule at a time), unless the schedule
		// allows multiple instances (ScheduleDefinition.AllowMultipleInstances) and fewer than the
		// domain's DomainSettings.MaximumInstances run. Throws
		// RunNowRefusedException when the schedule is disabled or paused, or when an earlier manual
		// occurrence of it is still pending (not yet claimed, or waiting for a retry).
		Task RunNowAsync( string identifier );

		// Returns the schedule's recorded runs, most recent first, optionally bounded by start
		// timestamp (inclusive). Throws UnknownScheduleException when the schedule does not exist.
		Task<IEnumerable<ScheduleRun>> GetRunsAsync( string identifier, DateTime? from = null, DateTime? to = null );
	}
}
