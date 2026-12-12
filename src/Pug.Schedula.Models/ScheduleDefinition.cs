using System;
using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.Models
{
	// User-authored portion of a schedule: what job it runs, and when. The owning principal is
	// assigned at registration and lives on ScheduleInfo, not here; runtime execution state
	// lives in ScheduleState and the schedule's occurrences (OccurrenceInfo), never here.
	[DataContract]
	public record ScheduleDefinition
	{
		// Tenant isolation scope, as in Pug.Authorized. Every query and authorization check is
		// qualified by this domain.
		[Required, DataMember( IsRequired = true )]
		public string Domain
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		[Required, DataMember( IsRequired = true )]
		public string Name
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Key of the job handler factory registered to execute this schedule's job.
		[Required, DataMember( IsRequired = true )]
		public string JobType
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Arbitrary job metadata as a JSON document, opaque to the scheduler. Interpreted only by
		// the job handler (and validated by the job type's IJobPayloadValidator, when registered).
		[DataMember]
		public string Payload
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		[Required, DataMember( IsRequired = true )]
		public Recurrence Recurrence
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Nullable: registrations that omit it are assigned the service-level default.
		[DataMember]
		public MisfirePolicy MisfirePolicy
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Nullable: registrations that omit it are assigned the service-level default.
		[DataMember]
		public RetryPolicy RetryPolicy
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Whether several occurrences of the schedule may run at the same time (docs/design/occurrences.md,
		// section 6, "Instances"). Off (the default), one run of the schedule at a time: an occurrence
		// waits while another one runs, and the next occurrence is created when the current one
		// concludes. On, up to the domain's DomainSettings.MaximumInstances run at once, and the next
		// occurrence is created as soon as the current one is first claimed, so a later occurrence can
		// start while an earlier one still runs. Handlers of such a schedule must tolerate overlapping
		// runs; each run still has its own idempotency key (Schedule, ScheduledFor).
		[DataMember]
		public bool AllowMultipleInstances
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Maximum duration of a single job execution; the run's cancellation token is signalled
		// once elapsed. Whole seconds; when specified, at least 5 seconds. Registrations that omit
		// it (TimeSpan.Zero) are assigned the service-level default, so a registered timeout is
		// always at least 5 seconds.
		[DataMember]
		public TimeSpan Timeout
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}
	}
}
