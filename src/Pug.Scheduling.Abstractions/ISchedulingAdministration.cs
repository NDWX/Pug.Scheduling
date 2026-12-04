using System.Threading.Tasks;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Abstractions
{
	// Administration of the scheduler's domains: their settings (DomainSettings), which bound what the
	// schedules of a domain may do. Separate from IScheduler, which manages schedules, because its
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
	}
}
