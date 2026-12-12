# Protected identity storage foundation

This prerequisite provides the storage boundary for PR #25. It does not activate
enrollment, migrate existing devices, change existing phone TLS behavior or program
hardware. The consumer PR must use these APIs before claiming protected identities.

`station_identity_store_init()` requires Secure Boot, flash encryption, and an
existing HMAC_UP key whose value and purpose are locked and whose value cannot be
read. Manufacturing chooses its slot explicitly through
`CONFIG_TEMPO_IDENTITY_HMAC_KEY_ID`; default -1 refuses initialization. No slot is
assumed, no eFuse is burned, and no failed partition is erased.

The hardware HMAC derives two domain-separated 256-bit XTS keys for the dedicated
`phone_tls` partition. Only `nvs_flash_secure_init_partition` initializes it. Labels
are storage-format constants. The encryption configuration is wiped from the stack.
Existing plaintext partitions require a separately reviewed manufacturing migration.

The reserved PSA IDs 0x30000001 and 0x30000002 use this encrypted backend, never the
SDK default NVS backend. Configuration mismatches fail compilation. Records are
bounded to 512 bytes, storage errors propagate, and runtime deletion is refused.
The identity API generates non-exportable persistent keys and uses opaque handles
for CSR creation, signatures and certificate matching. It rejects existing keys
whose type, algorithm, persistence or export policy does not match. PR #25 supplies
the enrollment worker and switches the HTTPS consumer to key handles.

This is software cryptography over encrypted storage, not secure-element isolation.
Privileged malicious firmware can still misuse keys and access RAM. Firmware trust,
physical provisioning, recovery, and real-device interrupted-write tests remain
release prerequisites. Host tests validate API selection and errors, not actual
flash confidentiality. No hardware or cloud activation is part of this PR.

Reference: [ESP-IDF NVS encryption](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/api-reference/storage/nvs_encryption.html).

## Certificate installer regression evidence

`bash scripts/test-identity-real.sh` (with the CI-pinned `IDF_PATH`) compiles the
production `station_identity_install()` with real mbedTLS/PSA. Ephemeral OpenSSL
fixtures from `tests/identity-chain-fixtures.mjs` (Node, covered by
`.github/scripts/identity-chain-fixtures.test.mjs`) supply a leaf and intermediate while only the root is embedded in the test binary.
Valid installation and replacement succeed; a missing intermediate, wrong name,
wrong key, unrelated issuer, expired certificate and malformed input fail. NVS
seams verify that a commit failure does not signal a successful replacement.
These seams do not prove physical flash power-loss behaviour.

mbedTLS parses the supplied chain into `cert` and `cert.next`; its verifier follows
that linked list as untrusted issuer candidates. Only the separately supplied roots
are trust anchors. The review's leaf-only interpretation is incorrect; no supplied
intermediate is promoted to trusted status. This regression runs in the required
ESP32-P4 CI job, alongside the existing real TLS checks.

Certificate epoch conversion now uses explicit UTC calendar arithmetic, independent
of process timezone. Tests cover leap/century boundaries and repeated installation
under US Eastern and Japan timezones. The signing API rejects null input/output or
zero capacity. The manufacturing public identity is logged once per boot, rather
than on every successful initialization.

CSR SAN encoding deliberately uses short-form DER: the maximum hostname is 96 bytes and a compile-time assertion limits it to 125 bytes (127-byte SEQUENCE contents including the dNSName tag/length). The runtime guard enforces the same bound. The real SDK CI test builds with a 61-byte suffix to generate a 96-byte hostname, then OpenSSL independently verifies the CSR signature and checks that its CN and sole DNS SAN exactly equal the generated hostname. It also checks the normal configured test hostname.

Reserved private-key records are write-once: repeating identical bytes is a no-op, while replacement and deletion are refused. Read errors also prevent writes. This does not assume NVS rollback: the pinned SDK writes in `nvs_set_blob`; its valid-handle `commit()` returns success without a deferred transaction. If initial creation reports an error after writing, the record may already exist and is not erased or overwritten on retry. Startup validates the existing PSA key policy; physical interrupted-write and recovery acceptance remain required. Tests model immediate writes and verify existing records survive attempted replacement even with a commit fault injected.
