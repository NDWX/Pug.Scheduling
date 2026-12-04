using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.WebApi.Models
{
	// Body of the 409 response to an action on a deleted schedule (ScheduleDeletedException). Its
	// Reason, DELETED, tells it apart from a refused run-now (RunNowRefusedResultInfo, whose reasons
	// are RunNowRefusals values) on the one route that can answer either. Shared by the endpoint that
	// renders it and the API client that reads it back.
	[DataContract]
	public record ScheduleDeletedResultInfo
	{
		public const string DeletedReason = "DELETED";

		public ScheduleDeletedResultInfo()
		{
			Schedule = string.Empty;
			Reason = DeletedReason;
		}

		public ScheduleDeletedResultInfo( string schedule )
		{
			Schedule = schedule;
			Reason = DeletedReason;
		}

		[Required( AllowEmptyStrings = true ), DataMember]
		public string Schedule
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}

		[Required( AllowEmptyStrings = true ), DataMember]
		public string Reason
		{
			get;
#if NET5_0_OR_GREATER
			init;
#else
			set;
#endif
		}
	}
}
