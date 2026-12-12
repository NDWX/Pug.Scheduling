select 1 from ( select domain, jobType, added from domainExclusion where 0 )
union all select 1 from domainExclusion indexed by uxDomainExclusion where domain = ''
limit 0;
