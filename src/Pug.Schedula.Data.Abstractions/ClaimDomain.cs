namespace Pug.Scheduling.Data.Abstractions
{
	// A domain in which a shared claim may find work: one of IDataSession.GetHeldClaimDomainsAsync, or a
	// due domain of a window GetDueClaimDomainsAsync returned (OwnHeld false). OwnHeld is true when the
	// claiming worker holds a running occurrence of the domain: the claim tries such a domain first, to
	// re-take its own work, without taking a turn of the rotation.
	public sealed record ClaimDomain( string Domain, bool OwnHeld );
}
