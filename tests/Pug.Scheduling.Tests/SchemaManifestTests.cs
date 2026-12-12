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

	// The manifests the rule tests check, per provider: the provider's own manifest, and a manifest that
	// releases today's plans as 0.1.0 (schedule-store, domain-exclusions) and 0.2.0 (schema-release) with
	// the provider's real release marker, so the generated marker steps, the first release's insert and a
	// later release's update, keep the rules before the first release ships.
	public static TheoryData<string, bool> ProvidersWithAndWithoutReleases => new()
	{
		{ "Postgres", false }, { "Postgres", true }, { "SQLite", false }, { "SQLite", true }
	};

	internal static SchemaManifest RuleManifest( string provider, bool released )
	{
		SchemaManifest manifest = Manifest( provider );

		if( !released )
			return manifest;

		return new SchemaManifest( ProviderResources( provider, new Dictionary<string, string>() ), "test store",
									new[]
									{
										new SchemaRelease( "0.1.0", manifest.Unreleased.Take( 2 ).ToArray() ),
										new SchemaRelease( "0.2.0", manifest.Unreleased.Skip( 2 ).ToArray() )
									},
									Array.Empty<SchemaPlan>(), ReleaseMarker( provider ) );
	}

	[Fact]
	public void TheReleasedRuleManifestHoldsBothKindsOfMarker()
	{
		Assert.Equal( new[] { "0.1.0/schema-release", "0.2.0/schema-release" },
					RuleManifest( "SQLite", true ).Steps.Where( step => step.Plan is "0.1.0" or "0.2.0" ).Select( step => step.Identity ) );
	}

	[Theory]
	[MemberData( nameof( ProvidersWithAndWithoutReleases ) )]
	public void AStepsScriptIsItsDeployThenItsVerify( string provider, bool released )
	{
		foreach( SchemaStep step in RuleManifest( provider, released ).Steps )
		{
			Assert.Equal( step.Deploy + "\n\n" + step.Verify, step.Script );
			Assert.False( string.IsNullOrWhiteSpace( step.Rollback ), $"{step.Identity} has no rollback SQL." );
			Assert.DoesNotContain( "\r", step.Script + step.Rollback );
		}
	}

	// Every SQL text a provider's schema runs, per step: its deploy, verify and rollback. With releases,
	// the release marker's preconditions too, which the file for database administrators runs before its
	// first step.
	private static IEnumerable<(string Name, string Sql)> RuleTexts( string provider, bool released )
	{
		foreach( SchemaStep step in RuleManifest( provider, released ).Steps )
		{
			yield return ( $"{step.Identity} deploy", step.Deploy );
			yield return ( $"{step.Identity} verify", step.Verify );
			yield return ( $"{step.Identity} rollback", step.Rollback );
		}

		if( released )
		{
			yield return ( "the new-database precondition", ReleaseMarker( provider ).Precondition( null ) );
			yield return ( "the release precondition", ReleaseMarker( provider ).Precondition( "0.1.0" ) );
		}
	}

	// The rules every step's SQL keeps: no "$word$" token, which DbUp would read as a variable; on
	// SQLite no line holding only ";", which DbUp's SQLite executor would split the script at; and the
	// stage-1 index ixOccurrenceOldestDue, folded away before the first release, appears nowhere.
	[Theory]
	[MemberData( nameof( ProvidersWithAndWithoutReleases ) )]
	public void TheStepsSqlKeepsTheRulesOfASchemaStep( string provider, bool released )
	{
		foreach( ( string name, string sql ) in RuleTexts( provider, released ) )
		{
			Assert.False( Regex.IsMatch( sql, @"\$\w+\$" ), $"{name} holds a $word$ token." );
			Assert.DoesNotContain( "ixOccurrenceOldestDue", sql, StringComparison.OrdinalIgnoreCase );

			if( provider == "SQLite" )
				Assert.False( Regex.IsMatch( sql, @"^\s*;\s*$", RegexOptions.Multiline ), $"{name} holds a line holding only ';'." );
		}
	}

	// --- Statements, as the rule tests read them ---

	// Comments ("-- …" to the end of the line, "/* … */") and the bodies of dollar-quoted blocks
	// ("do $$ … $$"), removed before a statement's first word is read: a block's inner statements
	// (PL/pgSQL's begin, end if) are not statements of the step.
	private static readonly Regex NotStatements = new( @"--[^\n]*|/\*.*?\*/|\$\$.*?\$\$", RegexOptions.Singleline );

	// The first word of each statement of sql: the text before the first ";", and each text after one.
	internal static IEnumerable<string> StatementKeywords( string sql ) =>
		NotStatements.Replace( sql, " " )
					.Split( ';' )
					.Select( statement => Regex.Match( statement, @"^\s*([A-Za-z]+)\b" ) )
					.Where( match => match.Success )
					.Select( match => match.Groups[ 1 ].Value.ToLowerInvariant() );

	private static readonly string[] TransactionControl = { "begin", "commit", "rollback", "end", "start", "savepoint", "release" };

	private static readonly string[] RowReturning = { "select", "with", "values", "pragma" };

	[Theory]
	[InlineData( "create table t( c integer );\nselect 1;", "create,select" )]
	[InlineData( "create table t( c integer ); -- a comment\n-- another; with a semicolon\nwith x as ( select 1 ) select 1;", "create,with" )]
	[InlineData( "/* select */ insert into t values ( 1 );", "insert" )]
	[InlineData( "do $$ begin if true then raise exception 'x'; end if; end $$;\nselect 1;", "do,select" )]
	[InlineData( "create table beginning( commit_time integer, rollback_count integer );", "create" )]
	[InlineData( "BEGIN;\nupdate t set c = 1;\nCommit;", "begin,update,commit" )]
	public void StatementKeywordsReadEachStatementsFirstWord( string sql, string expected )
	{
		Assert.Equal( expected.Split( ',' ), StatementKeywords( sql ) );
	}

	// One transaction per step: the adapters and the file for database administrators give each step its
	// transaction, so a step's SQL starts no transaction and ends none (PostgreSQL's "end" commits).
	[Theory]
	[MemberData( nameof( ProvidersWithAndWithoutReleases ) )]
	public void NoStepControlsItsTransaction( string provider, bool released )
	{
		foreach( ( string name, string sql ) in RuleTexts( provider, released ) )
		{
			string[] control = StatementKeywords( sql ).Intersect( TransactionControl ).ToArray();

			Assert.True( control.Length == 0, $"{name} holds the transaction statements {string.Join( ", ", control )}." );
		}
	}

	// On SQLite, Microsoft.Data.Sqlite's ExecuteNonQuery discards the errors of every statement after the
	// first one that returns columns (see the SQLite ScheduleStoreSchema). So a step's deploy holds no
	// statement that returns rows (one starting with a row-returning keyword, or with a returning clause),
	// and its verify, when it is not blank (no cheap check exists), is a single statement: one semicolon,
	// at its end. (The SQL holds no semicolon inside a literal.) The release marker's preconditions are
	// single statements too.
	[Theory]
	[InlineData( false )]
	[InlineData( true )]
	public void OnSqliteAVerifyIsOneStatementAndADeployReturnsNoRows( bool released )
	{
		foreach( SchemaStep step in RuleManifest( "SQLite", released ).Steps )
		{
			string[] returning = StatementKeywords( step.Deploy ).Intersect( RowReturning ).ToArray();

			Assert.True( returning.Length == 0, $"{step.Identity}'s deploy holds a statement starting with {string.Join( ", ", returning )}." );
			Assert.False( Regex.IsMatch( NotStatements.Replace( step.Deploy, " " ), @"\breturning\b", RegexOptions.IgnoreCase ),
						$"{step.Identity}'s deploy has a returning clause." );

			if( !string.IsNullOrWhiteSpace( step.Verify ) )
				AssertOneStatement( step.Identity + "'s verify", step.Verify );
		}

		if( released )
		{
			AssertOneStatement( "the new-database precondition", ReleaseMarker( "SQLite" ).Precondition( null ) );
			AssertOneStatement( "the release precondition", ReleaseMarker( "SQLite" ).Precondition( "0.1.0" ) );
		}
	}

	private static void AssertOneStatement( string name, string sql )
	{
		Assert.True( sql.Count( character => character == ';' ) == 1, $"{name} is not one statement." );
		Assert.EndsWith( ";", sql.TrimEnd() );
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

	// A release named after an earlier version than the release before it is a mistyped name (issue #69).
	[Theory]
	[InlineData( "0.2.0", "0.1.5" )]
	[InlineData( "0.2.0", "0.2.0-beta.1" )]
	[InlineData( "0.10.0", "0.9.0" )]
	public void AReleaseNamedAfterAnEarlierVersionThanTheOneBeforeItIsRefused( string first, string second )
	{
		string problems = Problems( () => Build( Resources( "a/x", "b/y" ),
												new[]
												{
													new SchemaRelease( first, new[] { Plan( "a", Array.Empty<string>(), "x" ) } ),
													new SchemaRelease( second, new[] { Plan( "b", Array.Empty<string>(), "y" ) } )
												},
												Array.Empty<SchemaPlan>() ) );

		Assert.Contains( $"Release '{second}' is not a later version than the release before it, '{first}'", problems );
	}

	// Release names in semantic versioning's precedence order (semver.org, item 11), each earlier than the
	// next: the list is compared pairwise, both ways.
	[Fact]
	public void ReleaseNamesCompareInSemanticVersioningPrecedence()
	{
		string[] ascending =
		{
			"0.9.0", "0.10.0", "1.0.0-alpha", "1.0.0-alpha.1", "1.0.0-alpha.beta", "1.0.0-beta", "1.0.0-beta.2",
			"1.0.0-beta.11", "1.0.0-rc.1", "1.0.0", "1.0.1", "1.1.0", "2.0.0"
		};

		for( int earlier = 0; earlier < ascending.Length; earlier++ )
		{
			Assert.Equal( 0, SchemaManifest.ComparePrecedence( ascending[ earlier ], ascending[ earlier ] ) );

			for( int later = earlier + 1; later < ascending.Length; later++ )
			{
				Assert.True( SchemaManifest.ComparePrecedence( ascending[ earlier ], ascending[ later ] ) < 0,
							$"{ascending[ earlier ]} is not earlier than {ascending[ later ]}." );
				Assert.True( SchemaManifest.ComparePrecedence( ascending[ later ], ascending[ earlier ] ) > 0,
							$"{ascending[ later ]} is not later than {ascending[ earlier ]}." );
			}
		}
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
		Assert.Equal( "delete from schedulingSchema where identifier = 1 and release = '0.1.0';", first.Rollback );
		Assert.Equal( "update schedulingSchema set release = '0.2.0-beta.1' where identifier = 1 and release = '0.1.0';", second.Deploy );
		Assert.Equal( "update schedulingSchema set release = '0.1.0' where identifier = 1 and release = '0.2.0-beta.1';", second.Rollback );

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
