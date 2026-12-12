using Pug.Effable;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Tests;

// Builders for the rule suites (ClaimRulesTests, ReportRulesTests, OccurrenceRulesTests,
// ManagementRulesTests): a schedule and its occurrences as a transition would have locked them.
internal static class RuleFixtures
{
	public const string Holder = "group/1";

	public static readonly DateTime Now = new( 2031, 5, 6, 12, 0, 0, DateTimeKind.Utc );

	// An hourly interval schedule on the grid of whole hours (NotBefore anchors it), with a five-minute
	// misfire threshold and a one-minute backoff.
	public static ScheduleInfo Schedule( string misfireHandling = MisfireHandlings.FireOnce, int maximumAttempts = 3,
										bool enabled = true, bool paused = false, string jobType = "test",
										DateTime? notAfter = null, bool allowMultipleInstances = false ) =>
		new()
		{
			Identifier = "schedule-1",
			Owner = new Reference { Type = "USER", Identifier = "owner-1" },
			Definition = new ScheduleDefinition
			{
				Domain = "tenant-1",
				Name = "Rules",
				JobType = jobType,
				Recurrence = new Recurrence
				{
					Interval = TimeSpan.FromHours( 1 ), TimeZone = "Etc/UTC",
					NotBefore = new DateTime( 2031, 1, 1, 0, 0, 0, DateTimeKind.Utc ), NotAfter = notAfter
				},
				MisfirePolicy = new MisfirePolicy { Handling = misfireHandling, Threshold = TimeSpan.FromMinutes( 5 ) },
				RetryPolicy = new RetryPolicy { MaximumAttempts = maximumAttempts, Backoff = TimeSpan.FromMinutes( 1 ) },
				Timeout = TimeSpan.FromMinutes( 10 ),
				AllowMultipleInstances = allowMultipleInstances
			},
			State = new ScheduleState { Enabled = enabled, Paused = paused }
		};

	// A PENDING occurrence of schedule-1, due at its scheduled time unless dueAt is given.
	public static OccurrenceInfo Pending( DateTime scheduledFor, int attempt = 0, string trigger = RunTriggers.Schedule,
										DateTime? dueAt = null, string identifier = "occurrence-1" ) =>
		new()
		{
			Identifier = identifier,
			Schedule = "schedule-1",
			Domain = "tenant-1",
			JobType = "test",
			ScheduledFor = scheduledFor,
			DueAt = dueAt ?? scheduledFor,
			Trigger = trigger,
			Status = OccurrenceStatuses.Pending,
			Attempt = attempt,
			Created = scheduledFor
		};

	// A PAUSED occurrence of schedule-1, never claimed unless run is given.
	public static OccurrenceInfo PausedOccurrence( DateTime scheduledFor, string identifier = "occurrence-1",
												string? run = null, string trigger = RunTriggers.Schedule ) =>
		Pending( scheduledFor, trigger: trigger, identifier: identifier ) with { Status = OccurrenceStatuses.Paused, Run = run };

	// The schedule paused at pausedAt (its LastPaused), still enabled unless said otherwise.
	public static ScheduleInfo PausedSince( ScheduleInfo schedule, DateTime pausedAt ) =>
		schedule with
		{
			State = schedule.State with
			{
				Paused = true,
				LastPaused = new ActionContext<Reference>
				{
					Actor = new Reference { Type = "USER", Identifier = "owner-1" }, Timestamp = pausedAt
				}
			}
		};

	// An IN_PROGRESS occurrence of schedule-1 held by holder on run-1 until expiry.
	public static OccurrenceInfo Running( DateTime scheduledFor, string holder, DateTime expiry, int attempt = 1,
										string identifier = "occurrence-1" ) =>
		Pending( scheduledFor, identifier: identifier ) with
		{
			Status = OccurrenceStatuses.InProgress,
			Attempt = attempt,
			Run = "run-1",
			Lease = new ExecutionLease { Run = "run-1", ClaimedBy = holder, Expiry = expiry },
			ClaimedAt = scheduledFor
		};
}
