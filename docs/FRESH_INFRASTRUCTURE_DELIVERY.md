# Tempo infrastructure delivery

Tempo uses the same delivery pattern as Voxa and DejaGroove: Bicep defines Azure
resources; GitHub Actions authenticates with OIDC and runs Azure CLI. There is no
Python infrastructure tooling and no resource migration workflow.

## One environment and predictable names

The sole environment is in West Europe. `project`, `location` and `generation`
in `infra/certificates/main.bicep` derive resource names. `generation` is stable
between deployments; changing it deliberately creates a new set of globally
unique resources, so it must never be randomized on each run. The fresh generation
uses a different naming seed from the deleted legacy foundation, avoiding the
soft-deleted legacy vault name without purging or weakening purge protection.

The five groups are `rg-${project}-${location}-{network,data,security,ops,compute}`.
The default project is `tempo`. The existing `rg-tempo-westeurope-security` group
and its `tempo-infrastructure-delivery` identity are retained. The bootstrap and
workload templates do not manage `rg-tinyrobotcompany` or `NetworkWatcherRG`.

Storage, registry and vault names derive from the same project/region/generation
seed. Consumers use Bicep module outputs, not copied resource IDs. Private DNS zone
names and built-in role IDs are Azure-defined constants, not resource naming inputs.

## One-time bootstrap after the user-deleted groups

Deleting the old groups also deleted their scoped pipeline permissions. The
preserved GitHub identity cannot create its own missing permissions. An authorised
Azure operator applies the reviewed bootstrap **after this code is merged**:

```sh
az deployment sub what-if \
  --subscription 923dd002-44bc-431c-b986-464d2ca524a2 \
  --location westeurope --template-file infra/certificates/bootstrap.bicep
az deployment sub create \
  --subscription 923dd002-44bc-431c-b986-464d2ca524a2 \
  --location westeurope --name tempo-bootstrap \
  --template-file infra/certificates/bootstrap.bicep \
  --query properties.outputs
```

This restores the five groups and their deployment permissions. It preserves the
existing identity and its corrected immutable GitHub federation subject. It does
not deploy the workload. Never grant subscription Owner or create a client secret.
The grants allow resource management in the five Tempo groups, plus subscription
deployment records. Role administration is ABAC-conditioned per group: the
identity may assign only the runtime roles `main.bicep` uses in that group, only
to service principals and never to itself, and may delete only those roles'
assignments. Groups whose workload assigns no roles (network, ops) allow no role
administration. In compute the only delegable role is Reader, which the workload
grants on the worker site alone to the operator identities. Owner, User Access Administrator and RBAC Administrator
are never delegable. CI fails if `delegableRoles` in `bootstrap.bicep` differs
from the roles the workload modules assign, so adding a runtime role needs both
changes in one reviewed PR and an operator re-run of bootstrap.

Re-running bootstrap updates the existing administrator assignments in place
(their names are unchanged) by adding the condition; nothing else changes.
Recipients are restricted by role and principal type, not by identity: runtime
identities are created by the workload after bootstrap, so they cannot be named
in the condition without a second bootstrap pass.

The `tempo-infrastructure` GitHub environment contains `AZURE_CLIENT_ID`,
`AZURE_TENANT_ID`, and `AZURE_SUBSCRIPTION_ID`. Use bootstrap outputs to verify
these values. If the identity survives, its client ID stays unchanged. The subject
is `repo:tinyrobotcompany@326183923/Tempo@1458582269:environment:tempo-infrastructure`.
Keep the main-only environment policy, required reviewer and disabled admin bypass.

## Alert recipient

Before merging the first Bicep change after alerts were added, create the
repository secret `ALERT_EMAIL` containing one email address (Settings → Secrets
and variables → Actions → New repository secret). Preview and apply both fail
with "Create the ALERT_EMAIL repository secret" while it is missing, so no
deployment can silently drop alert delivery. The address is passed to Bicep as
the secure `alertEmail` parameter through a parameters file in the runner's
temporary directory. It is never in the repository, a command line, the
uploaded plan or the deployment outputs. Azure sends a "you have been added to
an action group" email to it after the first apply. To change the recipient,
update the secret, then merge any reviewed Bicep change (or wait for the next).

## Normal deployment

1. Open a PR changing Bicep. PR checks compile templates and test the delivery
   guards, without Azure credentials.
2. The user merges the PR. Only changes matching `infra/certificates/**/*.bicep`
   on `main` start deployment. Main requires PRs and the existing required checks,
   without bypass. Script/workflow/docs/backend-only merges do not deploy Azure.
3. Approve the preview job. It checks subscription/tenant and current main, compiles
   Bicep and runs Azure what-if. The summary lists resource IDs and change types;
   it does not expose resolved secrets. A proposed resource deletion fails.
4. Inspect the preview, then approve apply. It verifies the same compiled artifact
   and current main, deploys it using `az deployment sub create`, and checks that
   storage and Key Vault remain private. This verifies control-plane configuration,
   not application-level private-network connectivity.
5. Review the output artifact. It contains generated names and endpoints, not keys.

All Azure CLI errors remain visible in the workflow logs. Concurrent deployments
queue rather than cancelling active writes. No local workload deployment script,
ordinary manual deployment trigger, resource move or deletion exists. Retry a
failed eligible run while its commit remains current main; a stale run requires
a new reviewed Bicep merge. Native GitHub path filters have a 300-file limit, so
keep infrastructure changes focused.

## Foundation and backend package

main.bicep deploys the foundation and the two Flex Consumption apps; the promoted
.NET package (`backendBuildRunId`, `backendPackageSha256`) is deployed onto them
(design section 6.3). There is no container registry or image. The retired Python
Container Apps service is deleted once by `scripts/infrastructure/retire.sh`
(`infra/certificates/retire.json`), last, after the .NET deploy and its checks succeed.

## Enrollment name (`enroll.tempo.tinyrobotcompany.io`)

Devices enroll on a stable custom name served by the .NET device API with the
free App Service managed certificate (design 2.5, cutover C2). Before the first
deployment of a fresh environment, add these records in Spaceship; Azure refuses
the binding without them:

| Type | Host | Value |
|---|---|---|
| CNAME | `enroll.tempo` | `<prefix>-device-api.azurewebsites.net` (`tempo-westeurope-device-api.azurewebsites.net`), directly, with no intermediate CNAME |
| TXT | `asuid.enroll.tempo` | the subscription's custom domain verification ID |

Both values are known before any deployment: the host name comes from the fixed
prefix, and the verification ID belongs to the subscription, not the app, so a
rebuild in this subscription keeps the existing records. In a new subscription the
first deployment creates the site, then fails at the binding: read
`properties.customDomainVerificationId` of the new device-api site (read-only
`az resource show`), add the TXT record, and retry the run while its commit is
still current main. Later deployments also give it as the `customDomainVerificationId`
output.

If the zone gets a CAA record, it must allow `digicert.com`. The deployment binds
the name, issues the certificate, then serves it over SNI; the package deployment
then fails unless `https://enroll.tempo.tinyrobotcompany.io/health` answers over a
chain curl trusts.

`enrollDomain` in main.bicep controls the name:

- `issue` binds the name without TLS, issues the certificate, then enables SNI.
  Every deployment in this mode re-binds without TLS first and warns about it.
- `serve` only re-applies SNI with the certificate's current thumbprint (managed
  certificates renew themselves), so a failed or cancelled run never leaves
  devices on the default certificate. Set it by a reviewed PR as soon as the
  first `issue` deployment succeeds.
- `off` leaves the name alone. Since cutover C4 production firmware enrolls only on
  this name and the Python fallback is deleted, so `off` or removing the binding is
  not a rollback: it stops every enrollment. Fix forward (redeploy a known-good package).

A fresh environment starts again with `issue`. `enrollmentUrl` is
`https://enroll.tempo.tinyrobotcompany.io/v1/device`, the URL the production firmware uses.

## Operator environments (one-time setup)

The factory registration, CA account bootstrap and registry restore workflows call
the worker's operator relay (`docs/CERTIFICATE_BACKEND_DOTNET.md` 1.4). Each runs in
its own GitHub environment, which Simon creates once, with himself as required
reviewer and deployments limited to `main`:

| Workflow | Environment | `OPERATOR_CLIENT_ID` variable |
| --- | --- | --- |
| Factory device registration | `tempo-factory` | client ID of `tempo-westeurope-factory` |
| Certificate CA account bootstrap | `tempo-ca-bootstrap` | client ID of `tempo-westeurope-bootstrap` |
| Device registry restore | `tempo-restore` | client ID of `tempo-westeurope-restore` |

Each of the three environments also needs the variables `AZURE_SUBSCRIPTION_ID` and
`AZURE_TENANT_ID` (the same values as in `tempo-infrastructure`): the workflows log in
with them, and environment variables are not shared between environments.

Each identity federates only with its own environment, and the worker accepts a
step only with a single-use approval token minted by an approved run of that
workflow on `main`. A run first confirms that the worker host belongs to this
deployment, and only then requests a token.

## CA account bootstrap

After the worker is deployed, an operator adds three repository secrets once:

- `SPACESHIP_CREDENTIALS`: `{"key":"…","secret":"…"}`, the generated Spaceship API
  key and secret (not the key's display name), limited to DNS record read/write;
- `ACME_CONTACT_EMAIL`: the CA account contact address;
- `ACCEPTED_ACME_TERMS_URL`: the exact Let's Encrypt subscriber agreement
  URL the operator has read and accepts (the bootstrap fails if it differs from the
  CA's current agreement).

Then start **Certificate CA account bootstrap** from `main`, choose the CA
(`staging` or `production`) and approve it in `tempo-ca-bootstrap`. The worker
stores the credential and the ACME account in Key Vault with that run's Key Vault
token. The credential exists on the runner only in a private request file, which
is removed afterwards, also on failure. The step is idempotent: re-run it after
switching `acmeEnvironment` or rotating the DNS credential. The account key is
reused, and the run reports whether the CA account was new or reused.

### Production Let's Encrypt

`acmeEnvironment` is `production`: the firmware trusts only the public ISRG roots,
so devices reject staging certificates. Each CA has its own account URI
(`acme-account-uri-staging`, `acme-account-uri-production`), so a bootstrap for
one CA never changes the other. Order, so certificate jobs never run without an
account:

1. Check that `ACCEPTED_ACME_TERMS_URL` equals `meta.termsOfService` of
   `https://acme-v02.api.letsencrypt.org/directory` (on 21 Dec 2026 both CAs gave
   `https://letsencrypt.org/documents/LE-SA-v1.8-July-06-2026.pdf`).
2. Run the bootstrap with `production` **before** the switch is deployed. The
   staging worker does not read the production URI, so this changes nothing yet.
3. Merge the switch, then approve preview (only the worker's `ACME_ENVIRONMENT`
   changes) and apply.
4. Verify with a fresh test identity (`scripts/test-device.mjs create`, then
   **Factory device registration**): its certificate chains to ISRG Root X1 or X2.

Rollback: revert the switch. The staging account URI is still in Key Vault.

## Device registry restore

Start **Device registry restore** from `main` and approve it in `tempo-restore`.
Without a backup name it lists the ten newest backups. With a name it compares
that backup with the registry and writes nothing, unless `apply` is checked. Then it
adds only the missing rows; it never overwrites or deletes one.

ACME `staging` means test certificates, not an additional Azure environment. Live
certificate issuance requires DNS credentials, CA account/terms setup and the
production CA mode above. These secrets are not workflow inputs or
Bicep outputs. Application startup, private access, issuance, renewal and actual
phone/device acceptance must be verified before declaring HTTPS operational.

The old migration pipeline is retired: the user deleted the old foundation. Do
not rerun historic migration workflows or restore the old resource-name allowlist.
