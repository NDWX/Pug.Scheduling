using System.Net;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;
using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.Tests;

/// <summary>
/// The administration endpoints (<c>schedulingDomains/settings?domain=</c>) over a TestServer host:
/// the HTTP contract (status codes, argument validation) and the grants, which the facade checks on
/// the domain with no owner rule. Each test works in a domain of its own: the database is shared.
/// </summary>
public class SchedulingAdministrationEndpointsTests : IClassFixture<SchedulingApiFixture>
{
	private const string Administrator = "domain-administrator-1";
	private const string OtherUser = "other-1";

	private readonly SchedulingApiFixture _fixture;
	private readonly string _domain = $"tenant-{Guid.NewGuid():N}";

	public SchedulingAdministrationEndpointsTests( SchedulingApiFixture fixture )
	{
		_fixture = fixture;
	}

	private string SettingsPath => $"/{ApiBasePaths.SchedulingDomains}/settings?domain={Uri.EscapeDataString( _domain )}";

	private void GrantAdministrator()
	{
		_fixture.Authorizations.Grant(
				Administrator, AdministrationSecurityOperations.GetDomainSettings, SecurityObjectTypes.SchedulingDomain, _domain );
		_fixture.Authorizations.Grant(
				Administrator, AdministrationSecurityOperations.SetDomainSettings, SecurityObjectTypes.SchedulingDomain, _domain );
	}

	// A domain never configured answers its default settings: every value null (no domain is unknown).
	[Fact]
	public async Task AnUnconfiguredDomainAnswersNullSettings()
	{
		GrantAdministrator();

		using HttpClient client = _fixture.CreateClient( Administrator );

		HttpResponseMessage response = await client.GetAsync( SettingsPath );

		Assert.Equal( HttpStatusCode.OK, response.StatusCode );

		DomainSettings settings = await SchedulingApiFixture.ReadAsync<DomainSettings>( response );

		Assert.Equal( _domain, settings.Domain );
		Assert.Null( settings.MaximumInstances );
		Assert.Null( settings.MaximumResumeOccurrences );
		Assert.Null( settings.LastUpdate );
	}

	[Fact]
	public async Task SettingsArePutAndReadBack()
	{
		GrantAdministrator();

		using HttpClient client = _fixture.CreateClient( Administrator );

		HttpResponseMessage put = await client.PutAsync(
				SettingsPath,
				SchedulingApiFixture.JsonContent( new DomainSettingsRequest { MaximumInstances = 5, MaximumResumeOccurrences = 20 } ) );

		Assert.Equal( HttpStatusCode.OK, put.StatusCode );

		DomainSettings settings = await SchedulingApiFixture.ReadAsync<DomainSettings>( await client.GetAsync( SettingsPath ) );

		Assert.Equal( 5, settings.MaximumInstances );
		Assert.Equal( 20, settings.MaximumResumeOccurrences );
		Assert.Equal( Administrator, settings.LastUpdate.Actor.Identifier );
	}

	// A value outside its bounds is a 400 naming the argument, and nothing is stored.
	[Theory]
	[InlineData( 0, null )]
	[InlineData( 101, null )]
	[InlineData( null, 100001 )]
	public async Task ASettingOutsideItsBoundsIsABadRequest( int? maximumInstances, int? maximumResumeOccurrences )
	{
		GrantAdministrator();

		using HttpClient client = _fixture.CreateClient( Administrator );

		HttpResponseMessage response = await client.PutAsync(
				SettingsPath,
				SchedulingApiFixture.JsonContent(
						new DomainSettingsRequest
						{
							MaximumInstances = maximumInstances, MaximumResumeOccurrences = maximumResumeOccurrences
						} ) );

		Assert.Equal( HttpStatusCode.BadRequest, response.StatusCode );
		Assert.Equal( "settings", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( response ) ).RequestArgument );

		Assert.Null(
				( await SchedulingApiFixture.ReadAsync<DomainSettings>( await client.GetAsync( SettingsPath ) ) ).LastUpdate );
	}

	[Fact]
	public async Task AMissingBodyIsABadRequest()
	{
		GrantAdministrator();

		using HttpClient client = _fixture.CreateClient( Administrator );

		HttpResponseMessage response = await client.PutAsync( SettingsPath, SchedulingApiFixture.JsonContent<object?>( null ) );

		Assert.Equal( HttpStatusCode.BadRequest, response.StatusCode );
	}

	// No owner rule: without the grant on the domain, both routes are forbidden; a grant in another
	// domain does not help.
	[Fact]
	public async Task WithoutTheGrantOnTheDomainBothRoutesAreForbidden()
	{
		_fixture.Authorizations.Grant(
				OtherUser, AdministrationSecurityOperations.SetDomainSettings, SecurityObjectTypes.SchedulingDomain, "elsewhere" );

		using HttpClient client = _fixture.CreateClient( OtherUser );

		Assert.Equal( HttpStatusCode.Forbidden, ( await client.GetAsync( SettingsPath ) ).StatusCode );
		Assert.Equal(
				HttpStatusCode.Forbidden,
				( await client.PutAsync( SettingsPath, SchedulingApiFixture.JsonContent( new DomainSettingsRequest() ) ) )
				.StatusCode );
	}

	// The API's gate, as for every scheduling API: 401 without authentication, 403 without a principal.
	[Fact]
	public async Task AnUnauthenticatedOrUnmappedCallerIsRefused()
	{
		using HttpClient anonymous = _fixture.CreateClient( null );
		using HttpClient unmapped = _fixture.CreateClient( SchedulingApiFixture.UnmappedUser );

		Assert.Equal( HttpStatusCode.Unauthorized, ( await anonymous.GetAsync( SettingsPath ) ).StatusCode );
		Assert.Equal( HttpStatusCode.Forbidden, ( await unmapped.GetAsync( SettingsPath ) ).StatusCode );
	}

	// The domain is a query value: a missing or blank one is a 400 naming it, on both routes.
	[Theory]
	[InlineData( "" )]
	[InlineData( "?domain=" )]
	[InlineData( "?domain=%20" )]
	public async Task AMissingOrBlankDomainIsABadRequest( string query )
	{
		using HttpClient client = _fixture.CreateClient( Administrator );

		string path = $"/{ApiBasePaths.SchedulingDomains}/settings{query}";

		HttpResponseMessage get = await client.GetAsync( path );
		HttpResponseMessage put = await client.PutAsync( path, SchedulingApiFixture.JsonContent( new DomainSettingsRequest() ) );

		Assert.Equal( HttpStatusCode.BadRequest, get.StatusCode );
		Assert.Equal( HttpStatusCode.BadRequest, put.StatusCode );
		Assert.Equal( "domain", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( get ) ).RequestArgument );
		Assert.Equal( "domain", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( put ) ).RequestArgument );
	}
}
