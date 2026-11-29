---
"tempo": patch
---

Add the .NET backend's device identity rules (wire contract v1), ported from the certificate service's `protocol.py` and `admission.py`: RFC 1918 LAN address validation with CPython `ipaddress` strictness, device hostnames, the per-process admission token bucket, P-256 public keys (uncompressed, compressed and hybrid points) and device ids, request authentication (freshness, strict base64, DER ECDSA over the signed context), and CSR validation (signature, P-256 key, exact CN and single DNS SAN). Vectors in `backend/tests/contract/v1/identity-vectors.json`, derived from `protocol.py` and the existing Python tests, are asserted by the .NET tests. Not yet used at runtime.
