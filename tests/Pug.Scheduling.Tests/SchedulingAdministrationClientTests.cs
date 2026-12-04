using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Client;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

/// <summary>
/// Round-trips <see cref="ISchedulingAdministration"/> through its API client against the live
/// endpoint pipeline: the client behaves like the in-process facade, exceptions included.
/// </summary>
public class SchedulingAdministrationClientTests : IClassFixture<SchedulingApiFixture>
{
	private const string Administrator = "client-domain-administrator-1";
	private const string OtherUser = "client-other-1";

	private readonly SchedulingApiFixture _fixture;
	private readonly string _domain = $"tenant-{Guid.NewGuid():N}";

	public SchedulingAdministrationClientTests( SchedulingApiFixture fixture )
	{
		_fixture = fixture;

		_fixture.Authorizations.Grant(
				Administrator, AdministrationSecurityOperations.GetDomainSettings, SecurityObjectTypes.SchedulingDomain, _domain );
		_fixture.Authorizations.Grant(
				Administrator, AdministrationSecurityOperations.SetDomainSettings, SecurityObjectTypes.SchedulingDomain, _domain );
	}

	private ISchedulingAdministration Client( string user ) =>
		new SchedulingAdministrationClient( _fixture.CreateApiClient( user ) );

	[Fact]
	public async Task SettingsRoundTripAndNullRestoresTheDefault()
	{
		ISchedulingAdministration administration = Client( Administrator );

		Assert.Null( ( await administration.GetDomainSettingsAsync( _domain ) ).MaximumInstances );

		await administration.SetDomainSettingsAsync(
				new DomainSettings { Domain = _domain, MaximumInstances = 4, MaximumResumeOccurrences = 50 } );

		DomainSettings settings = await administration.GetDomainSettingsAsync( _domain );

		Assert.Equal( 4, settings.MaximumInstances );
		Assert.Equal( 50, settings.MaximumResumeOccurrences );
		Assert.Equal( Administrator, settings.LastUpdate.Actor.Identifier );
		Assert.Equal( DateTimeKind.Utc, settings.LastUpdate.Timestamp.Kind );

		await administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumResumeOccurrences = 50 } );

		Assert.Null( ( await administration.GetDomainSettingsAsync( _domain ) ).MaximumInstances );
	}

	// 400 comes back as the facade's ArgumentException, with its parameter.
	[Fact]
	public async Task ASettingOutsideItsBoundsIsAnArgumentException()
	{
		ArgumentException exception = await Assert.ThrowsAsync<ArgumentException>(
				() => Client( Administrator ).SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = 0 } ) );

		Assert.Equal( "settings", exception.ParamName );
	}

	// 403 comes back as NotAuthorized.
	[Fact]
	public async Task WithoutTheGrantTheClientThrowsNotAuthorized()
	{
		ISchedulingAdministration administration = Client( OtherUser );

		await Assert.ThrowsAsync<NotAuthorized>( () => administration.GetDomainSettingsAsync( _domain ) );
		await Assert.ThrowsAsync<NotAuthorized>(
				() => administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = 2 } ) );
	}

	// A blank domain is the server's 400, an ArgumentException naming the domain, as in-process.
	[Fact]
	public async Task ABlankDomainIsAnArgumentException()
	{
		Assert.Equal(
				"domain",
				( await Assert.ThrowsAsync<ArgumentException>( () => Client( Administrator ).GetDomainSettingsAsync( " " ) ) )
				.ParamName );
	}

	// A domain may hold any character, '/' and '..' included: it travels as a query value, intact.
	[Fact]
	public async Task ADomainWithASlashRoundTrips()
	{
		string domain = $"{_domain}/../a b";

		_fixture.Authorizations.Grant(
				Administrator, AdministrationSecurityOperations.GetDomainSettings, SecurityObjectTypes.SchedulingDomain, domain );
		_fixture.Authorizations.Grant(
				Administrator, AdministrationSecurityOperations.SetDomainSettings, SecurityObjectTypes.SchedulingDomain, domain );

		ISchedulingAdministration administration = Client( Administrator );

		await administration.SetDomainSettingsAsync( new DomainSettings { Domain = domain, MaximumInstances = 6 } );

		DomainSettings settings = await administration.GetDomainSettingsAsync( domain );

		Assert.Equal( domain, settings.Domain );
		Assert.Equal( 6, settings.MaximumInstances );
		Assert.Null( ( await administration.GetDomainSettingsAsync( _domain ) ).MaximumInstances );
	}

	// == Exclusions (issue #54) ==

	// Added, listed and removed through the client, a null job type meaning every job type; without the
	// grant, NotAuthorized; a blank job type, ArgumentException naming it.
	[Fact]
	public async Task ExclusionsRoundTrip()
	{
		foreach( string operation in new[]
				{
					AdministrationSecurityOperations.GetDomainExclusions, AdministrationSecurityOperations.AddDomainExclusion,
					AdministrationSecurityOperations.RemoveDomainExclusion
				} )
			_fixture.Authorizations.Grant( Administrator, operation, SecurityObjectTypes.SchedulingDomain, _domain );

		ISchedulingAdministration administration = Client( Administrator );

		await administration.AddDomainExclusionAsync( _domain, null );
		await administration.AddDomainExclusionAsync( _domain, "report/monthly" );

		DomainExclusion[] exclusions = ( await administration.GetDomainExclusionsAsync( _domain ) ).ToArray();

		Assert.Equal( new[] { null, "report/monthly" }, exclusions.Select( exclusion => exclusion.JobType ) );
		Assert.Contains( await administration.GetDomainExclusionsAsync(), exclusion => exclusion.Domain == _domain );

		await administration.RemoveDomainExclusionAsync( _domain, "report/monthly" );

		Assert.Null( Assert.Single( await administration.GetDomainExclusionsAsync( _domain ) ).JobType );

		await Assert.ThrowsAsync<NotAuthorized>( () => Client( OtherUser ).AddDomainExclusionAsync( _domain, null ) );
		await Assert.ThrowsAsync<NotAuthorized>( () => Client( OtherUser ).GetDomainExclusionsAsync( _domain ) );

		Assert.Equal(
				"jobType",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.RemoveDomainExclusionAsync( _domain, " " ) ) )
				.ParamName );

		// An empty value is refused as in-process, never sent as an omitted one ("every job type" or
		// "every domain"), and nothing changes.
		Assert.Equal(
				"jobType",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.AddDomainExclusionAsync( _domain, "" ) ) )
				.ParamName );
		Assert.Equal(
				"jobType",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.RemoveDomainExclusionAsync( _domain, "" ) ) )
				.ParamName );
		Assert.Equal(
				"domain",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.GetDomainExclusionsAsync( "" ) ) ).ParamName );

		Assert.Null( Assert.Single( await administration.GetDomainExclusionsAsync( _domain ) ).JobType );
	}
}
