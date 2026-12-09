namespace Pug.Scheduling.Data.Dapper
{
	// One step of a store's schema: the SQL that deploys it, the SQL that verifies the deploy took
	// effect (it raises an error otherwise), and the SQL that rolls it back. A step belongs to a plan,
	// and its identity, "plan/step", is fixed when the step is written: it never names a release, so the
	// entry a migration tool's journal keeps for the step never changes. A release's closing marker step
	// is the one exception to the "plan/step" shape: its identity is "<release>/schema-release"
	// (see SchemaManifest).
	public sealed class SchemaStep
	{
		public SchemaStep( string plan, string name, string deploy, string verify, string rollback )
		{
			Plan = plan;
			Name = name;
			Identity = $"{plan}/{name}";
			Deploy = deploy;
			Verify = verify;
			Rollback = rollback;

			// The one composition of a step's SQL, used by every consumer that applies steps as single
			// scripts (DbUp, GetSchemaUpgradeScripts(), the DBA file): the verify runs in the deploy's
			// transaction, so a deploy that did not take effect fails and rolls the whole step back.
			Script = deploy + "\n\n" + verify;
		}

		public string Plan { get; }

		public string Name { get; }

		public string Identity { get; }

		public string Deploy { get; }

		public string Verify { get; }

		public string Rollback { get; }

		public string Script { get; }
	}
}
