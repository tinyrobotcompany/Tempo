---
"tempo": patch
---

Add the CA account bootstrap to the .NET worker as the operator route `POST /operator/v1/ca-account`. It replaces the bootstrap job and is idempotent per CA (design 3.4):
- One RSA-3072 account key serves both Let's Encrypt CAs. It is stored before registering, so a retry reuses it.
- Each CA's account URL gets its own secret, `acme-account-uri-staging` or `acme-account-uri-production`. The legacy `acme-account-uri` is never rewritten.
- Nothing at all is written unless the accepted terms match the CA's current terms, not even the DNS credentials. Python wrote those first.

The route uses the bootstrap identity's Key Vault token, behind the same single-use GitHub approval check as the factory route, from the `tempo-ca-bootstrap` environment. It logs `ca_account_ready ca=<ca> created=<true|false>`. Not deployed yet.
