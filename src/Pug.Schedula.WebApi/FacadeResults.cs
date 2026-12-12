using Microsoft.AspNetCore.Http;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.WebApi;

/// <summary>
/// The one place the facades' documented exceptions become HTTP results:
/// <see cref="NotAuthorized"/> → 403, <see cref="UnknownScheduleException"/> /
/// <see cref="UnknownRunException"/> → 404, <see cref="ClaimNotHeldException"/> → 409,
/// <see cref="RunNowRefusedException"/> → 409 with <see cref="RunNowRefusedResultInfo"/>,
/// <see cref="ScheduleDeletedException"/> → 409 with <see cref="ScheduleDeletedResultInfo"/>,
/// <see cref="ArgumentException"/> → 400 <see cref="BadRequestResultInfo"/>. Anything else is a
/// fault and propagates.
/// Every facade call goes through <see cref="TranslateAsync"/>, so no route can miss a mapping
/// (per-handler copies had drifted, answering 500 where the contract says 400). It wraps the
/// facade call alone, not the whole handler, so only an exception the facade threw is translated.
/// </summary>
internal static class FacadeResults
{
	internal static async Task<IResult> TranslateAsync( Func<Task<IResult>> call )
	{
		try
		{
			return await call().ConfigureAwait( false );
		}
		catch( NotAuthorized )
		{
			return Results.Forbid();
		}
		catch( UnknownScheduleException )
		{
			return Results.NotFound();
		}
		catch( UnknownRunException )
		{
			// The run does not exist. (A deleted schedule keeps its runs: its run in progress still
			// reports.)
			return Results.NotFound();
		}
		catch( ClaimNotHeldException )
		{
			// The reporter cannot be verified to hold the run: its occurrence was put back or
			// claimed again, it was never claimed by the reporter, or it already finished. Nothing was written.
			return Results.Conflict();
		}
		catch( ScheduleDeletedException exception )
		{
			// Refused: a deleted schedule takes no action. Nothing was recorded.
			return Results.Conflict( new ScheduleDeletedResultInfo( exception.Schedule ) );
		}
		catch( RunNowRefusedException exception )
		{
			// Refused, not queued: nothing was recorded.
			return Results.Conflict( new RunNowRefusedResultInfo( exception.Schedule, exception.Reason ) );
		}
		catch( ArgumentException exception )
		{
			return Results.BadRequest(
					new BadRequestResultInfo
					{
						Type = "INVALID_ARGUMENT",
						RequestArgument = exception.ParamName ?? string.Empty,
						Message = exception.Message
					}
				);
		}
	}
}
