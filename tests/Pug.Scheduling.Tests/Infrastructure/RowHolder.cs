using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling.Tests.Infrastructure;

/// <summary>
/// A peer's transition caught mid-unit: a write unit of its own, on its own connection, that locks rows
/// and keeps them locked until the test releases it.
/// </summary>
internal static class RowHolder
{
	/// <summary>
	/// Opens a write unit that locks rows (through <paramref name="lockRows"/>, with
	/// <see cref="RowLock.Wait"/>) and keeps them locked until the returned release completes. On SQLite
	/// the unit holds the database's write lock instead. Returns once the locks are held; the returned
	/// unit ends (commits, having written nothing) after release. <paramref name="bound"/> limits the wait
	/// for the locks, so a unit that never takes them fails the test instead of hanging it.
	/// </summary>
	internal static async Task<(Task Unit, TaskCompletionSource Release)> HoldAsync(
		IApplicationData<IDataSession> applicationData, Func<IDataSession, Task> lockRows, TimeSpan bound )
	{
		TaskCompletionSource locked = new( TaskCreationOptions.RunContinuationsAsynchronously );
		TaskCompletionSource release = new( TaskCreationOptions.RunContinuationsAsynchronously );

		Task unit = Task.Run(
				() => applicationData.WriteAsync(
						async ( session, context ) =>
						{
							await context( session );

							locked.SetResult();

							await release.Task;
						},
						lockRows ) );

		// A unit that failed before locking would otherwise leave this waiting forever.
		await Task.WhenAny( locked.Task, unit ).WaitAsync( bound );

		if( unit.IsFaulted )
			await unit;

		return ( unit, release );
	}
}
