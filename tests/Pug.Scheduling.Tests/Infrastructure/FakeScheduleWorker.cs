using Pug.Scheduling.Models;
using Pug.Scheduling.Worker;

namespace Pug.Scheduling.Tests.Infrastructure;

/// <summary>
/// Stands in for a hosted <c>ScheduleWorker</c> in endpoint tests: the management endpoints
/// only need the surface, and a real worker would claim the schedules the tests register.
/// </summary>
internal sealed class FakeScheduleWorker : IScheduleWorker
{
	private readonly string _claimant;
	private readonly int _worker;
	private readonly string? _jobType;

	private volatile bool _paused;
	private volatile string? _fault;

	internal FakeScheduleWorker( string claimant, int worker, string? jobType = null )
	{
		_claimant = claimant;
		_worker = worker;
		_jobType = jobType;
	}

	public WorkerInfo GetInfo() =>
		new()
		{
			Claimant = _claimant,
			Worker = _worker,
			JobType = _jobType!,
			Paused = _paused,
			Fault = _fault!,
			LastPoll = null,
			ActiveJobs = 0
		};

	public void Pause() => _paused = true;

	// As ScheduleWorker does while the coordinator refuses its claims; independent of the pause.
	internal void SetFault( string? fault ) => _fault = fault;

	public void Resume() => _paused = false;
}

/// <summary>
/// Registry over a fixed set of <see cref="IScheduleWorker"/> instances, addressed by the
/// number each reports.
/// </summary>
internal sealed class FakeScheduleWorkerRegistry : IScheduleWorkerRegistry
{
	private readonly IScheduleWorker[] _workers;

	internal FakeScheduleWorkerRegistry( params IScheduleWorker[] workers )
	{
		_workers = workers;
	}

	public IReadOnlyCollection<IScheduleWorker> Workers => _workers;

	public IScheduleWorker Find( int worker ) =>
		_workers.FirstOrDefault( candidate => candidate.GetInfo().Worker == worker )!;
}
