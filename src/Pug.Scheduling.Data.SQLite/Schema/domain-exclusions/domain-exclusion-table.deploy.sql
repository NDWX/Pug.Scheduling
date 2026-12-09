create table domainExclusion(
	domain text not null,
	jobType text,
	added text not null
);
create unique index uxDomainExclusion on domainExclusion(domain, coalesce(jobType, ''));
