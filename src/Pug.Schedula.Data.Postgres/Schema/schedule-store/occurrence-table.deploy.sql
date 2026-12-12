create table occurrence(
	identifier character varying not null primary key,
	schedule character varying not null,
	domain character varying not null,
	jobType character varying not null,
	allowMultipleInstances boolean not null default false,
	scheduledFor timestamp with time zone not null,
	dueAt timestamp with time zone not null,
	occurrenceTrigger character varying not null,
	status character varying not null,
	attempt integer not null,
	run character varying,
	holder character varying,
	claimedAt timestamp with time zone,
	leaseExpiry timestamp with time zone,
	lastResult character varying,
	lastOutcome character varying,
	ended timestamp with time zone,
	created timestamp with time zone not null
) with (fillfactor = 90);
create unique index uxOccurrence on occurrence(schedule, scheduledFor);
create index ixOccurrenceSchedule on occurrence(schedule, status);
create index ixOccurrenceDue on occurrence(domain, dueAt) where status = 'PENDING';
create index ixOccurrenceJobTypeDue on occurrence(domain, jobType, dueAt) where status = 'PENDING';
create index ixOccurrenceRunning on occurrence(domain)
	where status in ('IN_PROGRESS', 'PAUSING', 'CANCELLING');
create index ixOccurrenceEnded on occurrence(schedule, ended) where ended is not null;
