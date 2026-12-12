using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.WebApi;

/// <summary>
/// How the scheduling administration endpoints (domain settings) are mapped: where, and under which
/// authorization policies.
/// </summary>
public class SchedulingAdministrationEndpointOptions
{
	/// <summary>
	/// The API's first route segment(s). Leading and trailing <c>/</c> are ignored; it must not be
	/// empty. Clients are constructed with the same base path.
	/// </summary>
	public string BasePath { get; set; } = ApiBasePaths.SchedulingDomains;

	/// <summary>
	/// Policies every endpoint of the API requires, applied on the route group, as for
	/// <see cref="SchedulingEndpointOptions.AuthorizationPolicies"/>: empty means the host's
	/// <c>DefaultPolicy</c>; given, they are required together with an authenticated user. Either way
	/// the API's endpoint filter refuses a caller without authentication (401) or without a principal
	/// (403). Names must not be blank; the host registers the policies themselves.
	/// </summary>
	public IReadOnlyList<string> AuthorizationPolicies { get; set; } = Array.Empty<string>();
}
