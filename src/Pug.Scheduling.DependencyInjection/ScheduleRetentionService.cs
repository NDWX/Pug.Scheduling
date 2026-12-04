using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pug.Scheduling.Abstractions;

namespace Pug.Scheduling.DependencyInjection
{
	// The hosted service AddScheduleRetention registers: sweeps the schedule store (IScheduleRetention)
	// at start-up, then again interval after each sweep ends. A sweep that fails is logged and the next
	// one is tried after the interval, so a store outage never stops retention for good.
	internal sealed class ScheduleRetentionService : BackgroundService
	{
		private readonly IScheduleRetention _retention;
		private readonly TimeSpan _interval;
		private readonly ILogger<ScheduleRetentionService> _logger;

		public ScheduleRetentionService( IScheduleRetention retention, TimeSpan interval,
										ILogger<ScheduleRetentionService> logger )
		{
			_retention = retention;
			_interval = interval;
			_logger = logger;
		}

		protected override async Task ExecuteAsync( CancellationToken stoppingToken )
		{
			// Ends when the host stops: stoppingToken cancels the sweep between its units, or the wait.
			while( !stoppingToken.IsCancellationRequested )
			{
				try
				{
					await _retention.RemoveExpiredAsync( stoppingToken ).ConfigureAwait( false );
				}
				catch( OperationCanceledException ) when( stoppingToken.IsCancellationRequested )
				{
					return;
				}
				catch( Exception exception )
				{
					_logger.LogError( exception, "The schedule store's retention sweep failed; it is tried again in {Interval}.",
									_interval );
				}

				try
				{
					await Task.Delay( _interval, stoppingToken ).ConfigureAwait( false );
				}
				catch( OperationCanceledException )
				{
					return;
				}
			}
		}
	}
}
