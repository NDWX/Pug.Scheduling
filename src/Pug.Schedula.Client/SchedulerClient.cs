using System.Globalization;
using System.Net;
using System.Text.Json;
using Pug.Effable;
using Pug.HttpApiClient;
using Pug.HttpApiClient.Json;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.Client;

/// <summary>
/// <see cref="IScheduler"/> over the routes mapped by <c>MapSchedulingEndpoints()</c>. Callers
/// bind this in place of the in-process facade; the contract — including which exceptions surface
/// — is identical, so nothing above it needs to know where the scheduler runs.
/// The underlying <see cref="IHttpApiClient"/> carries the caller's credentials (its decorators
/// are where authentication is configured); authorization itself remains the server-side
/// facade's, owner rule included.
/// </summary>
public class SchedulerClient : ApiClient, IScheduler
{
	private readonly string _schedulesPath;

	/// <param name="httpClient">Carries the caller's credentials.</param>
	/// <param name="basePath">
	/// Where the host mapped the schedule endpoints (<c>SchedulingEndpointOptions.BasePath</c>);
	/// leading and trailing <c>/</c> are ignored. Throws <see cref="ArgumentException"/> when empty.
	/// </param>
	public SchedulerClient( IHttpApiClient httpClient, string basePath = ApiBasePaths.Schedules )
		: base( httpClient )
	{
		_schedulesPath = ApiBasePaths.Normalize( basePath, nameof(basePath) );
	}

	private string SchedulePath( string identifier ) =>
		$"{_schedulesPath}/{Uri.EscapeDataString( identifier )}";

	// Pug.HttpApiClient 0.6.0 aggregates the query collection without a seed, so an empty (but
	// non-null) dictionary throws where null is handled: hand it null when there is nothing to ask.
	private static IDictionary<string, string>? Queries( Dictionary<string, string> queries ) =>
		queries.Count > 0 ? queries : null;

	// The owner principal travels as a type/identifier query pair, as the endpoints expect.
	private static void AddOwner( IDictionary<string, string> queries, Reference? owner )
	{
		if( owner is null )
			return;

		queries["ownerType"] = owner.Type;
		queries["ownerIdentifier"] = owner.Identifier;
	}

	public Task<string> RegisterAsync( ScheduleDefinition definition, Reference? owner = null,
										ScheduleStateRequirement? state = null )
	{
		Dictionary<string, string> queries = new();

		AddOwner( queries, owner );

		return ApiFailures.TranslateAsync(
				() => HttpClient.PostAsync<ScheduleRegistration, string>(
						_schedulesPath, new ScheduleRegistration { Definition = definition, State = state! },
						queries: Queries( queries ) )
			);
	}

	public Task<IEnumerable<ScheduleInfo>> GetSchedulesAsync( string domain, Reference? owner = null,
															string? jobType = null )
	{
		Dictionary<string, string> queries = new() { ["domain"] = domain ?? string.Empty };

		AddOwner( queries, owner );

		if( !string.IsNullOrEmpty( jobType ) )
			queries["jobType"] = jobType;

		return ApiFailures.TranslateAsync(
				() => HttpClient.GetAsync<IEnumerable<ScheduleInfo>>( _schedulesPath, queries: Queries( queries ) )
			);
	}

	public Task<ScheduleInfo> GetScheduleAsync( string identifier ) =>
		ApiFailures.TranslateAsync(
				() => HttpClient.GetAsync<ScheduleInfo>( SchedulePath( identifier ) ),
				() => new UnknownScheduleException( identifier )
			);

	public Task UpdateDefinitionAsync( string identifier, ScheduleDefinition definition ) =>
		ApiFailures.TranslateAsync(
				async () =>
				{
					using HttpResponseMessage response =
						await HttpClient.PutAsync( SchedulePath( identifier ), definition )
										.ConfigureAwait( false );

					ApiFailures.EnsureSuccess( response );
				},
				() => new UnknownScheduleException( identifier ),
				() => new ScheduleDeletedException( identifier )
			);

	public Task DeleteAsync( string identifier ) =>
		ApiFailures.TranslateAsync(
				async () =>
				{
					using HttpResponseMessage response =
						await HttpClient.DeleteAsync( SchedulePath( identifier ) ).ConfigureAwait( false );

					ApiFailures.EnsureSuccess( response );
				},
				() => new UnknownScheduleException( identifier )
			);

	public Task PauseAsync( string identifier ) => PostAsync( identifier, "pause" );

	public Task ResumeAsync( string identifier, int? occurrences = null ) =>
		PostAsync(
				identifier, "resume",
				occurrences is null
					? null
					: new Dictionary<string, string> { ["occurrences"] = occurrences.Value.ToString( CultureInfo.InvariantCulture ) } );

	public Task EnableAsync( string identifier ) => PostAsync( identifier, "enable" );

	public Task DisableAsync( string identifier, bool keep = false ) =>
		PostAsync( identifier, "disable", keep ? new Dictionary<string, string> { ["keep"] = "true" } : null );

	public Task RunNowAsync( string identifier ) =>
		ApiFailures.TranslateAsync(
				async () =>
				{
					try
					{
						using HttpResponseMessage response =
							await HttpClient.PostAsync( $"{SchedulePath( identifier )}/run", new object() )
											.ConfigureAwait( false );

						ApiFailures.EnsureSuccess( response );
					}
					catch( HttpApiRequestException exception ) when( exception.ResponseStatusCode == HttpStatusCode.Conflict )
					{
						throw AsRunNowConflict( identifier, exception );
					}
				},
				() => new UnknownScheduleException( identifier )
			);

	// The run-now route's 409 is a refused run-now (RunNowRefusedResultInfo) or a deleted schedule
	// (ScheduleDeletedResultInfo); both bodies carry a reason, and DELETED tells the second apart. A
	// body that does not deserialize still yields a RunNowRefusedException, with an empty reason.
	private static Exception AsRunNowConflict( string schedule, HttpApiRequestException exception )
	{
		RunNowRefusedResultInfo? info = null;

		if( !string.IsNullOrWhiteSpace( exception.ResponseMessage ) )
			try
			{
				info = JsonSerializer.Deserialize<RunNowRefusedResultInfo>( exception.ResponseMessage, ApiFailures.JsonOptions );
			}
			catch( JsonException )
			{
				// Not a structured body — the reason is simply unknown.
			}

		return info?.Reason == ScheduleDeletedResultInfo.DeletedReason
					? new ScheduleDeletedException( schedule )
					: new RunNowRefusedException( schedule, info?.Reason ?? string.Empty );
	}

	// A state action on one schedule; action is the route's last segment. queries is null when
	// there is nothing to ask (see Queries).
	private Task PostAsync( string identifier, string action, IDictionary<string, string>? queries = null ) =>
		ApiFailures.TranslateAsync(
				async () =>
				{
					// These actions take no request body; an empty JSON object keeps the request
					// well-formed for the media type.
					using HttpResponseMessage response =
						await HttpClient.PostAsync( $"{SchedulePath( identifier )}/{action}", new object(), queries: queries )
										.ConfigureAwait( false );

					ApiFailures.EnsureSuccess( response );
				},
				() => new UnknownScheduleException( identifier ),
				() => new ScheduleDeletedException( identifier )
			);

	public Task<IEnumerable<ScheduleRun>> GetRunsAsync( string identifier, DateTime? from = null,
														DateTime? to = null )
	{
		Dictionary<string, string> queries = new();

		// Round-trip format so the server reads back the exact instant, kind included.
		if( from is not null )
			queries["from"] = from.Value.ToString( "o" );

		if( to is not null )
			queries["to"] = to.Value.ToString( "o" );

		return ApiFailures.TranslateAsync(
				() => HttpClient.GetAsync<IEnumerable<ScheduleRun>>(
						$"{SchedulePath( identifier )}/runs", queries: Queries( queries ) ),
				() => new UnknownScheduleException( identifier )
			);
	}
}
