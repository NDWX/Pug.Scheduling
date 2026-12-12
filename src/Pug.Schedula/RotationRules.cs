using Pug.Scheduling.Data.Abstractions;

namespace Pug.Scheduling
{
	// The order in which a shared claim tries domains (docs/design/domain-partitioned-claims.md,
	// section 5). A pure function, unit-tested without a store; the coordinator keeps the cursor.
	internal static class RotationRules
	{
		// The next domain a shared claim tries, among domains (those with claimable work, read once per
		// claim), none of tried (those the claim already tried or skipped); null when every domain was
		// tried.
		//
		// The domains where the claiming worker holds a running occurrence come first (OwnHeld): the
		// claim re-takes its own work there before it takes a turn of the rotation, and such a choice is
		// no turn, so the caller does not move the cursor for it. After them, the rotation: the first
		// untried domain after cursor (the last domain the rotation offered; null at the start), wrapping
		// round to the first domain. A cursor whose domain has no work any more still works: the domains
		// after it are still defined.
		//
		// Domains are ordered by ordinal comparison here, never by the order the store returned them in,
		// so the rotation does not depend on the database's collation.
		public static ClaimDomain Next( IReadOnlyCollection<ClaimDomain> domains, string cursor,
										IReadOnlySet<string> tried )
		{
			ClaimDomain[] untried = domains.Where( candidate => !tried.Contains( candidate.Domain ) )
											.OrderBy( candidate => candidate.Domain, StringComparer.Ordinal )
											.ToArray();

			return untried.FirstOrDefault( candidate => candidate.OwnHeld ) ??
					untried.FirstOrDefault( candidate => cursor is null ||
														StringComparer.Ordinal.Compare( candidate.Domain, cursor ) > 0 ) ??
					untried.FirstOrDefault();
		}
	}
}
