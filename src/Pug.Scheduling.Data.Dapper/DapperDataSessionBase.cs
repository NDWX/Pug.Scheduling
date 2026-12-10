using System.Data;
using Dapper;
using Pug.Application.Data;
using Pug.Effable;
using Pug.Scheduling.Data.Abstractions;
using Pug.Scheduling.Models;

namespace Pug.Scheduling.Data.Dapper
{
	// The schedule store's SQL and row mapping, shared by every Dapper provider. A provider
	// subclasses it with its dialect: the clause that locks a row read in each RowLock mode, how a
	// list parameter is matched, its current-time expression, and how stored timestamps are read back. Everything else -
	// statements, parameters, the flat row shapes and their composition into the models - is written
	// once here. The schema's SQL stays with each provider, in its Schema/<plan>/<step>.*.sql resources
	// listed by its ScheduleStoreSchema manifest.
	//
	// Occurrence statuses appear in the SQL as literals (interpolated from OccurrenceStatuses), not
	// as parameters: a partial index on a status is used only when the query states the same literal,
	// on Postgres under a generic plan and on SQLite always.
	//
	// Storage primitives only: no statement here decides anything (see IDataSession).
	public abstract class DapperDataSessionBase : ApplicationDataSession, IDataSession, IScheduleStoreSchemaSession
	{
		static DapperDataSessionBase()
		{
			SqlMapper.AddTypeHandler( new JsonTypeHandler<ActionContext<Reference>>() );
			SqlMapper.AddTypeHandler( new JsonTypeHandler<RunSummary>() );
			SqlMapper.AddTypeHandler( new JsonTypeHandler<JobOutcome>() );
		}

		// schemaReleases: the names of the provider's schema releases, oldest first (see
		// IScheduleStoreSchemaSession.SchemaReleases), which the provider takes from its manifest.
		protected DapperDataSessionBase( IDbConnection databaseSession, IReadOnlyList<string> schemaReleases )
			: base( databaseSession )
		{
			SchemaReleases = schemaReleases;
		}

		// == Dialect ==

		// Appended to a row read to lock the row in the given mode (see RowLock) until the unit
		// ends: empty for RowLock.None, and empty in every mode when the provider's write unit
		// already serializes writers (SQLite's BEGIN IMMEDIATE). of, when not null, names the aliases of
		// the tables of a join whose rows are locked, separated by commas (Postgres 'for update of o, s');
		// the other tables' rows are read without a lock.
		protected abstract string LockingReadClause( RowLock rowLock, string? of = null );

		// A predicate true when expression equals an element of the list parameter (a collection of
		// strings). Dapper hands a list to Npgsql as one array parameter, which Postgres matches with
		// '= any', and expands it into one parameter per element for other providers, which SQL
		// matches with 'in'. The list must not be empty: Dapper expands an empty one into a subquery
		// whose parameter has no type.
		protected abstract string InList( string expression, string parameter );

		// SQL expression for the database's current time at the best precision it offers, read at
		// evaluation rather than fixed at transaction start (see IDataSession.GetCurrentTimeAsync).
		// Its value is mapped by ReadTimestamp like a stored timestamp.
		protected abstract string CurrentTimeExpression { get; }

		// A query that answers whether a table named by the parameter @table exists where the connection
		// resolves an unqualified table name, as a boolean (Postgres) or 0 or 1 (SQLite). It reads the
		// catalog, never the table, so it does not fail when the table is missing.
		protected abstract string TableExistsQuery { get; }

		// Maps a timestamp as the provider returns it to the UTC DateTime the domain uses
		// (DECISIONS D12, D18). The identity by default, for providers whose column type carries
		// the offset.
		protected virtual DateTime ReadTimestamp( DateTime stored ) => stored;

		private DateTime? ReadTimestamp( DateTime? stored ) => stored is null ? null : ReadTimestamp( stored.Value );

		private ScheduleRun? ReadRun( ScheduleRun? run ) =>
			run is null
				? null
				: run with
				{
					ScheduledFor = ReadTimestamp( run.ScheduledFor ),
					Started = ReadTimestamp( run.Started ),
					Finished = ReadTimestamp( run.Finished )
				};

		private string LockClause( RowLock rowLock, string? of = null )
		{
			string clause = LockingReadClause( rowLock, of );

			return string.IsNullOrEmpty( clause ) ? string.Empty : " " + clause;
		}

		// == Row shapes ==

		// Flat row shape of the schedule table; composed into the sectioned ScheduleInfo model.
		private sealed class ScheduleRow
		{
			public string identifier { get; set; } = null!;
			public string domain { get; set; } = null!;
			public string ownerType { get; set; } = null!;
			public string owner { get; set; } = null!;
			public string name { get; set; } = null!;
			public string jobType { get; set; } = null!;
			public string? payload { get; set; }
			public string? cronExpression { get; set; }
			public long? intervalSeconds { get; set; }
			public string timeZone { get; set; } = null!;
			public DateTime? notBefore { get; set; }
			public DateTime? notAfter { get; set; }
			public string misfireHandling { get; set; } = null!;
			public long misfireThresholdSeconds { get; set; }
			public int maxAttempts { get; set; }
			public long retryBackoffSeconds { get; set; }
			public long timeoutSeconds { get; set; }
			public bool allowMultipleInstances { get; set; }
			public bool enabled { get; set; }
			public bool paused { get; set; }
			public RunSummary? lastRun { get; set; }
			public ActionContext<Reference> registration { get; set; } = null!;
			public ActionContext<Reference>? lastUpdate { get; set; }
			public ActionContext<Reference>? lastPaused { get; set; }
			public ActionContext<Reference>? lastEnabled { get; set; }
			public ActionContext<Reference>? deleted { get; set; }
		}

		// Flat row shape of the occurrence table; composed into OccurrenceInfo.
		private sealed class OccurrenceRow
		{
			public string identifier { get; set; } = null!;
			public string schedule { get; set; } = null!;
			public string domain { get; set; } = null!;
			public string jobType { get; set; } = null!;
			public bool allowMultipleInstances { get; set; }
			public DateTime scheduledFor { get; set; }
			public DateTime dueAt { get; set; }
			public string occurrenceTrigger { get; set; } = null!;
			public string status { get; set; } = null!;
			public int attempt { get; set; }
			public string? run { get; set; }
			public string? holder { get; set; }
			public DateTime? claimedAt { get; set; }
			public DateTime? leaseExpiry { get; set; }
			public string? lastResult { get; set; }
			public JobOutcome? lastOutcome { get; set; }
			public DateTime? ended { get; set; }
			public DateTime created { get; set; }
		}

		// Flat row shape of the domainExclusion table, with the listing's oldest due time.
		private sealed class DomainExclusionRow
		{
			public string domain { get; set; } = null!;
			public string? jobType { get; set; }
			public ActionContext<Reference>? added { get; set; }
			public DateTime? oldestDue { get; set; }
		}

		// Flat row shape of the domainSettings table.
		private sealed class DomainSettingsRow
		{
			public string domain { get; set; } = null!;
			public int? maximumInstances { get; set; }
			public int? maximumResumeOccurrences { get; set; }
			public ActionContext<Reference>? lastUpdate { get; set; }
		}

		private const string ScheduleColumns =
			@"identifier, domain, ownerType, owner, name, jobType, payload, cronExpression, intervalSeconds,
				timeZone, notBefore, notAfter, misfireHandling, misfireThresholdSeconds, maxAttempts,
				retryBackoffSeconds, timeoutSeconds, allowMultipleInstances, enabled, paused, lastRun, registration,
				lastUpdate, lastPaused, lastEnabled, deleted";

		// Qualified with the alias o, which every occurrence read gives the table.
		private const string OccurrenceColumns =
			@"o.identifier, o.schedule, o.domain, o.jobType, o.allowMultipleInstances, o.scheduledFor, o.dueAt,
				o.occurrenceTrigger, o.status, o.attempt, o.run, o.holder, o.claimedAt, o.leaseExpiry, o.lastResult,
				o.lastOutcome, o.ended, o.created";

		private const string RunColumns =
			@"identifier, schedule, occurrence, domain, scheduledFor, started, finished, attempt,
				runTrigger as Trigger, result, outcome, claimedBy";

		private ScheduleInfo Compose( ScheduleRow row ) =>
			new()
			{
				Identifier = row.identifier,
				Owner = new Reference { Type = row.ownerType, Identifier = row.owner },
				Definition = new ScheduleDefinition
				{
					Domain = row.domain,
					Name = row.name,
					JobType = row.jobType,
					Payload = row.payload,
					Recurrence = new Recurrence
					{
						CronExpression = row.cronExpression,
						Interval = row.intervalSeconds is null
										? null
										: TimeSpan.FromSeconds( row.intervalSeconds.Value ),
						TimeZone = row.timeZone,
						NotBefore = ReadTimestamp( row.notBefore ),
						NotAfter = ReadTimestamp( row.notAfter )
					},
					MisfirePolicy = new MisfirePolicy
					{
						Handling = row.misfireHandling,
						Threshold = TimeSpan.FromSeconds( row.misfireThresholdSeconds )
					},
					RetryPolicy = new RetryPolicy
					{
						MaximumAttempts = row.maxAttempts,
						Backoff = TimeSpan.FromSeconds( row.retryBackoffSeconds )
					},
					Timeout = TimeSpan.FromSeconds( row.timeoutSeconds ),
					AllowMultipleInstances = row.allowMultipleInstances
				},
				State = new ScheduleState
				{
					Enabled = row.enabled,
					Paused = row.paused,
					LastPaused = row.lastPaused,
					LastEnabled = row.lastEnabled,
					Deleted = row.deleted,
					LastRun = row.lastRun
				},
				Registration = row.registration,
				LastUpdate = row.lastUpdate
			};

		// The lease is the holder column with its expiry: the coordinator sets both when it claims the
		// occurrence and clears both when the claim ends.
		private OccurrenceInfo Compose( OccurrenceRow row ) =>
			new()
			{
				Identifier = row.identifier,
				Schedule = row.schedule,
				Domain = row.domain,
				JobType = row.jobType,
				AllowMultipleInstances = row.allowMultipleInstances,
				ScheduledFor = ReadTimestamp( row.scheduledFor ),
				DueAt = ReadTimestamp( row.dueAt ),
				Trigger = row.occurrenceTrigger,
				Status = row.status,
				Attempt = row.attempt,
				Run = row.run,
				Lease = row.holder is null
							? null
							: new ExecutionLease
							{
								Run = row.run!,
								ClaimedBy = row.holder,
								Expiry = ReadTimestamp( row.leaseExpiry ) ?? DateTime.MinValue
							},
				ClaimedAt = ReadTimestamp( row.claimedAt ),
				LastResult = row.lastResult,
				LastOutcome = row.lastOutcome,
				Ended = ReadTimestamp( row.ended ),
				Created = ReadTimestamp( row.created )
			};

		// The definition columns' parameter values, shared by insert and definition update.
		private static long? IntervalSeconds( Recurrence recurrence ) =>
			recurrence.Interval is null ? null : (long)recurrence.Interval.Value.TotalSeconds;

		// == Clock ==

		public async Task<DateTime> GetCurrentTimeAsync() =>
			ReadTimestamp(
				await Connection.ExecuteScalarAsync<DateTime>( $"select {CurrentTimeExpression};" ).ConfigureAwait( false ) );

		// == Schema (IScheduleStoreSchemaSession) ==

		public IReadOnlyList<string> SchemaReleases { get; }

		public async Task<string?> GetSchemaReleaseAsync()
		{
			// The catalog first: a select from a missing table would fail, and on Postgres it would also abort
			// the unit's transaction.
			bool exists = await Connection.ExecuteScalarAsync<bool>( TableExistsQuery, new { table = "schedulingSchema" } )
										.ConfigureAwait( false );

			if( !exists )
				return null;

			return await Connection.QuerySingleOrDefaultAsync<string?>( "select release from schedulingSchema where identifier = 1;" )
									.ConfigureAwait( false );
		}

		// == Schedules ==

		public Task InsertAsync( ScheduleInfo schedule )
		{
			return Connection.ExecuteAsync(
					$@"insert into schedule({ScheduleColumns})
						values(@identifier, @domain, @ownerType, @owner, @name, @jobType, @payload, @cronExpression,
							@intervalSeconds, @timeZone, @notBefore, @notAfter, @misfireHandling,
							@misfireThresholdSeconds, @maxAttempts, @retryBackoffSeconds, @timeoutSeconds,
							@allowMultipleInstances, @enabled, @paused, @lastRun, @registration, @lastUpdate, @lastPaused,
							@lastEnabled, @deleted);",
					new
					{
						identifier = schedule.Identifier,
						domain = schedule.Definition.Domain,
						ownerType = schedule.Owner.Type,
						owner = schedule.Owner.Identifier,
						name = schedule.Definition.Name,
						jobType = schedule.Definition.JobType,
						payload = schedule.Definition.Payload,
						cronExpression = schedule.Definition.Recurrence.CronExpression,
						intervalSeconds = IntervalSeconds( schedule.Definition.Recurrence ),
						timeZone = schedule.Definition.Recurrence.TimeZone,
						notBefore = schedule.Definition.Recurrence.NotBefore,
						notAfter = schedule.Definition.Recurrence.NotAfter,
						misfireHandling = schedule.Definition.MisfirePolicy.Handling,
						misfireThresholdSeconds = (long)schedule.Definition.MisfirePolicy.Threshold.TotalSeconds,
						maxAttempts = schedule.Definition.RetryPolicy.MaximumAttempts,
						retryBackoffSeconds = (long)schedule.Definition.RetryPolicy.Backoff.TotalSeconds,
						timeoutSeconds = (long)schedule.Definition.Timeout.TotalSeconds,
						allowMultipleInstances = schedule.Definition.AllowMultipleInstances,
						enabled = schedule.State.Enabled,
						paused = schedule.State.Paused,
						lastRun = schedule.State.LastRun,
						registration = schedule.Registration,
						lastUpdate = schedule.LastUpdate,
						lastPaused = schedule.State.LastPaused,
						lastEnabled = schedule.State.LastEnabled,
						deleted = schedule.State.Deleted
					}
				);
		}

		public async Task<ScheduleInfo?> GetScheduleAsync( string identifier, RowLock rowLock = RowLock.None )
		{
			ScheduleRow? row = await Connection.QueryFirstOrDefaultAsync<ScheduleRow?>(
									$"select {ScheduleColumns} from schedule where identifier = @identifier{LockClause( rowLock )};",
									new { identifier }
								).ConfigureAwait( false );

			return row is null ? null : Compose( row );
		}

		public async Task<IEnumerable<ScheduleInfo>> GetSchedulesAsync( string domain, Reference? owner = null,
																		string? jobType = null )
		{
			string filter = "domain = @domain and deleted is null";

			if( owner is not null )
				filter += " and ownerType = @ownerType and owner = @owner";

			if( jobType is not null )
				filter += " and jobType = @jobType";

			IEnumerable<ScheduleRow> rows = await Connection.QueryAsync<ScheduleRow>(
													$"select {ScheduleColumns} from schedule where {filter} order by name;",
													new { domain, ownerType = owner?.Type, owner = owner?.Identifier, jobType }
												).ConfigureAwait( false );

			return rows.Select( Compose ).ToList();
		}

		public Task UpdateDefinitionAsync( string schedule, ScheduleDefinition definition,
											ActionContext<Reference> lastUpdate )
		{
			return Connection.ExecuteAsync(
						@"update schedule set
								name = @name, jobType = @jobType, payload = @payload,
								cronExpression = @cronExpression, intervalSeconds = @intervalSeconds,
								timeZone = @timeZone, notBefore = @notBefore, notAfter = @notAfter,
								misfireHandling = @misfireHandling, misfireThresholdSeconds = @misfireThresholdSeconds,
								maxAttempts = @maxAttempts, retryBackoffSeconds = @retryBackoffSeconds,
								timeoutSeconds = @timeoutSeconds, allowMultipleInstances = @allowMultipleInstances,
								lastUpdate = @lastUpdate
							where identifier = @identifier;",
						new
						{
							identifier = schedule,
							name = definition.Name,
							jobType = definition.JobType,
							payload = definition.Payload,
							cronExpression = definition.Recurrence.CronExpression,
							intervalSeconds = IntervalSeconds( definition.Recurrence ),
							timeZone = definition.Recurrence.TimeZone,
							notBefore = definition.Recurrence.NotBefore,
							notAfter = definition.Recurrence.NotAfter,
							misfireHandling = definition.MisfirePolicy.Handling,
							misfireThresholdSeconds = (long)definition.MisfirePolicy.Threshold.TotalSeconds,
							maxAttempts = definition.RetryPolicy.MaximumAttempts,
							retryBackoffSeconds = (long)definition.RetryPolicy.Backoff.TotalSeconds,
							timeoutSeconds = (long)definition.Timeout.TotalSeconds,
							allowMultipleInstances = definition.AllowMultipleInstances,
							lastUpdate
						}
					);
		}

		public Task SetPausedAsync( string schedule, bool paused, ActionContext<Reference>? lastPaused )
		{
			return Connection.ExecuteAsync(
					"update schedule set paused = @paused, lastPaused = @lastPaused where identifier = @schedule;",
					new { schedule, paused, lastPaused }
				);
		}

		public Task SetEnabledAsync( string schedule, bool enabled, ActionContext<Reference>? lastEnabled )
		{
			return Connection.ExecuteAsync(
					"update schedule set enabled = @enabled, lastEnabled = @lastEnabled where identifier = @schedule;",
					new { schedule, enabled, lastEnabled }
				);
		}

		public Task SetDeletedAsync( string schedule, ActionContext<Reference> deleted )
		{
			return Connection.ExecuteAsync(
					"update schedule set deleted = @deleted where identifier = @schedule;",
					new { schedule, deleted }
				);
		}

		public Task SetLastRunAsync( string schedule, RunSummary lastRun )
		{
			return Connection.ExecuteAsync(
					"update schedule set lastRun = @lastRun where identifier = @schedule;",
					new { schedule, lastRun }
				);
		}

		public async Task DeleteAsync( string schedule )
		{
			// Run history and occurrences go with the schedule; explicit deletes rather than relying
			// on provider-specific foreign-key cascade enforcement.
			await Connection.ExecuteAsync(
						"delete from scheduleRun where schedule = @schedule;", new { schedule } )
					.ConfigureAwait( false );

			await Connection.ExecuteAsync(
						"delete from occurrence where schedule = @schedule;", new { schedule } )
					.ConfigureAwait( false );

			await Connection.ExecuteAsync(
						"delete from schedule where identifier = @schedule;", new { schedule } )
					.ConfigureAwait( false );
		}

		public async Task<IEnumerable<ScheduleInfo>> GetDeletedSchedulesAsync( string after, int limit )
		{
			// The partial index on deleted schedules (ixScheduleDeleted) serves it.
			IEnumerable<ScheduleRow> rows = await Connection.QueryAsync<ScheduleRow>(
													$@"select {ScheduleColumns} from schedule
														where deleted is not null and identifier > @after
														order by identifier
														limit @limit;",
													new { after, limit }
												).ConfigureAwait( false );

			return rows.Select( Compose ).ToList();
		}

		// == Occurrences ==

		public Task InsertOccurrenceAsync( OccurrenceInfo occurrence )
		{
			return Connection.ExecuteAsync(
					@"insert into occurrence(identifier, schedule, domain, jobType, allowMultipleInstances, scheduledFor, dueAt,
							occurrenceTrigger, status, attempt, run, holder, claimedAt, leaseExpiry, lastResult, lastOutcome,
							ended, created)
						values(@identifier, @schedule, @domain, @jobType, @allowMultipleInstances, @scheduledFor, @dueAt,
							@trigger, @status, @attempt, @run, @holder, @claimedAt, @leaseExpiry, @lastResult, @lastOutcome,
							@ended, @created);",
					new
					{
						identifier = occurrence.Identifier,
						schedule = occurrence.Schedule,
						domain = occurrence.Domain,
						jobType = occurrence.JobType,
						allowMultipleInstances = occurrence.AllowMultipleInstances,
						scheduledFor = occurrence.ScheduledFor,
						dueAt = occurrence.DueAt,
						trigger = occurrence.Trigger,
						status = occurrence.Status,
						attempt = occurrence.Attempt,
						run = occurrence.Run,
						holder = occurrence.Lease?.ClaimedBy,
						claimedAt = occurrence.ClaimedAt,
						leaseExpiry = occurrence.Lease?.Expiry,
						lastResult = occurrence.LastResult,
						lastOutcome = occurrence.LastOutcome,
						ended = occurrence.Ended,
						created = occurrence.Created
					}
				);
		}

		public async Task<OccurrenceInfo?> GetOccurrenceAsync( string identifier, RowLock rowLock = RowLock.None )
		{
			OccurrenceRow? row = await Connection.QueryFirstOrDefaultAsync<OccurrenceRow?>(
										$"select {OccurrenceColumns} from occurrence o where o.identifier = @identifier{LockClause( rowLock )};",
										new { identifier }
									).ConfigureAwait( false );

			return row is null ? null : Compose( row );
		}

		// The most schedules one read of GetOccurrencesAsync passes. SQLite takes at most 32,766
		// parameters in a statement, and the expansion of a list (InList) uses one per element.
		private const int ScheduleBatch = 500;

		public async Task<IEnumerable<OccurrenceInfo>> GetOccurrencesAsync( IReadOnlyCollection<string> schedules,
																			IReadOnlyCollection<string> statuses )
		{
			List<OccurrenceInfo> occurrences = new();

			// An empty list selects nothing, and cannot be passed (InList).
			if( statuses.Count == 0 )
				return occurrences;

			// In batches, so a listing of a domain's schedules stays within SQLite's parameter limit. A
			// schedule's occurrences all come from one batch, so each schedule's stay in order.
			foreach( string[] batch in schedules.Chunk( ScheduleBatch ) )
			{
				IEnumerable<OccurrenceRow> rows = await Connection.QueryAsync<OccurrenceRow>(
														$@"select {OccurrenceColumns} from occurrence o
															where {InList( "o.schedule", "@batch" )} and {InList( "o.status", "@statuses" )}
															order by o.schedule, o.scheduledFor;",
														new { batch, statuses }
													).ConfigureAwait( false );

				occurrences.AddRange( rows.Select( Compose ) );
			}

			return occurrences;
		}

		public async Task<IEnumerable<OccurrenceInfo>> GetOccurrencesAfterAsync( string schedule, DateTime after )
		{
			// The unique (schedule, scheduledFor) index serves it.
			IEnumerable<OccurrenceRow> rows = await Connection.QueryAsync<OccurrenceRow>(
												$@"select {OccurrenceColumns} from occurrence o
													where o.schedule = @schedule and o.scheduledFor > @after
													order by o.scheduledFor;",
												new { schedule, after }
											).ConfigureAwait( false );

			return rows.Select( Compose ).ToList();
		}

		public async Task<DateTime?> GetLatestScheduledForAsync( string schedule, IReadOnlyCollection<string> triggers )
		{
			// An empty list selects nothing, and cannot be passed (InList).
			if( triggers.Count == 0 )
				return null;

			// Read as a row, not a scalar: a scalar max over SQLite's text column would come back as a
			// string. The unique (schedule, scheduledFor) index serves it.
			OccurrenceRow? row = await Connection.QueryFirstOrDefaultAsync<OccurrenceRow?>(
									$@"select {OccurrenceColumns} from occurrence o
										where o.schedule = @schedule and {InList( "o.occurrenceTrigger", "@triggers" )}
										order by o.scheduledFor desc limit 1;",
									new { schedule, triggers }
								).ConfigureAwait( false );

			return row is null ? null : ReadTimestamp( row.scheduledFor );
		}

		// The claim's pre-filter (see IDataSession.GetHeldClaimDomainsAsync), as conditions on occurrences.
		// RunningStatuses is written exactly as in the ixOccurrenceRunning index's predicate, so both
		// providers match the index (SQLite only when the query repeats the term).
		private static readonly string RunningStatuses =
			$"('{OccurrenceStatuses.InProgress}', '{OccurrenceStatuses.Pausing}', '{OccurrenceStatuses.Cancelling}')";

		// For a PENDING occurrence aliased o: no other occurrence of its schedule is running.
		private static readonly string NoRunningSibling =
			$"not exists (select 1 from occurrence r where r.schedule = o.schedule and r.status in {RunningStatuses})";

		// For a PENDING occurrence aliased o: fewer of its schedule's occurrences run than its domain's
		// instance limit, the stored DomainSettings.MaximumInstances or, when the domain set none,
		// @defaultMaximumInstances (the caller's DomainSettings.DefaultMaximumInstances: the store holds
		// no default of its own). The count is read through ixOccurrenceSchedule (schedule, status), a
		// handful of rows per schedule; the limit by the domainSettings primary key.
		private static readonly string FewerRunningThanTheLimit =
			$"(select count(*) from occurrence r where r.schedule = o.schedule and r.status in {RunningStatuses}) < " +
			"coalesce((select d.maximumInstances from domainSettings d where d.domain = o.domain), @defaultMaximumInstances)";

		// For an occurrence aliased o: no DomainExclusion covers it, by its domain and its job type (the
		// occurrence's copy). Read through uxDomainExclusion, whose leading column is the domain.
		private const string NotExcluded =
			"not exists (select 1 from domainExclusion e where e.domain = o.domain and (e.jobType is null or e.jobType = o.jobType))";

		// The held candidates: running, and held by the caller or with a lapsed lease; with exclusions
		// applied (a shared claim), a lapsed one an exclusion covers is left to the domain's dedicated
		// claims, while the caller's own is never left out (it may hold an unrecorded success to replay).
		// The 'or' is read through the running statuses' partial index, which holds about one row per
		// working worker, so it is no scan of the table on SQLite.
		private static string HeldCandidates( bool applyExclusions ) =>
			$"o.status in {RunningStatuses} and (o.holder = @holder or (o.leaseExpiry <= @now" +
			( applyExclusions ? $" and {NotExcluded}))" : "))" );

		// The due candidates, by ClaimRules.Decide's instance limit: an occurrence of a single-instance
		// schedule when nothing of its schedule runs, one of a multi-instance schedule when fewer run than
		// its domain's limit. The flag tested is the occurrence's copy (OccurrenceInfo.AllowMultipleInstances).
		// The due domains' read and the due candidate read both use it, so a domain whose due work is all at
		// its limit is never offered: it would yield nothing. With exclusions applied, covered work is left
		// out.
		private static string DueCandidates( bool applyExclusions ) =>
			$"o.status = '{OccurrenceStatuses.Pending}' and o.dueAt <= @now and " +
			$"((not o.allowMultipleInstances and {NoRunningSibling}) or (o.allowMultipleInstances and {FewerRunningThanTheLimit}))" +
			( applyExclusions ? $" and {NotExcluded}" : string.Empty );

		// The job-type filter and the exclusions are appended rather than written '@jobType is null or
		// …': a null parameter carries no type, which Npgsql rejects, and the unfiltered read keeps the
		// plain index plans. An empty exclusion list is left out (InList).
		private string Filters( string? jobType, IReadOnlyCollection<string> excluded ) =>
			( jobType is null ? string.Empty : " and o.jobType = @jobType" ) +
			( excluded.Count == 0 ? string.Empty : $" and not {InList( "o.identifier", "@excluded" )}" );

		// The claim's candidate reads (IDataSession) select an occurrence joined to its schedule. The join
		// adds one primary-key lookup of the schedule per occurrence the read visits.
		private const string CandidateFrom = "occurrence o join schedule s on s.identifier = o.schedule";

		// The rows a candidate read locks (IDataSession):
		// - skipping (RowLock.SkipLocked): the occurrence's and the schedule's ('of o, s'). It never waits,
		//   so the order in which the database takes the two locks cannot make a cycle. Locking the
		//   occurrence too means a row a peer changed meanwhile (claimed it) is read again as committed and
		//   checked against the read's conditions inside the same statement, which then moves on to the
		//   next row instead of returning a stale candidate.
		// - waiting (RowLock.Wait): the schedule's alone ('of s'), so the unit never holds an occurrence while
		//   it waits for a schedule (the lock order of every unit: schedule, then occurrence).
		private string CandidateLockClause( RowLock rowLock ) =>
			LockClause( rowLock, rowLock == RowLock.SkipLocked ? "o, s" : "s" );

		// The shape of a row of GetHeldClaimDomainsAsync: ownHeld is 1 or 0, which both providers return
		// as an integer.
		private sealed class ClaimDomainRow
		{
			public string domain { get; set; } = null!;
			public long ownHeld { get; set; }
		}

		public async Task<IEnumerable<ClaimDomain>> GetHeldClaimDomainsAsync( DateTime now, string holder, string? jobType,
																			bool applyExclusions )
		{
			string jobTypeFilter = jobType is null ? string.Empty : " and o.jobType = @jobType";

			// The running statuses' small partial index (ixOccurrenceRunning), about one row per working
			// worker.
			IEnumerable<ClaimDomainRow> rows = await Connection.QueryAsync<ClaimDomainRow>(
													$@"select o.domain, max(case when o.holder = @holder then 1 else 0 end) as ownHeld
														from occurrence o
														where {HeldCandidates( applyExclusions )}{jobTypeFilter}
														group by o.domain;",
													new { now, holder, jobType }
												).ConfigureAwait( false );

			return rows.Select( row => new ClaimDomain( row.domain, row.ownHeld != 0 ) ).ToList();
		}

		// The shape of a row of GetDueClaimDomainsAsync: fromFirst is 1 for a domain the scan reached after
		// wrapping round to the first domain, 0 otherwise.
		private sealed class DueClaimDomainRow
		{
			public string domain { get; set; } = null!;
			public long fromFirst { get; set; }
		}

		public async Task<IEnumerable<(string Domain, bool FromFirst)>> GetDueClaimDomainsAsync(
			DateTime now, string? jobType, int defaultMaximumInstances, bool applyExclusions, string? after, bool wrap,
			int limit )
		{
			string jobTypeFilter = jobType is null ? string.Empty : " and o.jobType = @jobType";
			string afterFilter = after is null ? string.Empty : " and o.domain > @after";

			// The probe of one domain aliased p: does it hold a due candidate? A scalar subquery with 'limit
			// 1' rather than 'exists': Postgres may turn an 'exists' into a semi join that reads every
			// PENDING row of the domain (measured for #54, D33), and it never does that to a scalar
			// subquery. It reads the same index by due time and stops at the first candidate.
			string due = $@"(select 1 from occurrence o
								where o.domain = p.domain and {DueCandidates( applyExclusions )}{jobTypeFilter}
								limit 1) is not null";

			// A loose index scan over the distinct domains of the PENDING partial index (ixOccurrenceDue,
			// domain first): each recursive step moves to the next domain by one 'min' over the index, so it
			// reads one entry per domain rather than every PENDING row. The first 'min' and the step are
			// written alike, as scalar subqueries, because SQLite allows no 'limit' in a compound select's
			// member. fromAfter scans from after; fromFirst, only with wrap, from the first domain.
			string Step( string name, string filter ) =>
				$@"{name}(domain) as (
						select (select min(o.domain) from occurrence o where o.status = '{OccurrenceStatuses.Pending}'{filter})
						union all
						select (select min(o.domain) from occurrence o
								where o.status = '{OccurrenceStatuses.Pending}' and o.domain > s.domain)
						from {name} s
						where s.domain is not null
					)";

			string fromFirstScan = !wrap || after is null
								? string.Empty
								: $@"
									union all
									select p.domain, 1 as fromFirst from fromFirst p where p.domain is not null and {due}";

			// What bounds it: both providers produce a recursive query's rows one step at a time, as the
			// outer query asks for them (Postgres's CTE scans and Append, SQLite's co-routines and compound
			// select), and the outer 'limit' stops asking once limit domains qualified. So the scan from the
			// first domain is read only when the scan from after ended first, and one read visits the
			// domains up to the limit-th with due work, never every tenant at once. The rows come in the
			// order the scans step, each ascending in the store's collation, the domains after after first;
			// the caller continues the next window from the last one. An 'order by' would make the outer
			// query read every scan whole first.
			IEnumerable<DueClaimDomainRow> rows = await Connection.QueryAsync<DueClaimDomainRow>(
													$@"with recursive {Step( "fromAfter", afterFilter )}{( fromFirstScan.Length == 0 ? string.Empty : ", " + Step( "fromFirst", string.Empty ) )}
														select domain, fromFirst from (
															select p.domain, 0 as fromFirst from fromAfter p where p.domain is not null and {due}{fromFirstScan}
														) dueDomain
														limit @limit;",
													new { now, jobType, defaultMaximumInstances, after, limit }
												).ConfigureAwait( false );

			return rows.Select( row => ( row.domain, row.fromFirst != 0 ) ).ToList();
		}

		public async Task<OccurrenceInfo?> GetHeldClaimCandidateAsync( string domain, DateTime now, string holder,
																		string? jobType, bool applyExclusions,
																		IReadOnlyCollection<string> excluded, RowLock rowLock )
		{
			// The priority rule (IDataSession): the caller's own claim first, then the oldest lapse.
			OccurrenceRow? row = await Connection.QueryFirstOrDefaultAsync<OccurrenceRow?>(
										$@"select {OccurrenceColumns} from {CandidateFrom}
											where o.domain = @domain and {HeldCandidates( applyExclusions )}{Filters( jobType, excluded )}
											order by case when o.holder = @holder then 0 else 1 end, o.leaseExpiry
											limit 1{CandidateLockClause( rowLock )};",
										new { domain, now, holder, jobType, excluded }
									).ConfigureAwait( false );

			return row is null ? null : Compose( row );
		}

		public async Task<OccurrenceInfo?> GetDueClaimCandidateAsync( string domain, DateTime now, string? jobType,
																	int defaultMaximumInstances, bool applyExclusions,
																	IReadOnlyCollection<string> excluded, RowLock rowLock )
		{
			// The priority rule (IDataSession): oldest due time first; a MANUAL occurrence has no
			// priority of its own.
			OccurrenceRow? row = await Connection.QueryFirstOrDefaultAsync<OccurrenceRow?>(
										$@"select {OccurrenceColumns} from {CandidateFrom}
											where o.domain = @domain and {DueCandidates( applyExclusions )}{Filters( jobType, excluded )}
											order by o.dueAt
											limit 1{CandidateLockClause( rowLock )};",
										new { domain, now, jobType, defaultMaximumInstances, excluded }
									).ConfigureAwait( false );

			return row is null ? null : Compose( row );
		}

		public Task UpdateOccurrenceAsync( OccurrenceInfo occurrence )
		{
			return Connection.ExecuteAsync(
					@"update occurrence set
							status = @status, dueAt = @dueAt, attempt = @attempt, run = @run, holder = @holder,
							claimedAt = @claimedAt, leaseExpiry = @leaseExpiry, lastResult = @lastResult,
							lastOutcome = @lastOutcome, ended = @ended
						where identifier = @identifier;",
					new
					{
						identifier = occurrence.Identifier,
						status = occurrence.Status,
						dueAt = occurrence.DueAt,
						attempt = occurrence.Attempt,
						run = occurrence.Run,
						holder = occurrence.Lease?.ClaimedBy,
						claimedAt = occurrence.ClaimedAt,
						leaseExpiry = occurrence.Lease?.Expiry,
						lastResult = occurrence.LastResult,
						lastOutcome = occurrence.LastOutcome,
						ended = occurrence.Ended
					}
				);
		}

		public Task SetLeaseExpiryAsync( string occurrence, DateTime expiry )
		{
			return Connection.ExecuteAsync(
					"update occurrence set leaseExpiry = @expiry where identifier = @occurrence;",
					new { occurrence, expiry }
				);
		}

		public Task DeleteOccurrencesAsync( IReadOnlyCollection<string> identifiers )
		{
			// An empty list deletes nothing, and cannot be passed (InList).
			if( identifiers.Count == 0 )
				return Task.CompletedTask;

			return Connection.ExecuteAsync(
					$"delete from occurrence where {InList( "identifier", "@identifiers" )};", new { identifiers } );
		}

		public Task SetOccurrenceStatusAsync( IReadOnlyCollection<string> occurrences, string status, DateTime? ended )
		{
			// An empty list changes nothing, and cannot be passed (InList).
			if( occurrences.Count == 0 )
				return Task.CompletedTask;

			return Connection.ExecuteAsync(
					$"update occurrence set status = @status, ended = @ended where {InList( "identifier", "@occurrences" )};",
					new { occurrences, status, ended } );
		}

		public Task SetOccurrenceCopiesAsync( IReadOnlyCollection<string> occurrences, string jobType,
											bool allowMultipleInstances )
		{
			// An empty list changes nothing, and cannot be passed (InList).
			if( occurrences.Count == 0 )
				return Task.CompletedTask;

			return Connection.ExecuteAsync(
					$@"update occurrence set jobType = @jobType, allowMultipleInstances = @allowMultipleInstances
						where {InList( "identifier", "@occurrences" )};",
					new { occurrences, jobType, allowMultipleInstances } );
		}

		public async Task<IEnumerable<string>> GetSchedulesWithEndedOccurrencesAsync( DateTime endedBefore, string after,
																					int limit )
		{
			// The partial index on ended occurrences (ixOccurrenceEnded, schedule then ended) holds only
			// ended rows, in schedule order, so the page is read from it without touching live ones.
			IEnumerable<string> schedules = await Connection.QueryAsync<string>(
												@"select distinct o.schedule from occurrence o
													where o.ended < @endedBefore and o.schedule > @after
													order by o.schedule
													limit @limit;",
												new { endedBefore, after, limit }
											).ConfigureAwait( false );

			return schedules.ToList();
		}

		public async Task<IEnumerable<OccurrenceInfo>> GetEndedOccurrencesAsync( string schedule, DateTime endedBefore,
																				IReadOnlyCollection<string> excluded, int limit )
		{
			// ixOccurrenceEnded (schedule, ended) serves both the condition and the order. An empty
			// exclusion list is left out (InList).
			string exclusions = excluded.Count == 0 ? string.Empty : $" and not {InList( "o.identifier", "@excluded" )}";

			IEnumerable<OccurrenceRow> rows = await Connection.QueryAsync<OccurrenceRow>(
												$@"select {OccurrenceColumns} from occurrence o
													where o.schedule = @schedule and o.ended < @endedBefore{exclusions}
													order by o.ended
													limit @limit;",
												new { schedule, endedBefore, excluded, limit }
											).ConfigureAwait( false );

			return rows.Select( Compose ).ToList();
		}

		// == Runs ==

		public Task InsertRunAsync( ScheduleRun run )
		{
			return Connection.ExecuteAsync(
					@"insert into scheduleRun(identifier, schedule, occurrence, domain, scheduledFor, started, finished,
							attempt, runTrigger, result, outcome, claimedBy)
						values(@identifier, @schedule, @occurrence, @domain, @scheduledFor, @started, @finished,
							@attempt, @trigger, @result, @outcome, @claimedBy);",
					new
					{
						identifier = run.Identifier,
						schedule = run.Schedule,
						occurrence = run.Occurrence,
						domain = run.Domain,
						scheduledFor = run.ScheduledFor,
						started = run.Started,
						finished = run.Finished,
						attempt = run.Attempt,
						trigger = run.Trigger,
						result = run.Result,
						outcome = run.Outcome,
						claimedBy = run.ClaimedBy
					}
				);
		}

		public async Task<ScheduleRun?> GetRunAsync( string identifier )
		{
			return ReadRun(
					await Connection.QueryFirstOrDefaultAsync<ScheduleRun?>(
									$"select {RunColumns} from scheduleRun where identifier = @identifier;",
									new { identifier }
								)
								.ConfigureAwait( false )
				);
		}

		public async Task<IEnumerable<ScheduleRun>> GetRunsAsync( string schedule, DateTime? from = null,
																DateTime? to = null )
		{
			string filter = "schedule = @schedule";

			if( from is not null )
				filter += " and started >= @from";

			if( to is not null )
				filter += " and started <= @to";

			IEnumerable<ScheduleRun> runs = await Connection.QueryAsync<ScheduleRun>(
													$"select {RunColumns} from scheduleRun where {filter} order by started desc;",
													new { schedule, from, to }
												).ConfigureAwait( false );

			return runs.Select( run => ReadRun( run )! ).ToList();
		}

		public Task FinishRunAsync( string run, DateTime finished, string result, JobOutcome? outcome )
		{
			return Connection.ExecuteAsync(
					"update scheduleRun set finished = @finished, result = @result, outcome = @outcome where identifier = @run;",
					new { run, finished, result, outcome }
				);
		}

		public Task DeleteRunsAsync( IReadOnlyCollection<string> occurrences )
		{
			// An empty list deletes nothing, and cannot be passed (InList). ixScheduleRunOccurrence serves it.
			if( occurrences.Count == 0 )
				return Task.CompletedTask;

			return Connection.ExecuteAsync(
					$"delete from scheduleRun where {InList( "occurrence", "@occurrences" )};", new { occurrences } );
		}

		// == Domain settings ==

		public async Task<DomainSettings?> GetDomainSettingsAsync( string domain )
		{
			DomainSettingsRow? row = await Connection.QueryFirstOrDefaultAsync<DomainSettingsRow?>(
										@"select domain, maximumInstances, maximumResumeOccurrences, lastUpdate
											from domainSettings where domain = @domain;",
										new { domain }
									).ConfigureAwait( false );

			return row is null
						? null
						: new DomainSettings
						{
							Domain = row.domain,
							MaximumInstances = row.maximumInstances,
							MaximumResumeOccurrences = row.maximumResumeOccurrences,
							LastUpdate = row.lastUpdate
						};
		}

		public Task SetDomainSettingsAsync( DomainSettings settings )
		{
			// One statement on both providers (Postgres and SQLite 3.24 and later): an upsert keyed by the
			// domain, so two first writes of one domain cannot both insert.
			return Connection.ExecuteAsync(
					@"insert into domainSettings(domain, maximumInstances, maximumResumeOccurrences, lastUpdate)
						values(@domain, @maximumInstances, @maximumResumeOccurrences, @lastUpdate)
						on conflict(domain) do update set
							maximumInstances = excluded.maximumInstances,
							maximumResumeOccurrences = excluded.maximumResumeOccurrences,
							lastUpdate = excluded.lastUpdate;",
					new
					{
						domain = settings.Domain,
						maximumInstances = settings.MaximumInstances,
						maximumResumeOccurrences = settings.MaximumResumeOccurrences,
						lastUpdate = settings.LastUpdate
					}
				);
		}

		// == Domain exclusions ==

		public async Task<IEnumerable<DomainExclusion>> GetDomainExclusionsAsync( string? domain, DateTime? dueBy )
		{
			string filter = domain is null ? string.Empty : " where e.domain = @domain";

			// Each exclusion's oldest due time is read from the PENDING partial index ixOccurrenceDue
			// (domain, dueAt), in due-time order, stopping at the first row whose job type the exclusion
			// covers: an administrator's listing, not a claim's path. Like the claim's reads, the subquery
			// mirrors a rule (see IDataSession.GetDomainExclusionsAsync): the exclusion's coverage, its
			// domain and its job type or every one, which ClaimRules.Decide decides for the claim. It
			// decides nothing here; the value is only shown. It is read as a column of a row, as
			// GetLatestScheduledForAsync reads a time, never as a scalar: SQLite returns a time as text,
			// which the row mapping converts. Exclusions are few, so the listing reads them all.
			string oldestDue = dueBy is null
									? "null"
									: $@"(select o.dueAt from occurrence o
											where o.status = '{OccurrenceStatuses.Pending}' and o.domain = e.domain and o.dueAt <= @dueBy
												and (e.jobType is null or o.jobType = e.jobType)
											order by o.dueAt limit 1)";

			IEnumerable<DomainExclusionRow> rows = await Connection.QueryAsync<DomainExclusionRow>(
														$@"select e.domain, e.jobType, e.added, {oldestDue} as oldestDue
															from domainExclusion e{filter}
															order by e.domain, coalesce(e.jobType, '');",
														new { domain, dueBy }
													).ConfigureAwait( false );

			return rows.Select(
							row => new DomainExclusion
							{
								Domain = row.domain,
								JobType = row.jobType,
								Added = row.added,
								OldestDue = ReadTimestamp( row.oldestDue )
							} )
						.ToList();
		}

		public Task InsertDomainExclusionAsync( DomainExclusion exclusion )
		{
			// One statement on both providers (Postgres, and SQLite 3.24 and later): the unique index on
			// (domain, coalesce(jobType, '')) (uxDomainExclusion) refuses a second exclusion of the same
			// job type, or a second of every job type, and 'do nothing' keeps the first, so two first
			// adds of one exclusion cannot both insert.
			return Connection.ExecuteAsync(
					@"insert into domainExclusion(domain, jobType, added) values(@domain, @jobType, @added)
						on conflict do nothing;",
					new { domain = exclusion.Domain, jobType = exclusion.JobType, added = exclusion.Added }
				);
		}

		public Task DeleteDomainExclusionAsync( string domain, string? jobType )
		{
			// 'jobType = @jobType' never matches a null jobType, and a null parameter carries no type,
			// which Npgsql rejects: the exclusion of every job type is addressed by its own predicate.
			string jobTypeMatch = jobType is null ? "jobType is null" : "jobType = @jobType";

			return Connection.ExecuteAsync(
					$"delete from domainExclusion where domain = @domain and {jobTypeMatch};",
					new { domain, jobType }
				);
		}
	}
}
