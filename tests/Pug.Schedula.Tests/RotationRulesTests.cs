using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling.Tests;

// RotationRules.Next: the order in which a shared claim tries domains (issue #54). A pure function, no
// store.
public class RotationRulesTests
{
	private static readonly HashSet<string> NoneTried = new();

	private static ClaimDomain[] Domains( params string[] domains ) =>
		domains.Select( domain => new ClaimDomain( domain, false ) ).ToArray();

	private static string? Next( IReadOnlyCollection<ClaimDomain> domains, string? cursor, params string[] tried ) =>
		RotationRules.Next( domains, cursor!, tried.Length == 0 ? NoneTried : tried.ToHashSet() )?.Domain;

	[Fact]
	public void TheRotationStartsAtTheFirstDomain()
	{
		Assert.Equal( "a", Next( Domains( "b", "c", "a" ), null ) );
	}

	// The domain after the cursor, wrapping round past the last.
	[Theory]
	[InlineData( "a", "b" )]
	[InlineData( "b", "c" )]
	[InlineData( "c", "a" )]
	public void TheNextDomainFollowsTheCursor( string cursor, string expected )
	{
		Assert.Equal( expected, Next( Domains( "a", "b", "c" ), cursor ) );
	}

	// The cursor's domain has no work any more (it is not listed): the first domain after it still is.
	[Theory]
	[InlineData( "b", "c" )]
	[InlineData( "d", "a" )]
	[InlineData( "0", "a" )]
	public void ACursorWhoseDomainLeftTheListStillWorks( string cursor, string expected )
	{
		Assert.Equal( expected, Next( Domains( "a", "c" ), cursor ) );
	}

	// Within one claim: the domains already tried (or skipped) are passed over, round the whole list,
	// until none is left.
	[Fact]
	public void TriedDomainsArePassedOverUntilNoneIsLeft()
	{
		ClaimDomain[] domains = Domains( "a", "b", "c" );

		Assert.Equal( "a", Next( domains, "c", "b" ) );
		Assert.Equal( "b", Next( domains, "c", "c", "a" ) );
		Assert.Null( Next( domains, "c", "a", "b", "c" ) );
		Assert.Null( Next( Array.Empty<ClaimDomain>(), null ) );
	}

	// The worker's own held work comes before the rotation's turn, whatever the cursor.
	[Fact]
	public void OwnHeldDomainsComeFirst()
	{
		ClaimDomain[] domains = { new( "a", false ), new( "c", true ), new( "b", false ), new( "d", true ) };

		ClaimDomain? first = RotationRules.Next( domains, "a", NoneTried );

		Assert.Equal( new ClaimDomain( "c", true ), first );
		Assert.Equal( "d", Next( domains, "a", "c" ) );
		Assert.Equal( "b", Next( domains, "a", "c", "d" ) );
	}

	// Ordinal order, not culture or the store's collation: upper case before lower case, and a domain
	// before the longer one it prefixes.
	[Fact]
	public void DomainsAreOrderedOrdinally()
	{
		ClaimDomain[] domains = Domains( "tenant-b", "Tenant-z", "tenant", "tenant-a" );

		Assert.Equal( "Tenant-z", Next( domains, null ) );
		Assert.Equal( "tenant", Next( domains, "Tenant-z" ) );
		Assert.Equal( "tenant-a", Next( domains, "tenant" ) );
	}
}
