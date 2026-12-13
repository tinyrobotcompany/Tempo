---
"tempo": patch
---

Add the .NET backend's Let's Encrypt issuer on Certes 4.1.0, ported from the certificate service's `issuer.py`. Before ordering, the CA must report the stored account for the key. Exactly one DNS-01 authorization is accepted, for the device name. The challenge is checkpointed before the TXT record is written, and public DNS is probed every 5 s for up to 150 s. The budget is charged only after the CA validates the name, immediately before finalize; validation and finalize each get 90 s. The chain is kept exactly as the CA sent it, but only if it is for the device's key and name alone, builds to a trusted root as a TLS server certificate (staging: the published staging roots), fits the device's 8 KB buffer and has a day left. Not yet used at runtime.
