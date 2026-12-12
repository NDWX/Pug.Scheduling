using Microsoft.Extensions.Logging;
using Pug.Application.Data;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// Removes what the schedule store no longer needs (IScheduleRetention; docs/design/occurrences.md,
	// sections 12 and 17), in two steps per sweep:
	// 1. occurrences that ended before now less RetentionPeriod, with their runs;
	// 2. schedules deleted before now less DeletedScheduleRetentionPeriod that have nothing live left,
	//    with all their occurrences and runs.
	//
	// Each step pages through its candidate schedules with plain reads (in identifier order, so a
	// candidate that keeps something is passed once and never read again in the same sweep). For each
	// candidate it first decides on a plain read, which locks nothing: a schedule whose old rows are all
	// kept (its chain's latest occurrence, say, on every sweep) is never locked. Only when that read
	// shows something removable does it open a write unit of its own, lock, decide, write: the
	// schedule's row is locked (RowLock.Wait), what is decided on is read again under that lock with the
	// clock read after it, RetentionRules decides again, and the removal is written. The lock serializes
	// retention with every transition that changes the schedule's occurrences (an enable reviving a
	// cancelled one, a conclusion reading the chain's latest occurrence), and is held for one batch only.
	//
	// One schedule's failure (a broken row, a deadlock victim) is logged at Error and the sweep moves on
	// to the next schedule: it must not keep the rest of the store from being swept. Cancellation ends the
	// sweep.
	public class ScheduleRetention : IScheduleRetention
	{
		// The most occurrences one unit removes, and the most candidate schedules one read returns.
		private const int DefaultBatchSize = 500;

		private readonly IApplicationData<IDataSession> _applicationDataProvider;
		private readonly ScheduleRetentionOptions _options;
		private readonly ISchedulingClock _clock;
		private readonly ILogger<ScheduleRetention> _logger;
		private readonly int _batchSize;

		public ScheduleRetention( IApplicationData<IDataSession> applicationDataProvider, ScheduleRetentionOptions options,
								ISchedulingClock clock, ILogger<ScheduleRetention> logger )
			: this( applicationDataProvider, options, clock, logger, DefaultBatchSize )
		{
		}

		// batchSize: tests use a small one to exercise the batching without thousands of rows.
		internal ScheduleRetention( IApplicationData<IDataSession> applicationDataProvider, ScheduleRetentionOptions options,
									ISchedulingClock clock, ILogger<ScheduleRetention> logger, int batchSize )
		{
			_applicationDataProvider = applicationDataProvider ??
										throw new ArgumentNullException( nameof(applicationDataProvider) );

			_options = options ?? throw new ArgumentNullException( nameof(options) );
			_options.Validate();

			_clock = clock ?? throw new ArgumentNullException( nameof(clock) );
			_logger = logger ?? throw new ArgumentNullException( nameof(logger) );

			if( batchSize < 1 )
				throw new ArgumentOutOfRangeException( nameof(batchSize) );

			_batchSize = batchSize;
		}

		// Whether an exception of a schedule's turn is that schedule's failure, which the sweep logs and
		// passes over, rather than the sweep's cancellation, which ends it.
		private static bool IsScheduleFailure( Exception exception, CancellationToken cancellationToken ) =>
			!( exception is OperationCanceledException && cancellationToken.IsCancellationRequested );

		// What one batch of the schedule's ended occurrences comes to at the clock's time in the session's
		// unit: the occurrences read (up to a batch of those that ended before the cutoff, none of excluded)
		// and those among them RetentionRules lets go. Shared by the plain read and the locking unit,
		// which must decide alike.
		private async Task<(IReadOnlyList<string> Examined, IReadOnlyList<string> Removable)> DecideEndedAsync(
			IDataSession session, string schedule, IReadOnlyCollection<string> excluded )
		{
			DateTime now = await _clock.GetUtcNowAsync( session ).ConfigureAwait( false );
			DateTime cutoff = now - _options.RetentionPeriod;

			List<OccurrenceInfo> ended =
				( await session.GetEndedOccurrencesAsync( schedule, cutoff, excluded, _batchSize ).ConfigureAwait( false ) ).ToList();

			DateTime? latest = await session.GetLatestScheduledForAsync( schedule, OccurrenceRules.ChainTriggers )
											.ConfigureAwait( false );

			return ( ended.Select( occurrence => occurrence.Identifier ).ToList(),
					RetentionRules.Removable( ended, latest, cutoff, now ) );
		}

		// One schedule's turn in step 1: batch after batch, each decided first on a plain read and removed
		// in a locking unit only when that read found something. The occurrences a batch keeps (the
		// chain's latest, a future cancelled one) are excluded from the next batches, so kept rows at the
		// head of the order never hide removable ones behind them. Returns how many occurrences it removed.
		private async Task<int> RemoveEndedOccurrencesAsync( string schedule, CancellationToken cancellationToken )
		{
			int removed = 0;
			List<string> kept = new();

			// Bounded by the schedule's ended rows: every batch either removes rows or adds the rows it
			// kept to the exclusions, so no batch reads the same rows twice, and the turn ends with the
			// first batch that reads fewer than a full batch (or the schedule is gone).
			while( true )
			{
				cancellationToken.ThrowIfCancellationRequested();

				( IReadOnlyList<string> examined, IReadOnlyList<string> removable ) =
					await _applicationDataProvider.ReadAsync(
								( session, context ) => context.retention.DecideEndedAsync( session, context.schedule, context.kept ),
								context: new { retention = this, schedule, kept } )
							.ConfigureAwait( false );

				if( removable.Count > 0 )
				{
					( bool found, IReadOnlyList<string> lockedExamined, IReadOnlyList<string> lockedRemovable ) =
						await _applicationDataProvider.WriteAsync(
									async ( session, context ) =>
									{
										// Waits for a transition holding the schedule; none when it was removed since.
										if( await session.GetScheduleAsync( context.schedule, RowLock.Wait ).ConfigureAwait( false ) is null )
											return ( false, (IReadOnlyList<string>)Array.Empty<string>(), (IReadOnlyList<string>)Array.Empty<string>() );

										( IReadOnlyList<string> read, IReadOnlyList<string> locked ) =
											await context.retention.DecideEndedAsync( session, context.schedule, context.kept )
														.ConfigureAwait( false );

										// Runs first: a run names its occurrence.
										await session.DeleteRunsAsync( locked ).ConfigureAwait( false );
										await session.DeleteOccurrencesAsync( locked ).ConfigureAwait( false );

										return ( true, read, locked );
									},
									context: new { retention = this, schedule, kept } )
								.ConfigureAwait( false );

					if( !found )
						return removed;

					( examined, removable ) = ( lockedExamined, lockedRemovable );
					removed += removable.Count;
				}

				kept.AddRange( examined.Except( removable ) );

				if( examined.Count < _batchSize )
					return removed;
			}
		}

		// Step 1: occurrences that ended before now less RetentionPeriod.
		private async Task<int> RemoveEndedOccurrencesAsync( CancellationToken cancellationToken )
		{
			int removed = 0;
			string after = string.Empty;

			// Bounded by the store: each page starts after the last schedule of the previous one, and
			// the loop ends with the first empty page.
			while( true )
			{
				cancellationToken.ThrowIfCancellationRequested();

				List<string> schedules =
					( await _applicationDataProvider.ReadAsync(
								async ( session, context ) =>
									await session.GetSchedulesWithEndedOccurrencesAsync(
													await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false ) -
													context.period,
													context.after, context.batchSize )
												.ConfigureAwait( false ),
								context: new { clock = _clock, period = _options.RetentionPeriod, after, batchSize = _batchSize } )
							.ConfigureAwait( false ) ).ToList();

				if( schedules.Count == 0 )
					return removed;

				foreach( string schedule in schedules )
					try
					{
						removed += await RemoveEndedOccurrencesAsync( schedule, cancellationToken ).ConfigureAwait( false );
					}
					catch( Exception exception ) when( IsScheduleFailure( exception, cancellationToken ) )
					{
						_logger.LogError(
								exception,
								"Retention failed to remove the ended occurrences of schedule {Schedule}; moving on to the next schedule.",
								schedule );
					}

				after = schedules[^1];
			}
		}

		// One deleted schedule's turn in step 2: removed whole when RetentionRules.ScheduleRemovable allows
		// it, decided first on a plain read of its live occurrences, then again under its lock.
		private async Task<bool> RemoveDeletedScheduleAsync( string schedule )
		{
			bool removable = await _applicationDataProvider.ReadAsync(
									async ( session, context ) =>
									{
										ScheduleInfo read = await session.GetScheduleAsync( context.schedule ).ConfigureAwait( false );

										return read is not null &&
												RetentionRules.ScheduleRemovable(
														read,
														( await session.GetOccurrencesAsync( new[] { context.schedule }, OccurrenceStatuses.Live )
																		.ConfigureAwait( false ) ).ToList(),
														await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false ) - context.period );
									},
									context: new { schedule, clock = _clock, period = _options.DeletedScheduleRetentionPeriod } )
								.ConfigureAwait( false );

			if( !removable )
				return false;

			return await _applicationDataProvider.WriteAsync(
							async ( session, context ) =>
							{
								ScheduleInfo locked =
									await session.GetScheduleAsync( context.schedule, RowLock.Wait ).ConfigureAwait( false );

								if( locked is null )
									return false;

								DateTime now = await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false );

								List<OccurrenceInfo> live =
									( await session.GetOccurrencesAsync( new[] { context.schedule }, OccurrenceStatuses.Live )
												.ConfigureAwait( false ) ).ToList();

								if( !RetentionRules.ScheduleRemovable( locked, live, now - context.period ) )
									return false;

								await session.DeleteAsync( context.schedule ).ConfigureAwait( false );

								return true;
							},
							context: new { schedule, clock = _clock, period = _options.DeletedScheduleRetentionPeriod } )
						.ConfigureAwait( false );
		}

		// Step 2: schedules deleted before now less DeletedScheduleRetentionPeriod, with nothing live.
		private async Task<int> RemoveDeletedSchedulesAsync( CancellationToken cancellationToken )
		{
			int removed = 0;
			string after = string.Empty;

			// Bounded as step 1 is: page after page of deleted schedules, until an empty one.
			while( true )
			{
				cancellationToken.ThrowIfCancellationRequested();

				( DateTime now, List<ScheduleInfo> deleted ) =
					await _applicationDataProvider.ReadAsync(
								async ( session, context ) =>
									( await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false ),
									( await session.GetDeletedSchedulesAsync( context.after, context.batchSize )
													.ConfigureAwait( false ) ).ToList() ),
								context: new { clock = _clock, after, batchSize = _batchSize } )
							.ConfigureAwait( false );

				if( deleted.Count == 0 )
					return removed;

				// The page tells how long ago each was deleted; one deleted too recently is not read further.
				foreach( ScheduleInfo candidate in deleted.Where(
								schedule => RetentionRules.ScheduleRemovable(
										schedule, Array.Empty<OccurrenceInfo>(), now - _options.DeletedScheduleRetentionPeriod ) ) )
				{
					cancellationToken.ThrowIfCancellationRequested();

					try
					{
						if( await RemoveDeletedScheduleAsync( candidate.Identifier ).ConfigureAwait( false ) )
							removed++;
					}
					catch( Exception exception ) when( IsScheduleFailure( exception, cancellationToken ) )
					{
						_logger.LogError(
								exception, "Retention failed to remove deleted schedule {Schedule}; moving on to the next schedule.",
								candidate.Identifier );
					}
				}

				after = deleted[^1].Identifier;
			}
		}

		public async Task RemoveExpiredAsync( CancellationToken cancellationToken = default )
		{
			int occurrences = await RemoveEndedOccurrencesAsync( cancellationToken ).ConfigureAwait( false );
			int schedules = await RemoveDeletedSchedulesAsync( cancellationToken ).ConfigureAwait( false );

			_logger.LogInformation(
					"Retention removed {Occurrences} ended occurrences (with their runs) and {Schedules} deleted schedules.",
					occurrences, schedules );
		}
	}
}
