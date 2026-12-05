namespace Pug.Scheduling.Abstractions
{
	// Object types under which scheduling ACLs are registered in the authorization store.
	public static class SecurityObjectTypes
	{
		// Qualified by the schedule's domain (and, for schedule-specific grants, its identifier).
		public static string Schedule => "SCHEDULE";

		// Worker instances are not domain-scoped: management grants are qualified by the worker's
		// claimant identity only.
		public static string SchedulerWorker => "SCHEDULER_WORKER";

		// A domain's own settings and exclusions (ISchedulingAdministration): qualified by the domain.
		public static string SchedulingDomain => "SCHEDULING_DOMAIN";

		// Grants an out-of-process worker's service principal the right to act as a given
		// claimant identity against the execution coordinator, in a given domain: qualified by the
		// domain and by that claimant (Domain = the domain, Identifier = the claimant). Grant a
		// dedicated worker host on that full qualifier (domain, EXECUTION_COORDINATOR, claimant). A
		// shared host's "any domain" grant is the security provider's to express. Pug.Authorized falls
		// back from the exact object (domain, type, claimant) to the type in the domain (domain, type),
		// then to the operation in the domain on no type (domain), which lets a host act as every
		// claimant in that domain, then to the operation on no object, which covers every domain and
		// every claimant: that last is a shared host's grant.
		public static string ExecutionCoordinator => "EXECUTION_COORDINATOR";
	}
}
