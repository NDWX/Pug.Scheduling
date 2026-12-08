using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pug.Scheduling.Abstractions;

namespace Pug.Scheduling.Services
{
	// The hosted service that sweeps the schedule store (IScheduleRetention): at start-up, then again
	// interval after each sweep ends. A sweep that fails is logged and the next one is tried after the
	// interval, so a store outage never stops retention for good. AddScheduleRetention (in
	// Pug.Scheduling.DependencyInjection) registers it; a host that wires its own hosted services may
	// construct it itself.
	public sealed class ScheduleRetentionService : BackgroundService
	{
		private readonly IScheduleRetention _retention;
		private readonly TimeSpan _interval;
		private readonly ILogger<ScheduleRetentionService> _logger;

		public ScheduleRetentionService( IScheduleRetention retention, TimeSpan interval,
										ILogger<ScheduleRetentionService> logger )
		{
			ArgumentNullException.ThrowIfNull( retention );
			ArgumentNullException.ThrowIfNull( logger );

			// The same bounds as ScheduleRetentionOptions.Interval, which only AddScheduleRetention
			// validates: Task.Delay refuses a wait longer than TimerBounds.Maximum.
			if( interval <= TimeSpan.Zero || interval > TimerBounds.Maximum )
				throw new ArgumentOutOfRangeException( nameof(interval), interval,
														$"The interval must be positive and at most {TimerBounds.Maximum}." );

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
