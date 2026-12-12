namespace Pug.Scheduling.Abstractions
{
	// Operations checked against SecurityObjectTypes.SchedulingDomain, qualified by the domain, one per
	// ISchedulingAdministration capability. A domain's settings and exclusions belong to its operators, not to any
	// schedule's owner, so there is no owner rule: every caller needs the grant.
	public static class AdministrationSecurityOperations
	{
		public static string GetDomainSettings => "GET_DOMAIN_SETTINGS";

		public static string SetDomainSettings => "SET_DOMAIN_SETTINGS";

		public static string GetDomainExclusions => "GET_DOMAIN_EXCLUSIONS";

		public static string AddDomainExclusion => "ADD_DOMAIN_EXCLUSION";

		public static string RemoveDomainExclusion => "REMOVE_DOMAIN_EXCLUSION";
	}
}
