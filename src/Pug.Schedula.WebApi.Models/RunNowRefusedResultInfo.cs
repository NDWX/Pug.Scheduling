using System.ComponentModel.DataAnnotations;
using System.Runtime.Serialization;

namespace Pug.Scheduling.WebApi.Models
{
	// Body of the 409 response to a refused run-now request: the schedule and the reason
	// (a RunNowRefusals value). Shared by the endpoint that renders it and the API client that reads
	// it back — the client reconstructs the RunNowRefusedException the facade originally threw.
	[DataContract]
	public record RunNowRefusedResultInfo
	{
		public RunNowRefusedResultInfo()
		{
			Schedule = string.Empty;
			Reason = string.Empty;
		}

		public RunNowRefusedResultInfo( string schedule, string reason )
		{
			Schedule = schedule;
			Reason = reason;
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
