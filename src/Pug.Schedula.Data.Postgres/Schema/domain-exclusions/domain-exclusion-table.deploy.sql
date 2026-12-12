create table domainExclusion(
	domain character varying not null,
	jobType character varying,
	added character varying not null
);
create unique index uxDomainExclusion on domainExclusion(domain, coalesce(jobType, ''));
