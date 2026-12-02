using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.WebApi;

public static class SchedulingAdministrationEndpoints
{
	/// <summary>
	/// Maps the scheduling administration endpoints, under
	/// <see cref="SchedulingAdministrationEndpointOptions.BasePath"/> (default <c>schedulingDomains</c>),
	/// onto the given route builder: <c>GET {base}/settings?domain=</c> and
	/// <c>PUT {base}/settings?domain=</c> (body <see cref="DomainSettingsRequest"/>), over
	/// <see cref="ISchedulingAdministration"/>. All endpoints require an authenticated caller whom the
	/// host's <see cref="ISecurityManager"/> maps to a principal, plus the policies of
	/// <see cref="SchedulingAdministrationEndpointOptions.AuthorizationPolicies"/> (the host's
	/// <c>DefaultPolicy</c> when it sets none); neither a host policy nor <c>AllowAnonymous()</c> on the
	/// returned group lifts that (401 without authentication, 403 without a principal). The grants
	/// (<see cref="AdministrationSecurityOperations"/> on the domain) are enforced by
	/// <see cref="ISchedulingAdministration"/> itself, so these endpoints only translate its outcomes into
	/// HTTP results: 403 without the grant, 400 for a missing domain or a value outside its bounds. The
	/// domain is a query value, as for <c>GET schedules?domain=</c>, rather than a route segment: a
	/// domain may hold any character, and ASP.NET Core does not decode an escaped <c>/</c> in a route
	/// value, so a domain such as <c>a/b</c> could not be addressed as a segment. A domain needs no
	/// registration, so no domain is unknown: one never configured answers its default settings.
	/// Returns the endpoints' route group so the host can add further conventions to them.
	/// </summary>
	public static RouteGroupBuilder MapSchedulingAdministrationEndpoints( this IEndpointRouteBuilder routes,
																		SchedulingAdministrationEndpointOptions? options = null )
	{
		options ??= new SchedulingAdministrationEndpointOptions();

		RouteGroupBuilder group = routes.MapGroup( ApiBasePaths.Normalize( options.BasePath, nameof(options.BasePath) ) );

		// An authenticated user is always required, whatever the host's policies; they are added
		// to it, not substituted for it.
		ApiAccess.RequireAuthenticatedPrincipal( group, options.AuthorizationPolicies, nameof(options) );

		group.MapGet( "settings", GetDomainSettings )
			.WithName( "GetDomainSettings" )
			.WithTags( "SchedulingAdministration" )
			.WithSummary( "Get a domain's settings (null values are the defaults)" )
			.Produces<DomainSettings>( StatusCodes.Status200OK )
			.Produces<BadRequestResultInfo>( StatusCodes.Status400BadRequest )
			.Produces( StatusCodes.Status403Forbidden );

		group.MapPut( "settings", SetDomainSettings )
			.WithName( "SetDomainSettings" )
			.WithTags( "SchedulingAdministration" )
			.WithSummary( "Replace a domain's settings (null values restore the defaults)" )
			.Produces( StatusCodes.Status200OK )
			.Produces<BadRequestResultInfo>( StatusCodes.Status400BadRequest )
			.Produces( StatusCodes.Status403Forbidden );

		return group;
	}

	private static async Task<IResult> GetDomainSettings(
		// Nullable so an omitted domain reaches the handler and is reported as a structured
		// BadRequestResultInfo, rather than failing model binding with an empty 400 body.
		[FromQuery] string? domain,
		[FromServices] ISchedulingAdministration administration )
	{
		if( string.IsNullOrWhiteSpace( domain ) )
			return Results.BadRequest( new BadRequestResultInfo( "MISSING_ARGUMENT", nameof(domain) ) );

		return await FacadeResults.TranslateAsync(
								async () => Results.Ok(
										await administration.GetDomainSettingsAsync( domain ).ConfigureAwait( false ) )
							).ConfigureAwait( false );
	}

	private static async Task<IResult> SetDomainSettings(
		[FromQuery] string? domain,
		[FromBody] DomainSettingsRequest? settings,
		[FromServices] ISchedulingAdministration administration )
	{
		if( string.IsNullOrWhiteSpace( domain ) )
			return Results.BadRequest( new BadRequestResultInfo( "MISSING_ARGUMENT", nameof(domain) ) );

		if( settings is null )
			return Results.BadRequest( new BadRequestResultInfo( "MISSING_ARGUMENT", nameof(settings) ) );

		DomainSettings domainSettings = new()
		{
			Domain = domain,
			MaximumInstances = settings.MaximumInstances,
			MaximumResumeOccurrences = settings.MaximumResumeOccurrences
		};

		return await FacadeResults.TranslateAsync(
								async () =>
								{
									await administration.SetDomainSettingsAsync( domainSettings ).ConfigureAwait( false );

									return Results.Ok();
								}
							).ConfigureAwait( false );
	}
}
