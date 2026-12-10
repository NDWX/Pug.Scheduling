namespace Pug.Scheduling.Data.Schema
{
	// The SQL of a release's closing marker step, which a SchemaManifest generates after each release's
	// plans: it records the release's name in the store's schedulingSchema table, so a host can compare
	// the release its package needs with the release the database holds, however the database was
	// migrated. The SQL is the provider's (its dialect), so each provider implements this interface and
	// hands it to its manifest. The names given are release names the manifest has validated as
	// semantic versions, so they can be written into the SQL as literals.
	public interface ISchemaReleaseMarker
	{
		// Records release as the database's release. previous is the release before it in the manifest,
		// or null for the first release (when the table holds no row yet).
		string Deploy( string release, string? previous );

		// Raises an error unless the database's recorded release is release.
		string Verify( string release );

		// Restores previous as the database's release, or removes the record when previous is null.
		string Rollback( string release, string? previous );
	}
}
