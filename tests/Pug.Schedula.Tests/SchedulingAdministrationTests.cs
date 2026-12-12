using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;
using Pug.Scheduling.Tests.Infrastructure;

namespace Pug.Scheduling.Tests;

// The administration facade's domain settings and exclusions against a real schedule store of each
// provider: the defaults of a domain never configured, the upsert, validation and the grant; the
// exclusions' idempotent add and remove, their oldest due work, and their grants. Each test works in a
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

	// == Exclusions (issue #54) ==

	// Inserts a PENDING occurrence of the domain directly (no schedule row: the listing reads the
	// occurrence table alone), due at dueAt.
	private Task InsertPendingAsync( string jobType, DateTime dueAt ) =>
		_scheduleDatabase.ApplicationData.WriteAsync(
				( session, occurrence ) => session.InsertOccurrenceAsync( occurrence ),
				new OccurrenceInfo
				{
					Identifier = $"occurrence-{Guid.NewGuid():N}",
					Schedule = $"schedule-{Guid.NewGuid():N}",
					Domain = _domain,
					JobType = jobType,
					ScheduledFor = dueAt,
					DueAt = dueAt,
					Trigger = RunTriggers.Schedule,
					Status = OccurrenceStatuses.Pending,
					Created = dueAt
				} );

	// Adding is idempotent (the first add's record is kept); an exclusion of every job type and one of a
	// single job type are separate; removal is by that key, and idempotent too.
	[Fact]
	public async Task ExclusionsAreAddedOnceAndRemovedByTheirKey()
	{
		SchedulingAdministration administration = CreateAdministration();
		DateTime firstAdded = _clock.GetUtcNow().UtcDateTime;

		await administration.AddDomainExclusionAsync( _domain, null );
		await administration.AddDomainExclusionAsync( _domain, "report" );

		_clock.Advance( TimeSpan.FromMinutes( 1 ) );

		await administration.AddDomainExclusionAsync( _domain, null );
		await administration.AddDomainExclusionAsync( _domain, "report" );

		DomainExclusion[] exclusions = ( await administration.GetDomainExclusionsAsync( _domain ) ).ToArray();

		Assert.Equal( new[] { null, "report" }, exclusions.Select( exclusion => exclusion.JobType ) );
		Assert.All( exclusions, exclusion => Assert.Equal( _domain, exclusion.Domain ) );
		Assert.All( exclusions, exclusion => Assert.Equal( Administrator, exclusion.Added.Actor.Identifier ) );
		Assert.All( exclusions, exclusion => Assert.Equal( firstAdded, exclusion.Added.Timestamp ) );

		await administration.RemoveDomainExclusionAsync( _domain, "report" );
		await administration.RemoveDomainExclusionAsync( _domain, "report" );

		Assert.Null( Assert.Single( await administration.GetDomainExclusionsAsync( _domain ) ).JobType );

		await administration.RemoveDomainExclusionAsync( _domain, null );

		Assert.Empty( await administration.GetDomainExclusionsAsync( _domain ) );
	}

	// OldestDue: the oldest due PENDING occurrence each exclusion covers, by its job type (any, for an
	// exclusion of every job type); work not yet due is not counted.
	[Fact]
	public async Task EachExclusionShowsItsOldestDueWork()
	{
		SchedulingAdministration administration = CreateAdministration();
		DateTime now = _clock.GetUtcNow().UtcDateTime;

		await InsertPendingAsync( "report", now.AddMinutes( -5 ) );
		await InsertPendingAsync( "report", now.AddMinutes( -1 ) );
		await InsertPendingAsync( "email", now.AddMinutes( -10 ) );
		await InsertPendingAsync( "export", now.AddMinutes( 10 ) );

		foreach( string? jobType in new[] { null, "report", "export", "archive" } )
			await administration.AddDomainExclusionAsync( _domain, jobType! );

		Dictionary<string, DateTime?> oldestDue = ( await administration.GetDomainExclusionsAsync( _domain ) )
			.ToDictionary( exclusion => exclusion.JobType ?? "(every)", exclusion => exclusion.OldestDue );

		Assert.Equal( now.AddMinutes( -10 ), oldestDue["(every)"] );
		Assert.Equal( now.AddMinutes( -5 ), oldestDue["report"] );
		Assert.Null( oldestDue["export"] );
		Assert.Null( oldestDue["archive"] );
		Assert.Equal( DateTimeKind.Utc, oldestDue["(every)"]!.Value.Kind );
	}

	// Without a domain, the listing holds the exclusions of the domains the caller is granted, and none
	// of the others; with one, the grant is required. Adding and removing need their own grants, and
	// change nothing without them.
	[Fact]
	public async Task ExclusionsNeedTheirGrants()
	{
		string other = $"{_domain}-other";

		await CreateAdministration().AddDomainExclusionAsync( _domain, null );
		await CreateAdministration().AddDomainExclusionAsync( other, "report" );

		SchedulingAdministration listingOwnDomain = CreateAdministration(
				SecurityManagerFactory.CreateContextual(
						() => Administrator,
						( _, operation, resource ) => operation == AdministrationSecurityOperations.GetDomainExclusions &&
													resource.Type == SecurityObjectTypes.SchedulingDomain &&
													resource.Domain == _domain ) );

		DomainExclusion[] listed = ( await listingOwnDomain.GetDomainExclusionsAsync() ).ToArray();

		Assert.Contains( listed, exclusion => exclusion.Domain == _domain );
		Assert.DoesNotContain( listed, exclusion => exclusion.Domain == other );

		await Assert.ThrowsAsync<NotAuthorized>( () => listingOwnDomain.GetDomainExclusionsAsync( other ) );
		await Assert.ThrowsAsync<NotAuthorized>( () => listingOwnDomain.AddDomainExclusionAsync( _domain, "email" ) );
		await Assert.ThrowsAsync<NotAuthorized>( () => listingOwnDomain.RemoveDomainExclusionAsync( _domain, null ) );

		Assert.Null( Assert.Single( await CreateAdministration().GetDomainExclusionsAsync( _domain ) ).JobType );
	}

	[Fact]
	public async Task ABlankDomainOrJobTypeIsRefused()
	{
		SchedulingAdministration administration = CreateAdministration();

		Assert.Equal(
				"domain",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.AddDomainExclusionAsync( " ", null ) ) )
				.ParamName );
		Assert.Equal(
				"jobType",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.AddDomainExclusionAsync( _domain, " " ) ) )
				.ParamName );
		Assert.Equal(
				"jobType",
				( await Assert.ThrowsAsync<ArgumentException>( () => administration.RemoveDomainExclusionAsync( _domain, "" ) ) )
				.ParamName );
		await Assert.ThrowsAsync<ArgumentException>( () => administration.GetDomainExclusionsAsync( " " ) );

		Assert.Empty( await administration.GetDomainExclusionsAsync( _domain ) );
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
