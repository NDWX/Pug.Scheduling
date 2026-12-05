using System.Collections.Generic;
using System.Threading.Tasks;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Abstractions
{
	// Administration of the scheduler's domains: their settings (DomainSettings), which bound what the
	// schedules of a domain may do, and their exclusions from shared claims (DomainExclusion). Separate from IScheduler, which manages schedules, because its
	// callers are a domain's operators rather than schedule owners. Every operation requires its
	// AdministrationSecurityOperations grant on SecurityObjectTypes.SchedulingDomain in the domain.
	public interface ISchedulingAdministration
	{
		// The domain's settings as stored: a setting the domain never set is null, which means the
		// default (DomainSettings.DefaultMaximumInstances, DefaultMaximumResumeOccurrences). A domain
		// that was never configured yields settings with every value null and no LastUpdate. A blank
		// domain is an ArgumentException (400).
		Task<DomainSettings> GetDomainSettingsAsync( string domain );

		// Replaces the domain's settings with settings (its Domain names the domain; its LastUpdate is
		// ignored and recorded anew); a null value restores that setting's default. Takes effect for the
		// next claim or resume of the domain's schedules. Lowering MaximumInstances stops no run in
		// progress. A blank domain, or a value outside its bounds (DomainSettings), is an
		// ArgumentException (400).
		Task SetDomainSettingsAsync( DomainSettings settings );

		// The exclusions of the domain's work from shared claims (DomainExclusion), each with OldestDue,
		// the due time of the oldest due PENDING occurrence it covers: excluded work that no dedicated
		// worker group claims is never claimed, and OldestDue shows how long it has waited. With a domain,
		// requires GET_DOMAIN_EXCLUSIONS in it. Without one (null), lists the exclusions of every domain
		// in which the caller holds that grant, and none of the others. A blank domain is an
		// ArgumentException (400).
		Task<IEnumerable<DomainExclusion>> GetDomainExclusionsAsync( string domain = null );

		// Excludes the domain's work of jobType (of every job type when jobType is null) from shared
		// claims, recording who added the exclusion and when. Idempotent: an exclusion that already exists
		// is kept as it was. An exclusion of every job type and one of a single job type are separate
		// exclusions. The job type need not be registered. Takes effect at the next claim. A blank domain,
		// or a jobType that is not null but blank, is an ArgumentException (400).
		Task AddDomainExclusionAsync( string domain, string jobType );

		// Removes the domain's exclusion of jobType (of every job type when jobType is null). Idempotent:
		// removing an exclusion that does not exist changes nothing. Removing the exclusion of every job
		// type leaves the exclusions of single job types, and the other way round. A blank domain, or a
		// jobType that is not null but blank, is an ArgumentException (400).
		Task RemoveDomainExclusionAsync( string domain, string jobType );
	}
}
