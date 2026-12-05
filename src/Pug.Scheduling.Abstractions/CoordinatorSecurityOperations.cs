namespace Pug.Scheduling.Abstractions
{
	// Operations checked against SecurityObjectTypes.ExecutionCoordinator, one per
	// IExecutionCoordinator capability. The coordinator enforces them itself, qualified by the
	// claimant (worker group) identity being acted as and by the domain of the work (issue #54), so an
	// in-process worker is held to the same grants as one calling in over a transport, one group's
	// credentials cannot claim, renew, or complete runs as another, and a tenant's own worker host
	// cannot act on another tenant's work. Calls arriving with no principal at all are taken for
	// in-process calls and are not checked (see IExecutionCoordinator).
	public static class CoordinatorSecurityOperations
	{
		public static string ClaimJobs => "CLAIM_JOBS";

		public static string RenewClaim => "RENEW_CLAIM";

		public static string AbandonClaim => "ABANDON_CLAIM";

		public static string ReportCompletion => "REPORT_COMPLETION";
	}
}
