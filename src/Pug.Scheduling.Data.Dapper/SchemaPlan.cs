namespace Pug.Scheduling.Data.Dapper
{
	// A plan groups the steps of one schema change (one issue or task) in the order they run, and names
	// the plans whose objects those steps need. Plan and step names are kebab-case; each step's SQL is
	// read from the provider's embedded resources Schema/<plan>/<step>.{deploy,verify,rollback}.sql
	// by the SchemaManifest that lists the plan.
	public sealed class SchemaPlan
	{
		public SchemaPlan( string name, IReadOnlyList<string> requires, IReadOnlyList<string> steps )
		{
			Name = name;
			Requires = requires;
			Steps = steps;
		}

		public string Name { get; }

		// The plans that must be deployed before this one: each must come earlier in the manifest.
		public IReadOnlyList<string> Requires { get; }

		// The names of the plan's steps, in the order they run.
		public IReadOnlyList<string> Steps { get; }
	}
}
