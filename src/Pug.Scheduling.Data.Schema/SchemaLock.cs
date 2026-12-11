using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Pug.Scheduling.Data.Schema
{
	// One line of a schema lock: a released step's identity, its release, and the SHA-256 of its deploy,
	// verify and rollback SQL. LineNumber is the line's one-based number in the lock, for messages.
	internal sealed record SchemaLockEntry( string Release, string Identity, string Deploy, string Verify, string Rollback,
											int LineNumber );

	// The freeze of a store's released schema steps: a provider's Schema/schema.lock lists every step of
	// every release in the manifest, the generated release markers included, in the order they run, with
	// the SHA-256 of each step's three scripts. A released step must never change, so the lock and the
	// manifest must agree; SchemaLockTests checks it with Check, and releasing a version appends the
	// lines Lines returns for it. This type is the one place that knows the lock's format and hash.
	//
	// The format, one step per line, fields separated by one space:
	//   <release> <plan>/<step> <sha256 deploy> <sha256 verify> <sha256 rollback>
	// Each hash is lower-case hexadecimal over the script's UTF-8 text with CRLF line endings turned into
	// LF (exactly the text the manifest loads). Blank lines and lines starting with '#' are ignored.
	//
	// Internal for now (the tests see it); a release pipeline that wants it can have it made public.
	internal static class SchemaLock
	{
		private static readonly Regex Sha256Hex = new( "^[0-9a-f]{64}$", RegexOptions.CultureInvariant );

		public static string Hash( string text ) =>
			Convert.ToHexStringLower( SHA256.HashData( Encoding.UTF8.GetBytes( text.Replace( "\r\n", "\n" ) ) ) );

		// Reads a lock's lines in order. A line that is not a comment, not blank and not five fields, or
		// whose hashes are not 64 lower-case hexadecimal digits, throws a FormatException naming it.
		public static IReadOnlyList<SchemaLockEntry> Parse( string text )
		{
			List<SchemaLockEntry> entries = new();
			string[] lines = text.Replace( "\r\n", "\n" ).Split( '\n' );

			for( int index = 0; index < lines.Length; index++ )
			{
				string line = lines[ index ].Trim();

				if( line.Length == 0 || line.StartsWith( '#' ) )
					continue;

				string[] fields = line.Split( ' ' );

				if( fields.Length != 5 || !fields[ 1 ].Contains( '/' ) || fields.Skip( 2 ).Any( hash => !Sha256Hex.IsMatch( hash ) ) )
					throw new FormatException(
							$"Line {index + 1} of the schema lock is not '<release> <plan>/<step> <sha256 deploy> <sha256 verify> <sha256 rollback>': {line}" );

				entries.Add( new SchemaLockEntry( fields[ 0 ], fields[ 1 ], fields[ 2 ], fields[ 3 ], fields[ 4 ], index + 1 ) );
			}

			return entries;
		}

		// The lines that lock release's steps, in the order they run: what the release commit appends to
		// the lock. A release the manifest does not list throws an ArgumentException.
		public static IReadOnlyList<string> Lines( SchemaManifest manifest, string release )
		{
			if( manifest.Releases.All( listed => listed.Name != release ) )
				throw new ArgumentException( $"Release '{release}' is not in the manifest of the {manifest.Store}.", nameof( release ) );

			return manifest.ReleasedSteps
							.Where( step => step.Release == release )
							.Select( step => Line( step.Release, step.Step ) )
							.ToArray();
		}

		// Compares a lock with its manifest and returns every disagreement, or nothing when the lock holds
		// exactly the manifest's released steps, unchanged and in order. Each released step the lock does
		// not list is reported with the line that locks it: when a whole release is missing (a release
		// assigned in the manifest but not yet locked), the report gives its lines together, to append to
		// the lock as they are. A malformed lock throws Parse's FormatException.
		public static IReadOnlyList<string> Check( SchemaManifest manifest, string lockText )
		{
			IReadOnlyList<SchemaLockEntry> entries = Parse( lockText );
			List<string> problems = new();

			HashSet<string> releases = new( manifest.Releases.Select( release => release.Name ), StringComparer.Ordinal );
			Dictionary<string, (string Release, SchemaStep Step)> released =
				manifest.ReleasedSteps.ToDictionary( step => step.Step.Identity, StringComparer.Ordinal );
			HashSet<string> unreleased = new( manifest.Steps.Select( step => step.Identity ).Except( released.Keys ),
											StringComparer.Ordinal );

			// The locked steps the manifest releases under the same release, in the lock's order; the
			// order check compares them with the manifest's order.
			List<string> matched = new();

			// The released steps the lock accounts for: those it locks where the manifest has them, and
			// those it locks under another release of the manifest (reported as moved, not as missing). A
			// line of a release the manifest does not list accounts for nothing.
			HashSet<string> accountedFor = new( StringComparer.Ordinal );
			HashSet<string> locked = new( StringComparer.Ordinal );
			HashSet<string> unknownReleases = new( StringComparer.Ordinal );

			foreach( SchemaLockEntry entry in entries )
			{
				string where = $"line {entry.LineNumber}: {entry.Release} {entry.Identity}";

				if( !locked.Add( entry.Identity ) )
					problems.Add( $"The lock lists step '{entry.Identity}' more than once ({where})." );
				else if( !releases.Contains( entry.Release ) )
				{
					// One problem per unknown release, not one per line.
					if( unknownReleases.Add( entry.Release ) )
						problems.Add( $"The lock holds release '{entry.Release}', which is not in the manifest ({where})." );
				}
				else if( !released.TryGetValue( entry.Identity, out (string Release, SchemaStep Step) step ) )
					problems.Add( unreleased.Contains( entry.Identity )
						? $"The locked step '{entry.Identity}' of release '{entry.Release}' is unreleased in the manifest ({where})."
						: $"The locked step '{entry.Identity}' of release '{entry.Release}' is missing from the manifest ({where})." );
				else if( step.Release != entry.Release )
				{
					accountedFor.Add( entry.Identity );
					problems.Add( $"The locked step '{entry.Identity}' is under release '{entry.Release}' in the lock but under " +
								  $"release '{step.Release}' in the manifest ({where})." );
				}
				else
				{
					matched.Add( entry.Identity );
					accountedFor.Add( entry.Identity );

					foreach( ( string kind, string sql, string hash ) in new[]
							{
								( "deploy", step.Step.Deploy, entry.Deploy ),
								( "verify", step.Step.Verify, entry.Verify ),
								( "rollback", step.Step.Rollback, entry.Rollback )
							} )
						if( Hash( sql ) != hash )
							problems.Add( $"The released step '{entry.Identity}' changed: its {kind} SQL no longer has the locked hash ({where}). " +
										  "A released step must never change: write a new step in a new plan instead." );
				}
			}

			// Only the steps locked where the manifest has them take part, so a step locked under another
			// release is reported once, above, and not again as out of order.
			HashSet<string> matchedSet = new( matched, StringComparer.Ordinal );
			string[] expectedOrder = manifest.ReleasedSteps.Select( step => step.Step.Identity ).Where( matchedSet.Contains ).ToArray();

			if( !matched.SequenceEqual( expectedOrder, StringComparer.Ordinal ) )
				problems.Add( "The lock lists the released steps in another order than the manifest runs them, which is: " +
							  string.Join( ", ", expectedOrder ) + "." );

			// The released steps the lock does not account for, release by release.
			foreach( SchemaRelease release in manifest.Releases )
			{
				(string Release, SchemaStep Step)[] steps = manifest.ReleasedSteps.Where( step => step.Release == release.Name ).ToArray();
				(string Release, SchemaStep Step)[] missing = steps.Where( step => !accountedFor.Contains( step.Step.Identity ) ).ToArray();

				if( missing.Length == 0 )
					continue;

				if( missing.Length == steps.Length )
					problems.Add( $"Release '{release.Name}' is not in the lock yet. Append these lines to the lock:\n" +
								  string.Join( "\n", Lines( manifest, release.Name ) ) );
				else
					foreach( (string Release, SchemaStep Step) step in missing )
						problems.Add( $"The released step '{step.Step.Identity}' of release '{release.Name}' is missing from the lock; " +
									  $"its line is:\n{Line( step.Release, step.Step )}" );
			}

			return problems;
		}

		private static string Line( string release, SchemaStep step ) =>
			$"{release} {step.Identity} {Hash( step.Deploy )} {Hash( step.Verify )} {Hash( step.Rollback )}";
	}
}
