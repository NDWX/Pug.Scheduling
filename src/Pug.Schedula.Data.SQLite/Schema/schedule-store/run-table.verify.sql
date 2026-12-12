select 1 from ( select identifier, schedule, occurrence, domain, scheduledFor, started, finished, attempt, runTrigger, result, outcome, claimedBy from scheduleRun where 0 )
union all select 1 from scheduleRun indexed by uxScheduleRunFire where ( result is null or result <> 'ABORTED' ) and schedule = ''
union all select 1 from scheduleRun indexed by ixScheduleRunSchedule where schedule = ''
union all select 1 from scheduleRun indexed by ixScheduleRunOccurrence where occurrence = ''
limit 0;
