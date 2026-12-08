
namespace Pug.Scheduling.Worker
{
	/// <summary>
	/// The <see cref="ScheduleWorker"/> instances hosted in this process, by worker number.
	/// </summary>
	public sealed class ScheduleWorkerRegistry : IScheduleWorkerRegistry
	{
		private readonly IReadOnlyList<ScheduleWorker> _workers;
		private readonly Dictionary<int, ScheduleWorker> _byNumber;

		/// <exception cref="ArgumentException">Two workers share a number.</exception>
		public ScheduleWorkerRegistry( IEnumerable<ScheduleWorker> workers )
		{
			if( workers is null ) throw new ArgumentNullException( nameof(workers) );

			_workers = workers.OrderBy( worker => worker.Number ).ToArray();
			_byNumber = new Dictionary<int, ScheduleWorker>( _workers.Count );

			foreach( ScheduleWorker worker in _workers )
				if( !_byNumber.TryAdd( worker.Number, worker ) )
					throw new ArgumentException( $"More than one worker is numbered {worker.Number}.", nameof(workers) );
		}

		/// <summary>Every hosted worker, in worker-number order.</summary>
		public IReadOnlyList<ScheduleWorker> Workers => _workers;

		/// <summary>The worker with the given number, or null.</summary>
		public ScheduleWorker Find( int worker ) => _byNumber.GetValueOrDefault( worker );

		IReadOnlyCollection<IScheduleWorker> IScheduleWorkerRegistry.Workers => _workers;

		IScheduleWorker IScheduleWorkerRegistry.Find( int worker ) => Find( worker );
	}
}
