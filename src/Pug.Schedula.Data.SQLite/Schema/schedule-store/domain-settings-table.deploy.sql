create table domainSettings(
	domain text not null primary key,
	maximumInstances integer,
	maximumResumeOccurrences integer,
	lastUpdate text
);
