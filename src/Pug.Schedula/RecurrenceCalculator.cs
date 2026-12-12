using Cronos;
using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// Next-occurrence computation and recurrence validation — the only place recurrence syntax
	// and time zone rules are interpreted. Cron occurrences are evaluated in the recurrence's
	// IANA time zone (Cronos handles DST: skipped local times jump forward, ambiguous times fire
	// once); interval occurrences are simple UTC arithmetic. All inputs and outputs are UTC.
	public static class RecurrenceCalculator
	{
		public static void Validate( Recurrence recurrence )
		{
			if( recurrence == null )
				throw new ArgumentNullException( nameof(recurrence) );

			bool hasCron = !string.IsNullOrWhiteSpace( recurrence.CronExpression );
			bool hasInterval = recurrence.Interval is not null;

			if( hasCron == hasInterval )
				throw new ArgumentException(
						"Recurrence must specify exactly one of CronExpression or Interval.",
						nameof(recurrence) );

			if( hasInterval )
			{
				// Whole seconds and positive, hence at least 1 s.
				DurationRules.RequireWholeSeconds( recurrence.Interval!.Value, "Recurrence interval", nameof(recurrence) );

				if( recurrence.Interval <= TimeSpan.Zero )
					throw new ArgumentException( "Recurrence interval must be positive.", nameof(recurrence) );
			}

			if( string.IsNullOrWhiteSpace( recurrence.TimeZone ) )
				throw new ArgumentException( "Recurrence time zone is required.", nameof(recurrence) );

			TimeZoneInfo timeZone;

			try
			{
				timeZone = TimeZoneInfo.FindSystemTimeZoneById( recurrence.TimeZone );
			}
			catch( Exception exception ) when( exception is TimeZoneNotFoundException or InvalidTimeZoneException )
			{
				throw new ArgumentException(
						$"Unknown or invalid time zone '{recurrence.TimeZone}'.", nameof(recurrence), exception );
			}

			// IANA only. The zone is looked up again at every completion, possibly on another host
			// (the coordinator's), and every platform's tz database knows IANA IDs natively. A
			// Windows ID resolves on Linux only through ICU's conversion, so a schedule stored with
			// one would fail every completion on a host without ICU (#47).
			if( !timeZone.HasIanaId )
				throw new ArgumentException(
						$"Time zone '{recurrence.TimeZone}' is not an IANA identifier; use the IANA form " +
						"(e.g. 'Australia/Melbourne').", nameof(recurrence) );

			if( hasCron )
			{
				try
				{
					CronExpression.Parse( recurrence.CronExpression );
				}
				catch( CronFormatException exception )
				{
					throw new ArgumentException(
							$"Invalid cron expression '{recurrence.CronExpression}'.", nameof(recurrence), exception );
				}
			}

			if( recurrence.NotBefore is not null && recurrence.NotAfter is not null &&
				recurrence.NotBefore >= recurrence.NotAfter )
				throw new ArgumentException( "NotBefore must precede NotAfter.", nameof(recurrence) );
		}

		// The first occurrence of a recurrence registered (or changed) at nowUtc, or null when it is
		// already exhausted (past NotAfter).
		//
		// - Interval with NotBefore: NotBefore anchors the grid, so this is the smallest
		//   NotBefore + k*Interval (k >= 0) that is not before now.
		// - Interval without NotBefore: now + Interval.
		// - Cron: the first occurrence after now, or at NotBefore itself when that is still ahead.
		public static DateTime? GetFirstOccurrence( Recurrence recurrence, DateTime nowUtc )
		{
			if( recurrence == null )
				throw new ArgumentNullException( nameof(recurrence) );

			nowUtc = DateTime.SpecifyKind( nowUtc, DateTimeKind.Utc );

			if( recurrence.Interval is not null && recurrence.NotBefore is not null )
				return NotAfterClamped(
						recurrence,
						IntervalGridPoint( AsUtc( recurrence.NotBefore.Value ), recurrence.Interval.Value, nowUtc, true ) );

			return GetOccurrenceAfter( recurrence, nowUtc, nowUtc );
		}

		// The occurrence that follows previousOccurrence once time has reached afterUtc: the first
		// one strictly after both. An interval recurrence keeps the grid previousOccurrence is on
		// (previous + k*Interval, smallest k >= 1 landing after afterUtc), so late completions
		// never shift its phase and missed slots coalesce onto the grid. Null when exhausted
		// (past NotAfter).
		public static DateTime? GetNextOccurrence( Recurrence recurrence, DateTime previousOccurrence, DateTime afterUtc )
		{
			if( recurrence == null )
				throw new ArgumentNullException( nameof(recurrence) );

			previousOccurrence = AsUtc( previousOccurrence );
			afterUtc = AsUtc( afterUtc );

			return GetOccurrenceAfter(
					recurrence, previousOccurrence, afterUtc > previousOccurrence ? afterUtc : previousOccurrence );
		}

		// The most recent occurrences, at most count of them, strictly after after and at or before
		// atOrBefore, within NotBefore and NotAfter, in time order: the occurrences a RUN_ALL resume
		// missed. An interval recurrence uses the grid after is on (after + k*Interval, k >= 1), as
		// GetNextOccurrence does. Empty when count is not positive.
		//
		// Cronos only enumerates forward, so for cron the search looks back from atOrBefore through a
		// window that doubles (from one hour) until it holds count occurrences or reaches after. The
		// cost is about the occurrences in the last window, which for a regular cron is under twice
		// count, however long the range: a frequent cron needs a short window, a sparse one has few
		// occurrences to enumerate.
		public static IReadOnlyList<DateTime> GetLatestOccurrences( Recurrence recurrence, DateTime after, DateTime atOrBefore,
																	int count )
		{
			if( recurrence == null )
				throw new ArgumentNullException( nameof(recurrence) );

			after = AsUtc( after );
			DateTime upper = AsUtc( atOrBefore );

			if( recurrence.NotAfter is not null && AsUtc( recurrence.NotAfter.Value ) < upper )
				upper = AsUtc( recurrence.NotAfter.Value );

			// Occurrences are at or after NotBefore: the exclusive lower bound is just before it.
			DateTime lower = recurrence.NotBefore is not null && AsUtc( recurrence.NotBefore.Value ).AddTicks( -1 ) > after
								? AsUtc( recurrence.NotBefore.Value ).AddTicks( -1 )
								: after;

			if( count <= 0 || upper <= lower )
				return Array.Empty<DateTime>();

			if( recurrence.Interval is not null )
			{
				long interval = recurrence.Interval.Value.Ticks;

				if( interval <= 0 )
					throw new InvalidOperationException( "The stored interval is not positive." );

				// after + k*interval for k in [first, last]: last is the latest at or before upper, first
				// the earliest after lower (and at least 1, strictly after after).
				long last = ( upper - after ).Ticks / interval;
				long first = Math.Max( 1, ( lower - after ).Ticks / interval + 1 );

				List<DateTime> times = new();

				for( long k = Math.Max( first, last - count + 1 ); k <= last; k++ )
					times.Add( after.AddTicks( k * interval ) );

				return times;
			}

			CronExpression expression = CronExpression.Parse( recurrence.CronExpression );
			TimeZoneInfo timeZone = TimeZoneInfo.FindSystemTimeZoneById( recurrence.TimeZone );

			for( TimeSpan window = TimeSpan.FromHours( 1 );; window += window )
			{
				bool reachedLower = upper - lower <= window;
				DateTime from = reachedLower ? lower : upper - window;

				List<DateTime> occurrences =
					expression.GetOccurrences( from, upper, timeZone, fromInclusive: !reachedLower, toInclusive: true ).ToList();

				if( occurrences.Count >= count || reachedLower )
					return occurrences.Skip( Math.Max( 0, occurrences.Count - count ) ).ToList();
			}
		}

		// The first occurrence strictly after after, on the grid anchored at anchor (interval) and
		// not before NotBefore (inclusive of it), or null past NotAfter.
		private static DateTime? GetOccurrenceAfter( Recurrence recurrence, DateTime anchor, DateTime after )
		{
			bool atNotBefore = recurrence.NotBefore is not null && AsUtc( recurrence.NotBefore.Value ) > after;
			DateTime from = atNotBefore ? AsUtc( recurrence.NotBefore!.Value ) : after;

			DateTime? occurrence = recurrence.Interval is not null
										? IntervalGridPoint( anchor, recurrence.Interval.Value, from, atNotBefore )
										: CronOccurrence( recurrence, from, atNotBefore );

			return NotAfterClamped( recurrence, occurrence );
		}

		// The smallest anchor + k*interval (k >= 0) after from, or at from when inclusive: O(1).
		private static DateTime IntervalGridPoint( DateTime anchor, TimeSpan interval, DateTime from, bool inclusive )
		{
			// Rows written before interval validation existed may hold a zero (a sub-second interval
			// truncated by the store); fail clearly instead of dividing by zero.
			if( interval.Ticks <= 0 )
				throw new InvalidOperationException( "The stored interval is not positive." );

			long elapsed = ( from - anchor ).Ticks;

			if( elapsed < 0 )
				return anchor;

			long steps = elapsed / interval.Ticks;

			if( !inclusive || elapsed % interval.Ticks != 0 )
				steps++;

			return anchor.AddTicks( steps * interval.Ticks );
		}

		private static DateTime? CronOccurrence( Recurrence recurrence, DateTime from, bool inclusive )
		{
			TimeZoneInfo timeZone = TimeZoneInfo.FindSystemTimeZoneById( recurrence.TimeZone );

			return CronExpression.Parse( recurrence.CronExpression ).GetNextOccurrence( from, timeZone, inclusive );
		}

		private static DateTime? NotAfterClamped( Recurrence recurrence, DateTime? occurrence ) =>
			occurrence is not null && recurrence.NotAfter is not null && occurrence > recurrence.NotAfter
				? null
				: occurrence;

		private static DateTime AsUtc( DateTime value ) => DateTime.SpecifyKind( value, DateTimeKind.Utc );
	}
}
