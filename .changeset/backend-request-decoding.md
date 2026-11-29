---
"tempo": patch
---

Add the .NET backend's device request decoding (wire contract v1): a port of the certificate service's `protocol.decode` with CPython `json.loads` semantics reproduced exactly where the contract can observe them (UTF-8/16/32 detection with surrogatepass, NaN and Infinity, duplicate keys rejected as each object closes, the 4,300-digit integer limit, strict whitespace and no trailing data). 88 shared vectors in `backend/tests/contract/v1/decode-vectors.json` run against both the .NET decoder and the existing Python service tests, proving identical answers. Not yet used at runtime; the Python service still serves devices.
