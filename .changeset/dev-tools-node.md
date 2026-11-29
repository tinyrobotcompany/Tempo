---
"tempo": patch
---

The developer tools now run on Node.js 22 instead of Python. Use `node scripts/watch-device.mjs` (build and app-flash watcher), `node scripts/summarize-log.mjs <capture>` (serial log summary), and `node scripts/generate-cities.mjs` / `node scripts/generate-timezones.mjs` (regenerate the city and time-zone tables). They behave as before: the watcher keeps every flash refusal, the log summary prints the same JSON, and both generators reproduce the checked-in `cities.inc` and `timezones.c` byte for byte. The only firmware change is the generator name in the `timezones.c` header comment. Their Python tests are now `node --test` suites with every original assertion kept. Docs are updated.
