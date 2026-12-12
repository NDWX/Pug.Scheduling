using Pug.Scheduling.Models;

namespace Pug.Scheduling.Tests;

public class RecurrenceCalculatorTests
{
	private static DateTime Utc( int year, int month, int day, int hour = 0, int minute = 0 ) =>
		new( year, month, day, hour, minute, 0, DateTimeKind.Utc );

	private static Recurrence Hourly( DateTime? notBefore = null, DateTime? notAfter = null ) =>
		new() { Interval = TimeSpan.FromHours( 1 ), TimeZone = "Etc/UTC", NotBefore = notBefore, NotAfter = notAfter };

	// == First occurrence ==

	[Fact]
	public void IntervalWithoutNotBeforeFirstOccursOneIntervalFromNow()
	{
		Assert.Equal( Utc( 2030, 1, 1, 1 ), RecurrenceCalculator.GetFirstOccurrence( Hourly(), Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void IntervalFirstOccursAtAFutureNotBefore()
	{
		Assert.Equal(
				Utc( 2030, 2, 1 ),
				RecurrenceCalculator.GetFirstOccurrence( Hourly( Utc( 2030, 2, 1 ) ), Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void IntervalFirstOccursOnTheGridAnchoredAtAPastNotBefore()
	{
		Recurrence recurrence = Hourly( Utc( 2030, 1, 1, 0, 10 ) );

		Assert.Equal( Utc( 2030, 1, 1, 3, 10 ), RecurrenceCalculator.GetFirstOccurrence( recurrence, Utc( 2030, 1, 1, 2, 30 ) ) );
		Assert.Equal( Utc( 2030, 1, 1, 2, 10 ), RecurrenceCalculator.GetFirstOccurrence( recurrence, Utc( 2030, 1, 1, 2, 10 ) ) );
	}

	[Fact]
	public void CronFirstOccursAtAFutureNotBeforeInclusive()
	{
		Recurrence recurrence = new()
		{
			CronExpression = "0 * * * *", TimeZone = "Etc/UTC", NotBefore = Utc( 2030, 2, 1 )
		};

		Assert.Equal( Utc( 2030, 2, 1 ), RecurrenceCalculator.GetFirstOccurrence( recurrence, Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void CronFirstOccursStrictlyAfterNowOnceNotBeforeHasPassed()
	{
		Recurrence recurrence = new()
		{
			CronExpression = "0 * * * *", TimeZone = "Etc/UTC", NotBefore = Utc( 2029, 1, 1 )
		};

		Assert.Equal( Utc( 2030, 1, 1, 1 ), RecurrenceCalculator.GetFirstOccurrence( recurrence, Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void FirstOccurrenceIsNullPastNotAfter()
	{
		Assert.Null( RecurrenceCalculator.GetFirstOccurrence(
				Hourly( notAfter: Utc( 2030, 1, 1, 0, 30 ) ), Utc( 2030, 1, 1 ) ) );
	}

	// == Next occurrence ==

	[Fact]
	public void IntervalNextKeepsTheGridPhaseAfterALateCompletion()
	{
		// Occurrence 00:00 completed at 00:47: the next one is 01:00, not 01:47.
		Assert.Equal(
				Utc( 2030, 1, 1, 1 ),
				RecurrenceCalculator.GetNextOccurrence( Hourly(), Utc( 2030, 1, 1 ), Utc( 2030, 1, 1, 0, 47 ) ) );
	}

	[Fact]
	public void IntervalNextCoalescesMissedSlotsOntoTheGrid()
	{
		// Slots 01:00..03:00 were missed by 03:20; the next is the first one after it.
		Assert.Equal(
				Utc( 2030, 1, 1, 4 ),
				RecurrenceCalculator.GetNextOccurrence( Hourly(), Utc( 2030, 1, 1 ), Utc( 2030, 1, 1, 3, 20 ) ) );
	}

	[Fact]
	public void IntervalNextIsStrictlyAfterWhenAfterIsOnTheGrid()
	{
		Assert.Equal(
				Utc( 2030, 1, 1, 4 ),
				RecurrenceCalculator.GetNextOccurrence( Hourly(), Utc( 2030, 1, 1 ), Utc( 2030, 1, 1, 3 ) ) );
	}

	[Fact]
	public void IntervalNextStepsOneSlotWhenAfterIsThePreviousOccurrence()
	{
		// RUN_ALL: after == previous walks the backlog one slot at a time.
		DateTime previous = Utc( 2030, 1, 1 );

		Assert.Equal( Utc( 2030, 1, 1, 1 ), RecurrenceCalculator.GetNextOccurrence( Hourly(), previous, previous ) );
		Assert.Equal(
				Utc( 2030, 1, 1, 2 ),
				RecurrenceCalculator.GetNextOccurrence( Hourly(), Utc( 2030, 1, 1, 1 ), Utc( 2030, 1, 1, 1 ) ) );
	}

	[Fact]
	public void IntervalNextHonorsAFutureNotBeforeOnTheGrid()
	{
		Recurrence recurrence = Hourly( Utc( 2030, 1, 1, 5, 30 ) );

		Assert.Equal(
				Utc( 2030, 1, 1, 6 ),
				RecurrenceCalculator.GetNextOccurrence( recurrence, Utc( 2030, 1, 1 ), Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void NextOccurrenceIsNullPastNotAfter()
	{
		Assert.Null( RecurrenceCalculator.GetNextOccurrence(
				Hourly( notAfter: Utc( 2030, 1, 1, 0, 30 ) ), Utc( 2030, 1, 1 ), Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void CronNextIsAfterTheLaterOfPreviousAndAfter()
	{
		Recurrence recurrence = new() { CronExpression = "0 * * * *", TimeZone = "Etc/UTC" };

		Assert.Equal(
				Utc( 2030, 1, 1, 4 ),
				RecurrenceCalculator.GetNextOccurrence( recurrence, Utc( 2030, 1, 1 ), Utc( 2030, 1, 1, 3, 20 ) ) );
		Assert.Equal(
				Utc( 2030, 1, 1, 1 ),
				RecurrenceCalculator.GetNextOccurrence( recurrence, Utc( 2030, 1, 1 ), Utc( 2030, 1, 1 ) ) );
	}

	[Fact]
	public void CronOccurrencesFollowTheRecurrenceTimeZone()
	{
		// Daily 02:00 Melbourne time; June = AEST (UTC+10), so 02:00 local = 16:00 UTC previous day.
		Recurrence recurrence = new() { CronExpression = "0 2 * * *", TimeZone = "Australia/Melbourne" };

		Assert.Equal( Utc( 2030, 6, 1, 16 ), RecurrenceCalculator.GetFirstOccurrence( recurrence, Utc( 2030, 6, 1 ) ) );
	}

	[Fact]
	public void CronOccurrenceInDstGapJumpsForward()
	{
		// Melbourne DST starts Sunday 2030-10-06: 02:00 AEST jumps to 03:00 AEDT, so a 02:30
		// occurrence does not exist that day — Cronos fires at 03:00 AEDT = 16:00 UTC (05 Oct).
		Recurrence recurrence = new() { CronExpression = "30 2 * * *", TimeZone = "Australia/Melbourne" };

		Assert.Equal(
				Utc( 2030, 10, 5, 16 ),
				RecurrenceCalculator.GetFirstOccurrence( recurrence, Utc( 2030, 10, 5, 14 ) ) );
	}

	[Fact]
	public void CronNextAcrossADstTransitionKeepsLocalTime()
	{
		// New York DST starts 2030-03-10. Daily 09:00 local: EST (UTC-5) = 14:00 UTC on 9 March,
		// EDT (UTC-4) = 13:00 UTC on 10 March.
		Recurrence recurrence = new() { CronExpression = "0 9 * * *", TimeZone = "America/New_York" };

		Assert.Equal(
				Utc( 2030, 3, 10, 13 ),
				RecurrenceCalculator.GetNextOccurrence( recurrence, Utc( 2030, 3, 9, 14 ), Utc( 2030, 3, 9, 14, 30 ) ) );
	}

	// == Validation ==

	[Fact]
	public void RecurrenceMustSpecifyExactlyOneMode()
	{
		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence
						{
							CronExpression = "0 2 * * *",
							Interval = TimeSpan.FromHours( 1 ),
							TimeZone = "Etc/UTC"
						} ) );

		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate( new Recurrence { TimeZone = "Etc/UTC" } ) );
	}

	[Fact]
	public void SubSecondIntervalIsRejected()
	{
		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence { Interval = TimeSpan.FromMilliseconds( 500 ), TimeZone = "Etc/UTC" } ) );

		RecurrenceCalculator.Validate( new Recurrence { Interval = TimeSpan.FromSeconds( 1 ), TimeZone = "Etc/UTC" } );
	}

	// Rows written before validation existed may hold a zero interval: a clear error, not a
	// DivideByZeroException.
	[Fact]
	public void AStoredZeroIntervalFailsClearlyInsteadOfDividingByZero()
	{
		Recurrence zero = new() { Interval = TimeSpan.Zero, TimeZone = "Etc/UTC" };

		Assert.Throws<InvalidOperationException>( () => RecurrenceCalculator.GetFirstOccurrence( zero, Utc( 2030, 1, 1 ) ) );

		Assert.Throws<InvalidOperationException>(
				() => RecurrenceCalculator.GetNextOccurrence( zero, Utc( 2030, 1, 1 ), Utc( 2030, 1, 2 ) ) );
	}

	[Fact]
	public void ATimeZoneMustBeAnIanaIdentifier()
	{
		// A Windows ID: on a host with ICU it resolves (converted) but is not IANA; without ICU it
		// does not resolve at all. Refused either way.
		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence { Interval = TimeSpan.FromHours( 1 ), TimeZone = "AUS Eastern Standard Time" } ) );

		RecurrenceCalculator.Validate(
				new Recurrence { CronExpression = "0 7 * * MON", TimeZone = "Australia/Melbourne" } );
	}

	[Fact]
	public void InvalidRecurrenceDetailsAreRejected()
	{
		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence { Interval = TimeSpan.Zero, TimeZone = "Etc/UTC" } ) );

		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence { Interval = TimeSpan.FromHours( 1 ), TimeZone = "Neverland/Nowhere" } ) );

		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence { CronExpression = "not cron", TimeZone = "Etc/UTC" } ) );

		Assert.Throws<ArgumentException>(
				() => RecurrenceCalculator.Validate(
						new Recurrence
						{
							Interval = TimeSpan.FromHours( 1 ),
							TimeZone = "Etc/UTC",
							NotBefore = new DateTime( 2030, 2, 1 ),
							NotAfter = new DateTime( 2030, 1, 1 )
						} ) );
	}

	// == Latest occurrences ==

	// An interval keeps the grid of the occurrence it counts from; the most recent ones come in order.
	[Fact]
	public void LatestIntervalOccurrencesAreTheMostRecentOnTheGrid()
	{
		Assert.Equal(
				new[] { Utc( 2030, 1, 1, 8, 30 ), Utc( 2030, 1, 1, 9, 30 ) },
				RecurrenceCalculator.GetLatestOccurrences( Hourly(), Utc( 2030, 1, 1, 0, 30 ), Utc( 2030, 1, 1, 10 ), 2 ) );

		// Fewer than asked: every one after the first time, at or before the last.
		Assert.Equal(
				new[] { Utc( 2030, 1, 1, 1 ), Utc( 2030, 1, 1, 2 ) },
				RecurrenceCalculator.GetLatestOccurrences( Hourly(), Utc( 2030, 1, 1 ), Utc( 2030, 1, 1, 2 ), 10 ) );
	}

	[Fact]
	public void LatestOccurrencesStayWithinTheWindow()
	{
		Recurrence window = Hourly( Utc( 2030, 1, 1, 3 ), Utc( 2030, 1, 1, 5 ) );

		Assert.Equal(
				new[] { Utc( 2030, 1, 1, 3 ), Utc( 2030, 1, 1, 4 ), Utc( 2030, 1, 1, 5 ) },
				RecurrenceCalculator.GetLatestOccurrences( window, Utc( 2030, 1, 1 ), Utc( 2030, 1, 2 ), 10 ) );
	}

	// Cron is searched backwards through widening windows: a frequent one and a sparse one alike.
	[Fact]
	public void LatestCronOccurrencesAreFoundBackwards()
	{
		Recurrence everyMinute = new() { CronExpression = "* * * * *", TimeZone = "Etc/UTC" };
		Recurrence monthly = new() { CronExpression = "0 0 1 * *", TimeZone = "Etc/UTC" };

		IReadOnlyList<DateTime> minutes =
			RecurrenceCalculator.GetLatestOccurrences( everyMinute, Utc( 2029, 1, 1 ), Utc( 2030, 1, 1, 12 ), 1001 );

		Assert.Equal( 1001, minutes.Count );
		Assert.Equal( Utc( 2030, 1, 1, 12 ), minutes[^1] );
		Assert.Equal( Utc( 2030, 1, 1, 12 ).AddMinutes( -1000 ), minutes[0] );

		Assert.Equal(
				new[] { Utc( 2030, 2, 1 ), Utc( 2030, 3, 1 ) },
				RecurrenceCalculator.GetLatestOccurrences( monthly, Utc( 2030, 1, 1 ), Utc( 2030, 3, 15 ), 5 ) );
	}
}
