create table domainSettings(
	domain character varying not null primary key,
	maximumInstances integer,
	maximumResumeOccurrences integer,
	lastUpdate character varying
);
