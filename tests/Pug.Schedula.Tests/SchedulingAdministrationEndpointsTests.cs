using System.Net;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;
using Pug.Scheduling.WebApi.Models;

namespace Pug.Scheduling.Tests;

/// <summary>
/// The administration endpoints (<c>schedulingDomains/settings?domain=</c>, and
/// <c>schedulingDomains/exclusions?domain=&amp;jobType=</c>) over a TestServer host:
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

	// == Exclusions (issue #54) ==

	private string ExclusionsPath( string? jobType = null ) =>
		$"/{ApiBasePaths.SchedulingDomains}/exclusions?domain={Uri.EscapeDataString( _domain )}" +
		( jobType is null ? string.Empty : $"&jobType={Uri.EscapeDataString( jobType )}" );

	private void GrantExclusions( string domain )
	{
		foreach( string operation in new[]
				{
					AdministrationSecurityOperations.GetDomainExclusions, AdministrationSecurityOperations.AddDomainExclusion,
					AdministrationSecurityOperations.RemoveDomainExclusion
				} )
			_fixture.Authorizations.Grant( Administrator, operation, SecurityObjectTypes.SchedulingDomain, domain );
	}

	// PUT adds (an omitted job type meaning every job type), GET lists, DELETE removes; both writes
	// are idempotent.
	[Fact]
	public async Task ExclusionsArePutListedAndDeleted()
	{
		GrantExclusions( _domain );

		using HttpClient client = _fixture.CreateClient( Administrator );

		Assert.Equal( HttpStatusCode.OK, ( await client.PutAsync( ExclusionsPath(), null ) ).StatusCode );
		Assert.Equal( HttpStatusCode.OK, ( await client.PutAsync( ExclusionsPath( "report" ), null ) ).StatusCode );
		Assert.Equal( HttpStatusCode.OK, ( await client.PutAsync( ExclusionsPath( "report" ), null ) ).StatusCode );

		DomainExclusion[] exclusions =
			await SchedulingApiFixture.ReadAsync<DomainExclusion[]>( await client.GetAsync( ExclusionsPath() ) );

		Assert.Equal( new[] { null, "report" }, exclusions.Select( exclusion => exclusion.JobType ) );
		Assert.All( exclusions, exclusion => Assert.Equal( Administrator, exclusion.Added.Actor.Identifier ) );

		Assert.Equal( HttpStatusCode.OK, ( await client.DeleteAsync( ExclusionsPath() ) ).StatusCode );
		Assert.Equal( HttpStatusCode.OK, ( await client.DeleteAsync( ExclusionsPath() ) ).StatusCode );

		Assert.Equal(
				"report",
				Assert.Single( await SchedulingApiFixture.ReadAsync<DomainExclusion[]>( await client.GetAsync( ExclusionsPath() ) ) )
					.JobType );
	}

	// Without a domain, the listing holds only the domains the caller is granted.
	[Fact]
	public async Task TheListingWithoutADomainShowsOnlyGrantedDomains()
	{
		string other = $"{_domain}-other";

		GrantExclusions( _domain );
		_fixture.Authorizations.Grant(
				OtherUser, AdministrationSecurityOperations.AddDomainExclusion, SecurityObjectTypes.SchedulingDomain, other );

		using HttpClient client = _fixture.CreateClient( Administrator );
		using HttpClient otherClient = _fixture.CreateClient( OtherUser );

		Assert.Equal( HttpStatusCode.OK, ( await client.PutAsync( ExclusionsPath(), null ) ).StatusCode );
		Assert.Equal(
				HttpStatusCode.OK,
				( await otherClient.PutAsync(
						$"/{ApiBasePaths.SchedulingDomains}/exclusions?domain={Uri.EscapeDataString( other )}", null ) ).StatusCode );

		DomainExclusion[] listed = await SchedulingApiFixture.ReadAsync<DomainExclusion[]>(
				await client.GetAsync( $"/{ApiBasePaths.SchedulingDomains}/exclusions" ) );

		Assert.Contains( listed, exclusion => exclusion.Domain == _domain );
		Assert.DoesNotContain( listed, exclusion => exclusion.Domain == other );
	}

	// Without its grant, each route is a 403 and nothing changes; a missing or blank domain on a write,
	// or a blank job type, is a 400 naming it.
	[Fact]
	public async Task ExclusionRoutesAnswer403And400()
	{
		using HttpClient stranger = _fixture.CreateClient( OtherUser );

		Assert.Equal( HttpStatusCode.Forbidden, ( await stranger.GetAsync( ExclusionsPath() ) ).StatusCode );
		Assert.Equal( HttpStatusCode.Forbidden, ( await stranger.PutAsync( ExclusionsPath(), null ) ).StatusCode );
		Assert.Equal( HttpStatusCode.Forbidden, ( await stranger.DeleteAsync( ExclusionsPath() ) ).StatusCode );

		GrantExclusions( _domain );

		using HttpClient client = _fixture.CreateClient( Administrator );

		Assert.Empty( await SchedulingApiFixture.ReadAsync<DomainExclusion[]>( await client.GetAsync( ExclusionsPath() ) ) );

		foreach( string query in new[] { "", "?domain=", "?domain=%20" } )
		{
			string path = $"/{ApiBasePaths.SchedulingDomains}/exclusions{query}";

			HttpResponseMessage put = await client.PutAsync( path, null );
			HttpResponseMessage delete = await client.DeleteAsync( path );

			Assert.Equal( HttpStatusCode.BadRequest, put.StatusCode );
			Assert.Equal( HttpStatusCode.BadRequest, delete.StatusCode );
			Assert.Equal( "domain", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( put ) ).RequestArgument );
			Assert.Equal( "domain", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( delete ) ).RequestArgument );
		}

		HttpResponseMessage blankJobType = await client.PutAsync( ExclusionsPath( " " ), null );

		Assert.Equal( HttpStatusCode.BadRequest, blankJobType.StatusCode );
		Assert.Equal( "jobType", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( blankJobType ) ).RequestArgument );
	}

	// Only an omitted value means "every job type" or "every domain": an empty one is refused, never
	// widened, and nothing is stored.
	[Fact]
	public async Task AnEmptyJobTypeOrDomainIsABadRequestNotAnOmission()
	{
		GrantExclusions( _domain );

		using HttpClient client = _fixture.CreateClient( Administrator );

		HttpResponseMessage put = await client.PutAsync( ExclusionsPath( "" ), null );
		HttpResponseMessage delete = await client.DeleteAsync( ExclusionsPath( "" ) );
		HttpResponseMessage list = await client.GetAsync( $"/{ApiBasePaths.SchedulingDomains}/exclusions?domain=" );

		Assert.Equal( HttpStatusCode.BadRequest, put.StatusCode );
		Assert.Equal( "jobType", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( put ) ).RequestArgument );
		Assert.Equal( HttpStatusCode.BadRequest, delete.StatusCode );
		Assert.Equal( "jobType", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( delete ) ).RequestArgument );
		Assert.Equal( HttpStatusCode.BadRequest, list.StatusCode );
		Assert.Equal( "domain", ( await SchedulingApiFixture.ReadAsync<BadRequestResultInfo>( list ) ).RequestArgument );

		Assert.Empty( await SchedulingApiFixture.ReadAsync<DomainExclusion[]>( await client.GetAsync( ExclusionsPath() ) ) );
	}
}
