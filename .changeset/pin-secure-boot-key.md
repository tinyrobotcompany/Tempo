---
"tempo": patch
---
The Secure Boot release key's public half is pinned in `firmware/secure_boot_release_public.pem`, and the OTA release fails if it is signed with any other key. The factory lockdown checks the downloaded flash set against this reviewed key with `--signing-public-key firmware/secure_boot_release_public.pem`.
