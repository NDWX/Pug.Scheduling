using Pug.Scheduling.Models;

namespace Pug.Scheduling.Tests;

// DomainSettingsRules: the defaults and the bounds of a domain's settings. Pure functions, no store.
public class DomainSettingsRulesTests
{
	// A domain never configured, or a setting left null, takes the defaults (3 instances, 1,000 resume
	// occurrences); a given value is kept.
	[Fact]
	public void NullSettingsTakeTheDefaults()
	{
		DomainSettings none = DomainSettingsRules.Effective( null!, "tenant-1" );

		Assert.Equal( "tenant-1", none.Domain );
		Assert.Equal( 3, none.MaximumInstances );
		Assert.Equal( 1000, none.MaximumResumeOccurrences );

		DomainSettings partial = DomainSettingsRules.Effective(
				new DomainSettings { Domain = "tenant-1", MaximumInstances = 7 }, "tenant-1" );

		Assert.Equal( 7, partial.MaximumInstances );
		Assert.Equal( DomainSettings.DefaultMaximumResumeOccurrences, partial.MaximumResumeOccurrences );
	}

	[Theory]
	[InlineData( 1, 1 )]
	[InlineData( 100, 100000 )]
	[InlineData( null, null )]
	public void SettingsWithinTheirBoundsAreValid( int? maximumInstances, int? maximumResumeOccurrences )
	{
		DomainSettingsRules.Validate(
				new DomainSettings
				{
					Domain = "tenant-1", MaximumInstances = maximumInstances, MaximumResumeOccurrences = maximumResumeOccurrences
				} );
	}

	[Theory]
	[InlineData( "tenant-1", 0, null )]
	[InlineData( "tenant-1", 101, null )]
	[InlineData( "tenant-1", null, 0 )]
	[InlineData( "tenant-1", null, 100001 )]
	[InlineData( " ", null, null )]
	public void SettingsOutsideTheirBoundsAreRefused( string domain, int? maximumInstances, int? maximumResumeOccurrences )
	{
		Assert.Equal(
				"settings",
				Assert.Throws<ArgumentException>(
						() => DomainSettingsRules.Validate(
								new DomainSettings
								{
									Domain = domain, MaximumInstances = maximumInstances,
									MaximumResumeOccurrences = maximumResumeOccurrences
								} ) ).ParamName );
	}
}
