using System.Runtime.Serialization;
using Pug.Effable;

namespace Pug.Scheduling.Models
{
	// The settings of one domain (docs/design/occurrences.md, section 4.3), stored in the schedule
	// store and managed through ISchedulingAdministration. A null setting means the default below; a
	// domain that was never configured has every setting null. The defaults are constants rather than
	// host options because every host sharing a store must agree on them, as they must agree on the
	// one clock. A domain's exclusions from shared claims (DomainExclusion, issue #54) are stored apart,
	// one row per exclusion.
	[DataContract]
	public record DomainSettings
	{
		// The default of MaximumInstances.
		public const int DefaultMaximumInstances = 3;

		// The default of MaximumResumeOccurrences.
		public const int DefaultMaximumResumeOccurrences = 1000;

		// The largest MaximumInstances accepted; the smallest is 1.
		public const int MaximumInstancesBound = 100;

		// The largest MaximumResumeOccurrences accepted; the smallest is 1.
		public const int MaximumResumeOccurrencesBound = 100000;

		// The domain the settings apply to.
		[DataMember( IsRequired = true )]
		public string Domain
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// How many occurrences of one schedule that allows multiple instances
		// (ScheduleDefinition.AllowMultipleInstances) may run at the same time; PAUSING and CANCELLING
		// runs count. From 1 to MaximumInstancesBound; null for DefaultMaximumInstances. Lowering it
		// stops no run: the claim only refuses new starts until fewer run than the limit.
		[DataMember]
		public int? MaximumInstances
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The most missed occurrences a RUN_ALL resume runs (IScheduler.ResumeAsync): a resume that missed
		// more needs the caller's count, which may not exceed this. From 1 to
		// MaximumResumeOccurrencesBound; null for DefaultMaximumResumeOccurrences.
		[DataMember]
		public int? MaximumResumeOccurrences
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Who last set the settings, and when; null when the domain was never configured.
		[DataMember]
		public ActionContext<Reference> LastUpdate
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
