using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling.Data.Dapper.SchemaValidation
{
	public static class IServiceCollectionExtensions
	{
		/// <summary>
		/// Opts the host into the start-up check of the schedule store's schema: registers
		/// <see cref="SchemaReleaseCheckService"/>, a hosted service that fails the host's start, before any
		/// hosted service starts, when the store's database is not at the schema release this host's provider
		/// package needs (behind or ahead of it) or cannot be read. Call it in a host that migrates its
		/// database with the schema this library provides (the provider's DbUp package, or the release's SQL
		/// file), and migrate before starting the host.
		/// <para>
		/// It needs a registered <see cref="IApplicationData{IDataSession}"/> whose sessions implement
		/// <see cref="IScheduleStoreSchemaSession"/>: a Pug.Scheduling Dapper store, the Postgres or SQLite
		/// <c>DapperData</c>. With any other store the host does not start. It also needs logging
		/// (<see cref="ILogger{TCategoryName}"/>, which a generic host registers). Calling it more than once
		/// registers the check once.
		/// </para>
		/// </summary>
		public static IServiceCollection AddScheduleStoreSchemaValidation( this IServiceCollection services )
		{
			ArgumentNullException.ThrowIfNull( services );

			// AddHostedService adds the service once, however often this is called: it adds a hosted service
			// only when none of the same implementation type is registered, a factory's type included.
			services.AddHostedService(
					provider => new SchemaReleaseCheckService(
							provider.GetRequiredService<IApplicationData<IDataSession>>(),
							provider.GetRequiredService<ILogger<SchemaReleaseCheckService>>()
						)
				);

			return services;
		}
	}
}
