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
| Release | `6.0.0`, tag `v6.0.0`, source `5335d3d4ff674fb848800a6833f4947f496e86a0`, which `main` holds |
| Migration head | `20261127120000_ClassifierRuns` |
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
| Mailboxes | Its own `pegasustest@collisionengineers.co.uk`, Incoming and Outgoing, never approved on production. A production mailbox is used only while the operator enables it there |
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

All six rules page the action group `pegasus-prod-operations`, which has one
e-mail receiver, the release input `PEGASUS_ALERT_EMAIL`
(`infra/modules/platform.bicep`).

| Rule | Severity | Fires when | Auto-resolves |
| --- | --- | --- | --- |
| `pegasus-prod-web-http5xx` | 1 | The Web App returns more than one HTTP 5xx in five minutes | Yes |
| `pegasus-prod-web-readiness` | 1 | Three or more failed `/health/ready` probes in 15 minutes | Yes |
| `pegasus-prod-application-exceptions` | 2 | Every 15 minutes over 30: a correlated Web or Worker exception on a failed operation, one exception signature on three or more operations, or an uncorrelated signature in three or more minutes | Yes |
| `pegasus-prod-matching-failures` | 2 | Three or more image or Triage pairing step failures in 15 minutes | Yes |
| `pegasus-prod-chasing-failures` | 2 | One or more due-work sweep failures, or sweeps over their 60-second budget, in an hour | Yes |
| `pegasus-prod-telemetry-daily-cap` | 3 | Billable ingestion since 00:00Z reaches 80 % of the 0.5 GB daily cap (`telemetryDailyCapGb`, set on the component and the workspace) | No |

Log Analytics keeps 31 days, and the portal's own 90 % cap warning e-mail
stays. The budget `pegasus-prod-monthly` is 75 a month on the resource group,
e-mailing the same address at 50, 80 and 100 % actual and 100 % forecast. The
database runs on the 7-day point-in-time restore default, not declared in
`infra/`; the storage accounts keep deleted blobs for 7 days, declared. No
delete lock exists.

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

## Release 6.0.0 - 30 November 2026 (deployment live)

Release 6.0.0 deployed `dev` at the merge of #2259. The range runs from #2215 to #2259 (165 commits) and covers: sending rules and the Contact tab; the one-column e-mail dialogue; the Integrations page and table with Brego sign-in; Audatex estimates; Pegasus Desktop sign-in and market research; the classifier's run record; the rejection e-mail from Close case; one send dialogue; imported labour rate; the classifier's Case-or-no-type outcome; attachment filing types; the MP vehicle line; Principal API hardening (#2251, #2256, #2258); the custody upload retry (#2247); and the page p95 record (#2252, closing #2000). It took the destructive route as MAJOR for two non-additive migrations: `DropPrincipalSalvageMatrix` (0 of 71 rows held a value) and `SendingRulesAreBuilt`. The operator approved it with "Approve, window: now" once #2251's re-run was green. The estate was down from containment at 20:42:20Z to the smoke at 20:48:43Z.

| Observation | Value |
| --- | --- |
| Source | `5335d3d4ff674fb848800a6833f4947f496e86a0`, promoted from `b47e6c87a9fa1806e9200d6bbb1c71797ae7a366` after the smoke; `main` and the annotated tag `v6.0.0` read it back |
| Packages | manifest `48F9B6B845CADB2AEA1B9C637FC6FF10AC1532CC7D3541A9C6EBA55CDF8A3A30`; `web.zip` `9998CBA29460CE1F8D44302691766D3C90646B2F4A9128FD0DBBB8B20358D7F7`; `worker.zip` `6D9C5F83A58468340E261A0BD53E96B793525159CD4C2AAFBDDA94DDD224FEAF`; `classifier.zip` `E65701D31C4C896409687E610D599DF5EE59A0BB86E6645FE3751B6D460DB1C8`; `efbundle` `4807A7548200AC5C2339400BA85AC018607D78101D9AE0AE5B3E326DCB574D5C` |
| Candidate CI | dev push run 46459338563 green; the preflight listed #2215 to #2259, each green. #2251 needed its cancelled run 46438617957 re-run first; it merged by bypass on a docs-only head |
| Containment and restore | classifier, Worker and Web stopped and read back at 20:42:20Z; restore point 2026-11-30T20:42:34Z before SQL (earliestRestoreDate 2026-11-23T20:42:34Z) |
| Migration | head `20261123091500_WorkerRenumbersCaseDocuments` to `20261127120000_ClassifierRuns`: seven new migrations, two non-additive; the ULA and Parkhouse seeds edited without changing what they write |
| Deployment | Web OneDeploy `335aa974-3e0a-49ac-bf30-7d6aacafba6b`; Worker `05f6c4d8-5a58-4c07-ba6a-fe0e0b53385a`; classifier `95bcb65c-4483-4392-9b49-68d4a4695a57`, `Running`; `azd provision --no-state` 84 s (`classifier.bicep`) |
| Smoke | passed at 20:48:43Z; `/diagnostics/version` reads `6.0.0` at the SHA. The test instance served the candidate. Live check: the Principal API answered 404/405 problem documents and no sign-in redirect |
| Evidence | `artifacts/releases/release-6.0.0-5335d3d4` on `cemattypc-1`; Query Store before window `artifacts/performance/query-store-before-6.0.0-20261130.txt` |
| Owed | the Query Store after window (#2260) |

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
| [#2260](https://github.com/collisionengineers/pegasus/issues/2260) | Release 6.0.0's Query Store after window |
| [#1846](https://github.com/collisionengineers/pegasus/issues/1846) | An alert on three or more failed `PendingWorkRecoveryFunction` runs in 15 minutes (a stale Inbox), and a second alert recipient outside Exchange |
| [#1847](https://github.com/collisionengineers/pegasus/issues/1847) | The database's 7-day point-in-time retention declared in `infra/`, and delete locks on the database and both storage accounts, which a release lifts by name before deleting a locked resource |
| [#1732](https://github.com/collisionengineers/pegasus/issues/1732) | The production recovery drill, run once |
| [#2177](https://github.com/collisionengineers/pegasus/issues/2177) | The unused Brego password setting removed |
| [#2163](https://github.com/collisionengineers/pegasus/issues/2163) | The four old `experian-*` Key Vault secrets retired |
| [#2132](https://github.com/collisionengineers/pegasus/issues/2132) | A runbook section for an Exchange or Graph outage |
