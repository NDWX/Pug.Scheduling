select 1 from ( select identifier, domain, ownerType, owner, name, jobType, payload, cronExpression, intervalSeconds, timeZone, notBefore, notAfter, misfireHandling, misfireThresholdSeconds, maxAttempts, retryBackoffSeconds, timeoutSeconds, allowMultipleInstances, enabled, paused, lastRun, registration, lastUpdate, lastPaused, lastEnabled, deleted from schedule where 0 )
union all select 1 from schedule indexed by ixScheduleDomain where domain = ''
union all select 1 from schedule indexed by ixScheduleDeleted where deleted is not null and identifier = ''
limit 0;
