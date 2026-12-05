using Pug.Application.Security;

namespace Pug.Scheduling.Tests.Infrastructure;

/// <summary>
/// Mutable ACL grant set backing the test security manager. Grants are keyed by principal,
/// operation, object type, domain and resource identifier, and a check falls back as Pug.Authorized's
/// does (<c>Authorized.GetEffectivePermissionAsync</c>): the exact object (domain, type, identifier);
/// then the object's type in its domain (domain, type, ""); then the operation in the domain on no type
/// (domain, "", ""); then the operation on no object at all ("", "", ""). So an identifier-less grant is
/// a domain-wide role grant (what schedule ACLs are about), an identifier-scoped grant covers only that
/// resource (what worker and coordinator grants are about, being qualified by claimant identity), and a
/// grant on no object covers every domain, type and identifier, as a shared worker host's coordinator
/// grants do under Pug.Authorized. A grant naming a type or identifier but no domain covers only checks
/// that name no domain either. Nothing is granted by default, so any access a test does not explicitly
/// grant must be carried by the owner rule.
/// </summary>
internal sealed class TestAuthorizations
{
	private readonly HashSet<string> _grants = new();

	internal void Grant( string user, string operation, string objectType, string domain = "",
						string identifier = "" ) =>
		_grants.Add( Key( user, operation, objectType, domain, identifier ) );

	// The operation on no object: every domain, type and identifier.
	internal void GrantEverywhere( string user, string operation ) =>
		_grants.Add( Key( user, operation, string.Empty, string.Empty, string.Empty ) );

	internal bool IsGranted( string user, string operation, NounQualifier resource )
	{
		string domain = resource.Domain ?? string.Empty;
		string type = resource.Type ?? string.Empty;
		string identifier = resource.Identifier ?? string.Empty;

		return _grants.Contains( Key( user, operation, type, domain, identifier ) ) ||
				_grants.Contains( Key( user, operation, type, domain, string.Empty ) ) ||
				_grants.Contains( Key( user, operation, string.Empty, domain, string.Empty ) ) ||
				_grants.Contains( Key( user, operation, string.Empty, string.Empty, string.Empty ) );
	}

	private static string Key( string user, string operation, string objectType, string domain, string identifier ) =>
		$"{user}|{operation}|{objectType}|{domain}|{identifier}";
}
