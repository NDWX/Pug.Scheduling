using System;

namespace Pug.Scheduling.Abstractions
{
	// How long the schedule store keeps what ended (IScheduleRetention), and how often the hosted
	// retention service sweeps it.
	public record ScheduleRetentionOptions
	{
		// The shortest RetentionPeriod or DeletedScheduleRetentionPeriod accepted.
		public static readonly TimeSpan MinimumRetentionPeriod = TimeSpan.FromDays( 1 );

		// How long an occurrence is kept after it ended (OccurrenceInfo.Ended), with its run records.
		// At least MinimumRetentionPeriod.
		public TimeSpan RetentionPeriod { get; init; } = TimeSpan.FromDays( 30 );

		// How long a deleted schedule (ScheduleState.Deleted) is kept, readable with its runs, before it
		// is removed with everything it had. Counted from the delete; a schedule whose last run is still
		// finishing is kept until it ends. At least MinimumRetentionPeriod.
		public TimeSpan DeletedScheduleRetentionPeriod { get; init; } = TimeSpan.FromDays( 90 );

		// The time between the end of one sweep of the hosted retention service and the start of the
		// next. Positive, and within TimerBounds.Maximum.
		public TimeSpan Interval { get; init; } = TimeSpan.FromHours( 1 );

		// Throws ArgumentException for a value outside its bounds.
		public void Validate()
		{
			if( RetentionPeriod < MinimumRetentionPeriod )
				throw new ArgumentException(
						$"{nameof(RetentionPeriod)} must be at least {MinimumRetentionPeriod}.", nameof(RetentionPeriod) );

			if( DeletedScheduleRetentionPeriod < MinimumRetentionPeriod )
				throw new ArgumentException(
						$"{nameof(DeletedScheduleRetentionPeriod)} must be at least {MinimumRetentionPeriod}.",
						nameof(DeletedScheduleRetentionPeriod) );

			if( Interval <= TimeSpan.Zero || Interval > TimerBounds.Maximum )
				throw new ArgumentException(
						$"{nameof(Interval)} must be positive and at most {TimerBounds.Maximum}.", nameof(Interval) );
		}
	}
}
