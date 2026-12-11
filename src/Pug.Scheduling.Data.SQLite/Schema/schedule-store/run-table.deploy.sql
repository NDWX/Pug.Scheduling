create table scheduleRun(
	identifier text not null primary key,
	schedule text not null,
	occurrence text not null,
	domain text not null,
	scheduledFor text not null,
	started text not null,
	finished text,
	attempt integer not null,
	runTrigger text not null,
	result text,
	outcome text,
	claimedBy text
);
create unique index uxScheduleRunFire on scheduleRun(schedule, scheduledFor, attempt)
	where result is null or result <> 'ABORTED';
create index ixScheduleRunSchedule on scheduleRun(schedule, started desc);
create index ixScheduleRunOccurrence on scheduleRun(occurrence);
