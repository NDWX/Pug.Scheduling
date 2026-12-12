using System;
using System.Runtime.Serialization;
using Pug.Effable;

namespace Pug.Scheduling.Models
{
	// An exclusion of a domain's work from shared claims (docs/design/domain-partitioned-claims.md,
	// section 6), stored in the schedule store and managed through ISchedulingAdministration. A shared
	// claim (one that names no domain) leaves the domain's work of JobType, or of every job type when
	// JobType is null, to the domain's dedicated claims (ones that name the domain). It is not a
	// permission: it denies and authorizes no one, and a dedicated claim ignores it. Excluded work
	// that no dedicated worker group claims is never claimed: OldestDue shows how long it has waited.
	[DataContract]
	public record DomainExclusion
	{
		// The domain whose work the exclusion leaves to its dedicated claims.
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

		// The job type whose work is excluded; null excludes the domain's work of every job type.
		[DataMember]
		public string JobType
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// Who added the exclusion, and when.
		[DataMember]
		public ActionContext<Reference> Added
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		// The due time of the oldest PENDING occurrence the exclusion covers that is due at the time of
		// the listing; null when none is due. Filled by the listing (ISchedulingAdministration
		// .GetDomainExclusionsAsync), never stored. A time far in the past means that no dedicated worker
		// group claims the domain's excluded work.
		[DataMember]
		public DateTime? OldestDue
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
