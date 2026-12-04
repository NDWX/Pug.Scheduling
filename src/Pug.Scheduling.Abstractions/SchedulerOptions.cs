using System;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Abstractions
{
	// Service-level defaults applied to registrations that omit optional policies, and the
	// host-level limits on schedule durations. Every duration is whole seconds.
	public record SchedulerOptions
	{
		public MisfirePolicy DefaultMisfirePolicy { get; init; } = new()
		{
			Handling = MisfireHandlings.FireOnce,
			Threshold = TimeSpan.FromMinutes( 5 )
		};

		public RetryPolicy DefaultRetryPolicy { get; init; } = new()
		{
			MaximumAttempts = 3,
			Backoff = TimeSpan.FromMinutes( 1 )
		};

		// The shortest misfire threshold a schedule (or DefaultMisfirePolicy) may have. A threshold
		// smaller than the time a claim takes to arrive would turn every claim into a misfire, and
		// under SKIP skip nearly every occurrence. Whole seconds, not negative.
		public TimeSpan MinimumMisfireThreshold { get; init; } = TimeSpan.FromSeconds( 15 );

		// The execution timeout given to a schedule that omits one. Whole seconds, at least 5
		// seconds: the same floor as a timeout a schedule specifies.
		public TimeSpan DefaultTimeout { get; init; } = TimeSpan.FromMinutes( 10 );

		// A RUN_ALL schedule resumed after a pause longer than this (the resume's time less the time
		// it was paused, ScheduleState.LastPaused) runs the occurrences it missed only as many as the
		// caller says (IScheduler.ResumeAsync's occurrences). Positive.
		public TimeSpan LongPauseThreshold { get; init; } = TimeSpan.FromDays( 7 );

		// The most occurrences a RUN_ALL resume inserts for the ones it missed. A resume that missed
		// more needs the caller's count, which may not exceed this. At least 1. Issue #53's stage 3
		// replaces it with a per-domain setting.
		public int MaximumResumeOccurrences { get; init; } = 1000;
	}
}
