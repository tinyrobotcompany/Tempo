# Factory runbook: lock down and register a Tempo board

This runbook takes one ESP32-P4 board (Waveshare 10.1-inch P4, rev 3, 32 MB) from
"prototype" to "locked and registered". It turns on Secure Boot v2 and flash
encryption in **Development** mode, burns the identity HMAC key, flashes the
signed firmware, reads the device's PUBLIC identity key and registers it.

Do one step at a time. Every step says what you should see. If you see
something else, stop and go to [Failed-unit recovery](#7-failed-unit-recovery).

Steps marked **⚠️ IRREVERSIBLE** change eFuses. eFuses are one-time switches in
the chip: once burned they can never be un-burned.

> **Qualification gate: not yet for production units.** USB flashing and the
> USB console after the eFuse burns (section 3) are backed by Espressif's
> documentation only. They have not yet been confirmed on a real ESP32-P4.
> Until one board has passed this whole runbook, every run is a
> **qualification run**:
>
> - Use only a board whose loss the device owner accepts. The first
>   qualification board is the owner's prototype.
> - Record the run in `docs/commissioning/p4-lockdown-qualification.md`:
>   the board (model, revision, MAC), the ESP-IDF, esptool and espefuse
>   versions, the commands run, the terminal output, the `efuse-*.json` files
>   and `boot.log`. Never add `flash.bin`.
> - The run passes only if section 4 flashes (`Hash of data verified`) and
>   section 5 captures a non-empty boot log showing Secure Boot and
>   Development-mode flash encryption.
>
> Lock down production units only after a passed qualification run has been
> recorded and reviewed, **and** the prototype has passed the
> [OTA qualification gate](OTA.md#lockdown-and-ota-qualification-gate)
> (USB re-flash, then OTA), recorded in `docs/commissioning/p4-ota-qualification.md`. If the run fails, stop and go to section 7; do not
> lock down another board until the failure has been reviewed.

## What the tools do

| Tool | What it does | Touches the board? |
| --- | --- | --- |
| `scripts/factory-backup.sh` | Copies the whole flash to a file and proves the copy is complete. Can restore it. | Only with `--execute`, and only after you type the confirmation for each step. |
| `scripts/factory-lockdown.mjs` (Node.js 22+) | Checks the build, then burns the eFuses in Espressif's order and flashes the signed firmware. Also reads the identity key from a boot log. | Burning and flashing only with `--execute`; each step needs its own typed phrase, and espefuse then asks you to type `BURN` again. `--capture-log` (step 5.1) only reads the board's serial output, without `--execute`. |
| `scripts/factory-register.sh` | Adds the PUBLIC identity key to the cloud `DeviceRegistry`. | No. It talks to Azure only. |

Without `--execute`, both device tools only print what they would do (dry run). The one exception is `factory-lockdown.mjs --capture-log`, which reads the board's boot log and changes nothing.
No private key is ever printed, sent over serial or saved. The flash-encryption
and HMAC keys are made inside `factory-lockdown.mjs` and passed to espefuse
through an inherited file descriptor (`/dev/fd/3`). They never exist as files, so there is nothing to delete.

## Before you start

You need:

- The board, its USB cable and the power supply from the kit.
- A **Mac** with the pinned ESP-IDF 6.1.1 and Node.js 22 or newer installed.
  The lockdown script refuses to run on any other operating system, because it
  hands keys to espefuse through `/dev/fd/3` in a way that only works on macOS.
- The **signed** production build. GitHub builds and signs it in every OTA
  release (`docs/RELEASING.md`), so the Secure Boot key never leaves GitHub.
  Download the latest release's set into one folder:
  `gh release download --pattern tempo-factory-flash.tar --dir build-host/factory-flash && tar -xf build-host/factory-flash/tempo-factory-flash.tar -C build-host/factory-flash`.
  It holds the four signed images, `flash_args`, `secure_boot_public_key.pem`,
  `SHA256SUMS`, `SHA256SUMS.sig` and the build's signed `sdkconfig`. Pass
  `--build-dir build-host/factory-flash --signed-dir build-host/factory-flash`
  to every lockdown command, with `--signing-public-key firmware/secure_boot_release_public.pem`:
  the release key's public half, reviewed and committed in this repository. Every
  release is checked against it, so it is the release key reference for step 3.1.
  Its Secure Boot fingerprint is
  `4641a339aafbc944ae7456fcf2f655461d3b5eabf37bde0a676559261a5f1a8b`. (Building locally with
  `node scripts/secure-build.mjs build --signing-key …` still works and uses the
  default folders, but needs the private key on the Mac.)
- Two Secure Boot **public** key files (`.pem`): the release key, and the
  independent backup key from step 2. You never need either private key on this computer.
- A serial number for the unit, for example `P4-PROTO-001`.

The build must use layout `ab-8mb-secure-v1` (`firmware/partitions-secure.csv`).
Its offsets are: bootloader at `0x2000` (the signed bootloader is about `0xD000`
bytes), partition table at `0x10000`, NVS at `0x11000`, otadata at `0x17000`,
encrypted `nvs_keys` at `0x1A000`, and app at `0x20000`.

`factory-lockdown.mjs` refuses to start unless all of these pass:

1. **The production profile.** It runs `node scripts/secure-build.mjs check-config`
   on `build-host/secure-build/sdkconfig`. This is the release tooling's own gate,
   so there is one list of options, not two. It requires Secure Boot v2 (RSA),
   Development-mode flash encryption, both `..._REQUIRE_ALREADY_ENABLED` options,
   anti-rollback, NVS encryption and `CONFIG_TEMPO_IDENTITY_HMAC_KEY_ID=5`. It
   allows `SECURE_BOOT_INSECURE` only to unlock `SECURE_BOOT_REQUIRE_ALREADY_ENABLED`,
   and rejects every other option in that menu.
2. **What this plan relies on.** XTS-AES-128 with the key in eFuses (the key
   step 3.4 burns), the HMAC slot 5 (step 3.5), `PARTITION_TABLE_OFFSET=0x10000`,
   ROM download mode neither disabled nor switched to Secure Download Mode
   (either would block USB re-flashing and espefuse), and no
   `SECURE_BOOT_V2_ALLOW_EFUSE_RD_DIS`.
3. **The signed set.** First, `SHA256SUMS.sig` must be a valid RSA-PSS
   (SHA-256, salt 32) signature of `SHA256SUMS` by your `--signing-public-key`.
   This is checked with `openssl dgst -sha256 -sigopt rsa_padding_mode:pss -sigopt rsa_pss_saltlen:32 -verify ...`,
   never with the key copy inside the folder. Only then is every file listed
   in `SHA256SUMS` checked. The set is the four images, `flash_args`,
   `secure_boot_public_key.pem` and the build's `sdkconfig`; the `sdkconfig`
   checked in item 1 must be that signed copy.
   `--signing-public-key` must be the same key as `secure_boot_public_key.pem`,
   and the bootloader and app must verify against it.
   `secure_boot_public_key.pem` comes from the folder being checked, so it is
   only *compared* with your key and never trusted. Your `RELEASE-public.pem`
   must come from the release owner (step 2.4) and match the owner's
   fingerprint record (step 3.1).
4. **The flash plan.** `flash_args` names exactly the four signed images, with
   the bootloader at `0x2000` and the partition table at `0x10000`, and no image
   overlaps the next. The script flashes the signed copies, never the unsigned
   compiler output.
5. **The keys.** Both public keys are RSA-3072, and they are different keys.

### Where each key goes (ESP32-P4 eFuse layout)

The P4 has six key blocks, `BLOCK_KEY0` to `BLOCK_KEY5`. Other chips have a
different layout, so this table is for the P4 only.

| Block | Purpose | Read-protected | Source |
| --- | --- | --- | --- |
| `BLOCK_KEY0` | `XTS_AES_128_KEY` (flash encryption) | yes | random, made on the host for this unit only, never stored |
| `BLOCK_KEY2` | `SECURE_BOOT_DIGEST0` (hash of the release public key) | no (the ROM must read it) | `espsecure digest-sbv2-public-key` |
| `BLOCK_KEY3` | `SECURE_BOOT_DIGEST1` (hash of the backup public key) | no | `espsecure digest-sbv2-public-key` |
| `BLOCK_KEY5` | `HMAC_UP` (protects the identity storage) | yes | random, made on the host for this unit only, never stored |
| `BLOCK_KEY1`, `4` | left empty | | |

Secure Boot slot 3 (`SECURE_BOOT_KEY_REVOKE2`) is revoked. Slots 1 and 2 stay
usable, so firmware signed by either the release key or the backup key will boot.

The NVS encryption keys in the `nvs_keys` partition are not eFuses. The firmware
generates them on the chip on its first boot, into the empty `nvs_keys`
partition, and flash encryption protects them. This is why the erase in step 3.3 matters.

**Why the HMAC key is made on the host.** ESP-IDF's own NVS HMAC scheme can make
the key on the chip at first boot ("If no key is found, a key is generated
internally"). Tempo's firmware deliberately never burns eFuses
(`firmware/main/identity_store.c`), so using that scheme would mean changing a
reviewed security rule. This runbook keeps the firmware rule. It makes a fresh
random key for each unit and passes it to espefuse through an inherited file descriptor, so the key is
never on disk. espefuse read-protects `HMAC_UP` keys by default, so software
cannot read the key back. Only the HMAC hardware can use it.

## 0. Practise first (no board needed)

Do this once before your first real board. It runs the whole eFuse sequence
against a pretend chip.

0.1. Open Terminal. Go to the repository and activate ESP-IDF:
`source ~/.espressif/tools/activate_idf_v6.1.sh`.
You should see the ESP-IDF environment message. If you see "No such file", install ESP-IDF 6.1.1 first.

0.2. Create a blank pretend P4:
`node scripts/factory-lockdown.mjs --virtual-efuse build-host/factory-practice/efuse.bin --init-virtual`
You should see `Created a blank virtual esp32p4 v3.0 eFuse file`.

0.3. Run the full sequence on it:
`node scripts/factory-lockdown.mjs --virtual-efuse build-host/factory-practice/efuse.bin --record-dir build-host/factory-practice --signing-public-key RELEASE-public.pem --backup-signing-public-key BACKUP-public.pem --execute`
Type each phrase it asks for. Esptool steps are skipped. At the end you should see `eFuses match the plan.`
If anything else appears, stop and report it. Delete `build-host/factory-practice` afterwards.

## 1. Back up the board

1.1. Connect the board to the Mac with USB. Plug in the kit power supply.

1.2. Find the port: `ls /dev/cu.usb*`. You should see one name such as
`/dev/cu.usbmodem5C940599581`. If you see none, try another cable. If you see
several, unplug the board, run the command again and note which name went away.

1.3. Dry run: `bash scripts/factory-backup.sh --port PORT --unit p4-proto-1`.
You should see `DRY RUN` and four commands. Nothing is sent to the board.

1.4. Real backup: run the same command with `--execute` added at the end.
Type `yes` at each of the four prompts. Reading 32 MB takes several minutes.
At the end you should see `Backup verified: build-host/factory-units/p4-proto-1-<time>`.
Write down this folder name. The rest of this runbook calls it `UNIT`.

1.5. Check the USB connection type. Run `cat UNIT/manifest.json`.
`"usb_mode"` must be `"USB-Serial/JTAG"` or `"UART"`. If it is `"USB-OTG"`, stop.
Turning on Secure Boot or flash encryption turns off the ROM's USB-OTG download
port, so you could lose USB flashing. Ask for review.

1.6. Copy the `UNIT` folder to a second, private place, such as an encrypted USB
stick. The backup can contain Wi-Fi and API credentials, so never commit or share it.

**How to restore it** (only works before step 3.8 turns on flash encryption):
`bash scripts/factory-backup.sh --restore UNIT --port PORT --execute`.
Type `yes`, then `RESTORE FLASH`, then `yes`. The script first checks that the
connected board's MAC is the MAC in `UNIT/manifest.json`, and that flash
encryption and Secure Boot are still off. It refuses to restore onto a different
board, a backup without a MAC, or a backup that has changed since it was taken. Once step 3.8 has run, the backup can no longer
boot. It is then only a private record of the old data.

## 2. Signing keys: create the backup key, confirm both backups

Once Secure Boot is on, the board only runs firmware signed by the release key
or the backup key. If both private keys are lost, no new firmware can ever be
installed on this unit. The backup key is your way back if the release key is
lost or leaked.

2.1. You only do this once for all units. Skip it if the backup key already exists.
On a computer that is not this repository's checkout (ideally offline), with
ESP-IDF activated, create the backup key:
`espsecure generate-signing-key --version 2 --scheme rsa3072 tempo-secure-boot-backup.pem`.
You should see `RSA 3072 private key in PEM format written to ...`.

2.2. Make its public half: `openssl pkey -in tempo-secure-boot-backup.pem -pubout -out tempo-secure-boot-backup-public.pem`.
Then record its fingerprint:
`espsecure digest-sbv2-public-key --keyfile tempo-secure-boot-backup-public.pem --output backup-digest.bin && xxd -p -c 64 backup-digest.bin`.
Write the 64-character result into the backup key's password-manager entry,
then delete `backup-digest.bin`. Copy only the `-public.pem` file to the
factory Mac, as `BACKUP-public.pem`.

2.3. Store the backup **private** key separately from the release key: a
different password-manager vault or a different safe. Do not put it in GitHub,
in this repository, or anywhere next to the release key. Do not use it to sign
releases.

2.4. Get `RELEASE-public.pem` from the release key's owner, **not** from the
signed build folder. A key taken from the folder you are about to verify would
prove nothing. On the offline machine that holds the release **private** key
(see `docs/RELEASING.md`), the owner runs:
`openssl pkey -in <offline release key> -pubout -out RELEASE-public.pem`
and
`espsecure digest-sbv2-public-key --keyfile RELEASE-public.pem --output release-digest.bin && xxd -p -c 64 release-digest.bin`.
The owner keeps the 64-character fingerprint in their own record, for example
the release key's password-manager entry. Only `RELEASE-public.pem` is copied
to the factory Mac. The private key never leaves the offline machine.

2.5. Check both backups open, and are the keys whose fingerprints step 3.2 prints.
The script refuses to start unless both public keys are given and they are different keys.

## 3. Lock the board down (eFuse burn order)

The order follows Espressif's guide: flash encryption first, then Secure Boot.
Secure Boot's final step (write-protecting `RD_DIS`) stops any further key from
being read-protected, so all secret keys must be burned before it.

3.1. **Check both public keys against the owners' records.** On the factory Mac, run:
`espsecure digest-sbv2-public-key --keyfile RELEASE-public.pem --output release-check.bin && xxd -p -c 64 release-check.bin`
and the same for `BACKUP-public.pem`. Read each 64-character result to the
key's owner, or compare it with the record from step 2.2 or 2.4. Every
character must match. The first 16 characters are also the fingerprints that
step 3.2 prints. **If either one differs, stop.** You have the wrong key file,
or it was changed. Get a fresh copy from the owner. Delete the two `-check.bin` files.

3.1a. Dry run with your inputs:
`node scripts/factory-lockdown.mjs --signing-public-key RELEASE-public.pem --backup-signing-public-key BACKUP-public.pem --record-dir UNIT`
You should see `Host checks passed` and 12 numbered steps, nine marked `IRREVERSIBLE`.
If you see `REFUSED`, the message names what is wrong with the build or key. Do not continue.

3.2. Start the real run:
`node scripts/factory-lockdown.mjs --signing-public-key RELEASE-public.pem --backup-signing-public-key BACKUP-public.pem --record-dir UNIT --port PORT --execute`
It prints the two keys' fingerprints and asks you to type
`I HAVE VERIFIED OFFLINE BACKUPS OF <release> AND <backup>`. Type it only if
step 2 is done and both fingerprints are the ones you checked in step 3.1.
If either differs, stop.
It then reads the eFuses. It stops before changing anything if:
- `UNIT/flash.bin` is missing or no longer matches the hash in
  `UNIT/manifest.json` (`The backup image flash.bin is missing or changed`).
  Restore the `UNIT` folder from your second copy (step 1.6), or back up again.
- the board's MAC is not the MAC recorded in `UNIT/manifest.json` by the
  backup (`Connected board MAC ... is not the backed-up board ...`). You may
  have plugged in a different board. Connect the right board, or back up this
  one first.
- this board is not rev 3 or newer;
- any eFuse it needs is already used for something else;
- `BLOCK_KEY2` or `BLOCK_KEY3` already holds a Secure Boot digest of a
  **different** key (`already holds a different SECURE_BOOT_DIGEST…`);
- a key block is only partly programmed, or blank but already write-protected
  (`is only partly programmed`, `blank but already write-protected`);
- `BLOCK_KEY0` or `BLOCK_KEY5` already holds a key this script did not burn on
  this board (`a ... key this script did not burn`). Before each secret-key burn
  the script writes `UNIT/key-burns.json` (board MAC and key slot); only a key
  recorded there is treated as already done. Never edit or copy that file;
- a later eFuse (flash encryption, hardening, revocation, `SECURE_BOOT_EN`,
  `RD_DIS` protection) is already set while an earlier step is not finished, or
  is only partly set. Only the state an interrupted run of this script leaves
  behind can be resumed.

A slot that already holds exactly your key's digest is skipped. After burning
each digest, the script reads it back. If it does not match, it stops before
flash encryption is turned on.

For each step below the script shows the exact command and the phrase to type.
For burn steps, espefuse then asks you to type `BURN`. Typing anything else
stops the step, and nothing is changed.

3.3. Step 1, **erase flash**. Type `ERASE FLASH`. You should see `Chip erase completed successfully`.
This can be undone only from the backup made in step 1.

3.4. Step 2, **⚠️ IRREVERSIBLE**. Burns the flash-encryption key into `BLOCK_KEY0`. Type `BURN BLOCK_KEY0 XTS_AES_128_KEY`, then `BURN`.

3.5. Step 3, **⚠️ IRREVERSIBLE**. Burns the HMAC identity key into `BLOCK_KEY5`. Type `BURN BLOCK_KEY5 HMAC_UP`, then `BURN`.

3.6. Step 4, **⚠️ IRREVERSIBLE**. Burns the release key's digest into `BLOCK_KEY2`. Type `BURN BLOCK_KEY2 SECURE_BOOT_DIGEST0`, then `BURN`.

3.7. Step 5, **⚠️ IRREVERSIBLE**. Burns the backup key's digest into `BLOCK_KEY3`. Type `BURN BLOCK_KEY3 SECURE_BOOT_DIGEST1`, then `BURN`.

3.8. Step 6, **⚠️ IRREVERSIBLE**. Turns on flash encryption in Development mode (`SPI_BOOT_CRYPT_CNT = 1`). Type `BURN SPI_BOOT_CRYPT_CNT 1`, then `BURN`.
From now on the old plaintext backup cannot boot.

3.9. Step 7, **⚠️ IRREVERSIBLE**. Turns off JTAG debugging, direct boot and
download-mode cache access (`DIS_DIRECT_BOOT`, `DIS_PAD_JTAG`, `DIS_USB_JTAG`,
`SOFT_DIS_JTAG`, `SPI_DOWNLOAD_MSPI_DIS`). These are the eFuses the ESP-IDF 6.1
P4 bootloader would burn itself in Development mode. The one exception is
`DIS_DOWNLOAD_MANUAL_ENCRYPT`, which this runbook leaves unburned so that USB
re-flashing keeps working. Type `BURN HARDENING`, then `BURN`.
What still works afterwards is explained in [the USB evidence below](#usb-console-and-flashing-after-step-7).

   **Check right after step 7.** The script then reads the eFuses again over
   the same USB port, before asking for step 8. If you see the step 8 prompt,
   USB download mode still works. If you see `REFUSED: Could not read the eFuse summary`:
   - **Stop.** Do not run anything with `--force`. Secure Boot is not on yet.
   - Unplug the USB cable and the power, wait 10 seconds and reconnect both.
     Hold the BOOT button while you press RESET, then release BOOT. Run the
     step 3.2 command again. Finished steps are skipped.
   - If it still fails, keep the `UNIT` folder, and send the review bundle
     (section 7) with the terminal output. Do not burn anything else.

   Encrypted USB flashing is proved at step 4.1, and the USB serial console at
   step 5.1. Each has its own "if it fails" line below.

3.10. Step 8, **⚠️ IRREVERSIBLE**. Revokes Secure Boot key slot 3, which is not
used. Slots 1 and 2 (release and backup) stay valid. Type `BURN REVOKE UNUSED`, then `BURN`.

3.11. Step 9, **⚠️ IRREVERSIBLE**. Turns on Secure Boot v2. Type `BURN SECURE_BOOT_EN`, then `BURN`.

3.12. Step 10, **⚠️ IRREVERSIBLE**. Write-protects `RD_DIS`. This is the last eFuse change. Type `PROTECT RD_DIS`, then `BURN`.

3.13. Step 11, verification. Type `yes`. You should see `eFuses match the plan.`
The script checks:
- each key's purpose and its read and write protection;
- both digest values;
- every security eFuse;
- that slots 1 and 2 are not revoked;
- that `DIS_DOWNLOAD_MANUAL_ENCRYPT` is still 0.

If it lists problems, **do not flash**. Go to section 7.

### USB console and flashing after step 7

Step 7 removes JTAG debugging only. The USB serial console and USB (encrypted)
flashing keep working. The evidence:

- The ESP-IDF 6.1 ESP32-P4 eFuse table (`components/efuse/esp32p4/esp_efuse_table.csv`)
  describes `DIS_USB_JTAG` as "whether the function of usb switch to jtag is
  disabled". USB download and console have their own eFuses,
  `DIS_USB_SERIAL_JTAG_DOWNLOAD_MODE` and `DIS_USB_SERIAL_JTAG_ROM_PRINT`. This
  runbook never burns either of them.
- `SPI_DOWNLOAD_MSPI_DIS` only stops the AXI bus from reading flash or PSRAM
  while in download mode. Flash writes do not go through that path.
- Espressif's [flash encryption guide](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/security/flash-encryption.html)
  lists `DIS_PAD_JTAG`, `DIS_USB_JTAG`, `DIS_DIRECT_BOOT` and `DIS_DOWNLOAD_MSPI`
  as burned by default on the first Development-mode boot. It then documents
  re-flashing in Development mode ("the second stage bootloader allows the UART
  bootloader to re-flash encrypted binaries", using `idf.py encrypted-flash monitor`).
  It says the only eFuse that blocks this is `DIS_DOWNLOAD_MANUAL_ENCRYPT`.
- Espressif's [USB Serial/JTAG console page](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/api-guides/usb-serial-jtag-console.html)
  says the controller "is able to put the ESP32-P4 into download mode automatically".
- The [security overview](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/security/security.html)
  says Secure Download Mode "gets activated if any of the security features are
  enabled". In ESP-IDF 6.1 that only happens in Release mode, or with
  `SECURE_ENABLE_SECURE_ROM_DL_MODE`. `SECURE_ROM_DL_MODE_ENABLED` defaults to
  `!SECURE_FLASH_ENCRYPTION_MODE_DEVELOPMENT`, and the production profile sets
  `SECURE_INSECURE_ALLOW_DL_MODE`.

Not yet checked: the ESP32-P4 Technical Reference Manual could not be fetched,
and none of this has been confirmed on hardware. That is why the
[qualification gate](#factory-runbook-lock-down-and-register-a-tempo-board)
applies: sections 4 and 5 of a qualification run are the hardware confirmation.

If any step fails or you stop, run the step 3.2 command again. Steps already
done are detected from the eFuses and skipped.

## 4. First signed flash

4.1. Step 12. Type `FLASH SIGNED`. esptool writes the four signed images at
the offsets in `build-host/secure-release/flash_args`: bootloader `0x2000`,
partition table `0x10000`, otadata `0x17000`, app `0x20000`. It uses `--encrypt`,
so the chip encrypts each image as it is written. You should see
`Hash of data verified` for each file. This proves that encrypted USB flashing
still works after step 7.
**If it fails:**
- Run the step 3.2 command again. Only step 12 is left to do.
- If esptool reports that encrypted writes are not allowed, stop and report it.
  That would mean `DIS_DOWNLOAD_MANUAL_ENCRYPT` is set, and step 3.13 should have caught that.
- Do not flash any plaintext image.

4.2. Press the board's reset button, or unplug and replug the power.

4.3. **⚠️ IRREVERSIBLE, automatic.** On this first boot the firmware does two things by itself:
- it generates the NVS encryption keys into `nvs_keys`;
- the anti-rollback feature records secure version 1 in eFuse.

After this, firmware with a lower secure version will never boot on this unit.

## 5. Verify, then read the public key

5.1. Save the boot log: `node scripts/factory-lockdown.mjs --capture-log UNIT/boot.log --port PORT`.
Type `yes`, then press reset within a few seconds. It records 40 seconds.
A non-empty `UNIT/boot.log` proves that the USB serial console still works after step 7.
**If it is empty**, press reset and repeat the capture once. If it is still
empty, stop here, even if the screen starts: go to section 7
("The boot log stays empty"). Do not continue to 5.2.

5.2. Check the log: `grep -E "secure boot|flash encryption|Flash encryption mode" UNIT/boot.log`.
You should see lines saying Secure Boot v2 is already enabled, flash encryption
is enabled, and `Flash encryption mode is DEVELOPMENT`. If the log shows
`secure boot check fail` or `invalid header`, go to section 7.

5.3. Security summary (read-only): `esptool --chip esp32p4 --port PORT get-security-info`.
It should show Secure Boot enabled and flash encryption enabled. Afterwards,
reset the board again.

5.4. Extract the identity: `node scripts/factory-lockdown.mjs --extract-identity UNIT/boot.log --out UNIT`.
You should see `Device ID`, `Hostname` (`d-<id>.tempo.tinyrobotcompany.io`), and
one long line of base64 text. It saves `UNIT/identity-public.pem`. This is a
public key and is safe to share. If it says it found 0 identities, the firmware
did not start its identity storage. Check `CONFIG_TEMPO_IDENTITY_HMAC_KEY_ID=5`,
then go to section 7. If it mentions `PRIVATE`, stop and report it straight away.

5.5. **Set the board up again.** Lockdown erased the flash, and NVS is now
encrypted and starts empty. Re-enter everything on the device:
- **Wi-Fi:** on the touchscreen, open Settings, then Wi-Fi / time, and enter the network and password.
- **Settings:** clock style, brightness, colours and view rotation, on the touchscreen.
- **Phone pairing and location:** follow `docs/IPHONE_SETUP.md`.
- **PRIM transport key:** after pairing, run `node scripts/provision-transport-key.mjs`
  (see `docs/OTA.md`). Read the key from your private `.env`; never type it into a log or a commit.

The old backup does not help here. It is plaintext and cannot be restored onto
an encrypted unit.

## 6. Register the device

6.1. In GitHub, open Actions, then **Factory device registration**, then **Run workflow** on `main`.

6.2. Paste the base64 line into `public_key_base64`, the serial into `serial`
and the device ID into `device_id`. Start it.

6.3. Approve the `tempo-factory` environment when asked.

6.4. You should see a green run with `Registered device <id> (serial <serial>) as d-<id>.<suffix>`.
A red run that mentions `device_already_registered` means this key is already
registered. If it is the same unit, that is fine. A cancelled run leaves nothing
behind: the run's tokens expire, and its approval can be used only once. Start it
again.

Registration runs only from this workflow. The worker accepts it only with the
approval token that an approved run of it can mint, so it cannot run from the Mac.

### Check the device is in DeviceRegistry

The registry table is in a private network, so you cannot read it from your
laptop. That is deliberate. Check it like this instead:

6.5. A green run means the worker wrote the registry row. The run fails if the
row is not written.

6.6. The run prints the hostname `d-<id>.tempo.tinyrobotcompany.io`. It should
match step 5.4. The worker also logs `operator_step_completed step=factory` in
`FunctionAppLogs`.

6.7. The final proof is the device itself. When it is on Wi-Fi it enrols, and
its HTTPS name starts working. HTTP 401 from the service means the device is
not in the registry, or is disabled there.

## 7. Failed-unit recovery

Keep the `UNIT` folder private. It records every eFuse state (`efuse-*.json`), but `flash.bin` is the plaintext backup and can contain Wi-Fi and API credentials.

**Review bundle.** When a step below says "send the review bundle", share only these files from `UNIT`: every `efuse-*.json`, `key-burns.json`, `manifest.json` and `flash-id.txt`, plus the terminal output. **Never share `flash.bin`** or any other copy of the backup. If a reviewer really needs the backup, that is a separate decision by the device owner, and it is sent only encrypted to that named person.

- **You typed the wrong phrase, or a step failed.** Nothing more was burned. Run
  the step 3.2 command again. Steps already done are skipped. Never add
  `--force-write-always` to espefuse.
- **`SHA256SUMS.sig is missing` or `not a valid signature`.** The signed folder
  may have been changed or copied incompletely. Do not continue. Ask the
  firmware owner for a freshly signed set.
- **`Connected board MAC ... is not the backed-up board`.** Nothing was changed.
  Connect the board you backed up, or run section 1 for this board.
- **`The backup image flash.bin is missing or changed`.** Nothing was changed.
  Put back the `UNIT` folder from your second copy, or run section 1 again.
- **`this script did not burn`, `only partly programmed`, `blank but already
  write-protected`, `only partly set`, or `is already set but … is not`.**
  Nothing was changed. This board was programmed outside this plan. Stop and
  send the review bundle (above).
- **`already holds a different SECURE_BOOT_DIGEST…`, or `read back without the expected …`.**
  Another key could boot this unit, or a digest did not burn correctly. Stop.
  Do not continue with this unit. Send the review bundle (above).
- **`REFUSED` before step 3.3.** Nothing was changed. Fix what the message says,
  such as the build options or the key, and start again.
- **Verification (step 3.13) failed.** Do not flash. Send the review bundle
  (above). Development mode leaves `SPI_BOOT_CRYPT_CNT` writable, but changing it
  is a separate, reviewed decision. Do not try it on your own.
- **The board does not boot after step 4.** Usually the wrong build was used. In
  Development mode you can flash again over USB: run the step 3.2 command again
  with the correct signed build. Only step 12 is left to do. A plaintext or
  unsigned image will never boot on this unit.
- **The boot log stays empty (step 5.1).** The USB console did not survive the
  lockdown, or the board did not boot. Do not burn anything else and do not
  register the unit. Record this as a failed qualification run and send the
  review bundle (above). If the screen starts, the firmware is running; say so
  in the report. Do not lock down another board until this has been reviewed.
- **The identity is not printed.** Check that the build has
  `CONFIG_TEMPO_IDENTITY_HMAC_KEY_ID=5`, then flash the corrected build as in the
  previous item. The identity is created once and never replaced automatically.
  Recovering a missing or corrupt identity needs a separately reviewed procedure.
- **The release signing private key is lost or leaked.** The backup key in
  `SECURE_BOOT_DIGEST1` still works: firmware signed with it boots. Switching
  releases to the backup key (and revoking slot 1 if the key leaked) is a
  separately reviewed key-rotation procedure. If **both** private keys are lost,
  the unit keeps its current firmware but can never be updated.
- **The wrong key was registered.** Disable that registry entry, using the
  operator procedure in `docs/DEVICE_CERTIFICATE_SERVICE.md`, then register the right key.
- **USB-OTG was recorded in step 1.5.** Do not lock the unit down until this has been reviewed.

## Rehearsal chip (optional, later)

The scripts take `--chip`, but only `esp32p4` has a reviewed eFuse profile. They
refuse `esp32s3` and `esp32c6` until those layouts have been reviewed against
those chips' own Espressif pages. Until then, use the virtual eFuse practice in
section 0.

## Espressif references (ESP32-P4, ESP-IDF v6.1)

- [Security features enablement workflows](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/security/security-features-enablement-workflows.html): external enablement order, `burn-key` purposes, `SPI_BOOT_CRYPT_CNT`, `write-protect-efuse RD_DIS`, revocation.
- [Secure Boot v2](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/security/secure-boot-v2.html): RSA-3072 recommended on the P4, three digest slots, unused slots revoked, USB-OTG ROM download disabled.
- [Flash encryption](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/security/flash-encryption.html): XTS-AES key purposes, Development vs Release, `encrypted-flash`, `DIS_DOWNLOAD_MANUAL_ENCRYPT`.
- [HMAC](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/api-reference/peripherals/hmac.html): `HMAC_UP` purpose, key blocks 4 to 9 (`BLOCK_KEY0` to `BLOCK_KEY5`).
- [NVS encryption](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/api-reference/storage/nvs_encryption.html): HMAC-based scheme and on-chip key generation (not used, see above).
- [USB Serial/JTAG console](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/api-guides/usb-serial-jtag-console.html) and [security overview](https://docs.espressif.com/projects/esp-idf/en/stable/esp32p4/security/security.html): download mode over USB, and when Secure Download Mode applies.
- ESP-IDF 6.1 source: `components/bootloader_support/src/esp32p4/*_secure_features.c` (the eFuses the bootloader burns itself, which step 3.9 mirrors), `components/efuse/esp32p4/esp_efuse_table.csv` (P4 eFuse meanings) and `components/bootloader/Kconfig.projbuild` (download-mode defaults).
