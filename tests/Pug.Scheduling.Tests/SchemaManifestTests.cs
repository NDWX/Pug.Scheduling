using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Npgsql;
using Pug.Application.Data;
using Pug.Scheduling.Data.Schema;
using PostgresSchema = Pug.Scheduling.Data.Postgres.ScheduleStoreSchema;
using SqliteSchema = Pug.Scheduling.Data.SQLite.ScheduleStoreSchema;

namespace Pug.Scheduling.Tests;

// The schema manifests (issue #66): each provider's ScheduleStoreSchema, the steps' embedded SQL, the
// manifest's validation and the release marker steps it generates. No database: the SQL is checked as
// text, and the test databases of the store-backed suites run it.
public class SchemaManifestTests
{
	// Every step of today's schema, in the order it runs, on both providers.
	private static readonly string[] ExpectedIdentities =
	{
		"schedule-store/schedule-table",
		"schedule-store/occurrence-table",
		"schedule-store/run-table",
		"schedule-store/domain-settings-table",
		"domain-exclusions/domain-exclusion-table",
		"schema-release/schema-release-table"
	};

	public static TheoryData<string> Providers => new() { "Postgres", "SQLite" };

	internal static SchemaManifest Manifest( string provider ) =>
		provider == "Postgres" ? PostgresSchema.Manifest : SqliteSchema.Manifest;

	internal static Assembly ProviderAssembly( string provider ) =>
		provider == "Postgres" ? typeof( PostgresSchema ).Assembly : typeof( SqliteSchema ).Assembly;

	internal static ISchemaReleaseMarker ReleaseMarker( string provider ) =>
		provider == "Postgres" ? new PostgresSchema.ReleaseMarker() : new SqliteSchema.ReleaseMarker();

	[Theory]
	[MemberData( nameof( Providers ) )]
	public void TheManifestListsTodaysStepsAsUnreleasedPlans( string provider )
	{
		SchemaManifest manifest = Manifest( provider );

		Assert.Empty( manifest.Releases );
		Assert.Null( manifest.CurrentRelease );
		Assert.Equal( new[] { "schedule-store", "domain-exclusions", "schema-release" },
					manifest.Unreleased.Select( plan => plan.Name ) );
		Assert.Equal( ExpectedIdentities, manifest.Steps.Select( step => step.Identity ) );
	}

	[Fact]
	public void BothProvidersListTheSamePlansStepsAndRequirements()
	{
		static IEnumerable<string> Shape( SchemaManifest manifest ) =>
			manifest.Unreleased.Select( plan => $"{plan.Name} <- [{string.Join( ",", plan.Requires )}]: {string.Join( ",", plan.Steps )}" );

		Assert.Equal( Shape( PostgresSchema.Manifest ), Shape( SqliteSchema.Manifest ) );
		Assert.Equal( new[] { "schedule-store" }, PostgresSchema.Manifest.Unreleased[ 1 ].Requires );
	}

	// The resources' logical names use forward slashes whatever the build's operating system, and the
	// assembly embeds no schema resource the manifest does not list.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void TheEmbeddedResourcesAreExactlyTheStepsFiles( string provider )
	{
		string[] expected = ExpectedIdentities
							.SelectMany( identity => new[] { "deploy", "verify", "rollback" }
														.Select( kind => $"Schema/{identity}.{kind}.sql" ) )
							.Order( StringComparer.Ordinal )
							.ToArray();

		string[] embedded = ProviderAssembly( provider ).GetManifestResourceNames()
														.Where( name => name.StartsWith( "Schema", StringComparison.Ordinal ) )
														.Order( StringComparer.Ordinal )
														.ToArray();

		Assert.Equal( expected, embedded );
	}

	[Theory]
	[MemberData( nameof( Providers ) )]
	public void AStepsScriptIsItsDeployThenItsVerify( string provider )
	{
		foreach( SchemaStep step in Manifest( provider ).Steps )
		{
			Assert.Equal( step.Deploy + "\n\n" + step.Verify, step.Script );
			Assert.False( string.IsNullOrWhiteSpace( step.Verify ), $"{step.Identity} has no verify SQL." );
			Assert.False( string.IsNullOrWhiteSpace( step.Rollback ), $"{step.Identity} has no rollback SQL." );
			Assert.DoesNotContain( "\r", step.Script + step.Rollback );
		}
	}

	// The rules every step's SQL keeps: no "$word$" token, which DbUp would read as a variable; on
	// SQLite no line holding only ";", which DbUp's SQLite executor would split the script at; and the
	// stage-1 index ixOccurrenceOldestDue, folded away before the first release, appears nowhere.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void TheStepsSqlKeepsTheRulesOfASchemaStep( string provider )
	{
		foreach( SchemaStep step in Manifest( provider ).Steps )
			foreach( string sql in new[] { step.Deploy, step.Verify, step.Rollback } )
			{
				Assert.DoesNotMatch( new Regex( @"\$\w+\$" ), sql );
				Assert.DoesNotContain( "ixOccurrenceOldestDue", sql, StringComparison.OrdinalIgnoreCase );

				if( provider == "SQLite" )
					Assert.DoesNotMatch( new Regex( @"^\s*;\s*$", RegexOptions.Multiline ), sql );
			}
	}

	// On SQLite, Microsoft.Data.Sqlite's ExecuteNonQuery discards the errors of every statement after the
	// first one that returns columns (see the SQLite ScheduleStoreSchema). So a step's deploy starts no
	// statement with a row-returning keyword, and its verify is a single statement: one semicolon, at
	// its end. (The SQL holds no semicolon inside a literal.)
	[Fact]
	public void OnSqliteAVerifyIsOneStatementAndADeployReturnsNoRows()
	{
		Regex rowReturning = new( @"(?:^|;)\s*(?:select|with|values|pragma)\b", RegexOptions.IgnoreCase );

		foreach( SchemaStep step in SqliteSchema.Manifest.Steps )
		{
			Assert.DoesNotMatch( rowReturning, step.Deploy );
			Assert.Equal( 1, step.Verify.Count( character => character == ';' ) );
			Assert.EndsWith( ";", step.Verify.TrimEnd() );
		}
	}

	// Each rollback drops the table its deploy created; the store-backed suites run every deploy and
	// verify on both providers.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void EachRollbackDropsWhatItsDeployCreated( string provider )
	{
		foreach( SchemaStep step in Manifest( provider ).Steps )
		{
			string table = Regex.Match( step.Deploy, @"^create table (\w+)\(" ).Groups[ 1 ].Value;

			Assert.NotEqual( string.Empty, table );
			Assert.Equal( $"drop table {table};\n", step.Rollback );
		}
	}

	// GetSchemaUpgradeScripts() is the store's public API: one version, numbered 1, while every plan is
	// unreleased, with each step's identity, script and rollback in manifest order.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void GetSchemaUpgradeScriptsListsTheStepsInManifestOrder( string provider )
	{
		IApplicationData<Data.Abstractions.IDataSession> data = provider == "Postgres"
			? new Data.Postgres.DapperData( "Host=unused", NpgsqlFactory.Instance )
			: new Data.SQLite.DapperData( "Data Source=unused", SqliteFactory.Instance );

		SchemaUpgradeScript[] scripts = data.GetSchemaUpgradeScripts().ToArray();
		SchemaStep[] steps = Manifest( provider ).Steps.ToArray();

		Assert.Equal( ExpectedIdentities, scripts.Select( script => script.UpgradeScript.Name ) );
		Assert.All( scripts, script => Assert.Equal( 1, script.SchemaVersion ) );
		Assert.Equal( steps.Select( step => step.Script ), scripts.Select( script => script.UpgradeScript.Script ) );
		Assert.Equal( steps.Select( step => step.Rollback ), scripts.Select( script => script.UpgradeScript.RollbackScript ) );
	}

	// --- Manifests built from in-memory resources, through the manifest's internal seam (the lock
	// and render tests build theirs with these helpers too) ---

	// The marker of the manifests whose release markers no test reads.
	internal static readonly ISchemaReleaseMarker AnyMarker = new SqliteSchema.ReleaseMarker();

	// The three resources of each named step ("plan/step"), each holding its own name as SQL.
	internal static Dictionary<string, string> Resources( params string[] steps ) =>
		steps.SelectMany( step => new[] { "deploy", "verify", "rollback" }
										.Select( kind => $"Schema/{step}.{kind}.sql" ) )
			.ToDictionary( name => name, name => $"-- {name}\n" );

	internal static SchemaManifest Build( Dictionary<string, string> resources, SchemaRelease[] releases,
										SchemaPlan[] unreleased, ISchemaReleaseMarker? marker = null ) =>
		new( name => resources.GetValueOrDefault( name ), "test store", releases, unreleased, marker ?? AnyMarker );

	internal static SchemaPlan Plan( string name, string[] requires, params string[] steps ) => new( name, requires, steps );

	// The provider assembly's resources, with the test's own resources (extra) beside them: the source of
	// a manifest that releases today's plans and adds steps of the test's.
	internal static Func<string, string?> ProviderResources( string provider, IReadOnlyDictionary<string, string> extra )
	{
		Assembly assembly = ProviderAssembly( provider );

		return name =>
		{
			if( extra.TryGetValue( name, out string? sql ) )
				return sql;

			using Stream? stream = assembly.GetManifestResourceStream( name );

			if( stream is null )
				return null;

			using StreamReader reader = new( stream );

			return reader.ReadToEnd();
		};
	}

	private static string Problems( Action build ) =>
		Assert.Throws<InvalidOperationException>( build ).Message;

	[Fact]
	public void AManifestFromValidResourcesLoads()
	{
		SchemaManifest manifest = Build( Resources( "a/x", "a/y", "b/z" ), Array.Empty<SchemaRelease>(),
										new[] { Plan( "a", Array.Empty<string>(), "x", "y" ), Plan( "b", new[] { "a" }, "z" ) } );

		Assert.Equal( new[] { "a/x", "a/y", "b/z" }, manifest.Steps.Select( step => step.Identity ) );
		Assert.Equal( "-- Schema/a/x.deploy.sql\n\n\n-- Schema/a/x.verify.sql\n", manifest.Steps[ 0 ].Script );
		Assert.Equal( "-- Schema/a/x.rollback.sql\n", manifest.Steps[ 0 ].Rollback );
	}

	[Fact]
	public void TheResourcesLineEndingsAreNormalized()
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources[ "Schema/a/x.deploy.sql" ] = "create table t( c integer );\r\ncreate index ix on t( c );\r\n";

		SchemaManifest manifest = Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } );

		Assert.Equal( "create table t( c integer );\ncreate index ix on t( c );\n", manifest.Steps[ 0 ].Deploy );
	}

	[Fact]
	public void ADuplicateStepIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", Array.Empty<string>(), "x", "x" ) } ) );

		Assert.Contains( "Step 'a/x' appears more than once.", problems );
	}

	[Fact]
	public void ADuplicatePlanIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", Array.Empty<string>(), "x" ), Plan( "a", Array.Empty<string>(), "x" ) } ) );

		Assert.Contains( "Plan 'a' appears more than once.", problems );
	}

	[Fact]
	public void AMissingDependencyIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "nowhere" }, "x" ) } ) );

		Assert.Contains( "Plan 'a' requires 'nowhere', which is not in the manifest.", problems );
	}

	[Fact]
	public void ADependencyListedLaterIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "b" }, "x" ), Plan( "b", Array.Empty<string>(), "y" ) } ) );

		Assert.Contains( "Plan 'a' requires 'b', which comes after it", problems );
	}

	[Fact]
	public void ARequirementOnItselfIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "a" }, "x" ) } ) );

		Assert.Contains( "Plan 'a' requires itself.", problems );
	}

	[Theory]
	[InlineData( "deploy" )]
	[InlineData( "verify" )]
	[InlineData( "rollback" )]
	public void AMissingResourceIsRefused( string kind )
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources.Remove( $"Schema/a/x.{kind}.sql" );

		string problems = Problems( () => Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) );

		Assert.Contains( $"Step 'a/x' has no embedded resource 'Schema/a/x.{kind}.sql'.", problems );
	}

	[Fact]
	public void AnEmptyDeployIsRefused()
	{
		Dictionary<string, string> resources = Resources( "a/x" );
		resources[ "Schema/a/x.deploy.sql" ] = " \n";

		string problems = Problems( () => Build( resources, Array.Empty<SchemaRelease>(), new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) );

		Assert.Contains( "Step 'a/x' has an empty deploy script.", problems );
	}

	[Fact]
	public void AReleasedPlanRequiringAnUnreleasedOneIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ),
												new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", new[] { "b" }, "x" ) } ) },
												new[] { Plan( "b", Array.Empty<string>(), "y" ) } ) );

		Assert.Contains( "Released plan 'a' requires the unreleased plan 'b'.", problems );
	}

	[Theory]
	[InlineData( "Plan" )]
	[InlineData( "plan_one" )]
	[InlineData( "-plan" )]
	[InlineData( "plan-" )]
	[InlineData( "1plan" )]
	public void ANameNotInKebabCaseIsRefused( string name )
	{
		string problems = Problems( () => Build( Resources( $"{name}/x", $"a/{name}" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( name, Array.Empty<string>(), "x" ), Plan( "a", Array.Empty<string>(), name ) } ) );

		Assert.Contains( $"Plan '{name}' is not named in kebab-case.", problems );
		Assert.Contains( $"Step 'a/{name}' is not named in kebab-case.", problems );
	}

	[Fact]
	public void ADuplicateReleaseIsRefused()
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ),
												new[]
												{
													new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
													new SchemaRelease( "0.1.0", new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
												},
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( "Release '0.1.0' appears more than once.", problems );
	}

	[Fact]
	public void AReleaseWithoutPlansIsRefused()
	{
		string problems = Problems( () => Build( Resources(), new[] { new SchemaRelease( "0.1.0", Array.Empty<SchemaPlan>() ) },
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( "Release '0.1.0' has no plan.", problems );
	}

	[Theory]
	[InlineData( "v1" )]
	[InlineData( "0.1" )]
	[InlineData( "01.0.0" )]
	[InlineData( "0.1.0+build" )]
	[InlineData( "0.1.0'" )]
	public void AReleaseNotNamedAfterAPackageVersionIsRefused( string release )
	{
		string problems = Problems( () => Build( Resources( "a/x" ),
												new[] { new SchemaRelease( release, new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( $"Release '{release}' is not named after a package version", problems );
	}

	[Fact]
	public void EveryProblemIsReportedAtOnce()
	{
		string problems = Problems( () => Build( Resources( "a/x" ), Array.Empty<SchemaRelease>(),
												new[] { Plan( "a", new[] { "nowhere" }, "x", "missing" ) } ) );

		Assert.Contains( "'nowhere', which is not in the manifest", problems );
		Assert.Contains( "Step 'a/missing' has no embedded resource", problems );
	}

	// Releases: each closes with its generated marker step, "<release>/schema-release", whose SQL is the
	// provider's; the unreleased plans come after every release.
	[Theory]
	[MemberData( nameof( Providers ) )]
	public void EachReleaseClosesWithItsMarkerStep( string provider )
	{
		SchemaManifest manifest = Build( Resources( "a/x", "b/y", "c/z" ),
										new[]
										{
											new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
											new SchemaRelease( "0.2.0-beta.1", new[] { Plan( "b", new[] { "a" }, "y" ) } )
										},
										new[] { Plan( "c", new[] { "b" }, "z" ) },
										ReleaseMarker( provider ) );

		Assert.Equal( new[] { "a/x", "0.1.0/schema-release", "b/y", "0.2.0-beta.1/schema-release", "c/z" },
					manifest.Steps.Select( step => step.Identity ) );
		Assert.Equal( "0.2.0-beta.1", manifest.CurrentRelease );

		SchemaStep first = manifest.Steps[ 1 ];
		SchemaStep second = manifest.Steps[ 3 ];

		Assert.Equal( "insert into schedulingSchema( identifier, release ) values ( 1, '0.1.0' );", first.Deploy );
		Assert.Equal( "delete from schedulingSchema where identifier = 1;", first.Rollback );
		Assert.Equal( "update schedulingSchema set release = '0.2.0-beta.1' where identifier = 1;", second.Deploy );
		Assert.Equal( "update schedulingSchema set release = '0.1.0' where identifier = 1;", second.Rollback );

		Assert.Equal(
				provider == "Postgres"
					? "do $$ begin if ( select release from schedulingSchema ) is distinct from '0.1.0' then " +
					  "raise exception 'schedulingSchema.release is not 0.1.0'; end if; end $$;"
					: "select json( case when ( select release from schedulingSchema ) = '0.1.0' then '1' " +
					  "else 'schedulingSchema.release is not 0.1.0' end );",
				first.Verify );
		Assert.Equal( first.Deploy + "\n\n" + first.Verify, first.Script );
	}

	// Each release is a schema version numbered by its position, and the unreleased plans the next.
	[Fact]
	public void EachReleaseIsASchemaVersionAndTheUnreleasedPlansTheNext()
	{
		SchemaManifest manifest = Build( Resources( "a/x", "b/y", "c/z" ),
										new[]
										{
											new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
											new SchemaRelease( "0.2.0", new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
										},
										new[] { Plan( "c", Array.Empty<string>(), "z" ) } );

		SchemaVersion[] versions = manifest.ToSchemaVersions().ToArray();

		Assert.Equal( new[] { 1, 2, 3 }, versions.Select( version => version.Number ) );
		Assert.Equal( new[] { "a/x", "0.1.0/schema-release" }, versions[ 0 ].UpgradeScripts.Select( script => script.Name ) );
		Assert.Equal( new[] { "b/y", "0.2.0/schema-release" }, versions[ 1 ].UpgradeScripts.Select( script => script.Name ) );
		Assert.Equal( new[] { "c/z" }, versions[ 2 ].UpgradeScripts.Select( script => script.Name ) );
	}

	[Fact]
	public void WithoutUnreleasedPlansTheLastReleaseIsTheLastVersion()
	{
		SchemaManifest manifest = Build( Resources( "a/x" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
										Array.Empty<SchemaPlan>() );

		Assert.Equal( new[] { 1 }, manifest.ToSchemaVersions().Select( version => version.Number ) );
	}
}
