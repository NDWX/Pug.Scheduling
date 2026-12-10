using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling.Services
{
	// The start-up check of the schedule store's schema (issue #66): it fails the host's start when the
	// database's schema release is not the one this host's package needs (SchemaReleaseRules): when the
	// database is behind the package (not migrated yet), ahead of it (migrated by a newer host), or cannot
	// be read at all. It only reads: migrating is the host's to do, before it starts, with the provider's
	// migration package or the release's SQL file. AddScheduling (in Pug.Scheduling.DependencyInjection)
	// registers it; a host that wires its own hosted services may construct it itself.
	//
	// The check runs in StartingAsync, not StartAsync: the host calls the StartingAsync of every
	// IHostedLifecycleService before the StartAsync of any hosted service, and abandons its start when one
	// throws. So no hosted service starts against a schema the host cannot use, not even one registered
	// before AddScheduling (a worker group, retention), and an ASP.NET Core host, whose server starts in a
	// hosted service's StartAsync, never serves a request.
	public sealed class SchemaReleaseCheckService : IHostedLifecycleService
	{
		private readonly IApplicationData<IDataSession> _applicationData;
		private readonly ILogger<SchemaReleaseCheckService> _logger;

		public SchemaReleaseCheckService( IApplicationData<IDataSession> applicationData,
										ILogger<SchemaReleaseCheckService> logger )
		{
			ArgumentNullException.ThrowIfNull( applicationData );
			ArgumentNullException.ThrowIfNull( logger );

			_applicationData = applicationData;
			_logger = logger;
		}

		public async Task StartingAsync( CancellationToken cancellationToken )
		{
			IReadOnlyList<string> releases;
			string database;

			// One read unit; the unit needs no context. Any failure to read, an unreachable database first of
			// all, fails the start too: a host that cannot read the release cannot use the store either.
			try
			{
				( releases, database ) = await _applicationData.ReadAsync(
												async ( session, _ ) =>
													( session.SchemaReleases,
													await session.GetSchemaReleaseAsync().ConfigureAwait( false ) ),
												context: (object)null
											).ConfigureAwait( false );
			}
			catch( Exception exception )
			{
				throw new InvalidOperationException(
						"The schema release of the scheduling database could not be checked, so the host does not start: " +
						$"reading it failed ({exception.Message}). Make sure the host can reach the database with its " +
						"connection string.",
						exception );
			}

			// The release the package needs: the last of its releases, or none before its first release.
			string required = releases.Count == 0 ? null : releases[ releases.Count - 1 ];

			switch( SchemaReleaseRules.Compare( releases, database ) )
			{
				case SchemaReleaseComparison.Behind:
					throw new InvalidOperationException(
							( database is null
								? "The scheduling database records no schema release: it was never migrated, or only with " +
								"schema plans that no release has shipped. This host needs"
								: $"The scheduling database is at schema release {database}, but this host needs" ) +
							$" release {required}. Migrate the database to release {required} (with MigrateSchedulingSchema " +
							"from the provider's DbUp package, or with the release's SQL file) before starting the host." );

				case SchemaReleaseComparison.Ahead:
					throw new InvalidOperationException(
							$"The scheduling database is at schema release {database}, which this host's package does not know " +
							( required is null ? "(it has no release yet)" : $"(its latest release is {required})" ) +
							": a newer host migrated it. Upgrade this host's Pug.Scheduling packages before starting it." );

				default:
					if( required is null )
						_logger.LogInformation(
								"The scheduling schema release is not checked: this host's package has no release yet." );
					else
						_logger.LogInformation( "Scheduling schema release {Release} confirmed.", required );

					break;
			}
		}

		public Task StartAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StartedAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StoppingAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StopAsync( CancellationToken cancellationToken ) => Task.CompletedTask;

		public Task StoppedAsync( CancellationToken cancellationToken ) => Task.CompletedTask;
	}
}
