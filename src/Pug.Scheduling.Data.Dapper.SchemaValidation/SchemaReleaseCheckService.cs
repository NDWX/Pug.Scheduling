using System.Data.Common;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Pug.Application.Data;
using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling.Data.Dapper.SchemaValidation
{
	// The start-up check of the schedule store's schema (issue #66): it fails the host's start when the
	// database's schema release is not the one this host's package needs (SchemaReleaseRules): when the
	// database is behind the package (not migrated yet), ahead of it (migrated by a newer host), or cannot
	// be read at all. It only reads: migrating is the host's to do, before it starts, with a migration tool
	// (such as the provider's DbUp package) or the release's SQL file. It is opt-in, for hosts that use the
	// schema this library provides: AddScheduleStoreSchemaValidation registers it, and a host that wires
	// its own hosted services may construct it itself. It reads the release through the registered store's
	// sessions as IScheduleStoreSchemaSession, which only the Pug.Scheduling Dapper stores implement; a
	// store whose sessions do not fails the start, since the check has nothing to validate there.
	//
	// The check runs in StartingAsync, not StartAsync: the host calls the StartingAsync of every
	// IHostedLifecycleService before the StartAsync of any hosted service, and abandons its start when one
	// throws. So no hosted service starts against a schema the host cannot use, not even one registered
	// before AddScheduleStoreSchemaValidation (a worker group, retention), and an ASP.NET Core host, whose
	// server starts in a hosted service's StartAsync, never serves a request.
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
			string? foreignSession;
			IReadOnlyList<string> releases;
			string? database;

			// One read unit; the unit needs no context. Any failure to read, an unreachable database first of
			// all, fails the start too: a host that cannot read the release cannot use the store either.
			try
			{
				( foreignSession, releases, database ) =
					await _applicationData.ReadAsync<object?, ( string? ForeignSession, IReadOnlyList<string> Releases, string? Database )>(
											async ( session, _ ) =>
											{
												// A session that does not implement the interface is only named here, not
												// refused: the refusal is thrown after the unit, outside this try, so its
												// message is not taken for a failure to read.
												if( session is not IScheduleStoreSchemaSession schemaSession )
													return ( session.GetType().FullName, Array.Empty<string>(), null );

												return ( null, schemaSession.SchemaReleases,
														await schemaSession.GetSchemaReleaseAsync().ConfigureAwait( false ) );
											},
											context: null
										).ConfigureAwait( false );
			}
			catch( Exception exception )
			{
				// The advice follows the cause. Pug.Application.Data throws UnableToConnect when the session's
				// connection does not open, and a provider marks a broken connection or a timeout as a
				// transient DbException (Npgsql does); anything else reached the database and was refused or
				// failed there: a missing grant, or a schedulingSchema table of another shape.
				bool unreachable = exception is UnableToConnect or DbException { IsTransient: true };

				throw new InvalidOperationException(
						"The schema release of the scheduling database could not be checked, so the host does not start: " +
						$"reading it failed ({exception.Message}). " +
						( unreachable
							? "Make sure the host can reach the database with its connection string."
							: "Check that the database user may read the schedulingSchema table, and that the database holds " +
							  "the schema of a Pug.Scheduling Dapper store, which this check validates." ),
						exception );
			}

			if( foreignSession is not null )
				throw new InvalidOperationException(
						"The registered schedule store does not provide the schema this check validates, so the host does not " +
						$"start: its sessions ({foreignSession}) do not implement IScheduleStoreSchemaSession. Remove " +
						"AddScheduleStoreSchemaValidation from the host's services, or register a Pug.Scheduling Dapper store " +
						"(the Postgres or SQLite DapperData)." );

			// The release the package needs: the last of its releases, or none before its first release.
			string? required = releases.Count == 0 ? null : releases[ releases.Count - 1 ];

			switch( SchemaReleaseRules.Compare( releases, database ) )
			{
				case SchemaReleaseComparison.Behind:
					throw new InvalidOperationException(
							( database is null
								? "The scheduling database records no schema release: it was never migrated, or only with " +
								"schema plans that no release has shipped. This host needs"
								: $"The scheduling database is at schema release {database}, but this host needs" ) +
							$" release {required}. Migrate the database to release {required} (with your migration tool, " +
							"such as MigrateSchedulingSchema from the provider's DbUp package, or the release's SQL file) " +
							"before starting the host." );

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
