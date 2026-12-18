---
"tempo": patch
---
Make the .NET certificate worker safe to switch on (cutover C4). A timeout from Spaceship, Let's Encrypt or Azure Storage is now treated as a failure: it is logged for the alerts and the job is retried, where before it escaped as "cancelled" with no alert and no retry. All eight catch-alls in the backend now share one rule, so only a genuine cancellation of the run passes through and provider errors never reach the host log. Each worker invocation also starts no new job after two minutes from its start, and the worker's function timeout is raised from 10 to 30 minutes, so a backlog of issuances or a slow provider no longer gets runs killed mid-job; remaining jobs run a minute later.
