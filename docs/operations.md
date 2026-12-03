# Operations

The deployed estate as last recorded: what production runs, the hosted test
instance, mail and Box access, alerts and support, the latest page reading
and release, and what is owed. It is a record, not a fresh cloud reading, and
it grants no permission to change anything: writes follow the runbook's
[operational authority](runbook.md#operational-authority). Procedures are in
the [runbook](runbook.md) and the release and test-instance skills. Every
earlier dated record is one row in [operations history](operations-history.md).

## Production

| Fact | Value |
| --- | --- |
| Release | `7.0.0`, tag `v7.0.0`, source `0bc39556cacdf3e5143cd4408b2998eed0be37a7`, which `main` holds |
| Migration head | `20261203200000_LiveGarageAuditsMoveToTheInitialReportFlow` |
| Estate | Live Cases, not a disposable estate: a wipe or a destructive migration destroys real work |
| Azure target | Listed in the [release skill](../.agents/skills/pegasus-release/SKILL.md). The Web runs on one Linux B2 instance with Always On and the `/health/warm` start-up ping: the operator's chosen warm settings, not a minimum |
| Secrets | The Web and the Worker resolve them server-side through app-setting Key Vault references, each with its own managed identity |

## Hosted test instance

| Fact | Value |
| --- | --- |
| Host | The operator's WSL machine `cemattypc-1`, the Tailscale node that owns `cemattypc-1.tail432b53.ts.net`. `scripts/PegasusPlatform.ps1` holds the origin, and the lifecycle and the production copy refuse any other machine |
| Run | `83ec377dd6f249d59c2e8ae8e96459c3`, Web port 7139, from the host's primary clone. It serves `dev`'s tip unless the operator names a branch or pull request |
| Origin | `https://cemattypc-1.tail432b53.ts.net/`, Funnelled whole on 443, behind password sign-in |
| Funnel on 8443 | `/hooks/microsoft-graph/mail`, and `/c`, `/s` and `/capture` while photo capture is on there. It is on, and `PhotoCapture__PublicOrigin` is the 8443 origin |
| Opt-ins on | Live DVLA/DVSA, Box custody, Glass's, the Glass's, Cazana and Brego guide valuations, Experian, Graph mail, OCR, the Principal API, password sign-in, photo capture, and the Automation MCP with development keys, its own client secret, the claude.ai connector redirect and the Pegasus Desktop loopback redirect; and the live classifier's runs on the Mail classifier page |
| Box | Custody under the local-test root `425169015650`; folder-name search only under the old-system folder `3220448509` |
| Graph identity | The `CollisionSpike Graph Intake` registration, client id `5d37a155-2af8-4878-b96a-6faad5207137`, with its own secret `pegasus-test-instance (2026-11-03)`, which expires on 3 November 2027. Exchange RBAC grants it `Application Mail.Read`, `Mail.ReadWrite` and `Mail.Send` on scope `CollisionSpike-Intake-Prod`, whose filter is instructions@, desk@, engineers@, info@ and pegasustest@. Its other scope, `CS-Intake-EngDigital`, covers engineers@ and digital@ |
| Azure roles | The registration's service principal (`e25ca6f2-3eb2-4ea8-9953-229efcfd8893`) holds `Cognitive Services User` on production's Document Intelligence account `pegasus-prod-ocr-252ow37gij`, for OCR, and `Storage Table Data Reader` on the live classifier's storage account `pegclass252ow37gij` |
| Mailboxes | Its own `pegasustest@collisionengineers.co.uk`, Receiving and Sending, never approved on production. A production mailbox is used only while the operator enables it there |
| Data | Staff use and production copies. Not disposable: Reset of its run needs `-Approve` on the operator's word |

## Mail

| Fact | Value |
| --- | --- |
| Production identities | The Worker identity `pegasus-prod-worker-id-252ow37gij` holds `Application Mail.Read` and `Mail.ReadWrite`, and the Web identity those two and `Mail.Send`, on the Exchange scope `Pegasus Production Instructions Mailbox`: instructions@, desk@, engineers@ and info@ |
| digital@ | Neither production identity can read it. It is the Brego account's mailbox, so Brego's sign-in e-mail is read only on the test instance until the operator approves that Exchange change |
| Approved on production | instructions@ is the intake, with the staff-forward route; desk@ and engineers@ are Outgoing only, so only their Sent Items are retained; info@ is Disabled |

<a id="approved-box-integration-test-target"></a>
<a id="approved-box-custody-root"></a>

## Box roots

| Folder | Use |
| --- | --- |
| `405543781910` ("pegasus") | Production custody root. Case folders are created only beneath it, and both production hosts carry it |
| `3220448509` | Old-system case folders: a folder-name search only, by production's Web and the test instance |
| `392761581105` | The only eligible controlled integration-test boundary, confined to an approved disposable test subtree |
| `425169015650` | Local-test custody root for a hosted `DevelopmentOffline` run with `Features:LiveBoxCustody`; its holding folder is a child the operator creates |

The Box user `digital@collisionengineers.co.uk` owns the roots, with an
unlimited allowance. Production authenticates with the `box-config-json` JWT
configuration and the `box-client-secret` Key Vault secret; the Box SDK
refreshes short-lived tokens at runtime, and a static access token is never a
setting. No folder here is standing write authority. Every custody write stays
beneath the configured root; what custody writes is in
[documents](product/documents.md).

## Monitoring and alerts

All seven rules page the action group `pegasus-prod-operations`, which has one
e-mail receiver, the release input `PEGASUS_ALERT_EMAIL`
(`infra/modules/platform.bicep`).

| Rule | Severity | Fires when | Auto-resolves |
| --- | --- | --- | --- |
| `pegasus-prod-web-http5xx` | 1 | The Web App returns more than one HTTP 5xx in five minutes | Yes |
| `pegasus-prod-web-readiness` | 1 | Three or more failed `/health/ready` probes in 15 minutes | Yes |
| `pegasus-prod-stale-inbox` | 1 | Three or more failed `PendingWorkRecoveryFunction` runs in 15 minutes | Yes |
| `pegasus-prod-application-exceptions` | 2 | Every 15 minutes over 30: a correlated Web or Worker exception on a failed operation, one exception signature on three or more operations, or an uncorrelated signature in three or more minutes | Yes |
| `pegasus-prod-matching-failures` | 2 | Three or more image or Triage pairing step failures in 15 minutes | Yes |
| `pegasus-prod-chasing-failures` | 2 | One or more due-work sweep failures, or sweeps over their 60-second budget, in an hour | Yes |
| `pegasus-prod-telemetry-daily-cap` | 3 | Billable ingestion since 00:00Z reaches 80 % of the 0.5 GB daily cap (`telemetryDailyCapGb`, set on the component and the workspace) | No |

Log Analytics keeps 31 days, and the portal's own 90 % cap warning e-mail
stays. The budget `pegasus-prod-monthly` is 75 a month on the resource group,
e-mailing the same address at 50, 80 and 100 % actual and 100 % forecast. The
database keeps 7 days of point-in-time restore and the storage accounts keep
deleted blobs for 7 days, both declared in `infra/`. Three delete locks
exist: `pegasus-prod-sql-database-lock`,
`pegasus-prod-transport-storage-lock` and
`pegasus-prod-custody-storage-lock`; a release that deletes a locked
resource deletes the lock by name first.

## Support and incident response

Alex provides first-line application support and receives the security,
availability, failure and cost alerts. Critical incidents are acknowledged at
once while Alex is in the staffed office, and as soon as reasonably possible
outside staffed hours; there is no 24/7 commitment. Emergency production
access is Alex and specifically designated Administrators or Azure operators.
Credentials and grants are not kept here.

## Repository

| Fact | Value |
| --- | --- |
| GitHub | `collisionengineers/pegasus`. Rulesets `dev` 26469537, `main` 26469538 and `release tags` 26469540, all active; the one bypass actor is the repository-admin role, the operator's account. Specification: [runbook](runbook.md#branch-and-tag-protection) |
| GitLab mirror | `gitlab.com/collisionengineers-group/pegasus` (project 88963702) takes every pushed branch and tag from `.github/workflows/mirror.yml`, through a deploy key held as the Actions secret `GITLAB_MIRROR_SSH_KEY`. Its CI and Issues are off; issues and pull requests are not mirrored |
| CI and problem reports | CI runs on GitHub-hosted runners. Problem reports are filed as issues in the GitHub repository |

<a id="page-p95-reading---30-november-2026-read-only-observation"></a>

## Page p95 (latest reading)

Read from `pegasus-prod-appi-252ow37gij` through its workspace
`pegasus-prod-logs-252ow37gij` with this query; `AppRequests` is server time,
sampled. The budgets are in [engineering](engineering.md).

```kusto
AppRequests | where TimeGenerated > ago(7d)
| extend Page = tostring(split(Name, '?')[0])
| summarize Count = count(), P95 = round(percentile(DurationMs, 95)) by Page
```

**2.4.1** runs from 2.4.1's smoke (16:03:22Z, 9 November 2026) to 3.0.0's Web
stop (14:43:18Z, 11 November), the only span that ran the slowness changes.
**Week** is the seven days to 13:00Z on 30 November 2026, on 5.3.0 to 5.4.0.
Each cell gives rows / p50 / p95 in ms.

| Page | 2.4.1 | Week | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GET /Index` | 55 / 143 / 812 | 38 / 307 / 2,057 | 1,422 | 3,035 | 500 |
| `GET /Mail/Index` | 49 / 49 / 595 | 31 / 113 / 946 | 459 | 990 | 500 |
| `GET /Cases/Index` | 46 / 32 / 563 | 51 / 71 / 811 | 334 | 2,290 | 500 |
| `GET /Cases/Details` | 124 / 131 / 543 | 428 / 156 / 735 | 448 | 1,157 | 500 |
| `POST /Cases/Details` (all handlers) | 102 / 184 / 1,540 | 223 / 307 / 5,541 | 8,901 | 14,211 | 300 |
| `GET /Mail/Message` | 5 / 114 / 1,684 | 2 / 694 / 2,202 | 2,998 | 3,158 | 300 |
| `GET /Search/Index` | 10 / 52 / 737 | 18 / 101 / 1,663 | 822 | 2,139 | 1,000 |

Handlers: the 2.4.1 column is from the unsampled `AppServiceHTTPLogs`
(`TimeTaken`), which is off since 3.0.0; the week is sampled `AppRequests`.

| Handler | 2.4.1 (unsampled) | Week (sampled rows) | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `Save` | 110 / 0.21 s / 0.58 s | 119 / 0.28 s / 0.78 s | 1.0 s | 3.4 s | 0.3 s |
| `GenerateReport` | 6 / 9.1 s / 12.1 s | 11 / 6.7 s / 15.8 s | 11.4 s | 42 s | 3 s |
| `SendReport` | 3 / 2.0 s / 5.5 s | 8 / 1.7 s / 3.7 s | 7.3 s | 22 s | 3 s |

In the week every page and handler above is over its budget. The reading's
per-request statement counts and Query Store comparison are in its history row.

## Release 7.0.0 - 3 December 2026 (deployment live)

Release 7.0.0 deployed `dev` at the merge of #2377. The range is 56 pull requests on `dev`'s own line, #2170 to #2377 (414 commits), and covers: WhatsApp, which stays off in production because the Web carries no `WhatsApp:BridgeToken` (operator: "I do not want this online for the live deployment currently"; the switchover is #2382); Glass's Automation sessions and helper (#2170); the contacts directory migration (#2291); the initial report and automatic hold for garage Audits with the three live Cases converted (#2377); connector consent for any member of staff; Image Intake edit requests; the Claim Source Audit limit; the In hire fact; mail routes for MATT, NORTHONE, WIL, ALL, PARKERS and RC; the reviewed fixes of 2 December (#2322); and the docs rewrite. Destructive route; twelve migrations, four non-additive; the Web was down for about five minutes, from 11:50:44Z until its warm-up ended at 11:55:28Z. Approved by the operator: "run /pegasus-release and merge dev -> main. approval granted for the merge, and for the azure deploy.", window "Now".

| Observation | Value |
| --- | --- |
| Source | `0bc39556cacdf3e5143cd4408b2998eed0be37a7`, promoted from `5335d3d4ff674fb848800a6833f4947f496e86a0` after the smoke; `main` and the annotated tag `v7.0.0` read it back |
| Packages | manifest `42A16FACD075ECAC187CB3AFC1AFBE9AB4EDC82B59432E912621DA258D01D71D`; `web.zip` `E0CFE979B8981DB9AE0248560BF9BD5AB4F9BDB5EDC8AA118CDC056590B6D538`; `worker.zip` `FF7C69E0DA62F70F0C4724E532F11474157636B5636A045615DB44222AAAFB85`; `classifier.zip` `FE38CB5F153FBC67A854E650AC3A85EB941192682D06974849E606D41563B049`; `efbundle` `106115039D8A46AE15B43E8D67DADFAF5EE04375EB7FBEB1A9642EB95639DBCE` |
| Candidate CI | dev push run 47084823966 green; the preflight listed #2170 to #2377, each green. #2354's mirror push (run 46902147511, refused by GitLab on 2 December) was re-run and passed first; nothing was waived. Before the approval the bundle applied all twelve migrations to a scratch database with production's schema, directory tables and ULA Cases, since deleted |
| Containment and restore | classifier, Worker and Web stopped and read back at 11:50:44Z; restore point 2026-12-03T11:51:00Z before SQL (earliestRestoreDate 2026-11-26T11:51:00Z) |
| Migration | head `20261127120000_ClassifierRuns` to `20261203200000_LiveGarageAuditsMoveToTheInitialReportFlow`; non-additive: `GlassSessionOwner`, `AttributionAuditDirectory`, `RemoveWhatsAppFileRequests` and the live Case conversion. Read back: 404 contacts, 78 Principals (69 active), 498 links; three ULA Cases on the repair invoice hold, two sends marked initial, 16 pricing guide pictures removed |
| Deployment | Web OneDeploy `cc1b0eae-a80e-4237-95f1-4f2bfa84e0a7`; Worker `e97ab3a9-4b1a-40d5-99a7-f94c04d9dc0a`; classifier `f16e0c8f-288e-4937-a641-3bb3cd2e5ddc`, `Running`; `azd provision --no-state` 99 s: the 14 integration login settings left the Web (the five logins are in `IntegrationLogins`), `Glass__AutomationAccount__*` arrived, and the stale-Inbox rule, the declared retention and three delete locks were created |
| Smoke | passed at 11:58:37Z; `/diagnostics/version` reads `7.0.0` at the SHA. The test instance served the candidate. Live checks to 12:05Z: `/api/whatsapp/state` 404 and no WhatsApp row; a Glass's VIN fill, two valuations and a connector consent succeeded; the Inbox polled at 12:00Z and 12:05Z; no 5xx, exception or alert. The two `Glass__AutomationAccount__*` references read `AccessToKeyVaultDenied` (#2384) |
| Evidence | `artifacts/releases/release-7.0.0-0bc39556` on `cemattypc-1`; Query Store before window `artifacts/performance/query-store-7.0.0-before-20261203T1113Z.tsv` |
| Owed | the grants on the two Glass's Automation secrets (#2384); the Query Store after window (#2383); the retired login secrets and settings (#2177, #2163) |

## Retained evidence and recovery basis

Releases before 39 are in the
[baseline operations record](https://github.com/collisionengineers/pegasus/blob/af1625fae8ac8018054c95e988907f6c44fa4639/docs/operations.md)
(failed attempts, hashes, rollout limits, rollback artifacts, old cost
observations); Release 39 onward is one row each in
[operations history](operations-history.md). Each release's artifacts are
kept at `artifacts/releases/release-<version>-<sha8>` on the release
workstation, and from 1.0.0 every released SHA carries `v<version>`. Choose
recovery from the exact release's evidence: a later source fix does not imply
a deployed repair or rollback compatibility. The production point-in-time
recovery drill has not run. A new observation records the UTC time,
environment, artifact or revision, migration, observed activation and the
checks actually performed.

## Owed

| Issue | What is owed |
| --- | --- |
| [#2384](https://github.com/collisionengineers/pegasus/issues/2384) | A release that carries the connector acting as the member of staff who approved it and the Key Vault reference gate, which takes the two `Glass__AutomationAccount__*` settings off the Web App; then, once that release is verified and no rollback to 7.0.0 is wanted, `glass-automation-username` and `glass-automation-password` deleted from the vault and `GLASS_AUTOMATION_USERNAME_SECRET_URI` and `GLASS_AUTOMATION_PASSWORD_SECRET_URI` unset in the azd environment. Until that release the connector's Glass's session tools fail on the unresolved reference |
| [#2383](https://github.com/collisionengineers/pegasus/issues/2383) | Release 7.0.0's Query Store after window |
| [#2382](https://github.com/collisionengineers/pegasus/issues/2382) | WhatsApp switched over to production, when the operator says |
| [#1846](https://github.com/collisionengineers/pegasus/issues/1846) | A second alert recipient outside Exchange: `PEGASUS_ALERT_EMAIL_SECOND` is unset |
| [#1732](https://github.com/collisionengineers/pegasus/issues/1732) | The production recovery drill, run once |
| [#2177](https://github.com/collisionengineers/pegasus/issues/2177) | The 14 integration login secrets retired from Key Vault, their `*_SECRET_URI` keys unset in the azd environment, and `authentication-ring/brego-session.json` deleted |
| [#2163](https://github.com/collisionengineers/pegasus/issues/2163) | The four old `experian-*` Key Vault secrets retired |
