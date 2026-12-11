create table scheduleRun(
	identifier character varying not null primary key,
	schedule character varying not null,
	occurrence character varying not null,
	domain character varying not null,
	scheduledFor timestamp with time zone not null,
	started timestamp with time zone not null,
	finished timestamp with time zone,
	attempt integer not null,
	runTrigger character varying not null,
	result character varying,
	outcome character varying,
	claimedBy character varying
);
create unique index uxScheduleRunFire on scheduleRun(schedule, scheduledFor, attempt)
	where result is null or result <> 'ABORTED';
create index ixScheduleRunSchedule on scheduleRun(schedule, started desc);
create index ixScheduleRunOccurrence on scheduleRun(occurrence);
