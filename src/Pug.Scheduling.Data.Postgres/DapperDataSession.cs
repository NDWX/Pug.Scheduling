using System.Data;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Data.Dapper;

namespace Pug.Scheduling.Data.Postgres
{
	// The PostgreSQL dialect of the schedule store. Npgsql enlists in the ambient TransactionScope
	// natively, so unlike SQLite this session needs no enlistment of its own; timestamptz columns
	// come back as UTC, so timestamps are read as stored.
	public class DapperDataSession : DapperDataSessionBase
	{
		public DapperDataSession( IDbConnection databaseSession )
			: this( databaseSession, ScheduleStoreSchema.Manifest.Releases.Select( release => release.Name ).ToArray() )
		{
		}

		// The seam DapperData uses: schemaReleases are the release names the session reports
		// (IScheduleStoreSchemaSession.SchemaReleases), the manifest's in production and the tests' own in
		// the start-up check's tests.
		internal DapperDataSession( IDbConnection databaseSession, IReadOnlyList<string> schemaReleases )
			: base( databaseSession, schemaReleases )
		{
		}

		// Holds the row's lock until the unit's transaction ends, so a read the unit then acts on
		// cannot be overtaken by a concurrent writer under READ COMMITTED. 'for update' waits for a
		// concurrent holder and then reads the row as it committed; 'skip locked' returns no row
		// instead of waiting, so a held row reads like a missing one.
		// With of, only the named tables' rows of a join are locked ('for update of o, s'); a locked row
		// that changed after the statement began is read again as committed (and the statement's conditions
		// checked again), while the other tables' rows stay as first read.
		protected override string LockingReadClause( RowLock rowLock, string? of = null ) =>
			rowLock switch
			{
				RowLock.None => string.Empty,
				RowLock.Wait => of is null ? "for update" : $"for update of {of}",
				RowLock.SkipLocked => of is null ? "for update skip locked" : $"for update of {of} skip locked",
				_ => throw new ArgumentOutOfRangeException( nameof(rowLock), rowLock, null )
			};

		// Dapper passes a list to Npgsql as one text[] parameter.
		protected override string InList( string expression, string parameter ) => $"{expression} = any({parameter})";

		// clock_timestamp(), not now(): now() is the transaction's start, which a unit that waited
		// on a row lock has long passed. Microsecond precision, timestamptz, so it comes back UTC.
		protected override string CurrentTimeExpression => "clock_timestamp()";

		// to_regclass resolves an unqualified name through the connection's search_path, like the store's
		// own statements, and folds it to lower case, as the unquoted names of the schema's DDL were; it
		// answers null, not an error, when no such relation exists.
		protected override string TableExistsQuery => "select to_regclass( @table ) is not null;";
	}
}
