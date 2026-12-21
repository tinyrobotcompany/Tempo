# .NET certificate backend: design (Phase 1c)

Status: **approved by Simon. His decisions on Q1 to Q6 are recorded in
section 13 and applied throughout this document**. This document
describes how the Python certificate service in `services/certificates/` gets
replaced. It adds no code. Nothing here is implemented, deployed or verified
against Azure. Where a fact comes from documentation rather than a test, the
source is cited. Anything still to be proven is marked **verify in Phase 2**.

Baseline: `origin/main` at `4eae79b`. Related open PRs:

- #54: alerts and the log-event contract;
- #56: registry backup (draft). This design replaces its storage account and
  jobs;
- #58: production CA;
- #59: factory tooling.

## 0. Decisions already taken (Simon, via AiC)

| # | Decision |
| --- | --- |
| H | Hosting is **Azure Functions Flex Consumption**: isolated worker, .NET 10, West Europe, VNet integration to the existing private endpoints, on-demand only with **no always-ready instances**. |
| H1 | The **Container Apps environment, its apps and jobs, and the ACR are removed**. The managed `ME_` group (load balancer and public IP) goes with the environment. |
| H2 | **Added: two Flex apps (`device-api` and `worker`), each on its own plan, plus one new shared subnet** (/26, delegated to `Microsoft.App/environments`, separate from the Container Apps subnet). Code deploys as zip packages to blob storage. There is no ACR. Q3 decided this; see section 1.4. |
| H3 | Host storage: **H3-b**, one dedicated Standard_LRS account shared by both apps, with a `CanNotDelete` lock (Q1). |
| 1 | The enrollment URL is a stable custom name, `enroll.tempo.tinyrobotcompany.io`, served the cheapest way with a trusted certificate (section 2.5). |
| 3 | **No new Python anywhere** (revised 2026-11-29): not in `services/certificates`, tests, scratch or one-off checks. The contract vectors are derived from `protocol.py` and the cases in the existing Python tests, and the .NET tests assert every vector. The existing, unmodified Python suite may be run as before/after evidence. Zero Python at the end. |
| 4 | No other new paid resources: no Application Insights and no extra storage accounts beyond the H3 choice. |
| 5 | The live smoke test is run by Simon through the factory path, never by an agent. |
| 6 | Deletes go in one dedicated PR that allows deleting only the named old resources. Simon approves it in the preview, and the allowance is then removed. |
| A4 | Agent 4's requirements apply:<br>• exact log events (#54);<br>• CA bootstrap idempotent per CA;<br>• scheduled registry backup;<br>• a per-device certificate cap below Let's Encrypt's duplicate limit. |

### Why not Container Apps (evidence)

- Container Apps with a custom VNet bills a standard load balancer and public
  IPs:
  - for a workload-profiles environment, "One standard static public IP for
    egress… plus one standard static public IP for ingress if you're using an
    external environment" and "One standard load balancer";
  - for the legacy Consumption-only type, "Two standard load balancers if
    you're using an internal environment, or one standard load balancer if
    you're using an external environment".

  Source: [Custom virtual networks, Managed resources](https://learn.microsoft.com/azure/container-apps/custom-virtual-networks).
- Today's environment is workload-profiles, external, with a static IP.
  `ME_tempo-westeurope-environment_rg-tempo-westeurope-compute_westeurope`
  holds `capp-svc-lb` and `capp-svc-lb-ip`, both Standard. Verified read-only
  with `az resource list`, 2026-11-29.
- A Container Apps environment without a VNet cannot reach the private Key
  Vault or Table endpoints.

## 1. Component mapping

### 1.1 Solution layout (clean architecture, one host)

```
global.json                                   SDK pin (repository root, as in voxa)
backend/
  Tempo.Certificates.sln
  Directory.Build.props                       net10.0, Nullable, TreatWarningsAsErrors, AnalysisLevel latest
  Directory.Packages.props                    central package versions (section 3)
  coverage-thresholds.json                    section 6
  src/
    Tempo.Certificates.Domain/                pure rules, BCL only (System.Security.Cryptography, System.Formats.Asn1)
    Tempo.Certificates.Application/           use cases and ports; depends on Domain
    Tempo.Certificates.Infrastructure/        Azure Tables, Key Vault, Blob, Spaceship, ACME, DNS adapters
    Tempo.Certificates.Api/                   Function app "device-api": /v1/device, /health
    Tempo.Certificates.Worker/                Function app "worker": timers, backup, /operator/v1/*
  tests/
    Tempo.Certificates.{Domain,Application,Infrastructure,Api,Worker}.Tests/
    contract/v1/vectors.json                  shared request/response vectors (section 4.3)
```

Dependencies point inwards only. An architecture test in each test project
checks the referenced assemblies, with no extra library.

### 1.2 Python module to .NET type

| Python (`tempo_certificates/…`) | .NET project and type |
| --- | --- |
| `protocol.py` (`CONTEXT`, `MAX_BODY`, `MAX_CLOCK_SKEW`, `decode`, `authenticate`, `validate_csr`, `validate_address`, `device_id`, `hostname`, `Rejected`, `Reply`) | Domain: `DeviceProtocol`, `RequestDecoder`, `RequestSignature`, `CsrPolicy`, `LanAddress`, `DeviceId`, `DeviceHostname`, `Rejection`, `Reply` |
| `admission.py` | Domain: `AdmissionGate` (burst 60, 5/s per process, `TimeProvider`) |
| `service.py` | Application: `DeviceRequestHandler`, a line-for-line port |
| `worker.py` (plus #54 `report_expiring_certificates`) | Application: `JobProcessor`, `LaneRunner`, `NonceSweeper`, `ExpiryReporter`, `IssuanceBudget` (new, section 3.5) |
| `runtime.py` (`CloudIssuer`, `run_cycle`, two threads) | Application: `CloudIssuer`, `WorkerCycle`. Api: timer functions (section 2.4) |
| `secret_cache.py` | Application: `SecretCache` (allowlist, at most 300 s, never stale on error) |
| `store.py` | Infrastructure: `TableDeviceStore`, `TableValueCodec` |
| `dns.py` | Infrastructure: `SpaceshipDnsProvider` |
| `issuer.py` | Infrastructure: `AcmeDns01Issuer`, `CertificateChainVerifier`, `AcmeDirectories`, `TxtPropagationProbe` |
| `app.py` | Api: `DeviceFunction`, `HealthFunction`, `FallbackFunction`, `ContractResponseWriter` |
| `manufacturing.py` | Application: `FactoryAdmission`. Api: operator route `POST /operator/v1/factory` (section 1.4) |
| `bootstrap.py` | Application: `CaAccountBootstrap`. Api: operator route `POST /operator/v1/ca-account` (section 3.4) |
| `backup.py` (#56) | Application: `RegistryBackup`. Api: `RegistryBackup` timer and operator route `POST /operator/v1/registry-restore` (section 9) |

### 1.3 Azure resources: before and after

| Today | Identity | After |
| --- | --- | --- |
| Container App `…-api` | `…-api` | Function app `…-device-api`: `POST /v1/device`, `GET /health`, the enroll custom domain. **No Key Vault rights** |
| Container App `…-worker` (always one replica) | `…-worker` | Function app `…-worker`: `DnsLane`, `DeviceLane` and `RegistryBackup` timers |
| Job `…-factory` | `…-factory` | Worker app: route `/operator/v1/factory`, using the **caller's** factory token (1.4). The factory identity is **not** assigned to any app |
| Job `…-bootstrap` | `…-bootstrap` | Worker app: route `/operator/v1/ca-account`, using the **caller's** bootstrap token. Not assigned to any app |
| Jobs `…-registry-backup` and `…-restore` (#56, if merged) | `…-backup`, `…-restore` | Backup: daily timer on the worker, with the backup identity assigned to the worker. Restore: worker operator route with the **caller's** restore token |
| Container Apps environment, `ME_` LB and public IP, ACR | n/a | **Removed** |
| Compute subnet `10.62.0.0/23` (delegated) | n/a | **Removed** after the environment is gone |

Identity assignments:

- `device-api` gets only `api`;
- `worker` gets `worker` and `backup`.

All of these are existing user-assigned identities (#56 creates `backup`).

### 1.4 Privileged operator steps without Container Apps jobs: caller-token relay

Factory admission, CA bootstrap and restore need data-plane access to private
Table, Key Vault and Blob storage. Without jobs, the options are:

- **A GitHub-hosted runner inside the VNet: not possible.** It needs larger
  runners, and "Azure VNET private networking is only available for larger
  runners" ([GitHub Docs](https://docs.github.com/en/organizations/managing-organization-settings/about-azure-private-networking-for-github-hosted-runners-in-your-organization)).
  Larger runners require a paid GitHub plan, and the organisation's plan is
  `free` (`gh api orgs/tinyrobotcompany`).
- **ARM control plane: only partly possible.** Key Vault "firewall rules only
  apply to data plane operations… This includes deployment of secrets or keys
  through ARM templates" ([Key Vault network security](https://learn.microsoft.com/azure/key-vault/general/network-security)).
  So a GitHub workflow could *write* the CA secrets. But it cannot *read* the
  existing account key, which breaks idempotent bootstrap. The key would also
  have to be generated on a GitHub runner. Table entities have no ARM path, so
  this does not work for factory admission at all.
- **A privileged identity assigned to the app: rejected.** Any code in the app
  could then use it. A device-API compromise could register devices or
  overwrite CA secrets.

**Decision D1: the caller-token relay.**

1. A dedicated, approval-gated GitHub workflow runs on the existing
   environment-protected pattern:
   - one GitHub environment per role, `tempo-factory`, `tempo-ca-bootstrap` and
     `tempo-restore`, each requiring Simon's approval;
   - OIDC login as **that role's existing identity** (`factory`, `bootstrap`
     or `restore`), with a federated credential scoped to that environment.
2. It obtains an access token for the data plane only:
   `az account get-access-token --resource https://storage.azure.com`, or
   `https://vault.azure.net` for bootstrap.
3. It also requests a **GitHub OIDC token** for the audience
   `tempo-operator-<step>` (the job's `id-token: write` permission; no Entra app
   registration and no cost). Only a job of this repository, in that role's
   environment, can mint it.
4. It POSTs the input to `https://<worker default host>/operator/v1/<step>` with
   `Authorization: Bearer <data-plane token>` and
   `X-Tempo-Approval: <GitHub OIDC token>`.
   - The input is the public key and serial; or the CA, the contact and the
     DNS-credential object; or the backup name and dry-run flag.
   - The route is never served on the enroll custom domain: it checks the
     `Host` header.
5. The function fails closed at the first check that fails, in this order:
   1. **Authorization: the approval token verifies.** Its signature checks
      against GitHub's published keys
      (`https://token.actions.githubusercontent.com/.well-known/jwks`, cached),
      `iss` is that URL, `aud` is the route's audience, `exp` and `nbf` are
      valid, and `repository_id`, `repository_owner_id`, `environment` and
      `ref` (`refs/heads/main`) match the configured values for that route.
      This is the only authorization decision the app makes.
   2. **Prefilter only, not authorization:** the data-plane token's unverified
      `aud`, `tid` and `oid` claims match the configured principal. This
      only rejects obvious mistakes early and with a clear message.
   3. **Positive Azure validation, read-only:** one read with the data-plane
      token on the route's own target (query one row of `DeviceRegistry`, list
      the backups container, or read the CA secret's properties) must
      succeed. Azure checks the token's signature and role here; a forged or
      wrong token fails with no side effect.
   4. **Single use:** only now is the approval token's `jti` inserted into
      `DeviceState` (`PartitionKey=operator-approval`, expiring with the
      token). An existing row is a replay and is rejected, so a forged
      data-plane token can never consume an approval.

   Then it:
   - runs the step through the private network using
     `AccessToken`-backed `TokenCredential` **for this request only**. Storage
     or Key Vault validates the token;
   - never logs, stores or caches either token or the `Authorization` header.

   So a leaked data-plane token alone is useless: it also needs a fresh,
   unused approval token, which only the approved workflow can mint. The relay
   deliberately lets an approved run reach the private endpoints from outside
   the VNet; the approval token is what restricts it to that run.

As a result, the app's own identities never hold registry write, Key Vault
Officer or backup-read rights. Those rights exist only in a short-lived token
held during an approved run. That is equivalent to today's per-job identities.
The residual risk is that a compromised app process during an approved run
could misuse the token while it is live (Entra tokens: up to about 1 hour). The
operator routes are rate-limited (one in flight per route), body-capped
(8 KB) and audited with `operator_step_completed step=<name>` or
`operator_step_failed step=<name>`.

**Two apps at about €0 extra (Q3).** My earlier figure of €6.55 a month for a
second app assumed a second host account and private endpoint. Learn shows
neither is needed:

- **Shared host storage.** "Multiple function apps can share the same storage
  account without any problems." Host-ID collisions do not apply to Flex: "The
  host ID considerations in this section don't apply to Flex Consumption"
  ([Storage considerations, Shared storage accounts / Host ID considerations](https://learn.microsoft.com/azure/azure-functions/storage-considerations)).
- **Shared subnet.** "You can share the same subnet with more than one app
  running in a Flex Consumption plan", and /26 is "Recommended when hosting
  multiple apps" ([Flex how-to, Subnet sharing / sizing](https://learn.microsoft.com/azure/azure-functions/flex-consumption-how-to)).
- **Deployment containers.** Each app has its own deployment container in the
  shared account (`deploy-device-api`, `deploy-worker`), so one app's package
  cannot overwrite the other's (same page, *Configure deployment settings*).

Isolation inside the shared account comes from **container-scoped** roles:

- `api` holds Storage Blob Data Owner only on `deploy-device-api` and on the
  host containers;
- `worker` holds it only on `deploy-worker`, the host containers and the
  backup container (through `backup`).

The device API therefore cannot replace the worker's code.

**Verify in Phase 2** (C1): Learn does not say whether container scope is
enough for the host. It only names containers by the `azure-webjobs` and
`scm` prefixes. If the host needs account scope, the device API could
overwrite `deploy-worker` and so run code as the worker. In that case I stop
and report. The fallback is a second dedicated account plus a private endpoint
(about €6.55 a month), which needs Simon's decision.

**Shared host containers.** The two apps also share `azure-webjobs-hosts`
(timer leases) and `azure-webjobs-secrets` (function keys, including the
worker's master key). The worker app must stay publicly reachable for the
operator routes: GitHub-hosted runners have no fixed IPs, and App Service
access restrictions filter by IP or service tag, not by path. A device-API
identity that could read the worker's master key could therefore call the
worker's `/admin/functions/*` and start timers.

The fix is path isolation:

- each app gets an explicit host ID, set with `AzureFunctionsWebHost__hostid`
  ("between 1 and 32 characters": `tempo-device-api` and `tempo-worker`,
  per [App settings](https://learn.microsoft.com/azure/azure-functions/functions-app-settings));
- each identity's role on the two host containers carries an ABAC condition
  limiting blob paths to its own host ID prefix. This is the same conditioned
  assignment pattern #56 uses for delete-denied backups.

PR 10's template guard test fails if, in the compiled template:

- any `api` or `worker` role assignment on `azure-webjobs-hosts` or
  `azure-webjobs-secrets` lacks the ABAC condition limiting blob paths to that
  app's own `AzureFunctionsWebHost__hostid` prefix, or any app identity holds
  an unconditioned blob role on the host account or those containers;

- an identity assigned to an app holds Table Data Contributor on
  `DeviceRegistry`;
- an app's `AzureWebJobsStorage__clientId` is not one of its own identities,
  or `device-api` is assigned `worker` or `backup`;
- the `backup` assignment lacks the condition denying blob read and delete, or
  the backups container's immutability is not exactly 365 days with lifecycle
  delete at 366 days.

**Blocking gate at C1**, not only a check: the host must use `<hostId>/`
prefixes in both containers, and live negative-access tests must pass. With
`device-api`'s identity it must be impossible to list or read anything under
`tempo-worker/` in `azure-webjobs-hosts` and `azure-webjobs-secrets` (so the
worker's master and function keys stay out of reach), and to write
`deploy-worker`. If any of these succeeds, or the host does not use the
prefixes, C1 is rolled back and the fallback is separate host storage per app
(a second dedicated account plus a private endpoint, about €6.55 a month),
which needs Simon's decision before C2.

The operator routes live **only on the worker app** (Q4). They are not
registered in `device-api` at all, and a test fails if they ever appear in the
device-api function list.

## 2. Hosting on Flex Consumption

### 2.1 Facts relied on (Microsoft Learn, read 2026-11-28/29)

- One app per Flex plan. .NET 10 isolated worker is supported. Linux only. No
  deployment slots. Timers run in UTC. Source:
  [Flex Consumption plan, Considerations](https://learn.microsoft.com/azure/azure-functions/flex-consumption-plan).
- Instance memory is 512 MB (0.25 vCPU), 2,048 MB or 4,096 MB.
  `maximumInstanceCount` can be set from 1 to 1,000. Always-ready instances
  default to 0. On-demand billing is "GB-seconds of provisioned memory while an
  instance is actively executing" plus executions, each with a monthly free
  grant, with a minimum billable time of 1,000 ms rounded up to 100 ms.
  Source: same page, *Instance sizes*, *Billing*.
- Free grant per subscription per month: **250,000 executions** (25,000 units
  of 10) and **100,000 GB-s**. After that, US$0.000004 per 10 executions and
  US$0.000026 per GB-s. Source: Azure Retail Prices API, `Functions | Flex
  Consumption | On Demand`, West Europe, 2026-11-28.
- HTTP concurrency per instance is 4 at 512 MB. Source:
  [Concurrency](https://learn.microsoft.com/azure/azure-functions/functions-concurrency).
- The subnet:
  - must be delegated to `Microsoft.App/environments`;
  - must be at least /27;
  - can be shared between Flex apps;
  - **cannot be shared with a Container Apps environment**;
  - must not hold private or service endpoints;
  - outbound traffic reaches private endpoints.

  Sources: [Flex how-to, Subnet sections](https://learn.microsoft.com/azure/azure-functions/flex-consumption-how-to)
  and [Networking options](https://learn.microsoft.com/azure/azure-functions/functions-networking-options).
- Timeout is 30 minutes by default and unbounded at most. Source:
  [Scale, timeout table](https://learn.microsoft.com/azure/azure-functions/functions-scale).
- Timer:
  - NCRONTAB with a seconds field;
  - "only a single instance of a timer-triggered function is run across all
    instances";
  - "It will not trigger again if there is an outstanding invocation still
    running";
  - no retries;
  - `UseMonitor` is false below one minute.

  Source: [Timer trigger](https://learn.microsoft.com/azure/azure-functions/functions-bindings-timer).
- Host storage with an identity needs Storage Blob Data Owner. Source: same
  page, *Connections*. By default the host-storage account is also the
  deployment container. Source: [Flex plan, Deployment](https://learn.microsoft.com/azure/azure-functions/flex-consumption-plan).
- `extensions.http.routePrefix: ""` removes `api`. Source:
  [HTTP trigger, host.json settings](https://learn.microsoft.com/azure/azure-functions/functions-bindings-http-webhook).
- An app can have several user-assigned identities. Source:
  [Managed identities](https://learn.microsoft.com/azure/app-service/overview-managed-identity).
- Resource logs need a diagnostic setting. Function logs land in
  `FunctionAppLogs`, column `Message`. Source: [Monitor Azure Functions](https://learn.microsoft.com/azure/azure-functions/monitor-functions).

**Verify in Phase 2**, with read-only checks or the C1 deployment:

- Flex availability in West Europe (`az functionapp list-flexconsumption-locations`);
- that the `FunctionAppLogs` diagnostic category works on Flex, including the
  isolated worker's `ILogger` output;
- which storage sub-resources the host needs. Blob is required. Table can use
  the existing table endpoint if H3-a is chosen;
- that deployment works while the host storage is private;
- the managed-certificate question in section 2.5;
- that timers fire after the app has scaled to zero.

### 2.2 Topology

```
   devices ──HTTPS──► enroll.tempo.tinyrobotcompany.io  (CNAME → device-api default host; managed cert)
                          │
     ┌────────────────────▼─────────────────────┐   ┌─────────────────────────────────────────────┐
     │ plan A + …-device-api (identity api)     │   │ plan B + …-worker (identities worker,backup) │
     │ 512 MB, max 3, always-ready 0            │   │ 512 MB, max 1, always-ready 0                │
     │ /v1/device, /health  (NO Key Vault)      │   │ timers DnsLane/DeviceLane/RegistryBackup     │
     │ host ID tempo-device-api                 │   │ /operator/v1/* ; host ID tempo-worker         │
     └────────────────────┬─────────────────────┘   └──────────────────────┬──────────────────────┘
                          └──────── VNet integration: NEW shared subnet "functions" 10.62.3.0/26 ───┘
                                    (delegated Microsoft.App/environments)
   private subnet 10.62.2.0/24:  table PE (existing) · vault PE (existing) · blob PE (new) → stfn… (H3-b, shared)
```

App settings mirror today's environment variables: `TABLE_ENDPOINT`,
`DEVICE_SUFFIX`, `KEY_VAULT_URL`, `DNS_DOMAIN`, `ACME_ENVIRONMENT`, plus the
client IDs per identity. Host storage is set with
`AzureWebJobsStorage__blobServiceUri`, `__credential=managedidentity` and
`__clientId` set per app to an identity that app holds: `<api>` on
`device-api`, `<worker>` on `worker`. `device-api` is never assigned the
`worker` identity.

Hardening:

- both apps: `httpsOnly`, minimum TLS 1.2, FTP and basic publishing
  credentials disabled;
- device-api: `maximumInstanceCount: 3`, so admission stays bounded at
  3 × 60 burst as today, and HTTP concurrency 16 per instance through
  `scaleAndConcurrency`;
- worker: `maximumInstanceCount: 1`. Its HTTP functions are only the operator
  routes.

### 2.3 Host storage (decided: H3-b)

Each option needs a **blob private endpoint**. Host storage must be reachable
from the VNet-integrated app, and the existing data account has only table and
vault endpoints. That makes the private endpoint the one unavoidable addition
for private host storage.

| Option | What | Security trade-off | Monthly cost (EUR, list) | Resources |
| --- | --- | --- | --- | --- |
| **H3-a: reuse the data account** `st<project><unique>` (ZRS, Entra-only, private) | Add a blob service with containers `azure-webjobs-hosts`, `deployment` and `device-registry-backups`, plus a blob PE. The worker identity gets Storage Blob Data Owner **on the account** | Host metadata and the code package share an account with `DeviceRegistry`. Blob Data Owner grants no table rights, so registry integrity is unaffected. Account-wide settings, such as a future network or shared-key change, would affect both. The table sub-resource is already private if the host needs it | blob PE €6.55 + `privatelink.blob` zone €0.45 (none if #56 merged the zone) + blob operations about €0.10 = **about €7.10** | +1 PE, +1 DNS zone (unless already there) |
| **H3-b: dedicated account** `stfn<project><unique>` (Standard_LRS) | Same containers in a new account, blob PE, Blob Data Owner on that account | Separates the code and host blast radius from the registry account. Backups then live outside the registry account, so they survive the registry account's deletion. Lock both accounts with `CanNotDelete` (free) | **about €7.15** (as H3-a + about €0.05 capacity) | +1 account, +1 PE, +1 DNS zone |

Not proposed (H3-c): a dedicated account with public network access and
Entra-only auth would save the €6.55 private endpoint, but it breaks the
private data-plane baseline.

**Decision (Q1): H3-b**, Standard_LRS with a `CanNotDelete` lock. Both apps
share it, through per-app deployment containers and the path-scoped host roles
in 1.4. The backup lifecycle rule is filtered to the
`device-registry-backups/` prefix only, because Learn warns that lifecycle
policies "could remove blobs, such as keys, needed by the Functions host"
([Storage considerations](https://learn.microsoft.com/azure/azure-functions/storage-considerations)).
I recommended H3-b because For about €0.05 a month more, it keeps the
registry account single-purpose, and it puts the immutable backups in a
different account from the data they protect.

### 2.4 Worker cycle on timers, and the free grant

| Function | Schedule | Body |
| --- | --- | --- |
| `DnsLane` | `*/30 * * * * *` | nonce sweep, then due `dns` jobs (`WorkerCycle.Run("dns")`) |
| `DeviceLane` | `0 * * * * *` (every **60 s**, decided Q2) | nonce sweep, then due `device` jobs. It also runs the #54 expiry check whenever the last completed check (`last_expiry_check` in the `DeviceState` fleet row) is before the start of the current hour, and updates that time only after the check completes. A missed or overrunning invocation is therefore caught up on the next one, keeping one `certificate_expiring_soon` or `certificate_expiry_check_failed` event per hour |
| `RegistryBackup` | `0 17 3 * * *` | the #56 export (section 9) |

- **Lane isolation.** The lanes are separate functions, so a 4-minute ACME job
  in `DeviceLane` never holds back `DnsLane`
  (`test_dns_job_runs_while_certificate_is_waiting`).
- **No re-entry.** A timer is not re-triggered while it is still running, which
  matches the Python loop (cycle, then sleep).
- **Safe in parallel with Python.** Leases, ETags and `next_attempt` already
  make concurrent workers safe, which allows a parallel run with the Python
  worker during cutover.
- **Errors.** Exceptions are caught and logged as `worker_cycle_failed lane=<lane>`.
- **Timeout.** The worker's `functionTimeout` is `00:30:00` (the device API keeps `00:10:00`).
  Each invocation always starts its first due job, then no further job once two
  minutes have passed since it started
  (`JobProcessor.StartBudget`); the rest run a minute later. The 30 minutes give a
  worst-case issuance (ACME polls plus HTTP and Table timeouts) room to finish.

**Executions and GB-s each month, against the free grant** (30-day month, 512 MB
= 0.5 GB, each execution billed at the 1 s minimum; worst case, assuming no two
executions overlap on one instance):

| Item | Executions | GB-s |
| --- | --- | --- |
| `DnsLane` every 30 s | 86,400 | 43,200 |
| `DeviceLane` every 60 s (proposed) | 43,200 | 21,600 + about 1,000 for real ACME jobs |
| `RegistryBackup` daily | 30 | 15 |
| Device API (assume 100 devices × 10 requests a day) | 30,000 | 15,000 |
| **Total, `DeviceLane` at 60 s** | **159,630 (64% of 250,000)** | **about 80,800 (81% of 100,000)** |
| Total, `DeviceLane` at 30 s (as today) | 202,830 (81%) | about 102,400 (**102%**, about €0.06 over) |

With `DeviceLane` at 30 s, GB-s goes just over the grant. The excess is cents,
but the margin is gone. Hence the proposal to run `DeviceLane` every 60 s:
certificate jobs may wait up to 30 s longer, while address changes keep their
30 s lane. Simon chose 60 s (Q2). The grant is per subscription, so any other
Flex app in the subscription would share it.

### 2.5 `enroll.tempo.tinyrobotcompany.io` with a trusted certificate

**Cheapest path: the free managed certificate.**

- The Flex page states: "Managed certificates and App Service certificates are
  supported" ([Flex plan, Considerations](https://learn.microsoft.com/azure/azure-functions/flex-consumption-plan)).
- The App Service certificate page describes the managed certificate as "free
  of charge" and automatically renewed. Its requirements:
  - "a CNAME record mapped *directly* to `<app-name>.azurewebsites.net`";
  - no intermediate CNAME;
  - the app publicly reachable;
  - DigiCert allowed by any CAA record;
  - no wildcard.

  Source: [Add and manage TLS/SSL certificates, Create a free managed certificate](https://learn.microsoft.com/azure/app-service/configure-ssl-certificate).
- **Conflict to resolve in Phase 2.** That same page lists the Basic,
  Standard, Premium and Isolated tiers as prerequisites and does not mention
  Flex. The Flex page says managed certificates are supported. C2 (section 7)
  creates the certificate as the first live check, before any device depends
  on it.
- **Resolved 2026-12-17 (C2 deployment).** Flex scopes certificates to the site:
  Azure refused `Microsoft.Web/certificates` for the enroll name ("site scoped
  certificate feature enabled. Use Microsoft.Web\sites\certificates"), so the
  managed certificate is a `Microsoft.Web/sites/certificates` child of device-api.

Steps:

1. Simon adds, in Spaceship, a CNAME `enroll.tempo` pointing to the app's
   default hostname, and a TXT `asuid.enroll.tempo` with the app's
   `customDomainVerificationId` (a Bicep output). If the zone has a CAA record,
   it must allow `digicert.com`.
2. Bicep adds `Microsoft.Web/sites/hostNameBindings`, then
   `Microsoft.Web/sites/certificates` (site-scoped on Flex) with `canonicalName` (the managed certificate),
   then the SNI binding.
3. The firmware build sets `CONFIG_TEMPO_ENROLLMENT_URL=https://enroll.tempo.tinyrobotcompany.io/v1/device`.
   This is a build value only; no firmware code changes. ESP-IDF's
   `esp_crt_bundle` includes DigiCert roots. Before the C4 device test, check
   that the issued chain's root is in the bundle.

**Fallback at €0** (only if the managed certificate turns out to be unavailable
on Flex): a Let's Encrypt certificate for `enroll.tempo…` issued by our own
ACME DNS-01 code. A `DeviceLane` maintenance task renews it, and an operator
step stores it in Key Vault. Binding it needs App Service to read the private
Key Vault, so it would need a separate design decision. This is not proposed
unless the check fails.

The Spaceship adapter only mutates `d-<32 hex>` labels, so the `enroll.tempo`
records are outside its reach.

## 3. Libraries (pinned)

Latest stable versions on nuget.org on 2026-11-28, from the NuGet v3 API.
Versions are pinned centrally, with `RestorePackagesWithLockFile` and
`--locked-mode`. `dotnet list package --vulnerable --include-transitive`
replaces `pip-audit`.

| Package | Version | Use |
| --- | --- | --- |
| .NET SDK (`global.json`) | 10.0.404, `rollForward: latestPatch` | Runtime 10.0.15 (LTS) |
| `Microsoft.Azure.Functions.Worker` / `.Sdk` | 2.52.0 / 2.1.0 | Isolated worker |
| `Microsoft.Azure.Functions.Worker.Extensions.Http.AspNetCore` | 2.1.1 | Streaming body cap, exact headers |
| `Microsoft.Azure.Functions.Worker.Extensions.Timer` | 4.3.1 | Timers |
| `Azure.Data.Tables` | 12.13.0 | `DeviceState`, `DeviceRegistry` |
| `Azure.Security.KeyVault.Secrets` | 4.12.0 | Worker reads. Bootstrap writes with the caller's token |
| `Azure.Storage.Blobs` | 12.30.2 | Backup and restore |
| `Azure.Identity` | 1.21.0 | `ManagedIdentityCredential(clientId)` only |
| `Certes` | 4.1.0 (BouncyCastle.Cryptography 2.7.0) | ACME (3.1) |
| `DnsClient` | 1.8.0 | TXT propagation probe |
| Tests: `xunit.v3` 4.0.3, `xunit.runner.visualstudio` 4.0.1, `Microsoft.NET.Test.Sdk` 18.12.0, `coverlet.collector` 10.1.1, `Microsoft.Extensions.TimeProvider.Testing` 10.11.1 | | Hand-written fakes, no mocking library |
| Dev: `azurite` (npm) | 3.37.0 (3.38.0 is under two weeks old) | Table and Blob emulator for adapter tests |

There is no Application Insights package (decision 4). Azure SDK clients get
`IsLoggingEnabled = false`, `IsDistributedTracingEnabled = false` and
`MaxRetries = 2`, with 5 s connect and 15 s per try, mirroring the Python
`logging_enable=False`, `retry_total=2` and timeouts.

### 3.1 ACME client

| Option | Maintenance (2026-11-28) | Fit |
| --- | --- | --- |
| **Certes 4.1.0** (MIT) | Released 2026-09-27, with v5.0.0-beta.1 on 2026-09-29. Last push 2026-11-23, 4 open issues | RFC 8555, DNS-01, finalize with an external CSR, RS256 PEM keys, typed problem documents, ARI |
| ACMESharpCore 2.2.0.148 | Last release 2020-08-20 | Unmaintained. Rejected |
| Direct RFC 8555 | Ours | About 400 lines (JWS RS256, RFC 7638, nonces, POST-as-GET). No third-party crypto |

**D2: Certes behind `ICertificateIssuer`.** Fall back to a direct
implementation if the PR 6 spike fails any of these checks:

1. it loads the existing PKCS#8 RSA-3072 `acme-account-key`;
2. the account `kid` equals the stored URI. An `onlyReturnExisting` lookup is
   compared with it, and a mismatch fails closed. The `…/acct/` prefix check is
   kept;
3. finalize works with the device CSR;
4. the CA's PEM chain is stored verbatim (POST-as-GET if needed);
5. problem types `unauthorized`, `accountDoesNotExist` and `rateLimited` are
   visible.

**Spike result (PR 6, 2026-12-13): Certes 4.1.0 passes all five checks**, against
an in-process RFC 8555 fake that verifies every RS256 signature with the
account key. Two details: `Download()` re-encodes the chain, so the issuer
fetches it with its own POST-as-GET to keep the CA text verbatim, and problem
documents arrive as `AcmeRequestException.Error.Type`, mapped to
`AcmeProblemException`. The direct implementation is not needed.

The issuance flow matches `issuer.py`:

1. validate the CSR, then create the order;
2. require exactly one authorization for the name;
3. checkpoint `challenge`, then `PUT` the TXT record;
4. probe the TXT record every 5 s for up to 150 s;
5. answer the challenge;
6. **charge the weekly budget (3.5), then finalize**, with a 90 s deadline;
7. verify the chain.

### 3.2 P-256, CSR and X.509 with `System.Security.Cryptography`

- **Device key and id.** `ECDsa.ImportFromPem` accepts only `PUBLIC KEY`, and
  the curve must be `nistP256`. Otherwise the result is `invalid_public_key`.
  The id is the first 32 lowercase hex characters of SHA-256 over
  `ExportSubjectPublicKeyInfo()`, the canonical uncompressed SPKI, as
  `public_bytes(DER, SubjectPublicKeyInfo)` produces.
- **Signature.**
  - header at most 104 characters;
  - strict Base64 (`b64decode(validate=True)` rules);
  - `VerifyData(CONTEXT ‖ body, sig, SHA256, Rfc3279DerSequence)`.

  Vectors cover non-minimal DER, high-S signatures (accepted by both) and
  P1363 signatures (rejected).
- **CSR.**
  - length 1 to 4,096 characters;
  - `CertificateRequest.LoadSigningRequestPem(…, UnsafeLoadCertificateExtensions)`,
    used for inspection only. Nothing is signed from it, and its signature is
    checked by default;
  - P-256 key;
  - the subject, read with `AsnReader`, is exactly one RDN with CN equal to the
    hostname;
  - exactly one requested extension: a SAN with exactly one matching
    `dNSName`.

  **Verify in Phase 2** that the PEM labels and the handling of text around the
  block match `cryptography`. Firmware emits `CERTIFICATE REQUEST`.
- **Chain.**
  - UTF-8 length greater than 0 and less than 8,192;
  - leaf SPKI equals CSR SPKI;
  - SAN equals `[name]`;
  - `X509Chain` with `NoCheck` revocation (as today), `VerificationTime = now`,
    the serverAuth EKU, and the intermediates in `ExtraStore`;
  - staging trust is the four published Let's Encrypt staging roots, built in as
    `LetsEncryptStagingRoots` (no secret: nothing ever wrote `acme-staging-roots`,
    found on the first live run after C4). Production uses the platform store,
    the closest equivalent of `certifi`;
  - at least 1 day of validity left;
  - `renew_after = max(now + 3600, start + (end − start) / 2)`.

  Extra negative cases: a CA leaf, and a missing EKU.
- **LAN address.** A strict dotted-quad parser, because `IPAddress.TryParse`
  is too lenient. It rejects leading zeros like Python 3.14 `ipaddress`, keeps
  RFC 1918 only, and returns the canonical form.

### 3.3 Azure Tables and Key Vault

- Endpoint guards are kept. `ManagedIdentityCredential` is used for the app's
  own identities. Operator routes use a per-request `TokenCredential` built
  from the caller's token (1.4).
- **The EDM type contract.**
  - Python's `azure-data-tables` writes `int` as **Edm.Int32** when the value
    fits, and formats filter parameters without `L`.
  - Typed comparisons do not match an Int64 literal against Int32 properties.
  - So `TableValueCodec` reads Int32 and Int64 as `long`, writes Int32 when the
    value fits and Int64 otherwise, and builds every filter with the same rule.
    It never uses `CreateQueryFilter` with a `long`.
  - Without this, `candidates` and `expire_nonces` would silently miss rows
    written by the other implementation.
  - Rows from a Python-shaped fixture must round-trip byte-identical.
- Writes use `UpdateMode.Replace` with `IfMatch`.
  `SubmitTransactionAsync([Add nonce-<n>, Add|UpdateReplace(etag) row])`:
  - 409 at index 0 is `replayed_request`;
  - 409 or 412 elsewhere means retry;
  - anything else propagates.

  Registry identity fields are never written to `DeviceState`.
- `SecretCache` allowlist:
  - `spaceship-credentials`, `acme-account-key`;
  - `acme-account-uri-staging` and `acme-account-uri-production` (new, 3.4);
  - the legacy `acme-account-uri`, read-only fallback.

### 3.4 CA bootstrap: idempotent per CA

Secret names:

- `acme-account-key` (one RSA-3072 key, reused for both CAs, the existing
  name);
- `acme-account-uri-staging` and `acme-account-uri-production` (new);
- `spaceship-credentials`.

The legacy `acme-account-uri` is never rewritten. The worker reads
`acme-account-uri-<env>`. If that is missing, it falls back to the legacy value
only when the legacy value has `<env>`'s directory prefix.

`POST /operator/v1/ca-account`, body
`{"ca":"staging|production","contact":"…","accepted_terms":"…","dns_credentials":{…}?}`,
with the caller's Key Vault token. The bootstrap identity keeps Key Vault
Secrets Officer, and the app holds no Officer rights.

1. If `dns_credentials` is present, it must be exactly
   `{key, secret}` with non-empty strings. Nothing is written yet.
2. Directory `meta.termsOfService` must equal `accepted_terms`. Otherwise
   refuse and change nothing at all.
   Only then, if present, write `spaceship-credentials`. (Python wrote it
   before the terms check; this order is deliberately stricter.)
3. Read `acme-account-key`. If absent, generate it with `RSA.Create(3072)`,
   export it with `ExportPkcs8PrivateKeyPem()`, and **store it before
   registering**, so a retry reuses it.
4. `newAccount` with `termsOfServiceAgreed` and the `mailto:` contact. RFC 8555
   §7.3.1 says that for a key that is already registered, the server returns
   **200 with the existing account's `Location`**. 200 and 201 are treated the
   same: "already exists" means reuse. If the library raises a conflict
   carrying a `Location`, that location is used too. This is the High finding
   in #58, where acme 5.10 raises `ConflictError`.
5. Store `acme-account-uri-<ca>` only if it differs, and check it has the CA's
   `…/acct/` prefix.
6. Log `ca_account_ready ca=<ca> created=<true|false>`, with no URI in the
   message.

Tests (Application, with a fake ACME directory and a fake vault):

- first run on staging: key created, account created, URI stored;
- re-run on staging: no new key, the existing account is reused (200),
  nothing rewritten;
- staging to production: the same key is reused,
  `acme-account-uri-production` is stored, staging untouched;
- production to staging: the existing staging URI is reused, with no
  registration side effects beyond the idempotent `newAccount`;
- crash after the key is stored: the retry reuses the key;
- legacy migration: a legacy staging URI satisfies `env=staging` and is
  ignored for `env=production`;
- a terms mismatch writes nothing at all, not even the DNS credential.

### 3.5 Issuance cap below Let's Encrypt limits

Let's Encrypt (letsencrypt.org/docs/rate-limits, fetched 2026-11-29):

- "Up to 5 certificates can be issued per exact same set of identifiers every
  7 days", refilling "1 certificate every 34 hours";
- "Up to 50 certificates can be issued per registered domain … every 7 days",
  refilling one every 202 minutes;
- "Up to 300 new orders … by a single account every 3 hours".

Today's Python cap is up to 4 orders a day per device, which allows 28 a week.

- **Per device: at most 4 issued certificates in any rolling 7 days**,
  leaving one below the duplicate limit for incident handling.
  - A new additive field `issue_history` holds up to 4 Unix times, separated
    by spaces.
  - The budget is charged **durably, immediately before finalize**, which is
    where Let's Encrypt counts a certificate. A crash after finalize therefore
    still counts.
  - With 4 entries newer than `now − 604800`, the job stops with
    `state=error`, `error=issuance_quota` and
    `retry_after = oldest + 604800`, and logs `issuance_budget_reached scope=device`.
  - The existing daily `issue_window` and `issue_count` are still maintained,
    so a rollback to Python is never less strict than today.
  - Python ignores, and preserves, the extra field, because its `REPLACE`
    writes back the whole row.
- **Fleet: at most 40 per rolling 7 days** (decided Q5; configurable through the
  `FLEET_ISSUANCE_LIMIT` app setting, default 40, accepted range 1 to 45) for `tinyrobotcompany.io`. One
  `DeviceState` row (`PartitionKey=fleet`, `RowKey=issuance`) holds the
  history, updated with ETags. Python's `candidates` and nonce queries never
  match it.
- Tests:
  - the fifth issuance within 7 days is refused;
  - the window slides;
  - a crash after the charge counts;
  - a failed order before finalize does not count;
  - fleet contention with ETags;
  - rollback compatibility, where a Python-shaped row keeps its daily fields.

## 4. Contract preservation

### 4.1 Python tests become xUnit tests

All 46 Python test functions (more cases once parametrised), and those added by
#54 and #56, are ported one to one. Each .NET test carries
`[Trait("python", "<file>::<test>")]`. A Node check (`node --test`) fails if any
`def test_` name in `services/certificates/tests` has no matching trait. The
check is deleted together with the Python tests.

The fakes carry over: `MemoryStore`, `TableFake`, `DNS` and the inline issuers
become `MemoryDeviceStore`, `TableClientFake`, `RecordingDns` and
`ScriptedIssuer`. Time comes from `FakeTimeProvider` with `NOW = 1800000000`.

| Python file | .NET test classes |
| --- | --- |
| `test_service.py` (20) | `Application.Tests/DeviceRequestHandlerTests`, `JobProcessorTests`. `Domain.Tests/CsrPolicyTests`, `LanAddressTests`, `RequestSignatureTests`, `RequestDecoderTests`. `Api.Tests/DeviceFunctionTests`. `Infrastructure.Tests/SpaceshipDnsProviderTests` |
| `test_backend_guards.py` (9) | `DeviceRequestHandlerTests`, `SpaceshipDnsProviderTests`, `Api.Tests/AdmissionTests`, `Domain.Tests/AdmissionGateTests`, `Worker.Tests/LaneIsolationTests` (two timer bodies with barriers) |
| `test_secret_cache.py` (4) | `SecretCacheTests`, `SpaceshipDnsProviderTests`, `WorkerCycleTests`, `CloudIssuerTests` |
| `test_adapters.py` (13) | `Infrastructure.Tests/TableDeviceStoreTests` (fake) **and** `TableDeviceStoreAzuriteTests`, `CertificateChainVerifierTests`, `WorkerCycleTests`, `DeviceRequestHandlerStoreTests` |

The Azurite tests check the real SDK's batch, ETag, typed-filter and
Int32/Int64 behaviour against an emulator. This is not evidence of Azure
server behaviour, so live acceptance (section 7) is still required.

### 4.2 Byte-for-byte HTTP behaviour

The **contract surface** is the status code, the body bytes, the
`Content-Type`, `Cache-Control` and `Retry-After` headers, and the order of
checks. Transport headers are excluded. The firmware reads the status, the body
and `Retry-After`.

| Case | Status | Body | Extra headers |
| --- | --- | --- | --- |
| Admission bucket empty (checked first) | 429 | `{"error":"slow_down"}` | `Retry-After: 30` |
| `Content-Type` before `;` is not exactly `application/json` | 415 | `{"error":"json_required"}` | none |
| Streamed body over 6,144 bytes | 413 | `{"error":"request_too_large"}` | none |
| `Rejected(code, status)` | status | `{"error":"<code>"}` | `Cache-Control: no-store`, `Retry-After: 30` |
| Success | 200 or 202 | Python key order | `Cache-Control: no-store`, `Retry-After: 30` |
| Any other exception | 503 | `{"error":"service_unavailable"}` | `Retry-After: 60` |
| `GET /health` | 200 | `{"status":"ok"}` | none |

- **Serialisation.** `Utf8JsonWriter` with `UnsafeRelaxedJsonEscaping`. The
  default encoder escapes PEM `+` as `+`.
  - Fixed property order: `hostname, state, certificate, renew_after,
    expires_at, address, dns_state, error, retry_after`, or for 202
    `state, retry_after`.
  - Integers without exponent.
  - `Content-Type` exactly `application/json`.
- **Signature header.** `X-Device-Signature` if present, even if empty, else
  `X-Tempo-Signature`, else `""`. The first value is used if a header repeats.
- **The decoder mirrors CPython `json.loads` with the duplicate-key hook.**
  Each rule is a vector:
  - an empty body gives 413 `request_too_large`;
  - UTF-8, UTF-8 with BOM, UTF-16 and UTF-32 input is detected;
  - `NaN`, `Infinity` and `-Infinity` are accepted;
  - duplicate keys are detected when the object closes, at any depth;
  - lone surrogate escapes are accepted;
  - integers over 4,300 digits give `invalid_json`;
  - `issued_at` must be an integer token. An integer outside Int64 is later
    rejected as `stale_request`;
  - check order: `invalid_json`, `duplicate_field`, `invalid_request`,
    `invalid_fields`, `invalid_device_id`, `invalid_nonce`, `invalid_time`,
    `device_not_enrolled`, `stale_request`, `invalid_signature`, nonce sweep,
    `device_configuration_mismatch`, `slow_down`, then CSR or address
    validation.

  `System.Text.Json` does not follow these rules, so `RequestDecoder` is a
  small recursive-descent parser covered to the 95% Domain gate.
- **Routing.**
  - `routePrefix: ""`;
  - `/v1/device` and `/health` use `AuthorizationLevel.Anonymous`. The device
    signature is the authentication;
  - a fallback route gives `{"detail":"Not Found"}` (404), and a wrong method
    gives `{"detail":"Method Not Allowed"}` (405). These are best-effort.

  Operator routes live under `/operator/v1/*` and are never part of the device
  contract.

### 4.3 Cross-implementation contract test

`backend/tests/contract/v1/vectors.json` holds:

- a **test-only** P-256 identity, never registered in Azure;
- the registry and state rows;
- about 80 cases. Each case gives the body bytes, the signature headers,
  `content-type`, the clock, an optional contention script, the expected
  status, body and contract headers, and the resulting rows with EDM types.

**Runner and evidence** (decision 3, no new Python):

- `Api.Tests/ContractVectorTests` runs every case through the real ASP.NET
  Core Functions pipeline and the real `TableDeviceStore` on Azurite.
- Each expected value is derived from `protocol.py` and `service.py`. Every
  case in the existing Python tests is transcribed into a vector.
- Equivalence evidence: the .NET tests assert every vector. The existing,
  unmodified Python suite is run before and after each PR to show that the
  Python behaviour the vectors describe has not changed.
- No Python code is written or changed, and no Python is run in scratch.
- Every commit is first checked with
  `git diff --name-only origin/main...HEAD | grep '\.py$'`. It must be empty,
  except for deleting files.

The live smoke test (decision 5) is run by Simon through the factory workflow.
It registers a dedicated test identity, then sends signed `status` requests to
`enroll.tempo…`. `node scripts/test-device.mjs create` makes that identity (keys stay in
the git-ignored `build-host/test-device/`) and prints the three workflow inputs;
`status`, `certificate` and `address <RFC1918>` send signed requests to the enroll name.

## 5. Infrastructure changes

| File | Change |
| --- | --- |
| `infra/certificates/functions.bicep` (new, compute group) | Two Flex plans (`FC1`) and two sites (`functionapp,linux`, `DOTNET-ISOLATED` 10.0, 512 MB, `virtualNetworkSubnetId` = shared subnet):<br>• `…-device-api`: identity `api`, max 3, HTTP concurrency 16, host ID `tempo-device-api`, deployment container `deploy-device-api`, enroll host binding and managed certificate (C2);<br>• `…-worker`: identities `worker` and `backup`, max 1, host ID `tempo-worker`, deployment container `deploy-worker`.<br>A `FunctionAppLogs` diagnostic setting on each site, to the existing workspace |
| `network.bicep` | New subnet `functions` `10.62.3.0/26` (shared by both apps), delegated to `Microsoft.App/environments`. The `privatelink.blob` zone and VNet link (if #56 did not already add them). Later, removal of the `compute` subnet (C6) |
| `data.bicep` (H3-b account `stfn<project><unique>`, Standard_LRS, `CanNotDelete` lock) | Containers `azure-webjobs-hosts`, `azure-webjobs-secrets`, `deploy-device-api`, `deploy-worker` and `device-registry-backups` (365-day time-based immutability; 366-day lifecycle filtered to that prefix only; section 9). Container-scoped and path-conditioned role assignments (table below) |
| `endpoints.bicep` | Blob private endpoint for the H3 account |
| `security.bicep` | Federated credentials for factory, bootstrap and restore, each bound to its own GitHub environment. Bootstrap keeps Key Vault Secrets Officer. `backup` and `restore` identities if #56 has not created them |
| `compute.bicep` | Unchanged during the parallel run, then deleted in C6 |
| `main.bicep` (compute parts) | `functions` module. New parameters `backendPackageSha256` and `backendBuildRunId` (6.3). Outputs `enrollmentUrl` (Container Apps until C5b), `enrollHostName`, `enrollDomain`, `functionAppName`, `functionDefaultHostName`, `customDomainVerificationId` |
| `bootstrap.bicep` | `delegableRoles.data`: add Storage Blob Data Owner `b7e6dc6d-f1e8-4753-8033-0f276bb0955b`, plus #56's blob roles if they are not there yet. Remove AcrPull `7f951dda-…` after C6. Compute and security unchanged. Then an operator bootstrap re-run before C1 |
| `ops.bicep` (Agent 4, cross-component) | Alert queries also read `FunctionAppLogs` (section 8) |

**Role assignments after cutover.** No runtime identity gains registry write,
Key Vault Officer or backup read. Table roles are scoped per table, as
`data.bicep` already does today.

| Principal | Scope | Role | Held by app? |
| --- | --- | --- | --- |
| api | `DeviceRegistry` | Table Data Reader (read only) | yes (device-api) |
| api | `DeviceState` | Table Data Contributor. **No Key Vault role** | yes (device-api) |
| worker | `DeviceRegistry` | Table Data Reader (read only) | yes (worker) |
| worker | `DeviceState`; Key Vault | Table Data Contributor; Secrets User | yes (worker) |
| api | `deploy-device-api`; `azure-webjobs-hosts` and `azure-webjobs-secrets` with path condition `tempo-device-api/` | Storage Blob Data Owner | yes (device-api) |
| worker | `deploy-worker`; the host containers with path condition `tempo-worker/` | Storage Blob Data Owner | yes (worker) |
| backup | `DeviceRegistry`; backups container | Table Data Reader; Blob Data Contributor with an ABAC condition denying blob read and delete. The 365-day immutability (section 9) blocks overwrites, so it can only add new backups | yes (worker) |
| factory | `DeviceRegistry` | Table Data Contributor | **no** (caller token) |
| bootstrap | Key Vault | Secrets Officer | **no** (caller token) |
| restore | backups container; `DeviceRegistry` | Blob Data Reader; Table Data Contributor | **no** (caller token) |
| all | ACR | AcrPull | removed in C6 |

**Resource count.**

- Removed (8, or 11 with #56):
  - environment;
  - `ME_` load balancer and public IP;
  - api and worker apps;
  - factory and bootstrap jobs;
  - (backup and restore jobs, and #56's storage account and blob endpoint);
  - ACR;
  - compute subnet.
- Added (7): two plans, two sites, subnet, H3-b account, blob PE. The DNS
  zone only if #56 did not add it.
- Net: the count does not grow, and falls by 1 (or by 4 with #56).

`delegation.test.sh` already derives roles per group from the modules
`main.bicep` maps. A new `.github/scripts/infrastructure-functions.test.sh`
checks the compiled template:

- exactly two Flex plans and two sites, sharing one subnet and one host account;
- distinct host IDs and distinct deployment containers;
- device-api holds only `api`, and `api` has no Key Vault role;
- always-ready is 0;
- max instances 3 on device-api and 1 on worker;
- the subnet is delegated and is not the Container Apps subnet;
- storage is private and Entra-only;
- `routePrefix` is empty;
- no factory, bootstrap or restore identity on either site.
- the diagnostic setting is present.

## 6. CI, hooks, coverage and delivery

### 6.1 Hook and local suite

- `scripts/test-backend.sh` (new, POSIX shell):
  - the SDK version must satisfy `global.json`, otherwise the commit fails;
  - `dotnet restore --locked-mode`;
  - `dotnet test` with coverage and TRX;
  - `node .github/scripts/check-backend-coverage.mjs`;
  - `dotnet list package --vulnerable --include-transitive`.
- Azurite comes from a locked npm dev dependency, on a random local port, with
  data under `build-host/`.
- `scripts/test-all.sh` (now mine, for this wiring) gains
  `bash scripts/test-backend.sh`, with a `TEMPO_BACKEND_SEPARATE_JOB` switch.
  The hook already runs `test-all.sh` against the staged snapshot.
- Zero tests fail the run: the coverage script fails if any test project ran
  zero tests or produced no TRX file.

### 6.2 CI (`ci.yaml`)

- New job `Backend Tests` on `ubuntu-24.04`, using `setup-dotnet` and
  `setup-node` pinned by SHA, running `bash scripts/test-backend.sh`.
- `CI Required` needs it. `host-tests` sets the separate-job switch.
- `infrastructure-changes.sh` (now mine) routes `backend/**` to backend tests,
  not to the infrastructure validation.
- The Python job and `pip-audit` stay until PR 11a.

### 6.3 One immutable zip, no ACR

- `certificate-image.yaml` becomes the backend package build, with the same
  file and name so history stays (`.github/scripts/certificate-image.test.sh`
  is now mine). On push to `main` touching `backend/**` or `global.json`:
  1. run `scripts/test-backend.sh`;
  2. run `dotnet publish` for `Tempo.Certificates.Api` and `Tempo.Certificates.Worker`
     (Release, `linux-x64`, deterministic, `ContinuousIntegrationBuild`);
  3. create `device-api.zip`, `worker.zip` and `SHA256SUMS`;
  4. publish `device-api.zip`, `worker.zip` and `SHA256SUMS` as assets of a
     GitHub prerelease tagged `backend-package-<run id>` (`contents: write` on
     this job only). Release assets do not expire, so every promoted package
     stays available for rollback; the changeset `vX.Y.Z` releases are
     unaffected;
  5. write the step summary: run ID, tag and SHA-256.

  The build has no Azure access, so `scripts/certificate-image.sh` drops its
  `az acr build` path. Its Waveform guard moves to `backend/src`.
- Promotion works like `imageDigest` today. A reviewed PR sets
  `backendPackageSha256` (the SHA-256 of `SHA256SUMS`, which pins both zips)
  and `backendBuildRunId` in `main.bicep`.
- `infrastructure-deploy.yaml` (code-deploy steps now mine), after
  `az deployment sub create`:
  1. `gh release download backend-package-<backendBuildRunId>`, with
     `contents: read`;
  2. **check that `SHA256SUMS` hashes to `backendPackageSha256` and that both
     zips match it**, and fail otherwise;
  3. `az functionapp deployment source config-zip` for each app with its own
     zip. The platform writes each package to that app's deployment
     container;
  4. `scripts/infrastructure/verify.sh` (now mine) checks:
     - `GET /health`;
     - `POST /v1/device` with `{}` gives 400 `invalid_fields` with
       `Cache-Control: no-store`. This is a pure decode error with no storage
       access;
     - the expected function list of each app. The operator routes must be
       absent from device-api.

  Rollback after C6a is a reviewed PR that sets `backendPackageSha256` and
  `backendBuildRunId` back to the previous promoted package, whose release
  assets are still there. Packages are never deleted while promoted or the
  one before it.
- `certificate-account.yaml` and `scripts/certificate-account.sh` are
  rewritten as the caller-token relay (1.4, 3.4):
  - OIDC login as the bootstrap identity, in environment `tempo-ca-bootstrap`;
  - `get-access-token --resource https://vault.azure.net`;
  - POST to `/operator/v1/ca-account`, with the token passed through a mode-600
    file under `build-host/` and deleted on exit;
  - no `az containerapp`.

  `.github/scripts/certificate-account.test.sh` mocks `az` and `curl` and
  checks:
  - the token never appears in arguments or output;
  - the context checks are kept;
  - a non-2xx response fails the run.

### 6.4 Coverage gates

These are floors that may not be lowered:

```json
{ "overall": 80,
  "layers": { "Tempo.Certificates.Domain": 95, "Tempo.Certificates.Application": 90,
              "Tempo.Certificates.Infrastructure": 75, "Tempo.Certificates.Api": 75,
              "Tempo.Certificates.Worker": 75 } }
```

Line and branch coverage both count. The checker is Node 22 with its own
`*.test.mjs`. Only `*.g.cs` is excluded.

## 7. Cutover, rollback and retirement

Data stays compatible in both directions throughout: same rows, fields and
types (3.3), additive fields only (3.5), and workers that are safe to run
concurrently. Cut over **while `acmeEnvironment` is `staging`**, before #58.
Step C5c switches to and verifies the production CA **before** C6a deletes the
Python service, so a fallback exists while the production path is first
exercised. The prototype is locked only after C6b, so its first real
enrollment always gets a production certificate.

**Revised 2026-12-12 (Simon).** All project Python is removed before the
prototype is locked, so the prototype is locked **after** cutover, directly
with the new enrollment URL. No device is enrolled on the Container Apps
service, so nothing depends on it: the soak is 24 hours, the URL is set in
`sdkconfig.production` before the lockdown (step C5b, no OTA), and the first
real enrollment is the prototype's, over the new URL. The firmware code does
not change, only the `CONFIG_TEMPO_ENROLLMENT_URL` value.

| Step | Change (reviewed PR, deployed by the pipeline) | Verification | Rollback |
| --- | --- | --- | --- |
| C0 | Operator bootstrap re-run for the new delegable role. **Done 2026-11-29: Simon registered the `Microsoft.Insights` resource provider** (it had been NotRegistered, while `Microsoft.Web`, `Microsoft.Storage`, `Microsoft.Network` and `Microsoft.ManagedIdentity` were already Registered; AiC verified it read-only afterwards). The pipeline identity cannot register providers, and the `FunctionAppLogs` diagnostic settings are `Microsoft.Insights/diagnosticSettings`, so without that registration the deployment would have failed with `MissingSubscriptionRegistration`, as the #54 deploy did. PR 10 adds a preview-step check that fails early, naming the provider. Subnet, blob PE and H3 storage merged | Bootstrap outputs, `what-if`, `az provider show -n Microsoft.Insights` returns Registered | revert |
| C1 | Flex plan and app deployed, package deployed. `AzureWebJobs.DnsLane.Disabled`, `…DeviceLane.Disabled` and `…RegistryBackup.Disabled` set to `true`. Python api, worker and jobs still serve | `verify.sh` probes, `FunctionAppLogs` rows arrive, timers listed. **Blocking:** the host-prefix and negative-access tests (section 1.4, "Blocking gate at C1") pass | revert the module |
| C2 | Simon adds the CNAME, `asuid` TXT (and CAA if needed). The PR adds the host binding and managed certificate on device-api; once it is issued, a PR sets `enrollDomain` to `serve`, so later deployments never re-bind without TLS | `https://enroll.tempo…/health` with a trusted chain. Root present in `esp_crt_bundle` | before C4 only: merge `enrollDomain` `off`, then remove the binding. Since C4 firmware enrolls only on this name, so this is no longer a rollback |
| C3 | Operator routes live. Simon runs CA bootstrap through the relay on staging (idempotent: reuses the account), then the factory smoke test with a test identity (decision 5) | `ca_account_ready ca=staging created=false`. Registry row present. Signed `status` to enroll returns 200 | the Python jobs still exist |
| C4 | **Revised 2026-12-19 (Simon): Python goes now, no soak.** One PR turns the worker timers on, points `sdkconfig.production` and the `enrollmentUrl` output at `https://enroll.tempo.tinyrobotcompany.io/v1/device` (was C5b), removes the compute module, `imageDigest`, the ACR and AcrPull from Bicep, and adds the delete step (was C6a): last, once the Bicep apply, `verify.sh` and the package deploy with its checks have succeeded, `scripts/infrastructure/retire.sh` deletes exactly the names in `infra/certificates/retire.json` (the Container Apps api, worker, factory and bootstrap jobs, their environment, then the ACR). Any earlier failure stops the job before anything is deleted; until then the two workers run in parallel, which is safe (section 5). The Python worker could not issue anyway (its account-URI check expects `/acct/`, Let's Encrypt returns `/acme/acct/`) | Preview lists the retired names. Issuance and address change for the C3 smoke-test identity | **Point of no return for Python**: rollback means redeploying an earlier .NET package hash |
| C5c | A PR sets `acmeEnvironment=production` (replaces #58, which predates the .NET backend). Simon runs CA bootstrap through the relay on production **before** that deploy, then the factory smoke test with a fresh test identity ([steps](FRESH_INFRASTRUCTURE_DELIVERY.md#production-lets-encrypt)). **Gate: the prototype lockdown starts only after this step is verified** | `ca_account_ready ca=production`. The test identity's certificate chains to the production Let's Encrypt root | revert the PR (back to staging). No device is locked yet |
| C6b | **Done 2026-12-21**: `retire.json`, the delete step, `retire.sh` and its test, the `compute` subnet and the `ContainerAppConsoleLogs_CL` alert source are removed. The Python code is deleted: PR 16a removed its tests, lock files, `test-certificates.sh`, and the CI test, pip audit and Dependabot entries; PR 16b removed `tempo_certificates/` and the Dockerfile. CodeQL keeps scanning Python for the CAD model. | preview shows no deletes | n/a |
| C7 | **Prototype lockdown and OTA gate** ([OTA.md](OTA.md#lockdown-and-ota-qualification-gate)). Simon locks the prototype (FACTORY_RUNBOOK.md, Development mode), proves USB re-flash of the signed build, then runs the OTA checklist with two published releases | Lockdown enrolls over the new URL (C5b). USB re-flash boots. OTA checklist steps 3, 4, 6 and 7 pass on the board (step 5: provider timeout by cutting Wi-Fi during a download; its crafted faults are host-tested), including power cuts. Results recorded in `docs/commissioning/p4-ota-qualification.md` | USB re-flash of a signed set built from current `main` with `secure-build.mjs` (anti-rollback refuses a lower secure version). If USB re-flash fails: stop, lock no other board |

**Why deletes need a dedicated step.** `az deployment sub create` is
incremental, so deleting resources from Bicep does not remove them from Azure.
The current preview gate (`all(.changes[]; .changeType != "Delete")`) therefore
never sees them.

The C4 delete step works like this:

- `infra/certificates/retire.json` lists the exact names (resource group, type,
  name; the subscription comes from the run): the Container Apps api and worker,
  the factory and bootstrap jobs, their environment, and the ACR. The AcrPull
  assignments go with the ACR; the `compute` subnet is removed in C6b, once the
  environment no longer holds it;
- the preview prints the list for Simon's approval;
- last, after the Bicep apply, `verify.sh` and the package deploy succeed, `scripts/infrastructure/retire.sh`
  refuses any name outside a fixed set, then deletes the worker, the other apps and jobs, then
  the environment (which also removes the `ME_` group), then the ACR. It is
  idempotent, and a failed lookup fails the run;
- `.github/scripts/infrastructure-retire.test.sh` tested all of this. C6b removed the step, the list, the script and that test; `.github/scripts/python-service-retired.test.sh` keeps them from coming back.

`acmeEnvironment=production` (#58) is step C5c, before the prototype lockdown.

## 8. Observability

- **Event names are copied exactly.** They are defined in `LoggerMessage`
  source-generated `CertificateEvents`, category `tempo.certificates`, with
  the same levels as Python.
  - #54 contract:
    - `worker_cycle_failed lane={Lane}`;
    - `device_job_failed`, `device_job_invalid`;
    - `nonce_cleanup_failed admission=denied|worker`,
      `nonce_cleanup_budget_reached limit={Limit}`;
    - `certificate_expiring_soon count={Count}` (hourly, count only),
      `certificate_expiry_check_failed`, `ca_rate_limited`.
  - Kept from Python: `device_job_lease_lost`,
    `device_job_succeeded operation={Operation}`.
  - #56: `registry_backup_completed entities={Count}`,
    `registry_backup_failed`, `registry_restore_checked|applied …`.
  - New: `issuance_budget_reached scope=device|fleet`,
    `ca_account_ready ca=… created=…`,
    `operator_step_completed|failed step=…`.

  A test renders every message with a recording logger and compares it with
  one list. The alert test reads the same list.
- **Redaction.** Nothing is logged from these:
  - exceptions and request bodies;
  - signatures, addresses and CSRs;
  - provider bodies and URLs;
  - tokens and `Authorization` headers.

  Azure SDK logging is off.
- **Destination.** There is no Application Insights (decision 4). A diagnostic
  setting on the site sends category `FunctionAppLogs` to the existing
  workspace, table `FunctionAppLogs`, column `Message`. The table and column
  come from Learn's sample query, so **verify in Phase 2** that worker
  `ILogger` lines arrive one per event. The ingestion cap stays at 1 GB a day.
  - `host.json` keeps `logLevel` for `Function` and `tempo.certificates` at
    Information.
  - `Host.Results` and `Microsoft` stay at Warning, to limit volume.
- **Alerts (Agent 4, cross-component).** #54 already unions
  `ContainerAppConsoleLogs_CL` and `AppTraces`. A third leg is needed:
  `FunctionAppLogs | where Message contains_cs '<event>'`. After C6 the
  Container Apps leg can be dropped. `infrastructure-alerts.test.sh` and
  `infrastructure-backup.test.sh` must read event names from `backend/src`
  instead of Python sources, and the backup check must look for the timer
  function instead of a job command.

## 9. Registry backup (replaces PR #56's code, jobs and storage account)

- **Storage.** The `device-registry-backups` container in the H3 account:
  - 365-day time-based immutability (unlocked; Simon may lock it later), so a
    backup cannot be changed or deleted for its whole retention period, not
    even by the `backup` identity, which holds no management rights to change
    the policy (revised 2026-12-12, Simon; #56 had 90 days);
  - 366-day lifecycle delete, after the immutability period ends;
  - 30-day blob and container soft delete.

  No new storage account or endpoint beyond H3 (cost €0 extra). #56's
  separate GRS account and its private endpoint (about €6.55 a month) are not
  built. If H3-b is chosen, its SKU can be `Standard_GRS` for about €0.02
  extra at KB scale, matching #56's geo-redundancy.
- **Export** runs as the daily `RegistryBackup` timer with the `backup`
  identity:
  - query `DeviceRegistry` and sort by `(PartitionKey, RowKey)`;
  - write `{"entities":[…],"exported_at":N,"format":"tempo-device-registry-v1"}`
    with sorted keys, compact;
  - Int64 values are written as `{"edm":"Edm.Int64","value":N}`, as Python
    does;
  - blob name `device-registry/YYYY/MM/DD/YYYYMMDDTHHMMSSZ.json`;
  - upload with `IfNoneMatch = *`;
  - log `registry_backup_completed entities=N` or `registry_backup_failed`.
- **Restore** is the operator relay route `POST /operator/v1/registry-restore`
  with the **restore identity's** storage token, from a workflow in
  environment `tempo-restore`. The body is
  `{"backup":"<name>"|null,"apply":false}`.
  - Without a name, it lists the ten newest backups.
  - Every row is validated: `RowKey == identity`, the ID derives from the
    public key, the hostname derives from the ID, and `enabled` is a boolean.
    Otherwise the whole backup is rejected.
  - It compares with the live registry. With `apply: true` it **only adds
    missing rows**; a 409 is skipped. It never updates, and `DeviceState` is
    untouched.
  - It prints counts.
- **Format compatibility** is a test requirement: a Python-produced fixture
  from #56 (its committed test fixture) restores in .NET. A .NET export
  follows the same document format, checked by .NET tests against that
  fixture's structure. No Python is added.
- The 10 tests from #56 carry over, plus relay token-claim tests.

## 10. Cost (EUR, before and after)

**Before** is Agent 4's measured total of about **€38 a month**, with about €20
of that from the `ME_` load balancer and public IP. Checked against list
prices from the Azure Retail Prices API (EUR, West Europe, 2026-11-28/29):

| Item | EUR per month |
| --- | --- |
| Standard load balancer (US$0.025/h × 0.898 = €0.0225/h, public list price; the Retail Prices API returned no LB row, so Agent 4's measurement is authoritative) + 1 static public IP (€0.0045/h) | €16.4 + €3.3 = **€19.7** (Agent 4: about €20) |
| 2 private endpoints, table and vault (US$0.01/h each, about €6.55 each) | €13.1 |
| ACR Basic (€0.1496/day) | €4.5 |
| 2 private DNS zones (€0.449 each) | €0.9 |
| Container Apps compute (worker at idle rates, API scale-to-zero), within the free grant | about €0 |
| **Derived total** | **about €38.2**, matching the measured €38 |

**After** (two on-demand Flex apps, no always-ready, H3-b):

| Change | EUR per month |
| --- | --- |
| − load balancer and public IP | −19.7 |
| − ACR | −4.5 |
| − Container Apps compute | −0 |
| + blob private endpoint (H3) | +6.55 |
| + `privatelink.blob` zone (0 if #56 merged it) | +0.45 |
| + H3-b account capacity and operations (H3-a: about €0.10 operations only) | +0.15 |
| + Flex executions and GB-s for both apps (section 2.4, within the shared free grant) | +0 |
| + second app, second plan, shared host account and subnet (Q3) | +0 |
| + `FunctionAppLogs` ingestion (within the workspace's existing volume and cap) | about +0 |
| **Total after** | **about €20.7 a month**, a saving of about **€17.5 a month (46%)** |

#56 as drafted would have added about €8 a month (blob endpoint, zone, GRS
account). This design avoids that.

## 11. PR plan

Before opening or updating each PR, the diff against `main` is measured with
`git diff origin/main...HEAD | wc -c` and kept well below 100,000 bytes. Each
PR carries its tests (Red, Green, Refactor) and a changeset where required.

| # | Branch | Content | Estimate | Depends on |
| --- | --- | --- | --- | --- |
| 1 | `docs/certificate-backend-dotnet-design` | This document | about 70 KB | none |
| 2 | `ci/backend-dotnet-skeleton` | `global.json`, solution, empty projects, architecture tests, `test-backend.sh`, Node coverage checker and its test, CI job, `test-all.sh` wiring, `infrastructure-changes.sh` | about 30 KB | 1 approved |
| 3 | `feat/backend-domain-protocol` | Domain request decoding plus `decode-vectors.json` (PR 3b: identity, signature and CSR rules plus `identity-vectors.json`) | about 75 KB | 2 |
| 4 | `feat/backend-application` | Handler, job processor, issuance budget, cycle, cache, cloud issuer, events | about 75 KB | 3 |
| 5 | `feat/backend-tables-keyvault-dns` | `TableDeviceStore` and codec (Azurite), Key Vault, Spaceship | about 70 KB | 4 |
| 6 | `feat/backend-acme` | Certes spike (3.1), then issuer, chain verifier, TXT probe | about 60 KB | 5 |
| 7 | `feat/backend-function-apps` | Api (device-api) and Worker hosts, `host.json`, all vectors, function-list guard | about 70 KB | 6 |
| 8 | `feat/backend-operator-steps` | Factory, CA bootstrap (per CA) and restore relay routes, backup timer, token-claim checks | about 70 KB | 7 |
| 9 | `ci/backend-package-delivery` | Package build workflow, `certificate-image.sh` and its test, deploy-workflow code-deploy steps, `verify.sh` | about 30 KB | 7 |
| 10 | `feat/infra-flex-function-app` | Subnet, H3 storage, blob PE, `functions.bicep`, delegable role, template guard test (C0 to C1) | about 40 KB | 8, 9, H3 decision |
| 11 | `feat/infra-enroll-domain` | Host binding and managed certificate (C2) | about 5 KB | 10, DNS records |
| 12 | `ci/operator-relay-workflows` | `certificate-account.yaml` and `.sh` rewrite, restore workflow, `factory-register.sh` and `.yaml` relay call (C3) | about 25 KB | 10, #59 merged |
| 13 | `feat/infra-worker-cutover` | Timers on (C4a); the Container Apps worker to zero follows in a separate PR (C4b) | about 3 KB | 12 |
| 14 | `chore/infra-retire-container-apps` | `retire.json`, delete step and guard (C6a) | about 10 KB | C5 complete, C5b merged, C5c verified |
| 15 | `chore/infra-remove-retire-step` | Remove the delete exception, `compute.bicep` and the AcrPull roles (C6b) | about 15 KB | 14 applied |
| 16a | `refactor/remove-python-certificate-tests` | Delete Python tests, lockfiles, `lock_dependencies.py`, `test-certificates.sh`, the Python CI and audit steps | about 50 KB | 15 |
| 16b | `refactor/remove-python-certificate-service` | Delete `tempo_certificates/` and the Dockerfile. Update `DEVICE_CERTIFICATE_SERVICE.md` and `CERTIFICATE_IMAGE_DELIVERY.md` | about 60 KB | 16a |

`services/certificates/` is about 92 KB today, and about 105 KB with #56.
Deleted lines count towards the diff, so its removal is split into 16a and 16b
from the start.

## 12. Ownership and requests outside it

Mine (AiC reassignments up to Phase 1c):

- the `backend/` folder;
- the compute parts of `main.bicep`, plus `compute.bicep`, `functions.bicep`,
  `network.bicep` and `bootstrap.bicep`;
- `data.bicep`, `endpoints.bicep` and `security.bicep`;
- `certificate-image.*`, `certificate-account.*`;
- `scripts/test-all.sh` (dotnet wiring);
- `.github/scripts/certificate-image.test.sh`, `infrastructure-changes.sh`;
- `infrastructure-deploy.yaml` (the code-deploy steps and the C6a delete
  step) and `verify.sh`;
- in PR 12, after #59 merges: `scripts/factory-register.sh` and
  `factory-register.yaml`, for the relay call.

Outside my ownership:

1. Agent 4:
   - add the `FunctionAppLogs` leg to the `ops.bicep` alerts;
   - point `infrastructure-alerts.test.sh` and `infrastructure-backup.test.sh`
     at `backend/src`;
   - build no #56 storage account or jobs.
2. #58: `acmeEnvironment`.
3. The firmware owner: the C5b `sdkconfig.production` URL change, before the
   lockdown (no OTA release).

## 13. Decisions (Simon, 2026-11-29)

| # | Decision |
| --- | --- |
| Q1 | H3-b: a dedicated Standard_LRS host account with a `CanNotDelete` lock, shared by both apps |
| Q2 | `DeviceLane` runs every 60 s |
| Q3 | Two apps, `device-api` (no Key Vault rights) and `worker`, sharing one host account and one /26 subnet at about €0 extra (section 1.4). If Phase 2 shows the host needs account-scope roles, I stop and report |
| Q4 | Caller-token relay accepted. Operator routes are on the worker app only. Revised 2026-12-12: each call also needs a verified, single-use GitHub OIDC approval token (1.4) |
| Backups | Revised 2026-12-12: 365-day immutability, matching retention, so no backup can be changed (section 9) |
| Q5 | Fleet cap of 40 per rolling 7 days, configurable |
| Q6 | Reassignments as in section 12 |
| Cutover | Revised 2026-12-12: all project Python goes before the lockdown. The production CA is verified in C5c, before Python is deleted (C6a). The prototype is locked after C6b, directly with the new URL (C5b sets it, no OTA). The soak (C5) is 24 hours, because no device depends on the old service |
