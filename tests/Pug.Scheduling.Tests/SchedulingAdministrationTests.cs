using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

// The administration facade's domain settings against a real schedule store of each provider: the
// defaults of a domain never configured, the upsert, validation and the grant. Each test works in a
// domain of its own (the database is shared by the class).
public abstract class SchedulingAdministrationTests<TScheduleDatabase>
	where TScheduleDatabase : class, IScheduleDatabaseFixture
{
	private const string Administrator = "administrator-1";

	private readonly string _domain = $"tenant-{Guid.NewGuid():N}";
	private readonly TScheduleDatabase _scheduleDatabase;

	// Whole milliseconds: Postgres keeps microseconds, so stored times then compare exactly.
	private readonly ManualTimeProvider _clock = new( DateTime.UnixEpoch.AddMilliseconds(
			Math.Floor( ( DateTime.UtcNow - DateTime.UnixEpoch ).TotalMilliseconds ) ) );

	protected SchedulingAdministrationTests( TScheduleDatabase scheduleDatabase )
	{
		_scheduleDatabase = scheduleDatabase;
	}

	private SchedulingAdministration CreateAdministration( ISecurityManager? securityManager = null ) =>
		new( _scheduleDatabase.ApplicationData, securityManager ?? SecurityManagerFactory.CreateAlwaysAuthorized( Administrator ),
			new TimeProviderClock( _clock ) );

	[Fact]
	public async Task ADomainNeverConfiguredHasEverySettingNull()
	{
		DomainSettings settings = await CreateAdministration().GetDomainSettingsAsync( _domain );

		Assert.Equal( new DomainSettings { Domain = _domain }, settings );

		// The store itself has no row for it.
		Assert.Null(
				await _scheduleDatabase.ApplicationData.ReadAsync(
						( session, domain ) => session.GetDomainSettingsAsync( domain ), _domain ) );
	}

	// The first write inserts the row, a later one replaces it (a null restoring the default), and each
	// records who set it, when.
	[Fact]
	public async Task SettingsAreUpsertedWithTheirLastUpdate()
	{
		SchedulingAdministration administration = CreateAdministration();

		await administration.SetDomainSettingsAsync(
				new DomainSettings { Domain = _domain, MaximumInstances = 5, MaximumResumeOccurrences = 30 } );

		DomainSettings first = await administration.GetDomainSettingsAsync( _domain );

		Assert.Equal( 5, first.MaximumInstances );
		Assert.Equal( 30, first.MaximumResumeOccurrences );
		Assert.Equal( Administrator, first.LastUpdate.Actor.Identifier );
		Assert.Equal( _clock.GetUtcNow().UtcDateTime, first.LastUpdate.Timestamp );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		await administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = 7 } );

		DomainSettings second = await administration.GetDomainSettingsAsync( _domain );

		Assert.Equal( 7, second.MaximumInstances );
		Assert.Null( second.MaximumResumeOccurrences );
		Assert.Equal( _clock.GetUtcNow().UtcDateTime, second.LastUpdate.Timestamp );
		Assert.Equal( DateTimeKind.Utc, second.LastUpdate.Timestamp.Kind );
	}

	// One domain's settings are its own.
	[Fact]
	public async Task SettingsBelongToTheirDomain()
	{
		SchedulingAdministration administration = CreateAdministration();

		await administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = 9 } );

		Assert.Null( ( await administration.GetDomainSettingsAsync( $"{_domain}-other" ) ).MaximumInstances );
	}

	[Fact]
	public async Task ASettingOutsideItsBoundsIsRefusedAndNothingIsStored()
	{
		SchedulingAdministration administration = CreateAdministration();

		await Assert.ThrowsAsync<ArgumentException>(
				() => administration.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = 101 } ) );
		await Assert.ThrowsAsync<ArgumentException>( () => administration.GetDomainSettingsAsync( " " ) );

		Assert.Null( ( await administration.GetDomainSettingsAsync( _domain ) ).LastUpdate );
	}

	// No owner rule: without the grant, both operations are refused, and nothing is stored.
	[Fact]
	public async Task WithoutTheGrantBothOperationsAreRefused()
	{
		SchedulingAdministration denied = CreateAdministration( SecurityManagerFactory.CreateAlwaysDenied( Administrator ) );

		await Assert.ThrowsAsync<NotAuthorized>( () => denied.GetDomainSettingsAsync( _domain ) );
		await Assert.ThrowsAsync<NotAuthorized>(
				() => denied.SetDomainSettingsAsync( new DomainSettings { Domain = _domain, MaximumInstances = 2 } ) );

		Assert.Null( ( await CreateAdministration().GetDomainSettingsAsync( _domain ) ).LastUpdate );
	}
}

public sealed class SqliteSchedulingAdministrationTests
	: SchedulingAdministrationTests<SqliteScheduleDatabaseFixture>, IClassFixture<SqliteScheduleDatabaseFixture>
{
	public SqliteSchedulingAdministrationTests( SqliteScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}
}

[Trait( "Category", "Postgres" )]
public sealed class PostgresSchedulingAdministrationTests
	: SchedulingAdministrationTests<PostgresScheduleDatabaseFixture>, IClassFixture<PostgresScheduleDatabaseFixture>
{
	public PostgresSchedulingAdministrationTests( PostgresScheduleDatabaseFixture scheduleDatabase ) : base( scheduleDatabase )
	{
	}
}
