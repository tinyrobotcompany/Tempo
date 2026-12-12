---
"tempo": patch
---
The repository's own scripts and tests no longer use Python. The full test suite needs only `python3.14` for Espressif's espsecure test environment, and a guard test fails if a Python file appears outside the 3D-printing model, Espressif's vendored code or the certificate service (which the .NET backend replaces next).
