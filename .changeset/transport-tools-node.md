---
"tempo": patch
---

The PRIM transport key and diagnostic tools now run on Node.js instead of Python. Operators: provision the key with `node scripts/provision-transport-key.mjs [--env <private .env>] [--ca <pem>]` (was `python3 scripts/provision-transport-key.py`). It keeps the hidden prompts, the HTTPS-only DNS setup QR rule, TLS 1.2+ certificate verification without proxies or redirects, and it never prints the key or pairing token. The PRIM contract diagnostic is now `node scripts/check-transport-services.mjs --latitude <deg> --longitude <deg> [--radius <m>]`, with the same bounded, redacted, owner-only captures under `build-host/transport-preflight/` and the same exit codes. No firmware or device behaviour changes.
