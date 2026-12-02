# Local live-integration verification matrix

The hosted test instance runs the `DevelopmentOffline` lifecycle with the
opt-in features in the [configuration reference](configuration.md) and the
local live-integration run in the [runbook](../runbook.md). This matrix
names what each row proves there, how it is driven, and what stays outside
local proof. The owning [product docs](../product/README.md) state the
behaviour. A green row is local evidence for that flow, not acceptance.

`scripts/Invoke-LocalVerification.ps1 -RunId <id>` walks one running run in
headless Chromium (`scripts/Test-LocalVerificationBrowser.mjs`) and writes
`artifacts/local-verification/<run-id>/<role>-<timestamp>/result.json` with
one screenshot per step. It signs in as the Administrator automatically, or
as the account given by `-User` and `-Password` with `-Role`. A step whose
flag or input is missing is recorded `skipped`, never `passed`. Manual rows
are walked in a browser on the same machine and recorded in the same folder
by the operator.

## Scripted steps

| Area | Step | Passes when | Needs |
| --- | --- | --- | --- |
| Health | `health`, `version` | `/health/ready` is 200, and `/diagnostics/version` is 200 with a 40-character `sourceSha` | run `Running` |
| Sign-in | `sign-in` | the named account signs in at `/Account/SignIn` and lands outside the sign-in page, not on a forced password change | `-User`, `-Password`; `Features__PasswordSignIn` |
| Roles | `administration` | `/Administration` opens for the Administrator and sends an Engineer or User to Access denied | accounts created in Administration > Accounts |
| Work Centre and Cases | `work-centre`, `cases-list` | the Work Centre opens with its title and the Cases queue renders | — |
| Case creation | `create-case` | New case for the Principal code (default `AX`) with a claimant, a claim number and the registration (default `AB12CDE`) opens the new Case with no error | — |
| Case record | `case-details` | the Case page renders its record and loads its workspace script | a Case |
| Manual upload | `upload` | the files are accepted and the upload lands on the Case, the upload status or the group page | files passed with `-UploadFiles` |
| Vehicle lookup | `vehicle-lookup` | the Case's lookup is queued and the Worker's answer, not a failure, shows within 90 s | `Features__LiveVehicleLookup`; a real registration (`-Registration`) |
| Box custody | `documents` | the Files section renders; an uploaded file is listed within 90 s; with Box custody, the Case folder is confirmed in Box within 150 s | `Features__LiveBoxCustody` for the Box check |
| Glass's control | `glass-control` | the Launch control is hidden when Glass's is not composed; when it is, the step records whether Launch shows, which needs the account's own Glass's credential and an editable Case | `Features__LiveGlass` |
| Principal API | `principal-api` | an unauthenticated submission to `/api/principal/v1/submissions` is refused with 401 | `Features__PrincipalApi` |
| Automation MCP | `mcp` | an anonymous client-credentials grant at `/connect/token` is refused with 400 or 401 | `Features__AutomationMcp` with development keys |

A `sign-out` step ends a named account's walk.

## Manual rows

| Area | Flow | Passes when | Notes |
| --- | --- | --- | --- |
| Estimates | Glass's launch, estimator, return and import | the export lands on the Case as the current repair spec and the file is filed in the Case folder in Box | needs the staff member's own browser on this machine with the dev certificate trusted; cannot run headless |
| Estimates | Estimate PDF or XML import | the parsed estimate matches the source | needs real estimate files from the supplied corpus |
| Mailbox | Mailbox-folder ingestion and Unidentified routing | `.eml` files seeded into `<run>/mailbox/inbox` become Received items, matched Cases or Unidentified items | folder adapter, not Graph; see seeding in the runbook |
| Mailbox | Graph ingestion, webhook and recovery poll from the test mailbox, or a production mailbox the operator enables | with `Features__LiveGraphMail` and a mailbox enabled in Administration > Mailboxes, the Worker log shows the `subscriptions` POST within five minutes, a webhook wake follows new mail, and the recovery poll turns it into Received items, matched Cases or Unidentified items | the instance's app registration and its own subscription under the Funnelled webhook; without the two webhook keys the poll alone carries mail; mail before the activation time is never re-ingested |
| Reports and sending | Sent-item evidence | `*.sent.json` seeded into `<run>/mailbox/sent` attach as report-sent evidence; with `Features__LiveGraphMail`, the enabled mailbox's Sent Items are polled | folder adapter, or Graph |
| Reports and sending | Staff send and report send | with `Features__LiveGraphMail`, a send to an address the operator names leaves the enabled mailbox, and the Sent-evidence poll settles it to Sent | a real e-mail; send only to addresses the operator names; production remains the proof of record |
| Mailbox | Answered-instruction move, and the Delete case correspondence move | after a report send on the instance, the Worker moves the answered instruction to Deleted Items and the log shows the `/move` request; after a send ticked Delete case correspondence, it moves the Case's received e-mails, including the original of a forward held in `pegasustest@` and the original of a forward from a mailbox whose Incoming is off, found there by its Message-ID, and the Case's Notes tab shows **Case e-mails moved to Deleted Items** | a real move in the shared mailbox; a production copy closes production's pending tidies first |
| Documents | OCR of a scanned PDF | with `Features__LiveOcr`, the Worker's `intake_ocr` work for a scanned page completes instead of ending `queue_poisoned`, and the scanned report is read and re-filed as in production | a charged call to production's Document Intelligence account over the instance's Graph app registration; production remains the proof of record |
| Image intake | Image intake and plate reading | uploaded vehicle photos read their registration and group | in-process ONNX |
| Cases | Triage Case lifecycle | a Triage Case walks its states | the outcome reply cannot send |
| Reports and sending | Report rendering | the Inspection and Audit PDFs render and download | in-process renderer |
| Findings | Assessment findings and repair spec | the Engineer sections save and the report reflects them | — |
| Administration | Administration workspace | accounts, Contacts, the mailbox allowlist and configuration save | the local mailbox resolver stands in for Graph unless `Features__LiveGraphMail` is on, when the Graph resolver and access check answer |
| Administration | Release notes | a published note is shown once | — |
| Administration | Report a problem | the report is kept as Not sent and can be retried | the GitHub sink is deliberately unconfigured locally |
| Administration | Management reports | figures reflect the seeded data | needs data in the database |

## Not provable locally

| Area | Why | Owner |
| --- | --- | --- |
| Staff mail send, report send and the Triage reply, without `Features__LiveGraphMail` | `Unavailable` under the folder mailbox adapters; the hosted test instance composes them, and production remains the proof of record | [reports and sending](../product/reports-and-sending.md) |
| Graph subscriptions, webhooks and the answered-instruction move, without `Features__LiveGraphMail` and the webhook keys | not composed under the folder adapters; the recovery poll stands in for the subscription | [mailbox](../product/mailbox.md) |
| OCR, without `Features__LiveOcr` | no OCR provider is composed, so OCR work fails closed; the hosted test instance composes Production's adapter against production's account, and production remains the proof of record | [documents](../product/documents.md) |
| Problem-report issue creation | a real token would file issues in the production repository | [administration](../product/administration.md) |
| Durable cloud behaviour, RBAC and deployment | the local run proves the process graph and these flows only | [runbook](../runbook.md) |
