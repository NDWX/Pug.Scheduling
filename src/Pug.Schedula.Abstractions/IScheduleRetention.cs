using System.Threading;
using System.Threading.Tasks;

namespace Pug.Scheduling.Abstractions
{
	// Removes what the schedule store no longer needs to keep (docs/design/occurrences.md, section 12,
	// as resolved in section 17): occurrences that ended longer ago than
	// ScheduleRetentionOptions.RetentionPeriod, with their run records, and schedules deleted longer
	// ago than ScheduleRetentionOptions.DeletedScheduleRetentionPeriod, with everything they had. It
	// never removes a live occurrence, nor any record that the schedule still needs to continue its
	// recurrence correctly.
	//
	// In-process only: no HTTP route and no security operation reach it. A host either registers the
	// hosted service that calls it on an interval (AddScheduleRetention), or calls it itself.
	public interface IScheduleRetention
	{
		// One sweep over the whole store, in small units of work: one per schedule and batch, each
		// holding the schedule's lock only for its batch, so it never holds back claims and reports for
		// long. A schedule is locked only when a plain read first shows that something of it can go.
		// One schedule's failure is logged at Error and the sweep moves on to the next schedule. Several
		// hosts may sweep the same store at once; they then wait on each other's schedule locks.
		// cancellationToken stops the sweep between units (OperationCanceledException); what was removed
		// until then stays removed.
		Task RemoveExpiredAsync( CancellationToken cancellationToken = default );
	}
}
