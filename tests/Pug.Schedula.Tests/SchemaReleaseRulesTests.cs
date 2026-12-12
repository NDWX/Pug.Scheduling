using Pug.Scheduling.Data.Dapper.SchemaValidation;

namespace Pug.Scheduling.Tests;

// The start-up check's rule, SchemaReleaseRules.Compare (issue #66): the database's recorded release
// against the package's releases, oldest first, the last being the one the package needs. No database.
public class SchemaReleaseRulesTests
{
	private static readonly string[] Releases = { "0.1.0", "0.2.0", "1.0.0" };

	private static readonly string[] NoRelease = Array.Empty<string>();

	[Fact]
	public void TheDatabaseAtThePackagesLastReleaseIsCurrent() =>
		Assert.Equal( SchemaReleaseComparison.Current, SchemaReleaseRules.Compare( Releases, "1.0.0" ) );

	[Theory]
	[InlineData( "0.1.0" )]
	[InlineData( "0.2.0" )]
	public void TheDatabaseAtAnEarlierReleaseIsBehind( string database ) =>
		Assert.Equal( SchemaReleaseComparison.Behind, SchemaReleaseRules.Compare( Releases, database ) );

	// No release recorded: the table is missing (never migrated) or holds no row.
	[Fact]
	public void TheDatabaseWithNoReleaseIsBehindAPackageWithOne() =>
		Assert.Equal( SchemaReleaseComparison.Behind, SchemaReleaseRules.Compare( Releases, null ) );

	[Theory]
	[InlineData( "1.1.0" )]
	[InlineData( "0.1.5" )]
	public void TheDatabaseAtAReleaseThePackageDoesNotKnowIsAhead( string database ) =>
		Assert.Equal( SchemaReleaseComparison.Ahead, SchemaReleaseRules.Compare( Releases, database ) );

	// Release names are compared exactly: a name that differs only in case is a release the package does
	// not know.
	[Fact]
	public void ReleaseNamesAreComparedOrdinally() =>
		Assert.Equal( SchemaReleaseComparison.Ahead, SchemaReleaseRules.Compare( new[] { "1.0.0-beta" }, "1.0.0-BETA" ) );

	// Before the package's first release there is nothing to check against.
	[Fact]
	public void BeforeThePackagesFirstReleaseADatabaseWithNoReleaseIsCurrent() =>
		Assert.Equal( SchemaReleaseComparison.Current, SchemaReleaseRules.Compare( NoRelease, null ) );

	[Fact]
	public void BeforeThePackagesFirstReleaseADatabaseWithAReleaseIsAhead() =>
		Assert.Equal( SchemaReleaseComparison.Ahead, SchemaReleaseRules.Compare( NoRelease, "0.1.0" ) );
}
