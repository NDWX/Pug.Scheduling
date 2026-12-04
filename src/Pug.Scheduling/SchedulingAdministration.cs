using Pug.Application.Data;
using Pug.Application.Security;
using Pug.Scheduling.Abstractions;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// Administration facade over the schedule store: a domain's settings (DomainSettings) and its
	// exclusions from shared claims (DomainExclusion). Every operation requires its
	// AdministrationSecurityOperations grant on the domain (ResourceQualifiers.SchedulingDomain); there
	// is no owner rule, since a domain's settings and exclusions belong to its operators. Like
	// Scheduler, it requires a principal: the settings' LastUpdate and an exclusion's Added record it.
	// The security provider is never called inside a unit of work.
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

		// A domain (not blank) and a job type (null for every job type, otherwise not blank) naming an
		// exclusion. The job type is not checked against the registry: an exclusion may be added before
		// its job type is registered, or outlive it.
		private static void ValidateExclusion( string domain, string jobType )
		{
			if( string.IsNullOrWhiteSpace( domain ) )
				throw new ArgumentException( "Value cannot be null or whitespace.", nameof(domain) );

			if( jobType is not null && string.IsNullOrWhiteSpace( jobType ) )
				throw new ArgumentException( "Value cannot be whitespace; pass null for every job type.", nameof(jobType) );
		}

		public async Task<IEnumerable<DomainExclusion>> GetDomainExclusionsAsync( string domain = null )
		{
			if( domain is not null && string.IsNullOrWhiteSpace( domain ) )
				throw new ArgumentException( "Value cannot be whitespace; pass null for every domain.", nameof(domain) );

			// With a domain, the grant is checked before anything is read.
			if( domain is not null )
				await CheckAuthorizationAsync( AdministrationSecurityOperations.GetDomainExclusions,
												ResourceQualifiers.SchedulingDomain( domain ) )
					.ConfigureAwait( false );

			// OldestDue is judged at the scheduling clock's time, read in the same read unit.
			List<DomainExclusion> exclusions =
				( await ApplicationDataProvider.ReadAsync(
							async ( session, context ) =>
								await session.GetDomainExclusionsAsync(
												context.domain, await context.clock.GetUtcNowAsync( session ).ConfigureAwait( false ) )
											.ConfigureAwait( false ),
							context: new { domain, clock = Clock }
						).ConfigureAwait( false ) ).ToList();

			if( domain is not null )
				return exclusions;

			// Without a domain, every domain's exclusions were read, and only the domains the caller holds
			// the grant in are kept. Each domain is checked once, after the read unit ended.
			List<DomainExclusion> granted = new();

			foreach( IGrouping<string, DomainExclusion> ofDomain in exclusions.GroupBy( exclusion => exclusion.Domain ) )
			{
				if( await IsAuthorizedAsync( AdministrationSecurityOperations.GetDomainExclusions,
											ResourceQualifiers.SchedulingDomain( ofDomain.Key ) )
						.ConfigureAwait( false ) )
					granted.AddRange( ofDomain );
			}

			return granted;
		}

		public async Task AddDomainExclusionAsync( string domain, string jobType )
		{
			ValidateExclusion( domain, jobType );

			await CheckAuthorizationAsync( AdministrationSecurityOperations.AddDomainExclusion,
											ResourceQualifiers.SchedulingDomain( domain ) )
				.ConfigureAwait( false );

			// One insert that keeps an existing exclusion as it was (its Added included), so the unit
			// decides nothing on what is stored and needs no lock. The claims read the exclusions in their
			// units, so it takes effect at the next claim.
			await ApplicationDataProvider.WriteAsync(
						async ( session, context ) =>
						{
							DateTime now = await Clock.GetUtcNowAsync( session ).ConfigureAwait( false );

							await session.InsertDomainExclusionAsync(
											new DomainExclusion
											{
												Domain = context.domain, JobType = context.jobType, Added = CreateActionContext( now )
											} )
										.ConfigureAwait( false );
						},
						context: new { domain, jobType }
					).ConfigureAwait( false );
		}

		public async Task RemoveDomainExclusionAsync( string domain, string jobType )
		{
			ValidateExclusion( domain, jobType );

			await CheckAuthorizationAsync( AdministrationSecurityOperations.RemoveDomainExclusion,
											ResourceQualifiers.SchedulingDomain( domain ) )
				.ConfigureAwait( false );

			// One delete by the exclusion's key; removing one that does not exist changes nothing.
			await ApplicationDataProvider.WriteAsync(
						( session, context ) => session.DeleteDomainExclusionAsync( context.domain, context.jobType ),
						context: new { domain, jobType }
					).ConfigureAwait( false );
		}
	}
}
