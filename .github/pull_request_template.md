Closes #

<!-- What this pull request changes, and why. -->

## Checklist
- [ ] The gate passes: `dotnet build Pug.Scheduling.slnx -warnaserror -m:1` with no warnings, and
      `dotnet test tests/Pug.Scheduling.Tests` on SQLite and Postgres.
- [ ] If the store's SQL needs a new or changed table, column or index: a schema plan adds it, with the
      same plan and step names on both providers, each step with a deploy, a verify that raises an error
      on failure, and a rollback that is the exact inverse of the deploy
      ([docs/schema-steps.md](https://github.com/NDWX/Pug.Scheduling/blob/develop/docs/schema-steps.md)).
- [ ] If a plan that no release has shipped was edited: named here, so development databases that
      applied its earlier form get recreated.
- [ ] No released step changed (`SchemaLockTests` passes).
- [ ] Docs, `CLAUDE.md` and `docs/DECISIONS.md` are updated where behaviour or a decision changed.
