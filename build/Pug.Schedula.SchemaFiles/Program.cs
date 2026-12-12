using System.Text;
using Pug.Scheduling.Data.Schema;
using PostgresSchema = Pug.Scheduling.Data.Postgres.ScheduleStoreSchema;
using SqliteSchema = Pug.Scheduling.Data.SQLite.ScheduleStoreSchema;

namespace Pug.Scheduling.SchemaFiles
{
	// Writes, for each schedule store provider, the SQL files for database administrators that a release
	// attaches to its GitHub release (docs/schema-steps.md, "Applying the schema"):
	//
	//   pug-scheduling-<provider>-<version>.sql              SchemaManifest.Render( null ): every schema
	//                                                        release, for a new database;
	//   pug-scheduling-<provider>-<release>-to-<version>.sql SchemaManifest.Render( release ), for each
	//                                                        schema release before the manifest's newest:
	//                                                        a database at that release upgraded in one file.
	//
	// <version> is the package version being released, so every file name says which packages it serves,
	// including a version that changed no schema and so has no schema release of its own: its files then
	// end at the newest earlier schema release, which is the one its packages need. No upgrade file starts
	// at the newest schema release, since it would hold no step.
	//
	//   Pug.Scheduling.SchemaFiles <output directory> <package version>
	//
	// It fails when a provider's manifest has no schema release at all: such a file would hold no step.
	// build/build.ps1 -Stage schema-files runs it on the build the tests ran, for release builds only
	// (-SchemaRelease), whose tests have already refused unreleased plans.
	internal static class Program
	{
		private static int Main( string[] arguments )
		{
			if( arguments.Length != 2 )
			{
				Console.Error.WriteLine( "Usage: Pug.Scheduling.SchemaFiles <output directory> <package version>" );

				return 2;
			}

			string directory = Path.GetFullPath( arguments[ 0 ] );
			string version = arguments[ 1 ];

			// The provider's name in the file names, and its manifest.
			(string Provider, SchemaManifest Manifest)[] stores =
			{
				( "postgres", PostgresSchema.Manifest ),
				( "sqlite", SqliteSchema.Manifest )
			};

			string[] withoutRelease = stores.Where( store => store.Manifest.Releases.Count == 0 )
											.Select( store => $"the {store.Manifest.Store}" )
											.ToArray();

			if( withoutRelease.Length > 0 )
			{
				Console.Error.WriteLine( "No schema release to render: no SchemaRelease is listed yet in the manifest of " +
										$"{string.Join( " or in that of ", withoutRelease )} (docs/schema-steps.md, Releasing)." );

				return 1;
			}

			Directory.CreateDirectory( directory );

			// The steps' SQL is read with LF line endings, and Render writes LF, so the files are the same on
			// every operating system; no byte order mark, which psql would read as part of the first line.
			UTF8Encoding encoding = new( encoderShouldEmitUTF8Identifier: false );

			foreach( ( string provider, SchemaManifest manifest ) in stores )
			{
				Write( $"pug-scheduling-{provider}-{version}.sql", manifest.Render( null ) );

				foreach( SchemaRelease earlier in manifest.Releases.Take( manifest.Releases.Count - 1 ) )
					Write( $"pug-scheduling-{provider}-{earlier.Name}-to-{version}.sql", manifest.Render( earlier.Name ) );
			}

			return 0;

			void Write( string name, string content )
			{
				string path = Path.Combine( directory, name );

				File.WriteAllText( path, content, encoding );
				Console.WriteLine( $"wrote {path}" );
			}
		}
	}
}
