using Pug.Scheduling.Models;

namespace Pug.Scheduling
{
	// The rules of a domain's settings (DomainSettings): their bounds, and the values that apply when a
	// setting was never given. Pure functions, used by the administration facade (Validate), the claim
	// (the instance limit) and resume (the cap).
	internal static class DomainSettingsRules
	{
		// The settings that apply to the domain: each null setting, or every setting when the domain was
		// never configured (settings null), replaced by its default (DomainSettings.Default…).
		public static DomainSettings Effective( DomainSettings settings, string domain ) =>
			new()
			{
				Domain = settings?.Domain ?? domain,
				MaximumInstances = settings?.MaximumInstances ?? DomainSettings.DefaultMaximumInstances,
				MaximumResumeOccurrences = settings?.MaximumResumeOccurrences ?? DomainSettings.DefaultMaximumResumeOccurrences,
				LastUpdate = settings?.LastUpdate
			};

		// Throws ArgumentException (parameter settings) for a blank domain or a setting outside its
		// bounds: MaximumInstances from 1 to DomainSettings.MaximumInstancesBound, MaximumResumeOccurrences
		// from 1 to DomainSettings.MaximumResumeOccurrencesBound. A null setting is valid: it means the
		// default.
		public static void Validate( DomainSettings settings )
		{
			if( settings is null )
				throw new ArgumentNullException( nameof(settings) );

			if( string.IsNullOrWhiteSpace( settings.Domain ) )
				throw new ArgumentException( "The domain is required.", nameof(settings) );

			if( settings.MaximumInstances is < 1 or > DomainSettings.MaximumInstancesBound )
				throw new ArgumentException(
						$"{nameof(DomainSettings.MaximumInstances)} must be from 1 to {DomainSettings.MaximumInstancesBound}.",
						nameof(settings) );

			if( settings.MaximumResumeOccurrences is < 1 or > DomainSettings.MaximumResumeOccurrencesBound )
				throw new ArgumentException(
						$"{nameof(DomainSettings.MaximumResumeOccurrences)} must be from 1 to " +
						$"{DomainSettings.MaximumResumeOccurrencesBound}.",
						nameof(settings) );
		}
	}
}
