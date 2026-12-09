using System.Reflection;
using System.Text.RegularExpressions;
using Pug.Application.Data;

namespace Pug.Scheduling.Data.Dapper
{
	// A store's schema: its released plans, release by release, then the plans no release has shipped
	// yet (allowed on a branch, refused by a release build). The manifest, not the resource names,
	// decides the order the steps run in and their names. It holds no SQL of its own: each step's SQL is
	// read eagerly, when the manifest is built, from the provider assembly's embedded resources
	// Schema/<plan>/<step>.{deploy,verify,rollback}.sql, and each release's closing marker step takes its
	// SQL from the provider's ISchemaReleaseMarker.
	//
	// The manifest is validated as it is built, and every problem found is reported at once in one
	// InvalidOperationException. A provider keeps its manifest in a static, since ApplicationData calls
	// InitializeUpgradeScripts() from its constructor.
	public sealed class SchemaManifest
	{
		// The name of the step generated at the end of each release, whose identity is
		// "<release>/schema-release". A release name is a semantic version and never kebab-case, so that
		// identity cannot collide with a plan's step.
		public const string ReleaseMarkerStep = "schema-release";

		private static readonly Regex KebabCase = new( "^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant );

		// A semantic version without build metadata (NuGet ignores it): the package version a release is
		// named after. It holds no quote, so the release marker can write it into its SQL as a literal.
		private static readonly Regex SemanticVersion = new(
				@"^(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?$",
				RegexOptions.CultureInvariant );

		private readonly IReadOnlyList<IReadOnlyList<SchemaStep>> _releaseSteps;
		private readonly IReadOnlyList<SchemaStep> _unreleasedSteps;

		public SchemaManifest( Assembly assembly, string store, IReadOnlyList<SchemaRelease> releases,
								IReadOnlyList<SchemaPlan> unreleased, ISchemaReleaseMarker releaseMarker )
			: this( resource => ReadResource( assembly, resource ), store, releases, unreleased, releaseMarker )
		{
		}

		// The seam the tests use: readResource returns a resource's text, or null when there is none.
		internal SchemaManifest( Func<string, string?> readResource, string store, IReadOnlyList<SchemaRelease> releases,
								IReadOnlyList<SchemaPlan> unreleased, ISchemaReleaseMarker releaseMarker )
		{
			Store = store;
			Releases = releases;
			Unreleased = unreleased;

			List<string> problems = new();

			// Every plan in the manifest, to tell a requirement on a later plan from one on a plan that does
			// not exist, and the unreleased ones, to name the most likely mistake in the message.
			HashSet<string> allPlans = new( releases.SelectMany( release => release.Plans ).Concat( unreleased )
														.Select( plan => plan.Name ), StringComparer.Ordinal );
			HashSet<string> unreleasedPlans = new( unreleased.Select( plan => plan.Name ), StringComparer.Ordinal );

			// The plans already listed, in manifest order: a plan may require only these.
			HashSet<string> earlierPlans = new( StringComparer.Ordinal );
			HashSet<string> releaseNames = new( StringComparer.Ordinal );

			List<IReadOnlyList<SchemaStep>> releaseSteps = new();
			string? previousRelease = null;

			foreach( SchemaRelease release in releases )
			{
				if( !SemanticVersion.IsMatch( release.Name ) )
					problems.Add( $"Release '{release.Name}' is not named after a package version (a semantic version such as 0.1.0)." );
				else if( !releaseNames.Add( release.Name ) )
					problems.Add( $"Release '{release.Name}' appears more than once." );

				if( release.Plans.Count == 0 )
					problems.Add( $"Release '{release.Name}' has no plan." );

				List<SchemaStep> steps = new();

				foreach( SchemaPlan plan in release.Plans )
					steps.AddRange( LoadPlan( plan, readResource, earlierPlans, allPlans, unreleasedPlans, true, problems ) );

				// The release's closing marker, after its plans: it records the release in the database. Its
				// SQL is generated only for a valid name, which the SQL holds as a literal.
				if( SemanticVersion.IsMatch( release.Name ) )
					steps.Add( new SchemaStep(
							release.Name, ReleaseMarkerStep,
							releaseMarker.Deploy( release.Name, previousRelease ),
							releaseMarker.Verify( release.Name ),
							releaseMarker.Rollback( release.Name, previousRelease ) ) );

				releaseSteps.Add( steps );
				previousRelease = release.Name;
			}

			List<SchemaStep> unreleasedSteps = new();

			foreach( SchemaPlan plan in unreleased )
				unreleasedSteps.AddRange( LoadPlan( plan, readResource, earlierPlans, allPlans, unreleasedPlans, false, problems ) );

			if( problems.Count > 0 )
				throw new InvalidOperationException(
						$"The schema manifest of the {store} is invalid:{Environment.NewLine}- " +
						string.Join( Environment.NewLine + "- ", problems ) );

			_releaseSteps = releaseSteps;
			_unreleasedSteps = unreleasedSteps;
			Steps = releaseSteps.SelectMany( steps => steps ).Concat( unreleasedSteps ).ToArray();
		}

		// The store the manifest describes, as the manifest's error messages name it.
		public string Store { get; }

		public IReadOnlyList<SchemaRelease> Releases { get; }

		public IReadOnlyList<SchemaPlan> Unreleased { get; }

		// Every step in the order it runs: each release's plans and its closing marker, release by
		// release, then the unreleased plans.
		public IReadOnlyList<SchemaStep> Steps { get; }

		// The release the package needs the database to hold: the last one, or null before the first.
		public string? CurrentRelease => Releases.Count == 0 ? null : Releases[ Releases.Count - 1 ].Name;

		// The steps as Pug.Application.Data schema versions: each release is a version numbered by its
		// position (1 for the first), and the unreleased plans, when there are any, are the version after
		// the last release. Each step is one upgrade script named by its identity, whose script is the
		// step's Script (deploy, then verify) and whose rollback is the step's rollback.
		public IEnumerable<SchemaVersion> ToSchemaVersions()
		{
			List<SchemaVersion> versions = new();

			foreach( IReadOnlyList<SchemaStep> steps in _releaseSteps )
				versions.Add( new SchemaVersion( versions.Count + 1, steps.Select( ToUpgradeScript ).ToArray() ) );

			if( _unreleasedSteps.Count > 0 )
				versions.Add( new SchemaVersion( versions.Count + 1, _unreleasedSteps.Select( ToUpgradeScript ).ToArray() ) );

			return versions;
		}

		private static UpgradeScript ToUpgradeScript( SchemaStep step ) =>
			new( step.Identity, string.Empty, step.Script, step.Rollback );

		// Validates one plan where it stands in the manifest and loads its steps' SQL, adding what is
		// wrong to problems. The plan joins earlierPlans afterwards, so the plans after it may require it.
		private static IEnumerable<SchemaStep> LoadPlan( SchemaPlan plan, Func<string, string?> readResource,
														HashSet<string> earlierPlans, HashSet<string> allPlans,
														HashSet<string> unreleasedPlans, bool released, List<string> problems )
		{
			if( !KebabCase.IsMatch( plan.Name ) )
				problems.Add( $"Plan '{plan.Name}' is not named in kebab-case." );

			foreach( string required in plan.Requires )
			{
				if( required == plan.Name )
					problems.Add( $"Plan '{plan.Name}' requires itself." );
				else if( earlierPlans.Contains( required ) )
					continue;
				else if( released && unreleasedPlans.Contains( required ) )
					problems.Add( $"Released plan '{plan.Name}' requires the unreleased plan '{required}'." );
				else if( allPlans.Contains( required ) )
					problems.Add( $"Plan '{plan.Name}' requires '{required}', which comes after it: a plan must come after the plans it requires." );
				else
					problems.Add( $"Plan '{plan.Name}' requires '{required}', which is not in the manifest." );
			}

			// A plan listed again is reported here, and its steps are still checked.
			if( !earlierPlans.Add( plan.Name ) )
				problems.Add( $"Plan '{plan.Name}' appears more than once." );

			if( plan.Steps.Count == 0 )
				problems.Add( $"Plan '{plan.Name}' has no step." );

			HashSet<string> stepNames = new( StringComparer.Ordinal );
			List<SchemaStep> steps = new();

			foreach( string step in plan.Steps )
			{
				if( !KebabCase.IsMatch( step ) )
					problems.Add( $"Step '{plan.Name}/{step}' is not named in kebab-case." );

				if( !stepNames.Add( step ) )
					problems.Add( $"Step '{plan.Name}/{step}' appears more than once." );

				string? deploy = ReadStepResource( plan.Name, step, "deploy", readResource, problems );
				string? verify = ReadStepResource( plan.Name, step, "verify", readResource, problems );
				string? rollback = ReadStepResource( plan.Name, step, "rollback", readResource, problems );

				// Only the deploy must hold SQL: a verify can be empty where no cheap check exists, and the
				// rollback's correctness is the step's author's to review.
				if( deploy is not null && string.IsNullOrWhiteSpace( deploy ) )
					problems.Add( $"Step '{plan.Name}/{step}' has an empty deploy script." );

				if( deploy is not null && verify is not null && rollback is not null )
					steps.Add( new SchemaStep( plan.Name, step, deploy, verify, rollback ) );
			}

			return steps;
		}

		// Reads one of a step's three resources, with its line endings normalized to LF, so the SQL a step
		// holds is the same on every operating system, whatever the checkout did to the file.
		private static string? ReadStepResource( string plan, string step, string kind,
												Func<string, string?> readResource, List<string> problems )
		{
			string resource = $"Schema/{plan}/{step}.{kind}.sql";
			string? text = readResource( resource );

			if( text is null )
				problems.Add( $"Step '{plan}/{step}' has no embedded resource '{resource}'." );

			return text?.Replace( "\r\n", "\n" );
		}

		private static string? ReadResource( Assembly assembly, string resource )
		{
			using Stream? stream = assembly.GetManifestResourceStream( resource );

			if( stream is null )
				return null;

			// StreamReader drops a byte order mark, so it never reaches the SQL.
			using StreamReader reader = new( stream );

			return reader.ReadToEnd();
		}
	}
}
