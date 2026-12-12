create table occurrence(
	identifier text not null primary key,
	schedule text not null,
	domain text not null,
	jobType text not null,
	allowMultipleInstances integer not null default 0,
	scheduledFor text not null,
	dueAt text not null,
	occurrenceTrigger text not null,
	status text not null,
	attempt integer not null,
	run text,
	holder text,
	claimedAt text,
	leaseExpiry text,
	lastResult text,
	lastOutcome text,
	ended text,
	created text not null
);
create unique index uxOccurrence on occurrence(schedule, scheduledFor);
create index ixOccurrenceSchedule on occurrence(schedule, status);
create index ixOccurrenceDue on occurrence(domain, dueAt) where status = 'PENDING';
create index ixOccurrenceJobTypeDue on occurrence(domain, jobType, dueAt) where status = 'PENDING';
create index ixOccurrenceRunning on occurrence(domain)
	where status in ('IN_PROGRESS', 'PAUSING', 'CANCELLING');
create index ixOccurrenceEnded on occurrence(schedule, ended) where ended is not null;
