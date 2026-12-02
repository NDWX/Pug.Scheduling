using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// Administration facade over the schedule store: a domain's settings (DomainSettings). Every
	// operation requires its AdministrationSecurityOperations grant on the domain
	// (ResourceQualifiers.SchedulingDomain); there is no owner rule, since a domain's settings belong to
	// its operators. Like Scheduler, it requires a principal: the settings' LastUpdate records it.
	public class SchedulingAdministration : SchedulerBase, ISchedulingAdministration
	{
		public SchedulingAdministration( IApplicationData<IDataSession> applicationDataProvider,
										ISecurityManager securityManager,
										ISchedulingClock clock )
			: base( applicationDataProvider, securityManager, clock )
		{
		}

		public async Task<DomainSettings> GetDomainSettingsAsync( string domain )
		{
			if( string.IsNullOrWhiteSpace( domain ) )
				throw new ArgumentException( "Value cannot be null or whitespace.", nameof(domain) );

			await CheckAuthorizationAsync( AdministrationSecurityOperations.GetDomainSettings,
											ResourceQualifiers.SchedulingDomain( domain ) )
				.ConfigureAwait( false );

			// As stored; a domain never configured has every setting null (the defaults).
			return await ApplicationDataProvider.ReadAsync(
							( session, context ) => session.GetDomainSettingsAsync( context ),
							context: domain
						).ConfigureAwait( false ) ??
					new DomainSettings { Domain = domain };
		}

		public async Task SetDomainSettingsAsync( DomainSettings settings )
		{
			DomainSettingsRules.Validate( settings );

			await CheckAuthorizationAsync( AdministrationSecurityOperations.SetDomainSettings,
											ResourceQualifiers.SchedulingDomain( settings.Domain ) )
				.ConfigureAwait( false );

			// One upsert, which decides nothing on what is stored: the new settings replace the old
			// whatever they were, so the unit needs no lock. The claims and resumes that read the
			// settings take the committed value from then on.
			await ApplicationDataProvider.WriteAsync(
						async ( session, context ) =>
						{
							DateTime now = await Clock.GetUtcNowAsync( session ).ConfigureAwait( false );

							await session.SetDomainSettingsAsync(
											context with { LastUpdate = CreateActionContext( now ) } )
										.ConfigureAwait( false );
						},
						context: settings
					).ConfigureAwait( false );
		}
	}
}
