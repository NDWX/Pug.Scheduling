select identifier, schedule, occurrence, domain, scheduledFor, started, finished, attempt, runTrigger, result, outcome, claimedBy from scheduleRun where false;
select 'uxScheduleRunFire'::regclass, 'ixScheduleRunSchedule'::regclass, 'ixScheduleRunOccurrence'::regclass;
