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
// release build, run with the SchemaRelease property, fails until every plan is in a SchemaRelease.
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
