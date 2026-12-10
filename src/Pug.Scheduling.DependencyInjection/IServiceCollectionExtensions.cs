using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Services;

namespace Pug.Scheduling.DependencyInjection
{
	public static class IServiceCollectionExtensions
	{
		/// <summary>
		/// Registers the scheduling management facade (<see cref="IScheduler"/>), the administration
		/// facade (<see cref="ISchedulingAdministration"/>: domain settings) and the execution
		/// coordinator (<see cref="IExecutionCoordinator"/>). The host is expected to have
		/// already registered <see cref="IApplicationData{IDataSession}"/> for the schedule store
		/// (a concrete provider such as the Postgres or SQLite <c>DapperData</c>; execution leases
		/// live on its occurrence rows), <see cref="ISecurityManager"/>, and logging
		/// (<see cref="ILogger{TCategoryName}"/>, e.g. via <c>AddLogging()</c>).
		/// <para>
		/// The facades read the time from <see cref="ISchedulingClock"/>, registered here as
		/// <see cref="DatabaseClock"/> unless the host registers its own, before or after this call:
		/// for example a <see cref="TimeProviderClock"/> for tests or a single-host deployment. A
		/// registered <see cref="TimeProvider"/> alone does not change the facades' clock: several
		/// coordinator hosts judging leases by their own clocks would let clock skew put back live
		/// claims.
		/// </para>
		/// <para>
		/// It also registers <see cref="SchemaReleaseCheckService"/>, a hosted service that fails the host's
		/// start, before any hosted service starts, when the store's database is not at the schema release
		/// this host's provider package needs (behind or ahead of it) or cannot be read. Migrate the database
		/// before starting the host.
		/// </para>
		/// </summary>
		public static IServiceCollection AddScheduling( this IServiceCollection serviceCollection,
														IdentifierGenerator identifierGenerator,
														SchedulerOptions options = null,
														ExecutionCoordinatorOptions coordinatorOptions = null )
		{
			if( identifierGenerator == null ) throw new ArgumentNullException( nameof(identifierGenerator) );

			JobTypeRegistrations registrations = GetOrAddRegistrations( serviceCollection );

			// TryAdd, so a clock the host registered first is kept; one registered later is the one
			// resolved, as the last registration of a service is.
			serviceCollection.TryAddSingleton<ISchedulingClock, DatabaseClock>();

			serviceCollection.TryAddSingleton<IJobTypeRegistry>(
					provider => new JobTypeRegistry( registrations, provider )
				);

			serviceCollection.TryAddSingleton<IScheduler>(
					provider => new Scheduler(
							identifierGenerator,
							provider.GetRequiredService<IApplicationData<IDataSession>>(),
							provider.GetRequiredService<ISecurityManager>(),
							provider.GetRequiredService<IJobTypeRegistry>(),
							options ?? new SchedulerOptions(),
							provider.GetRequiredService<ISchedulingClock>()
						)
				);

			serviceCollection.TryAddSingleton<ISchedulingAdministration>(
					provider => new SchedulingAdministration(
							provider.GetRequiredService<IApplicationData<IDataSession>>(),
							provider.GetRequiredService<ISecurityManager>(),
							provider.GetRequiredService<ISchedulingClock>()
						)
				);

			serviceCollection.TryAddSingleton<IExecutionCoordinator>(
					provider => new ExecutionCoordinator(
							identifierGenerator,
							provider.GetRequiredService<IApplicationData<IDataSession>>(),
							provider.GetRequiredService<ISecurityManager>(),
							coordinatorOptions ?? new ExecutionCoordinatorOptions(),
							provider.GetRequiredService<ISchedulingClock>(),
							provider.GetRequiredService<ILogger<ExecutionCoordinator>>()
						)
				);

			// AddHostedService adds the service once, however often this is called: it adds a hosted service
			// only when none of the same implementation type is registered, a factory's type included.
			serviceCollection.AddHostedService(
					provider => new SchemaReleaseCheckService(
							provider.GetRequiredService<IApplicationData<IDataSession>>(),
							provider.GetRequiredService<ILogger<SchemaReleaseCheckService>>()
						)
				);

			return serviceCollection;
		}

		/// <summary>
		/// Opts the host into retention of the schedule store: registers <see cref="IScheduleRetention"/>
		/// (<see cref="ScheduleRetention"/>) and a hosted service that calls
		/// <see cref="IScheduleRetention.RemoveExpiredAsync"/> once at start-up and then every
		/// <see cref="ScheduleRetentionOptions.Interval"/> after a sweep ends, until the host stops.
		/// Without it nothing is ever removed. A host that wants its own trigger instead resolves
		/// <see cref="IScheduleRetention"/> (or constructs <see cref="ScheduleRetention"/>) and calls it
		/// itself. Needs what <see cref="AddScheduling"/> needs (the store, the clock it registers,
		/// logging). Several hosts sharing a store may each run it. Throws
		/// <see cref="ArgumentException"/> for options outside their bounds
		/// (<see cref="ScheduleRetentionOptions.Validate"/>).
		/// </summary>
		public static IServiceCollection AddScheduleRetention( this IServiceCollection serviceCollection,
																ScheduleRetentionOptions options = null )
		{
			options ??= new ScheduleRetentionOptions();
			options.Validate();

			serviceCollection.TryAddSingleton<ISchedulingClock, DatabaseClock>();

			serviceCollection.TryAddSingleton<IScheduleRetention>(
					provider => new ScheduleRetention(
							provider.GetRequiredService<IApplicationData<IDataSession>>(),
							options,
							provider.GetRequiredService<ISchedulingClock>(),
							provider.GetRequiredService<ILogger<ScheduleRetention>>()
						)
				);

			// AddHostedService adds the service once, however often this is called.
			serviceCollection.AddHostedService(
					provider => new ScheduleRetentionService(
							provider.GetRequiredService<IScheduleRetention>(),
							options.Interval,
							provider.GetRequiredService<ILogger<ScheduleRetentionService>>()
						)
				);

			return serviceCollection;
		}

		/// <summary>
		/// Registers a payload validator for the job type and declares the job type schedulable.
		/// </summary>
		public static IServiceCollection AddJobPayloadValidator<TValidator>( this IServiceCollection serviceCollection,
																			string jobType )
			where TValidator : class, IJobPayloadValidator
		{
			ValidateJobType( jobType );

			GetOrAddRegistrations( serviceCollection ).JobTypes.Add( jobType );

			serviceCollection.AddKeyedSingleton<IJobPayloadValidator, TValidator>( jobType );

			return serviceCollection;
		}

		/// <summary>
		/// Declares a job type schedulable without registering a local handler — for deployments
		/// where this host only accepts schedules, e.g. because jobs execute in separate worker hosts, or
		/// to pair with a handler registered through Pug.Scheduling.Worker.DependencyInjection.
		/// </summary>
		public static IServiceCollection AddSchedulableJobType( this IServiceCollection serviceCollection,
																string jobType )
		{
			ValidateJobType( jobType );

			GetOrAddRegistrations( serviceCollection ).JobTypes.Add( jobType );

			return serviceCollection;
		}

		private static void ValidateJobType( string jobType )
		{
			if( string.IsNullOrWhiteSpace( jobType ) )
				throw new ArgumentException( "Value cannot be null or whitespace.", nameof(jobType) );
		}

		private static JobTypeRegistrations GetOrAddRegistrations( IServiceCollection serviceCollection )
		{
			ServiceDescriptor existing = serviceCollection.FirstOrDefault(
					descriptor => descriptor.ServiceType == typeof(JobTypeRegistrations) &&
								descriptor.ImplementationInstance is not null );

			if( existing?.ImplementationInstance is JobTypeRegistrations registrations )
				return registrations;

			JobTypeRegistrations created = new();

			serviceCollection.AddSingleton( created );

			return created;
		}
	}
}
