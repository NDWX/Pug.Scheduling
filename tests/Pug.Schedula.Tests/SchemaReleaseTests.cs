using System.Reflection;
using Pug.Scheduling.Data.Schema;
using static Pug.Scheduling.Tests.SchemaManifestTests;
using PostgresSchema = Pug.Scheduling.Data.Postgres.ScheduleStoreSchema;
using SqliteSchema = Pug.Scheduling.Data.SQLite.ScheduleStoreSchema;

namespace Pug.Scheduling.Tests;

// A fact that runs only in a release build, `dotnet test -p:SchemaRelease=true`, and is skipped
// otherwise. xUnit 2 has no skip decided while a test runs, so the attribute decides when it is
// constructed, from the SchemaRelease assembly metadata the test project writes from the MSBuild
// property of the same name.
public sealed class SchemaReleaseFactAttribute : FactAttribute
{
	public SchemaReleaseFactAttribute()
	{
		if( !IsReleaseBuild )
			Skip = "Runs only in a release build: dotnet test -p:SchemaRelease=true.";
	}

	internal static bool IsReleaseBuild =>
		string.Equals( typeof( SchemaReleaseFactAttribute ).Assembly
															.GetCustomAttributes<AssemblyMetadataAttribute>()
															.FirstOrDefault( metadata => metadata.Key == "SchemaRelease" )?.Value,
						"true", StringComparison.OrdinalIgnoreCase );
}

// A release ships no unreleased schema plan (issue #66): plans may stay unreleased on a branch, but the
// release build, run with the SchemaRelease property, fails until every plan is in a SchemaRelease. Nor
// does it ship a schema release named after a version newer than its packages (issue #69).
public class SchemaReleaseTests
{
	[SchemaReleaseFact]
	public void NoSchemaPlanIsUnreleased()
	{
		string? unreleased = UnreleasedPlans( new[] { PostgresSchema.Manifest, SqliteSchema.Manifest } );

		Assert.True( unreleased is null, unreleased );
	}

	// The release build's message, naming each store's unreleased plans, or null when there are none.
	private static string? UnreleasedPlans( IEnumerable<SchemaManifest> manifests )
	{
		string[] stores = manifests.Where( manifest => manifest.Unreleased.Count > 0 )
									.Select( manifest => $"the {manifest.Store}: {string.Join( ", ", manifest.Unreleased.Select( plan => plan.Name ) )}" )
									.ToArray();

		return stores.Length == 0
			? null
			: $"Unreleased schema plans: {string.Join( "; ", stores )}; assign them to a SchemaRelease named after the " +
			  "package version before releasing.";
	}

	// A release build ships no schema release named after a version newer than the package (issue #69):
	// in a 0.1.0 package, a release named 0.2.0 is a mistyped name, and a database it migrated would
	// record a release that no package of that version ships. Each provider is compared with its own
	// assembly's informational version, which is the version the build gave the assembly and its package
	// (build/build.ps1 builds and packs at one version).
	[SchemaReleaseFact]
	public void NoSchemaReleaseIsNewerThanThePackageVersion()
	{
		string? newer = ReleasesNewerThanTheirPackage( new[]
		{
			( PostgresSchema.Manifest, PackageVersion( typeof( PostgresSchema ) ) ),
			( SqliteSchema.Manifest, PackageVersion( typeof( SqliteSchema ) ) )
		} );

		Assert.True( newer is null, newer );
	}

	// The informational version the build compiled into a type's assembly: the package version, followed
	// by "+<commit>" when Source Link adds the commit.
	private static string PackageVersion( Type type ) =>
		type.Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ??
		throw new InvalidOperationException( $"{type.Assembly.GetName().Name} has no informational version." );

	// The release build's message, naming each store whose newest schema release is newer than its
	// package version, or null when there is none. A store with no release has nothing to compare.
	private static string? ReleasesNewerThanTheirPackage( IEnumerable<(SchemaManifest Manifest, string PackageVersion)> stores )
	{
		string[] newer = stores.Where( store => store.Manifest.CurrentRelease is not null &&
												IsNewerThan( store.Manifest.CurrentRelease, store.PackageVersion ) )
								.Select( store => $"the {store.Manifest.Store}'s release {store.Manifest.CurrentRelease} is newer than its package " +
												$"version {store.PackageVersion.Split( '+' )[ 0 ]}" )
								.ToArray();

		return newer.Length == 0
			? null
			: $"{string.Join( "; ", newer )}. A schema release is named after the package version that ships it: correct the " +
			  "release's name in ScheduleStoreSchema.cs (docs/schema-steps.md, Releasing).";
	}

	// Whether the schema release's version is newer than the package version, comparing their X.Y.Z
	// numerically (0.10.0 is newer than 0.9.0) and ignoring the pre-release label and build metadata of
	// either, so a release named 0.1.0 is not newer than the package 0.1.0-dev.202612110600+<commit>.
	internal static bool IsNewerThan( string release, string packageVersion ) => CoreVersion( release ) > CoreVersion( packageVersion );

	// X.Y.Z of a semantic version: the part before any '-' (pre-release label) or '+' (build metadata).
	private static Version CoreVersion( string version )
	{
		int end = version.IndexOfAny( new[] { '-', '+' } );
		string core = end < 0 ? version : version[ ..end ];

		// System.Version also accepts X.Y and W.X.Y.Z, which no package or release version takes.
		if( !Version.TryParse( core, out Version? parsed ) || parsed.Build < 0 || parsed.Revision >= 0 )
			throw new ArgumentException( $"'{version}' is not a version of the form X.Y.Z.", nameof( version ) );

		return parsed;
	}

	// The comparison is proved here on every run, since the release-build test is skipped outside one.
	[Theory]
	[InlineData( "0.2.0", "0.1.0", true )]
	[InlineData( "0.1.0", "0.1.0", false )]
	[InlineData( "0.1.0", "0.2.0", false )]
	[InlineData( "0.10.0", "0.9.0", true )]
	[InlineData( "0.9.0", "0.10.0", false )]
	[InlineData( "1.0.0", "0.99.99", true )]
	[InlineData( "0.1.1", "0.1.0", true )]
	[InlineData( "0.1.0", "0.1.0-dev.202612110600", false )]
	[InlineData( "0.1.0", "0.1.0-pre.202612110600+0123abc", false )]
	[InlineData( "0.1.0-beta.1", "0.1.0", false )]
	[InlineData( "0.2.0-beta.1", "0.1.0-preview.7", true )]
	[InlineData( "0.1.0", "0.1.0+0123abc", false )]
	public void AReleaseIsNewerOnlyWhenItsXyzIs( string release, string packageVersion, bool newer )
	{
		Assert.Equal( newer, IsNewerThan( release, packageVersion ) );
	}

	[Theory]
	[InlineData( "0.1" )]
	[InlineData( "0.1.0.0" )]
	[InlineData( "v0.1.0" )]
	[InlineData( "" )]
	public void AVersionThatIsNotXyzIsRefused( string version )
	{
		Assert.Throws<ArgumentException>( () => IsNewerThan( version, "0.1.0" ) );
		Assert.Throws<ArgumentException>( () => IsNewerThan( "0.1.0", version ) );
	}

	[Fact]
	public void TheReleasesNewerThanTheirPackageAreNamedPerStore()
	{
		SchemaManifest released = Build( Resources( "a/x" ),
										new[] { new SchemaRelease( "0.2.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
										Array.Empty<SchemaPlan>() );
		SchemaManifest none = Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } );

		Assert.Null( ReleasesNewerThanTheirPackage( new[] { ( released, "0.2.0+0123abc" ), ( released, "0.3.0" ), ( none, "0.1.0" ) } ) );
		Assert.Equal( "the test store's release 0.2.0 is newer than its package version 0.1.0-dev.1. A schema release is named after " +
					"the package version that ships it: correct the release's name in ScheduleStoreSchema.cs (docs/schema-steps.md, " +
					"Releasing).",
					ReleasesNewerThanTheirPackage( new[] { ( released, "0.2.0" ), ( released, "0.1.0-dev.1+0123abc" ) } ) );
	}

	// The message is proved here on every run, since the release-build test is skipped outside one.
	[Fact]
	public void TheUnreleasedPlansAreNamedPerStore()
	{
		SchemaManifest released = Build( Resources( "a/x" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
										Array.Empty<SchemaPlan>() );
		SchemaManifest unreleased = Build( Resources( "a/x", "b/y" ), Array.Empty<SchemaRelease>(),
											new[] { Plan( "a", Array.Empty<string>(), "x" ), Plan( "b", Array.Empty<string>(), "y" ) } );

		Assert.Null( UnreleasedPlans( new[] { released } ) );
		Assert.Equal( "Unreleased schema plans: the test store: a, b; assign them to a SchemaRelease named after the package version " +
					"before releasing.",
					UnreleasedPlans( new[] { released, unreleased } ) );
	}
}
