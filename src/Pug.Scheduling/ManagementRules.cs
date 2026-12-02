using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// An occurrence a management action creates: its scheduled time (it is due then), trigger and
	// status. The scheduler gives it an identifier and the schedule's copies (OccurrenceRules.New).
	internal sealed record OccurrenceCreation( DateTime ScheduledFor, string Trigger, string Status );

	// What a management action does to the schedule's occurrences: the new status of each occurrence
	// it changes, the occurrences it creates, and the occurrences its misfire policy skips. A skipped
	// occurrence is among the transitions too (to SKIPPED); Skipped also tells the scheduler to record
	// a SKIPPED run of it and the schedule's last run, as the claim does for a misfire SKIP. The
	// scheduler sets the schedule's flag itself and writes these as given.
	internal sealed record ManagementChange( IReadOnlyDictionary<string, string> Transitions,
											IReadOnlyList<OccurrenceCreation> Creations,
											IReadOnlyList<OccurrenceInfo> Skipped );

	// The management actions' rules (docs/design/occurrences.md, sections 8.1 to 8.4, 8.7 and 10, as
	// decided for issue #53's stage 2). Pure functions of the schedule as locked, its occurrences read
	// under that lock, and the time read after locking. Each returns null when the action changes
	// nothing (its flag is already set), so the schedule's record of it does not move.
	//
	// Together the actions keep these invariants, on which the claim relies to decide by status
	// alone:
	// - paused: no PENDING or IN_PROGRESS occurrence; not paused: no PAUSED or PAUSING one;
	// - enabled and not deleted: no CANCELLING occurrence (a delete leaves the enabled flag as it was);
	// - deleted: no live occurrence but CANCELLING ones;
	// - disabled with cancel: no PENDING or PAUSED occurrence; disabled with keep: no live future one.
	internal static class ManagementRules
	{
		// Each live occurrence of statuses, to become status.
		private static IEnumerable<KeyValuePair<string, string>> Becoming( IEnumerable<OccurrenceInfo> live,
																			string status, params string[] statuses ) =>
			live.Where( occurrence => statuses.Contains( occurrence.Status ) )
				.Select( occurrence => new KeyValuePair<string, string>( occurrence.Identifier, status ) );

		private static ManagementChange Change( IEnumerable<KeyValuePair<string, string>> transitions ) =>
			new( transitions.ToDictionary( transition => transition.Key, transition => transition.Value ),
				Array.Empty<OccurrenceCreation>(), Array.Empty<OccurrenceInfo>() );

		// Whether, once transitions apply, an occurrence still holds the schedule's chain
		// (OccurrenceRules.HoldsChain under definition): its head. Without one, the action creates the
		// next occurrence itself.
		private static bool ChainHeadRemains( IEnumerable<OccurrenceInfo> live, ScheduleDefinition definition,
											IReadOnlyDictionary<string, string> transitions ) =>
			live.Any(
					occurrence => OccurrenceRules.HoldsChain(
							transitions.TryGetValue( occurrence.Identifier, out string status )
								? occurrence with { Status = status }
								: occurrence,
							definition ) );

		// The first occurrence after now on the recurrence's grid: after latest, the schedule's latest
		// occurrence of the recurrence (concluded ones included), so an interval keeps its phase; from
		// the recurrence's first time when it never had one. Null when the recurrence is exhausted.
		private static DateTime? NextFromNow( Recurrence recurrence, DateTime? latest, DateTime now ) =>
			latest is null
				? RecurrenceCalculator.GetFirstOccurrence( recurrence, now )
				: RecurrenceCalculator.GetNextOccurrence( recurrence, latest.Value, now );

		// The state a schedule is registered in, as far as it can be checked before the registering
		// unit. A NextRun is refused (ArgumentException) for a disabled schedule, which would have no
		// occurrence to hold it; unless it is UTC; unless it is a whole second, like every duration
		// and every grid time; and outside the recurrence's NotBefore and NotAfter. Its lower bound needs
		// the clock inside the unit (FirstOccurrence).
		public static void ValidateState( ScheduleStateRequirement state, Recurrence recurrence )
		{
			if( state.NextRun is null )
				return;

			DateTime nextRun = state.NextRun.Value;

			if( !state.Enabled )
				throw new ArgumentException( "A disabled schedule takes no first run time.", nameof(state) );

			if( nextRun.Kind != DateTimeKind.Utc )
				throw new ArgumentException( "The first run time must be UTC.", nameof(state) );

			if( nextRun.Ticks % TimeSpan.TicksPerSecond != 0 )
				throw new ArgumentException( "The first run time must be a whole second.", nameof(state) );

			if( ( recurrence.NotBefore is not null && nextRun < recurrence.NotBefore ) ||
				( recurrence.NotAfter is not null && nextRun > recurrence.NotAfter ) )
				throw new ArgumentException(
						"The first run time must be within the recurrence's NotBefore and NotAfter.", nameof(state) );
		}

		// The first occurrence of a schedule registered in state at now: state.NextRun when given,
		// otherwise the recurrence's first time; null for a disabled schedule, or when the recurrence
		// is already exhausted. NextRun's other bounds are checked before the registering unit
		// (ValidateState); this one needs the time read inside it. A NextRun earlier than now less 2
		// seconds (the scheduling clock's time inside the unit; the slack allows for the request's own
		// transit) is an ArgumentException.
		public static DateTime? FirstOccurrence( ScheduleDefinition definition, ScheduleStateRequirement state, DateTime now )
		{
			if( !state.Enabled )
				return null;

			if( state.NextRun is null )
				return RecurrenceCalculator.GetFirstOccurrence( definition.Recurrence, now );

			if( state.NextRun.Value < now - TimeSpan.FromSeconds( 2 ) )
				throw new ArgumentException(
						$"The first run time {state.NextRun.Value:O} is in the past (now is {now:O}).", nameof(state) );

			return state.NextRun.Value;
		}

		// Pause: PENDING occurrences become PAUSED, work kept by a disable included (user decision);
		// IN_PROGRESS ones become PAUSING and finish their run. CANCELLING ones stay CANCELLING.
		public static ManagementChange Pause( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live ) =>
			schedule.State.Paused
				? null
				: Change(
						Becoming( live, OccurrenceStatuses.Paused, OccurrenceStatuses.Pending )
							.Concat( Becoming( live, OccurrenceStatuses.Pausing, OccurrenceStatuses.InProgress ) ) );

		// Resume: PAUSED occurrences become PENDING and PAUSING ones IN_PROGRESS, even while the schedule
		// is disabled (user decision: a PAUSED occurrence would otherwise be stranded). While disabled,
		// nothing else happens and count is not looked at. Otherwise:
		//
		// - FIRE_ONCE and SKIP insert nothing and ignore count: the claim applies the misfire policy to
		//   the late occurrences released, as it does to any late one. FIRE_ONCE runs the chain's head
		//   once (the misfire) and continues after now; SKIP skips it and continues after now.
		// - RUN_ALL runs the occurrences missed during the pause. They are, oldest first, the PAUSED
		//   occurrences of the recurrence never claimed and scheduled at or before now (normally the
		//   one head), then the recurrence's times after latest (the schedule's latest occurrence of the
		//   recurrence, concluded ones included) up to now, which are inserted, PENDING with trigger
		//   MISFIRE.
		//
		// count (user decisions) is how many of the missed occurrences run, most recent first. A missed
		// occurrence it does not reach is not run: a head is SKIPPED (recorded as a SKIPPED run), a
		// time is not inserted. A head claimed before always runs, its work having started, and does not
		// use up the count; neither does a MANUAL one, nor one scheduled after now, which was never
		// missed. A count is needed (ArgumentException without one) when the pause (now less
		// LastPaused's time) was longer than longPauseThreshold and anything was missed, or when more
		// were missed than maximum, the domain's cap (DomainSettings.MaximumResumeOccurrences, as
		// DomainSettingsRules.Effective gives it). A negative count, or one above maximum, is an
		// ArgumentException; each message states the pause's length, the threshold and the cap. When
		// nothing was missed, a count is ignored.
		//
		// When nothing holds the schedule's chain any more (OccurrenceRules.HoldsChain) and nothing was
		// inserted, the next one after now is created.
		public static ManagementChange Resume( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live,
												DateTime? latest, DateTime now, int? count, TimeSpan longPauseThreshold,
												int maximum )
		{
			if( !schedule.State.Paused )
				return null;

			ScheduleDefinition definition = schedule.Definition;

			Dictionary<string, string> transitions =
				Becoming( live, OccurrenceStatuses.InProgress, OccurrenceStatuses.Pausing )
					.Concat( Becoming( live, OccurrenceStatuses.Pending, OccurrenceStatuses.Paused ) )
					.ToDictionary( pair => pair.Key, pair => pair.Value );

			if( !schedule.State.Enabled )
				return new ManagementChange( transitions, Array.Empty<OccurrenceCreation>(), Array.Empty<OccurrenceInfo>() );

			List<OccurrenceCreation> creations = new();
			List<OccurrenceInfo> skipped = new();

			if( definition.MisfirePolicy.Handling == MisfireHandlings.RunAll )
			{
				// The missed heads, oldest first. Every recurrence time below comes after them: it is after
				// latest, which is at least each head's scheduled time.
				List<OccurrenceInfo> heads =
					live.Where(
								occurrence => occurrence.Status == OccurrenceStatuses.Paused && occurrence.Run is null &&
											occurrence.Trigger != RunTriggers.Manual && occurrence.ScheduledFor <= now )
						.OrderBy( occurrence => occurrence.ScheduledFor )
						.ToList();

				// The most recent recurrence times missed, one more than the cap: enough to tell whether
				// more were missed than it allows, and every time a count of at most the cap can reach.
				IReadOnlyList<DateTime> times =
					latest is null
						? Array.Empty<DateTime>()
						: RecurrenceCalculator.GetLatestOccurrences( definition.Recurrence, latest.Value, now, maximum + 1 );

				int missed = heads.Count + times.Count;
				TimeSpan paused = now - ( schedule.State.LastPaused?.Timestamp ?? now );
				bool countNeeded = ( paused > longPauseThreshold && missed > 0 ) || missed > maximum;

				if( ( countNeeded && count is null ) || count < 0 || count > maximum )
					throw new ArgumentException(
							$"Resuming this RUN_ALL schedule after a pause of {paused} " +
							( missed > maximum ? $"that missed more than {maximum} occurrences " : $"that missed {missed} occurrences " ) +
							$"needs the number of missed occurrences to run, from 0 to {maximum} " +
							$"(the long-pause threshold is {longPauseThreshold}, the domain's cap {maximum}).",
							"occurrences" );

				// The oldest missed occurrences that do not run: none without a count (it was not needed,
				// so missed is within the cap) or when nothing was missed (the count is then ignored).
				int notRun = count is null ? 0 : Math.Max( 0, missed - count.Value );

				for( int index = 0; index < heads.Count && index < notRun; index++ )
				{
					transitions[heads[index].Identifier] = OccurrenceStatuses.Skipped;
					skipped.Add( heads[index] );
				}

				creations.AddRange(
						times.Skip( Math.Max( 0, notRun - heads.Count ) )
							.Select( time => new OccurrenceCreation( time, RunTriggers.Misfire, OccurrenceStatuses.Pending ) ) );
			}

			if( creations.Count == 0 && !ChainHeadRemains( live, definition, transitions ) )
			{
				DateTime? next = NextFromNow( definition.Recurrence, latest, now );

				if( next is not null )
					creations.Add( new OccurrenceCreation( next.Value, RunTriggers.Schedule, OccurrenceStatuses.Pending ) );
			}

			return new ManagementChange( transitions, creations, skipped );
		}

		// Disable: with keep false (cancel, the default), PENDING and PAUSED occurrences become CANCELLED
		// and running ones (IN_PROGRESS, PAUSING) CANCELLING; with keep, only the PENDING and PAUSED
		// ones scheduled after now are cancelled, and earlier work stays to run. Disabling a disabled
		// schedule changes nothing (user decision), even with another keep: work a disable with keep
		// left can then be cancelled only by a delete.
		public static ManagementChange Disable( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live, bool keep,
												DateTime now )
		{
			if( !schedule.State.Enabled )
				return null;

			if( keep )
				return Change(
						Becoming(
								live.Where( occurrence => occurrence.ScheduledFor > now ), OccurrenceStatuses.Cancelled,
								OccurrenceStatuses.Pending, OccurrenceStatuses.Paused ) );

			return Change(
					Becoming( live, OccurrenceStatuses.Cancelled, OccurrenceStatuses.Pending, OccurrenceStatuses.Paused )
						.Concat(
								Becoming( live, OccurrenceStatuses.Cancelling, OccurrenceStatuses.InProgress,
										OccurrenceStatuses.Pausing ) ) );
		}

		// Enable (user decisions, design section 8.4): CANCELLING occurrences run on, IN_PROGRESS again,
		// or PAUSING while paused; while not paused, any PAUSED one becomes PENDING (a safeguard: none
		// should exist). future is every occurrence of the schedule scheduled after now, whatever its
		// status.
		//
		// The future occurrences a disable cancelled and that were never claimed (CANCELLED, Run null)
		// wait again: PENDING, or PAUSED while paused (OccurrenceRules.StatusFor). This is the one
		// change of a terminal status: such an occurrence ran nothing, and a disable followed soon by an
		// enable should not lose it. One whose time has passed stays CANCELLED, so the disabled period
		// is skipped. When nothing was revived and nothing holds the schedule's chain any more
		// (OccurrenceRules.HoldsChain: work a disable kept may), the next one after both latest and now
		// is created on the recurrence's grid.
		public static ManagementChange Enable( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live,
												IReadOnlyCollection<OccurrenceInfo> future, DateTime? latest,
												DateTime now )
		{
			if( schedule.State.Enabled )
				return null;

			bool paused = schedule.State.Paused;

			List<string> revived =
				future.Where( occurrence => OccurrenceRules.IsRevivable( occurrence, now ) )
					.Select( occurrence => occurrence.Identifier )
					.ToList();

			Dictionary<string, string> transitions =
				Becoming( live, paused ? OccurrenceStatuses.Pausing : OccurrenceStatuses.InProgress, OccurrenceStatuses.Cancelling )
					.Concat( paused
								? Enumerable.Empty<KeyValuePair<string, string>>()
								: Becoming( live, OccurrenceStatuses.Pending, OccurrenceStatuses.Paused ) )
					.Concat( revived.Select(
							identifier => new KeyValuePair<string, string>( identifier, OccurrenceRules.StatusFor( schedule.State ) ) ) )
					.ToDictionary( pair => pair.Key, pair => pair.Value );

			List<OccurrenceCreation> creations = new();

			if( revived.Count == 0 && !ChainHeadRemains( live, schedule.Definition, transitions ) )
			{
				DateTime? next = NextFromNow( schedule.Definition.Recurrence, latest, now );

				if( next is not null )
					creations.Add(
							new OccurrenceCreation( next.Value, RunTriggers.Schedule, OccurrenceRules.StatusFor( schedule.State ) ) );
			}

			return new ManagementChange( transitions, creations, Array.Empty<OccurrenceInfo>() );
		}

		// Delete (soft): running occurrences (IN_PROGRESS, PAUSING) become CANCELLING and finish their
		// run; PENDING and PAUSED ones become CANCELLED. Nothing is created for the schedule again.
		public static ManagementChange Delete( ScheduleInfo schedule, IReadOnlyCollection<OccurrenceInfo> live ) =>
			schedule.State.Deleted is not null
				? null
				: Change(
						Becoming( live, OccurrenceStatuses.Cancelling, OccurrenceStatuses.InProgress, OccurrenceStatuses.Pausing )
							.Concat( Becoming( live, OccurrenceStatuses.Cancelled, OccurrenceStatuses.Pending, OccurrenceStatuses.Paused ) ) );
	}
}
