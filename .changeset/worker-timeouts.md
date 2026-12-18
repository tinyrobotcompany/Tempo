---
"tempo": patch
---
Make the .NET certificate worker safe to switch on (cutover C4). A timeout from Spaceship, Let's Encrypt or Azure Storage is now treated as a failure: it is logged for the alerts and the job is retried, where before it escaped as "cancelled" with no alert and no retry. Each worker run also stops starting new jobs after two minutes, so a backlog of issuances can no longer push every run past the ten-minute function limit; remaining jobs run one minute later.
