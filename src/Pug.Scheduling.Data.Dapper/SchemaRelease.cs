namespace Pug.Scheduling.Data.Dapper
{
	// The plans a package release shipped, in the order they run. A release is named after the package
	// version that shipped it (a semantic version such as 0.1.0) and is assigned only when that version
	// is released. Once released, its steps must never change: a fix is a new step in a later release.
	public sealed class SchemaRelease
	{
		public SchemaRelease( string name, IReadOnlyList<SchemaPlan> plans )
		{
			Name = name;
			Plans = plans;
		}

		public string Name { get; }

		public IReadOnlyList<SchemaPlan> Plans { get; }
	}
}
