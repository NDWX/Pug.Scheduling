using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.DependencyInjection;
using Pug.Scheduling.Services;
using Pug.Scheduling.Tests.Infrastructure;
using DapperData = Pug.Scheduling.Data.SQLite.DapperData;

namespace Pug.Scheduling.Tests;

// The scheduler host's DI for stage 3: the administration facade and the schema release check
// AddScheduling registers, and the opt-in retention AddScheduleRetention registers.
public class SchedulingRegistrationTests
{
	// Counts sweeps, and signals the first.
	private sealed class CountingRetention : IScheduleRetention
	{
		public TaskCompletionSource Swept { get; } = new( TaskCreationOptions.RunContinuationsAsynchronously );

		public int Sweeps { get; private set; }

		public Task RemoveExpiredAsync( CancellationToken cancellationToken = default )
		{
			Sweeps++;
			Swept.TrySetResult();

			return Task.CompletedTask;
		}
	}

	// What AddScheduling needs from the host. The store is never opened by these tests: none starts the
	// schema release check, the one hosted service that would read it.
	private static ServiceCollection HostServices()
	{
		ServiceCollection services = new();

		services.AddSingleton<ILoggerFactory>( NullLoggerFactory.Instance );
		services.AddSingleton( typeof(ILogger<>), typeof(Logger<>) );
		services.AddSingleton<IApplicationData<IDataSession>>( new DapperData( "Data Source=:memory:", SqliteFactory.Instance ) );
		services.AddSingleton<ISecurityManager>( SecurityManagerFactory.CreateAlwaysAuthorized() );

		return services;
	}

	[Fact]
	public void AddSchedulingRegistersTheAdministrationFacade()
	{
		ServiceCollection services = HostServices();

		services.AddScheduling( new SequentialIdGenerator( "schedule" ) );

		using ServiceProvider provider = services.BuildServiceProvider();

		Assert.IsType<SchedulingAdministration>( provider.GetRequiredService<ISchedulingAdministration>() );

		// Retention is opt-in: the one hosted service is the schema release check.
		Assert.Null( provider.GetService<IScheduleRetention>() );
		Assert.IsType<SchemaReleaseCheckService>( Assert.Single( provider.GetServices<IHostedService>() ) );
	}

	// The schema release check is registered once however often AddScheduling is called, as the host
	// would otherwise check the database twice.
	[Fact]
	public void AddSchedulingCalledTwiceRegistersOneSchemaReleaseCheck()
	{
		ServiceCollection services = HostServices();

		services.AddScheduling( new SequentialIdGenerator( "schedule" ) );
		services.AddScheduling( new SequentialIdGenerator( "schedule" ) );

		using ServiceProvider provider = services.BuildServiceProvider();

		Assert.IsType<SchemaReleaseCheckService>( Assert.Single( provider.GetServices<IHostedService>() ) );
	}

	// One hosted service however often it is added; it sweeps once at start-up, before any interval.
	[Fact]
	public async Task AddScheduleRetentionSweepsAtStartUp()
	{
		ServiceCollection services = HostServices();
		CountingRetention retention = new();

		// Registered first, so AddScheduleRetention keeps it (TryAdd) and the service calls it.
		services.AddSingleton<IScheduleRetention>( retention );

		services.AddScheduleRetention( new ScheduleRetentionOptions { Interval = TimeSpan.FromDays( 1 ) } );
		services.AddScheduleRetention();

		using ServiceProvider provider = services.BuildServiceProvider();

		IHostedService service = Assert.Single( provider.GetServices<IHostedService>() );

		await service.StartAsync( CancellationToken.None );

		// Bounded only so that a service that never sweeps fails rather than hangs.
		await retention.Swept.Task.WaitAsync( TimeSpan.FromSeconds( 10 ) );

		await service.StopAsync( CancellationToken.None );

		Assert.Equal( 1, retention.Sweeps );
	}

	[Fact]
	public void AddScheduleRetentionRegistersTheStoreRetention()
	{
		ServiceCollection services = HostServices();

		services.AddScheduleRetention();

		using ServiceProvider provider = services.BuildServiceProvider();

		Assert.IsType<ScheduleRetention>( provider.GetRequiredService<IScheduleRetention>() );
	}

	// The service constructed directly, as a host that wires its own hosted services would: it sweeps at
	// start-up and ends when the host stops.
	[Fact]
	public async Task AConstructedRetentionServiceSweepsAtStartUpAndStops()
	{
		CountingRetention retention = new();

		using ScheduleRetentionService service =
			new( retention, TimeSpan.FromDays( 1 ), NullLogger<ScheduleRetentionService>.Instance );

		await service.StartAsync( CancellationToken.None );

		// Bounded only so that a service that never sweeps fails rather than hangs.
		await retention.Swept.Task.WaitAsync( TimeSpan.FromSeconds( 10 ) );

		await service.StopAsync( CancellationToken.None );

		Assert.Equal( 1, retention.Sweeps );
		Assert.True( service.ExecuteTask!.IsCompleted );
	}

	[Fact]
	public void TheRetentionServiceRefusesInvalidArguments()
	{
		CountingRetention retention = new();
		ILogger<ScheduleRetentionService> logger = NullLogger<ScheduleRetentionService>.Instance;

		Assert.Throws<ArgumentNullException>( () => new ScheduleRetentionService( null!, TimeSpan.FromHours( 1 ), logger ) );
		Assert.Throws<ArgumentNullException>( () => new ScheduleRetentionService( retention, TimeSpan.FromHours( 1 ), null! ) );
		Assert.Throws<ArgumentOutOfRangeException>( () => new ScheduleRetentionService( retention, TimeSpan.Zero, logger ) );
		Assert.Throws<ArgumentOutOfRangeException>(
				() => new ScheduleRetentionService( retention, TimerBounds.Maximum + TimeSpan.FromMilliseconds( 1 ), logger ) );
	}

	[Theory]
	[InlineData( 0.5, 90, 1 )]
	[InlineData( 30, 0.5, 1 )]
	[InlineData( 30, 90, 0 )]
	public void RetentionOptionsOutsideTheirBoundsAreRefused( double retentionDays, double deletedDays, double intervalHours )
	{
		Assert.Throws<ArgumentException>(
				() => new ServiceCollection().AddScheduleRetention(
						new ScheduleRetentionOptions
						{
							RetentionPeriod = TimeSpan.FromDays( retentionDays ),
							DeletedScheduleRetentionPeriod = TimeSpan.FromDays( deletedDays ),
							Interval = TimeSpan.FromHours( intervalHours )
						} ) );
	}
}
