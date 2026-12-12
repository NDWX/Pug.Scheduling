using System.Runtime.Serialization;

namespace Pug.Scheduling.WebApi.Models
{
	// Request body of ISchedulingAdministration.SetDomainSettingsAsync over HTTP
	// (PUT {base}/settings?domain=): the domain's settings, the domain itself coming from the query.
	// Each value replaces the stored one; null restores the default (DomainSettings).
	[DataContract]
	public record DomainSettingsRequest
	{
		// See DomainSettings.MaximumInstances: from 1 to DomainSettings.MaximumInstancesBound, or null.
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

		// See DomainSettings.MaximumResumeOccurrences: from 1 to
		// DomainSettings.MaximumResumeOccurrencesBound, or null.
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
	}
}
