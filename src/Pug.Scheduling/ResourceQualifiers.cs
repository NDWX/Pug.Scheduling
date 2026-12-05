using Pug.Application.Security;
using Pug.Effable;
using Pug.Scheduling.Abstractions;

namespace Pug.Scheduling
{
	public static class ResourceQualifiers
	{
		public static NounQualifier AnySchedule( string domain ) => new NounQualifier
		{
			Domain = domain,
			Type = SecurityObjectTypes.Schedule
		};

		public static NounQualifier Schedule( string domain, string identifier ) => new NounQualifier
		{
			Domain = domain,
			Type = SecurityObjectTypes.Schedule,
			Identifier = identifier
		};

		// The owner principal a schedule is registered for, in the schedule's domain: owner types
		// map directly onto security object types.
		public static NounQualifier Principal( string domain, Reference principal ) => new NounQualifier
		{
			Domain = domain,
			Type = principal.Type,
			Identifier = principal.Identifier
		};

		// A domain's own settings and exclusions (ISchedulingAdministration), qualified by the domain
		// alone.
		public static NounQualifier SchedulingDomain( string domain ) => new NounQualifier
		{
			Domain = domain,
			Type = SecurityObjectTypes.SchedulingDomain
		};

		// Coordinator grants (issue #54): the claimant identity being acted as, in the domain of the
		// work: a dedicated claim's domain, each domain a shared claim tries, or the run's domain. A
		// shared worker host holds a grant for every domain, which the security provider expresses
		// (under Pug.Authorized, the operation granted on no object: SecurityObjectTypes).
		public static NounQualifier ExecutionCoordinator( string claimant, string domain ) => new NounQualifier
		{
			Domain = domain,
			Type = SecurityObjectTypes.ExecutionCoordinator,
			Identifier = claimant
		};
	}
}
