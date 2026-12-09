select 1 from ( select identifier, schedule, domain, jobType, allowMultipleInstances, scheduledFor, dueAt, occurrenceTrigger, status, attempt, run, holder, claimedAt, leaseExpiry, lastResult, lastOutcome, ended, created from occurrence where 0 )
union all select 1 from occurrence indexed by uxOccurrence where schedule = ''
union all select 1 from occurrence indexed by ixOccurrenceSchedule where schedule = ''
union all select 1 from occurrence indexed by ixOccurrenceDue where status = 'PENDING' and domain = ''
union all select 1 from occurrence indexed by ixOccurrenceJobTypeDue where status = 'PENDING' and domain = ''
union all select 1 from occurrence indexed by ixOccurrenceRunning where status in ('IN_PROGRESS', 'PAUSING', 'CANCELLING') and domain = ''
union all select 1 from occurrence indexed by ixOccurrenceEnded where ended is not null and schedule = ''
limit 0;
