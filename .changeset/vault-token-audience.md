---
"tempo": patch
---
Fix the CA account bootstrap failing with `token_mismatch`: Azure issues Key Vault tokens with Key Vault's application ID (`cfa8b339-82a2-471a-a3c9-0fc0be7a4093`) as the audience, not `https://vault.azure.net`, so the worker's operator relay refused every genuine token. The relay now accepts that audience for the Key Vault step only. Storage-based steps (factory registration, registry restore) are unchanged.
