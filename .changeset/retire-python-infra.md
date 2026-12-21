---
"tempo": patch
---
Remove what is left of the Python service's infrastructure: the one-off delete step, its list and script, the empty `compute` subnet and the Python log table in the alert query. Nothing that runs changes, and costs stay the same (these were free). No action needed.
