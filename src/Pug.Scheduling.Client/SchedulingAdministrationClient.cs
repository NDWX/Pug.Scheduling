using Pug.HttpApiClient;
using Pug.HttpApiClient.Json;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.Client;

/// <summary>
/// <see cref="ISchedulingAdministration"/> over the routes mapped by
/// <c>MapSchedulingAdministrationEndpoints()</c>. Callers bind this in place of the in-process facade;
/// the contract, including which exceptions surface (403 → <c>NotAuthorized</c>, 400 →
/// <see cref="ArgumentException"/>), is identical. The <see cref="IHttpApiClient"/>'s decorators carry
/// the caller's credentials; the grants are the server-side facade's.
/// </summary>
public class SchedulingAdministrationClient : ApiClient, ISchedulingAdministration
{
	private readonly string _basePath;

	/// <param name="httpClient">Carries the caller's credentials.</param>
	/// <param name="basePath">
	/// Where the host mapped the administration endpoints
	/// (<c>SchedulingAdministrationEndpointOptions.BasePath</c>); leading and trailing <c>/</c> are
	/// ignored. Throws <see cref="ArgumentException"/> when empty.
	/// </param>
	public SchedulingAdministrationClient( IHttpApiClient httpClient, string basePath = ApiBasePaths.SchedulingDomains )
		: base( httpClient )
	{
		_basePath = ApiBasePaths.Normalize( basePath, nameof(basePath) );
	}

	private string SettingsPath => $"{_basePath}/settings";

	private string ExclusionsPath => $"{_basePath}/exclusions";

	// The domain travels as a query value (the endpoints' contract), so any domain, one holding a '/'
	// included, reaches the server intact. A blank one is the server's 400, as the facade's.
	private static IDictionary<string, string> DomainQuery( string domain ) =>
		new Dictionary<string, string> { ["domain"] = domain ?? string.Empty };

	public Task<DomainSettings> GetDomainSettingsAsync( string domain ) =>
		ApiFailures.TranslateAsync( () => HttpClient.GetAsync<DomainSettings>( SettingsPath, queries: DomainQuery( domain ) ) );

	public Task SetDomainSettingsAsync( DomainSettings settings )
	{
		if( settings is null )
			throw new ArgumentNullException( nameof(settings) );

		return ApiFailures.TranslateAsync(
				async () =>
				{
					using HttpResponseMessage response =
						await HttpClient.PutAsync(
											SettingsPath,
											new DomainSettingsRequest
											{
												MaximumInstances = settings.MaximumInstances,
												MaximumResumeOccurrences = settings.MaximumResumeOccurrences
											},
											queries: DomainQuery( settings.Domain ) )
										.ConfigureAwait( false );

					ApiFailures.EnsureSuccess( response );
				} );
	}

	// An exclusion travels as query values: the domain and, unless every job type is meant, the job
	// type. An empty dictionary is never handed to the client (see SchedulerClient.Queries).
	private static IDictionary<string, string> ExclusionQuery( string domain, string? jobType )
	{
		Dictionary<string, string> queries = new() { ["domain"] = domain ?? string.Empty };

		if( jobType is not null )
			queries["jobType"] = jobType;

		return queries;
	}

	public Task<IEnumerable<DomainExclusion>> GetDomainExclusionsAsync( string? domain = null ) =>
		ApiFailures.TranslateAsync(
				() => HttpClient.GetAsync<IEnumerable<DomainExclusion>>(
						ExclusionsPath, queries: domain is null ? null : DomainQuery( domain ) ) );

	public Task AddDomainExclusionAsync( string domain, string? jobType ) =>
		ApiFailures.TranslateAsync(
				async () =>
				{
					// The route takes no body; an empty JSON object keeps the request well-formed.
					using HttpResponseMessage response =
						await HttpClient.PutAsync( ExclusionsPath, new object(), queries: ExclusionQuery( domain, jobType ) )
										.ConfigureAwait( false );

					ApiFailures.EnsureSuccess( response );
				} );

	public Task RemoveDomainExclusionAsync( string domain, string? jobType ) =>
		ApiFailures.TranslateAsync(
				async () =>
				{
					using HttpResponseMessage response =
						await HttpClient.DeleteAsync( ExclusionsPath, queries: ExclusionQuery( domain, jobType ) )
										.ConfigureAwait( false );

					ApiFailures.EnsureSuccess( response );
				} );
}
