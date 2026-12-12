namespace Pug.Scheduling.Abstractions
{
	// Well-known values of RunNowRefusedException.Reason.
	public static class RunNowRefusals
	{
		// The schedule is paused: a manual run would run work the pause is holding back.
		public const string Paused = "PAUSED";

		// The schedule is disabled (IScheduler.DisableAsync): it runs nothing new until it is enabled.
		public const string Disabled = "DISABLED";

		// An earlier manual run of the schedule has not been claimed yet, or is waiting to be
		// retried. A second request would only queue the same work again.
		public const string ManualPending = "MANUAL_PENDING";
	}
}
