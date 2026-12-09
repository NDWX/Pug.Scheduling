using Pug.Scheduling.Data.Dapper;
using static Pug.Scheduling.Tests.SchemaManifestTests;

namespace Pug.Scheduling.Tests;

// The freeze of the released schema steps (issue #66): each provider's Schema/schema.lock must list
// exactly the steps its manifest releases, unchanged and in order (SchemaLock.Check). The checks are
// proved on small manifests and lock texts built here, so no test edits the real locks.
public class SchemaLockTests
{
	// The locks are embedded in the test assembly (see the test project), under these names.
	private static string ReadLock( string provider )
	{
		using Stream stream = typeof( SchemaLockTests ).Assembly.GetManifestResourceStream( $"SchemaLocks/{provider}.schema.lock" )
							?? throw new InvalidOperationException( $"The test assembly embeds no lock for {provider}." );
		using StreamReader reader = new( stream );

		return reader.ReadToEnd();
	}

	// The real locks: before the first release they hold only their header, and from then on every
	// released step. When a release is assigned in the manifest but not yet locked, the failure message
	// gives the lines to append.
	[Theory]
	[MemberData( nameof( Providers ), MemberType = typeof( SchemaManifestTests ) )]
	public void TheLockHoldsExactlyTheReleasedSteps( string provider )
	{
		IReadOnlyList<string> problems = SchemaLock.Check( Manifest( provider ), ReadLock( provider ) );

		Assert.True( problems.Count == 0,
					$"src/Pug.Scheduling.Data.{provider}/Schema/schema.lock disagrees with the manifest:\n- " +
					string.Join( "\n- ", problems ) );
	}

	// --- The lock's format and hash ---

	[Fact]
	public void TheHashIsLowerCaseSha256OfTheTextWithLfLineEndings()
	{
		Assert.Equal( "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", SchemaLock.Hash( string.Empty ) );
		Assert.Equal( "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", SchemaLock.Hash( "abc" ) );
		Assert.Equal( SchemaLock.Hash( "a\nb\n" ), SchemaLock.Hash( "a\r\nb\r\n" ) );
	}

	// Two releases: plan a (steps x, y) in 0.1.0, plan b (step z) in 0.2.0, each closed by its marker.
	private static SchemaManifest TwoReleases( Dictionary<string, string>? resources = null ) =>
		Build( resources ?? Resources( "a/x", "a/y", "b/z" ),
				new[]
				{
					new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ),
					new SchemaRelease( "0.2.0", new[] { Plan( "b", new[] { "a" }, "z" ) } )
				},
				Array.Empty<SchemaPlan>() );

	private const string Header = "# a lock's header\n# its second line\n";

	private static string LockOf( SchemaManifest manifest, params string[] releases ) =>
		Header + string.Concat( releases.SelectMany( release => SchemaLock.Lines( manifest, release ) )
										.Select( line => line + "\n" ) );

	[Fact]
	public void TheLinesOfAReleaseLockItsStepsAndItsMarkerInOrder()
	{
		SchemaManifest manifest = TwoReleases();
		SchemaStep x = manifest.Steps[ 0 ];

		IReadOnlyList<string> lines = SchemaLock.Lines( manifest, "0.1.0" );

		Assert.Equal( 3, lines.Count );
		Assert.Equal( $"0.1.0 a/x {SchemaLock.Hash( x.Deploy )} {SchemaLock.Hash( x.Verify )} {SchemaLock.Hash( x.Rollback )}", lines[ 0 ] );
		Assert.StartsWith( "0.1.0 a/y ", lines[ 1 ] );
		Assert.StartsWith( "0.1.0 0.1.0/schema-release ", lines[ 2 ] );
		Assert.Throws<ArgumentException>( () => SchemaLock.Lines( manifest, "0.3.0" ) );
	}

	[Fact]
	public void ParseReadsEachLineAndSkipsCommentsAndBlankLines()
	{
		SchemaManifest manifest = TwoReleases();
		string text = LockOf( manifest, "0.1.0" ).Replace( "\n", "\r\n" ) + "\r\n";

		IReadOnlyList<SchemaLockEntry> entries = SchemaLock.Parse( text );
		SchemaStep x = manifest.Steps[ 0 ];

		Assert.Equal( new[] { "a/x", "a/y", "0.1.0/schema-release" }, entries.Select( entry => entry.Identity ) );
		Assert.Equal( new SchemaLockEntry( "0.1.0", "a/x", SchemaLock.Hash( x.Deploy ), SchemaLock.Hash( x.Verify ),
											SchemaLock.Hash( x.Rollback ), 3 ),
					entries[ 0 ] );
	}

	[Theory]
	[InlineData( "0.1.0 a/x 00" )]
	[InlineData( "0.1.0 a/x e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" )]
	[InlineData( "0.1.0 x E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855 " +
				 "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855 " +
				 "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855" )]
	public void AMalformedLineIsRefusedByItsNumber( string line )
	{
		FormatException exception = Assert.Throws<FormatException>( () => SchemaLock.Parse( Header + line + "\n" ) );

		Assert.StartsWith( "Line 3 of the schema lock", exception.Message );
	}

	// --- The checks, one failure mode at a time ---

	[Fact]
	public void ALockOfEveryReleaseHasNoProblem()
	{
		SchemaManifest manifest = TwoReleases();

		Assert.Empty( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ) ) );
	}

	// Unreleased plans are never locked: a lock of every release passes while some plans are unreleased.
	[Fact]
	public void UnreleasedPlansNeedNoLine()
	{
		SchemaManifest manifest = Build( Resources( "a/x", "b/z" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x" ) } ) },
										new[] { Plan( "b", Array.Empty<string>(), "z" ) } );

		Assert.Empty( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0" ) ) );
	}

	// (a) A release assigned in the manifest but not yet locked: the message gives its lines to append.
	[Fact]
	public void AnUnlockedReleaseIsReportedWithTheLinesToAppend()
	{
		SchemaManifest manifest = TwoReleases();

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0" ) ) );

		Assert.Equal( "Release '0.2.0' is not in the lock yet. Append these lines to the lock:\n" +
					string.Join( "\n", SchemaLock.Lines( manifest, "0.2.0" ) ),
					problem );
	}

	// (a) One released step missing from a release that is otherwise locked.
	[Fact]
	public void AMissingReleasedStepIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string line = SchemaLock.Lines( manifest, "0.1.0" )[ 1 ];

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ).Replace( line + "\n", "" ) ) );

		Assert.Equal( $"The released step 'a/y' of release '0.1.0' is missing from the lock; its line is:\n{line}", problem );
	}

	// (b) A released step whose SQL changed after it was locked.
	[Theory]
	[InlineData( "deploy" )]
	[InlineData( "verify" )]
	[InlineData( "rollback" )]
	public void AChangedReleasedStepIsReported( string kind )
	{
		string locked = LockOf( TwoReleases(), "0.1.0", "0.2.0" );

		Dictionary<string, string> resources = Resources( "a/x", "a/y", "b/z" );
		resources[ $"Schema/a/y.{kind}.sql" ] += "-- edited\n";

		string problem = Assert.Single( SchemaLock.Check( TwoReleases( resources ), locked ) );

		Assert.StartsWith( $"The released step 'a/y' changed: its {kind} SQL no longer has the locked hash (line 4: 0.1.0 a/y).", problem );
	}

	// (c) A locked step the manifest no longer has.
	[Fact]
	public void ALockedStepMissingFromTheManifestIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string gone = SchemaLock.Lines( manifest, "0.1.0" )[ 0 ].Replace( " a/x ", " a/gone " );

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ) + gone + "\n" ) );

		Assert.Equal( "The locked step 'a/gone' of release '0.1.0' is missing from the manifest (line 8: 0.1.0 a/gone).", problem );
	}

	// (c) A locked step the manifest moved to another release.
	[Fact]
	public void ALockedStepUnderAnotherReleaseIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string locked = LockOf( manifest, "0.1.0", "0.2.0" ).Replace( "0.2.0 b/z ", "0.1.0 b/z " );

		string problem = Assert.Single( SchemaLock.Check( manifest, locked ) );

		Assert.Equal( "The locked step 'b/z' is under release '0.1.0' in the lock but under release '0.2.0' in the manifest (line 6: 0.1.0 b/z).",
					problem );
	}

	// (c) A locked step the manifest moved back among the unreleased plans.
	[Fact]
	public void ALockedStepTheManifestNoLongerReleasesIsReported()
	{
		string locked = LockOf( TwoReleases(), "0.1.0" ) + SchemaLock.Lines( TwoReleases(), "0.2.0" )[ 0 ].Replace( "0.2.0 b/z ", "0.1.0 b/z " ) + "\n";

		SchemaManifest manifest = Build( Resources( "a/x", "a/y", "b/z" ),
										new[] { new SchemaRelease( "0.1.0", new[] { Plan( "a", Array.Empty<string>(), "x", "y" ) } ) },
										new[] { Plan( "b", new[] { "a" }, "z" ) } );

		string problem = Assert.Single( SchemaLock.Check( manifest, locked ) );

		Assert.Equal( "The locked step 'b/z' of release '0.1.0' is unreleased in the manifest (line 6: 0.1.0 b/z).", problem );
	}

	// (d) The lock's lines out of the manifest's order.
	[Fact]
	public void ALockInAnotherOrderIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		IReadOnlyList<string> lines = SchemaLock.Lines( manifest, "0.1.0" );
		string swapped = Header + string.Join( "\n", lines[ 1 ], lines[ 0 ], lines[ 2 ] ) + "\n" +
						string.Join( "\n", SchemaLock.Lines( manifest, "0.2.0" ) ) + "\n";

		string problem = Assert.Single( SchemaLock.Check( manifest, swapped ) );

		Assert.Equal( "The lock lists the released steps in another order than the manifest runs them, which is: " +
					"a/x, a/y, 0.1.0/schema-release, b/z, 0.2.0/schema-release.",
					problem );
	}

	// (e) A locked release the manifest does not list: reported once, however many lines it has.
	[Fact]
	public void ALockedReleaseMissingFromTheManifestIsReportedOnce()
	{
		SchemaManifest manifest = TwoReleases();
		string locked = LockOf( manifest, "0.1.0" ) +
						string.Concat( SchemaLock.Lines( manifest, "0.2.0" ).Select( line => line.Replace( "0.2.0 ", "0.9.0 " ) + "\n" ) );

		IReadOnlyList<string> problems = SchemaLock.Check( manifest, locked );

		Assert.Equal( 2, problems.Count );
		Assert.Equal( "The lock holds release '0.9.0', which is not in the manifest (line 6: 0.9.0 b/z).", problems[ 0 ] );
		Assert.StartsWith( "Release '0.2.0' is not in the lock yet.", problems[ 1 ] );
	}

	[Fact]
	public void ADuplicateLineIsReported()
	{
		SchemaManifest manifest = TwoReleases();
		string line = SchemaLock.Lines( manifest, "0.2.0" )[ 0 ];

		string problem = Assert.Single( SchemaLock.Check( manifest, LockOf( manifest, "0.1.0", "0.2.0" ) + line + "\n" ) );

		Assert.Equal( "The lock lists step 'b/z' more than once (line 8: 0.2.0 b/z).", problem );
	}
}
