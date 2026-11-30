# Operations

This is the last recorded deployed-state and support summary. It is not a fresh
cloud observation. Exact source structure belongs in [architecture](current-architecture.md);
procedures are reached through [the runbook](runbook.md). Records before
Release 124 are one line each in [operations history](operations-history.md).

## Box allowance and Worker grant on CaseDocuments - 23 November 2026

- Production (5.2.0). The nine Cases created between 08:21 and 08:30 UTC,
  QDOS26183-p to QDOS26191-p, failed Case storage with
  `custody_dependency_failure`: Box answered 403 `storage_limit_exceeded` to
  the first upload. The last upload before it was on 20 November at 12:33
  UTC; the test instance had the same answer from 21 November at 09:51 UTC.
- The Box user `digital@collisionengineers.co.uk` owns both roots and had a
  10 GiB allowance with 10.86 GB used. At 09:01 UTC the allowance was set to
  unlimited through the service account (R1225) and Box's upload preflight
  on the QDOS26183-p folder answered 200.
- The Worker's role could not update `CaseDocuments`, so the retry of a Case
  holding a Glass's valuation report failed on the move R719 makes. The role
  holds `UPDATE` on the table from 09:13 UTC, granted by hand ahead of
  migration `WorkerRenumbersCaseDocuments` (R1227). A release whose record
  lacks that row stops at the database check.
- The Automation Actor retried the nine (R1226). All nine read back
  `confirmed` and in Review by 09:10 UTC, with their valuation reports filed
  by 09:11 UTC.

## QDOS26191-p type corrected in the database - 23 November 2026

- Production (5.2.0), on R1230. `Cases.Type` of QDOS26191-p
  (`8b8bd88e-3c5b-4e2d-8a2f-ee8c39f3befc`) was set from `inspection` to
  `inspection_and_audit` at 09:31 UTC in one transaction, run first as a
  rolled-back trial: the Case's concurrency token renewed, its workflow
  version 6 to 7, and one `case_type_corrected` row each in
  `CaseWorkflowEvents`, `ActionHistory` and `CaseHistory`. It read back
  Inspection and Audit, in Review, with no Audit reference.
- The Case details action then filled four details from the letter
  (version 8). The reverse update undoes the type only until Create audit runs.
- Cause and fix of the unread letter: #2174 (R1228).

## Brego valuation account changed twice - 23 November 2026

- Production (5.2.0), on R1229. From 09:25 UTC the Web App's two
  `Brego__ValuationAccount__*` settings referenced new Key Vault versions
  naming another account (`brego-valuation-email` `4157ba5c…`,
  `brego-valuation-password` `c1fce565…`). That account signed in and valued
  at 09:27 UTC, and its session replaced the stored `brego-session`.
- On R1231, from 10:26 UTC the settings reference the earlier versions again
  (`d4d6bd1e…` and `fce005f2…`, the `digital@` account); both read
  `Resolved`, and the release environment's `BREGO_VALUATION_*_SECRET_URI`
  keys hold the same addresses. Each change restarted the Web App. The two
  newer versions stay in the vault, unused.
- Brego now signs `digital@` in by an e-mailed link: a sign-in with the
  stored password was answered `Incorrect username or password` at about
  10:30 UTC. Brego valuations on production are unavailable from 10:26 UTC
  until the release that carries the refresh-token sign-in and the first run
  of `scripts/Connect-BregoAccount.ps1` (R1231).
- A live test at 10:38 UTC from the release workstation: the link request was
  accepted, the operator's pasted link redeemed there, `GetTokensFromRefreshToken`
  answered 200, and Brego's device approval for the host's device answered
  `challenge_required`. No session was minted and nothing was stored.
- The test instance's settings name `digital@` and its stored session is the
  earlier one; the first Redeem names it beside Production.

## Repository returned to GitHub - 22 November 2026

- The `collisionengineers` GitHub account answered again and the operator
  moved Pegasus back (R1220). Nothing in Azure was read or written, and
  production was not touched.
- Pushed to `github.com/collisionengineers/pegasus` as fast-forwards: `dev`
  from `c8262dc2d` and `main` from `2af9e0c22`, both to `be9eda50a` (5.2.0),
  the tags `v4.0.0` to `v5.2.0` and the four open branches; `git ls-remote`
  equalled GitLab's. The push used the rulesets' repository-admin bypass and
  was not a release.
- Issues: #2142 to #2166 were created under their GitLab numbers with their
  comments; the 54 carried to GitLab got the comments, labels, titles and
  closures made there. Both hosts then held the same 42 open issues.
- Pull requests: GitLab's !71, !72, !75 and !76 are #2167 to #2170. Six of the
  eleven left open on 13 November read Merged on the push; the five stacked
  ones (#2123 to #2125, #2127, #2128) were closed by hand, their heads being
  in `dev` through !15.
- CI is GitHub's runners again (R1221). The GitLab runners on the operator's
  WSL box and `desktop-s1m5c7p` are unregistered and their service disabled;
  the machine `a` was unreachable, so its service still holds a registration
  GitLab no longer accepts.
- GitLab is a push mirror (R1223, [runbook](runbook.md#gitlab-mirror)): its
  CI, schedule, CI variable and Issues are off or deleted, and its four open
  merge requests are closed with a pointer to their pull requests.
- Problem reports were never moved and stay on GitHub (R1222); #2142 is
  closed as not needed.
- Siblings (R1224): `claude-brain` took one newer commit from GitLab;
  `pegasus-market-research` and `pegasus-workspace` are new private GitHub
  repositories; the other four already matched or were ahead on GitHub.

## Brego sign-in lookup stopped naming the tenant - 19 November 2026

- Read in production (5.0.0) at 09:24 UTC: five Get valuation presses for
  Brego on one Case each called `POST www.brego.ai/login/api/getAuthorizer`
  (200) and logged `brego.valuation.unreadable stage=authorizer
  authorizer=absent`. The last Brego valuation answered in production was on
  12 November at 14:11 UTC. Glass's and Cazana answered on 19 November.
- Brego's answer now holds only `authorizer`, `authorizerId` and
  `allowPasskeyLogin`, for the valuation account and for an unknown address
  alike. A password sign-in with the Key Vault details still issues tokens,
  and its ID token names `organizationId` and `slug`. Both Key Vault
  references read `Resolved`; nothing in Azure changed.
- The operator signed in to Brego in a browser at 09:37 UTC. The organisation
  allows one web session per user, so the stored `brego-session` may have
  ended; that is not read.

## Third CI runner - 18 November 2026

- On R1174, `pegasus-a` (id 59485411) joined `pegasus-wsl` and
  `pegasus-s1m5c7p`: Ubuntu 24.04 on the machine `a`, 4 cores and 7.6 GB, one
  job at a time, the settings of the other two
  ([runbook](runbook.md#ci-runner-and-image)). Its connection runs at about
  0.8 MB/s.
- It registered unpaused before it held `ci:1`, so `sql-integration-coverage`
  on !46 and `infrastructure` on !47 failed pulling the image after their
  5- and 10-minute timeouts; both were retried, and the !47 retry passed.
  `ci:1` was then streamed from the first box (32 minutes).
- Its first shard, `sql-integration 3/6` on !47, passed in 41 minutes: a cold
  NuGet restore of 19 minutes, a 5.5-minute build and 14 minutes 20 seconds of
  tests. Later jobs restore from its warm `pegasus-ci-cache` volume.

## Test instance OCR and old-system folder settings - 17 November 2026

- On R1111, `Box__OldSystemRootFolderId=3220448509` (R970), `Features__LiveOcr=true`
  and `DocumentIntelligence__Endpoint` (R931) were appended to the instance's
  settings file, and run `83ec377dd6f249d59c2e8ae8e96459c3` was stopped and
  started with its run id at 08:33 UTC, on `4645e8951`. Neither line had been
  in the file, last written on 10 November: all 22 old-system folder lookups
  the classifier made from 10 November answered `unavailable`, and all 15 OCR
  operations had failed `queue_poisoned`, leaving 9 receipts at
  `ocr_required`.
- Read after the start: Smoke passed with `ocr=True`, `/health/ready` 200 on
  both origins, and `pegasus_old_system_folder_search` for `QDOS26175`
  answered `available` with the folder `A.QDOS26175`. No scanned page has
  been read on the instance yet, and the 15 failed operations stand as they
  were. Nothing in Azure changed.

## Repository moved to GitLab - 15 November 2026

- The `collisionengineers` GitHub organisation read as suspended from 13
  November 2026, about 15:33 UTC: its API and git return 403 and its page
  404. The operator chose GitLab (R1057). Nothing in Azure was read or
  written for the move, and production was not touched.
- Pushed to `gitlab.com/collisionengineers-group/pegasus` from the
  workstation clone (last fetch 13 November, 15:33 UTC): `main` at
  `2af9e0c22`, `dev` at `c8262dc2d`, the tags `v1.0.0` to `v3.0.2` and the
  eleven open pull request branches; `git ls-remote` equalled the local refs.
  Five sibling repositories went to the same group (R1060).
- Recreated: the 54 open issues under their original numbers, with the 22
  comments that could be recovered; the eleven open pull requests as merge
  requests !2 to !12 (#1965 is !2, #2121 to #2128 are !3 to !10, #2138 is
  !11, #2139 is !12); the labels in use; and R691's protection as protected
  branches and a protected tag, read back the same day
  ([runbook](runbook.md#branch-and-tag-protection)). Issue and pull request
  text came from what earlier sessions had read or sent through `gh`; the
  bodies of #1600, #1601 and #1731 survive only as their first 700 to 900
  characters.
- Lost with GitHub: closed issues and merged pull requests as records, review
  comments, CI run history and artifacts, and anything done in its web
  interface after the last read.
- CI runs in the image `ci:1` on two runners, one job each: `pegasus-wsl`
  (id 59248102) on the operator's WSL box (R1058) and `pegasus-s1m5c7p` (id
  59250103) on `desktop-s1m5c7p`, added the same day (R1061;
  [runbook](runbook.md#ci-runner-and-image)). The first box was set to two
  jobs and ran out of memory and swap with two SQL shards beside the test
  instance, so it takes one.
- Still open: problem reports still post to GitHub (#2142, R1059); the
  dependency-advisories job has no token to file its issue with; GitLab's
  Ultimate trial ends on 15 December 2026, and merged results pipelines stop
  with it.

## Production Worker mail move grant - 11 November 2026

- Read-only, after Release 3.0.0 (#2085). `Test-ServicePrincipalAuthorization`
  for the Worker identity `pegasus-prod-worker-id-252ow37gij`
  (`4f4d9606-3634-4c21-a1ee-3238351cfc69`) lists `Application Mail.Read` and
  `Application Mail.ReadWrite`, `InScope True`, on the management scope
  `Pegasus Production Instructions Mailbox` for instructions@, desk@,
  engineers@ and info@; the Web identity holds those two and
  `Application Mail.Send` on the same four. No Exchange grant was changed.
- The answered-instruction tidy (ADR-0071) had 16 `StaffMailSendOperations`
  rows `Moved` in instructions@, none failed. Production retained Inbox mail
  from instructions@ alone (desk@ and engineers@ are Outgoing only, info@ is
  Disabled), and 20 of its 22 messages were staff forwards naming an original
  (19 from desk@, 1 from engineers@) of which Pegasus held none: until R975 a
  ticked send would have moved each forward and left its original.
- Graph compares `internetMessageId` without regard to case and needs its
  angle brackets: 9 of 9 mixed-case Message-IDs in desk@, engineers@ and
  info@ were found from their upper-cased form, none without the brackets;
  a mailbox's stored Sent Items identity equals the `parentFolderId` Graph
  reports for a message there (read with the test instance's identity).

## Test instance OCR identity admitted - 11 November 2026

- On R931, the `CollisionSpike Graph Intake` registration's service principal
  (object id `e25ca6f2-3eb2-4ea8-9953-229efcfd8893`) was assigned
  `Cognitive Services User` on `pegasus-prod-ocr-252ow37gij`
  (`rg-pegasus-prod`) at 09:20 UTC. The account has keys disabled; until
  then only the production Worker's identity held the role. Nothing else in
  Azure changed.
- The instance's settings file does not yet carry `Features__LiveOcr` or
  `DocumentIntelligence__Endpoint`; they are added once `dev` holds the
  opt-in, and the first scanned page read on the instance is the check.
- The same day, on R932, the Automation Actor retried document storage on
  `QDOS26171-p` and re-ran the vehicle lookup on `QDOS26198-p` and
  `QDOS26199-p` on run `83ec377dd6f249d59c2e8ae8e96459c3`; all three reached
  Review.

## Test instance MCP connector - 10 November 2026

- On R899, the settings file gained
  `AutomationMcp__RedirectUris=https://claude.ai/api/mcp/auth_callback`, run
  `83ec377dd6f249d59c2e8ae8e96459c3` (at `00121b6e0`) was stopped and started
  with `-RunId`, and Smoke passed. Port 443 is Funnelled
  (`tailscale funnel --bg --https=443 https+insecure://localhost:7139`).
- On the tailnet name, the protected-resource and authorization-server
  metadata list the `authorization_code` grant, `/connect/authorize` sends the
  claude.ai redirect to sign-in, and the client-credentials helper still gets a
  token. The public route was not checked from the host; the first connector
  sign-in is that check. Correction, 13 November 2026: the consent page is
  `/authorize`, and `/connect/authorize` has no endpoint, so its redirect to
  sign-in showed nothing about the consent page.
- A `Start` without `-RunId` made a second run, `94d575fb`, with an empty
  database. It was stopped about a minute later, before any function ran or
  any Graph subscription was made. On the operator's word ("remove the
  94d575fb run") it was Reset with `-Approve` the same day.

## Inspection location register cleanup - 5 November 2026

- On the operator's word ("lets get rid of the ones that only appear once",
  every Principal "unless its a garage or storage location or similar", hard
  delete, the instance first, then production on "approved"), 884 of the 1,328
  `InspectionLocations` rows and their 864 `InspectionLocationPrincipalLinks`
  were deleted. These are the addresses that appear once in the `Final` sheet of
  `providers-worked-on.xlsx` (matched by postcode and name), are linked to at
  most one Principal, and read as a home address: no trade word, no repairer or
  storage contact postcode, and no named place apart from its street.
- 444 locations and 374 links remain on both databases. Cases keep their
  address as text, so no Case changed.
- Instance run `83ec377d` went first. One attempt rolled back whole on
  `QUOTED_IDENTIFIER` and was rerun with `-I`. Production then ran one
  transaction after a read-only preflight found all 884 ids with identical
  names and postcodes. Restore point: `2026-11-05T19:11:33Z`. Each database's
  deleted rows and links are kept as JSON beside the delete and keep lists,
  outside the repository.

## Test instance Automation MCP and classifier - 5 November 2026

- Run `83ec377dd6f249d59c2e8ae8e96459c3` (at `a6b5cd387`) had never run the
  classifier: `automationMcp` was off and there was no agent `.env`. Of its 33
  received e-mails, 9 waited in No Case Found, among them three Robert James
  instructions blocked by their `Re:` subject (R713) and two repairer jobs from
  a sender with no route.
- The settings file gained `Features__AutomationMcp=true`,
  `AutomationMcp__UseDevelopmentKeys=true`, `AutomationMcp__ClientId=pegasus-automation`
  and a fresh `AutomationMcp__ClientSecret`. The first Start failed on the
  missing ClientId, which the skill's list omitted. Then Stop, Start
  `-RunId` and Smoke passed with `automationMcp` on, and a
  client-credentials token was issued on the public origin.
- The classifier's ignored `.env` points at the instance's `/mcp` in write
  mode (operator, 5 November 2026). Its systemd user timer
  `pegasus-classifier.timer` (every 15 minutes) waits for the operator's
  Anthropic key. Claude Code on this host connects as `pegasus-test`
  through a client-credentials `headersHelper`, without `automation.send`
  (R679).

## Test Case removal - 5 November 2026

- Approved one-off removal of the test Cases `QCL26005-p`, `AB12CDE-p` and
  `QDOS26158-p` (R697). Worker and classifier Function Apps were stopped and
  read back `Stopped`; the Web App stayed Running. A fresh inventory matched
  the approved dry run before one SQL transaction deleted 1,243 rows across
  54 tables in `pegasus` (the Cases, their receipts, 4 retained e-mails, 2
  report sends and 228 action-log rows), with no constraint disabled.
- `CaseSequences` was unchanged. Cases went from 8 to 5, mailbox receipts from
  8 to 6, and observed report sends from 7 to 5. The instructions@ inbox
  boundary moved to `2026-11-05T09:02:56Z` and the desk@ Sent boundary to
  `2026-11-05T08:29:35Z`; cursors were kept.
- 93 of 339 blobs in `pegcustody252ow37gij/transient-intake` were deleted,
  none shared with another Case. Box folders `434473135134`, `433877230818`
  and `433570134392` went to Box trash. Outlook was untouched. A scan of every
  id and reference column found no remaining reference, and both apps read
  back `Running`.

## Test instance on dev's tip - 5 November 2026

- The hosted test instance (run `83ec377dd6f249d59c2e8ae8e96459c3` on
  `cemattypc-1`, Web port 7139) first ran from `dev`'s tip: Stop, `git
  checkout dev` pulled to `f41fd034d` (the merge of PR 1879), Initialize,
  Start, Smoke passed with `SourceSha` `f41fd034db0551cb608deeac3162192dc6e5619c`
  and `Version` `0.0.0-dev`; the `/Cases` redirect lands on
  `https://cemattypc-1.tail432b53.ts.net/`. It had served a detached
  `8cbc26146` with the 3 November production copy since the rehearsal; the
  database migrated forward and kept its data (skill §6).
- Opt-ins on: vehicleLookup, boxCustody, glass, graphMail, passwordSignIn,
  principalApi; automationMcp off. The Graph identity, Funnel path and
  mailboxes are as the 3 and 4 November records say; nothing about them
  changed. Release 1.0.0's preflight read the instance serving this SHA (R684).

## Test instance mailbox - 4 November 2026

- The operator created the shared mailbox `pegasustest@collisionengineers.co.uk`
  at 08:39 UTC for the test environment alone (R693); it is never approved on
  production. At 08:50 UTC the agent, under the operator's `az` sign-in, widened
  the management scope `CollisionSpike-Intake-Prod` with `Set-ManagementScope`
  to add `PrimarySmtpAddress -eq 'pegasustest@collisionengineers.co.uk'` to its
  filter; the four production addresses are unchanged.
- `Test-ServicePrincipalAuthorization` for `5d37a155-2af8-4878-b96a-6faad5207137`
  afterwards lists `Application Mail.Read`, `Mail.ReadWrite` and `Mail.Send`
  `InScope True` on `CollisionSpike-Intake-Prod` for pegasustest@ and for
  instructions@; for digital@ the three read `InScope False` on that scope
  (its only grant is `CS-Intake-EngDigital`).
- The instance (run `83ec377d`, serving `8cbc26146`) approved pegasustest@ in
  Administration > Mailboxes, Incoming and Outgoing, at 08:52 UTC; the Web's
  access check read the Inbox and Sent Items, and the Worker's next pass
  created the instance's own change subscription at 08:55 UTC, Active,
  expiring 10 November, no failure code. No send was made (no recipient
  named). desk@ (Outgoing) and instructions@ were already re-approved on the
  instance by the operator; instructions@ holds no subscription row.

## First release rehearsal on a copy of production - 3 November 2026

- The instance (run `83ec377d`) was stopped, checked out detached at the
  release-readiness branch's tip `8cbc26146` (PR #1879), initialized, and
  `Copy-ProductionDatabaseToRun.ps1 -Approve` ran under the operator's `az`
  sign-in at 17:33 UTC with the operator's approval (#1864, R627): record
  `state/production-copy-20261103T173340Z.json`, dacpac SHA-256
  `b0458fc3…51e391`, migration head `20261103120000_ImpactsEnteredByHand`,
  3 Cases, 4 mailbox rows deactivated, 4 subscription rows cleared, 0 Principal
  API keys paused, 0 pending instruction tidies closed.
- `Start` migrated the copy forward (head unchanged: the branch adds no
  migration; production already holds the same head) and `Smoke` passed at
  17:34 UTC: `Version 0.0.0-dev`, `SourceSha 8cbc26146`, administrator route
  validated. The copied Cases are the operator's to walk on the instance.
- What the first SqlPackage run needed: the tool's runtime 10.0.11 beside the
  SDK, and `-I` on the run statements (fixed in `8cbc26146`); the first
  attempt's extract and publish had succeeded before the statements failed.

## Branch and tag protection - 3 November 2026

- Three rulesets created from the runbook's
  [specification](runbook.md#branch-and-tag-protection) (R691, PR #1879) and
  read back `active` at 17:15 UTC: `dev` (id 26469537, branch: a pull request
  and the eleven `repository-check` jobs; no deletion or force push), `main`
  (id 26469538, branch: update, deletion and force push only by the bypass
  actor) and `release tags` (id 26469540, tag `v*`: creation, update, deletion
  and force push only by the bypass actor). The one bypass actor is the
  repository-admin role, the operator's account the release pushes from.
  `gh api repos/collisionengineers/pegasus/branches/{dev,main}` read
  `protected: true`.

## Test instance production extracts removed - 4 November 2026

- The two SqlPackage extracts of production that the 3 November copy left
  under the instance's run `state/` (`pegasus-production-20261103T172851Z`
  from the first, failed attempt and `pegasus-production-20261103T173340Z`
  from the copy the instance runs on) were removed from the host on
  4 November 2026 (R696); the copy record keeps the second's SHA-256. The
  copy script now removes its extract itself once published.

## Test instance Graph parity first run - 3 November 2026

- The instance ran `5627a801f` (PR #1865 head; CI run 41624879453 green in
  every lane) with `Features__LiveGraphMail` and `Features__PrincipalApi` on
  from 11:17 UTC; Smoke passed. The first start, on `65806bf36`, failed at
  host build: the Worker's Graph mail side composed the Web's staff send,
  which needs data protection no Worker has; `5627a801f` composes the
  staff-send store alone, as production's Worker needs.
- desk@, engineers@, info@ and instructions@ were enabled on the instance,
  Incoming and Outgoing. The Worker's subscription pass created four change
  subscriptions, one per mailbox, under the Funnel URL: all Active, rows
  timestamped 11:20 UTC, expiring 9 November, no maintenance failure. By
  11:45 UTC the instance held 16 retained messages, 7 receipts and 2 Cases
  from the shared incoming mail. No send was made (no recipient named).
- One SQL deadlock at 11:40 UTC between two instruction analyses inserting
  `RetainedInstructionAnalyses`; the victim was retried and one analysis stands.

## Test instance Graph identity admitted - 3 November 2026

- The hosted test instance's Graph identity is the tenant's existing
  `CollisionSpike Graph Intake` app registration, client id
  `5d37a155-2af8-4878-b96a-6faad5207137` (ADR-0088 as amended, R675, R677).
  Its Exchange RBAC grant on 3 November 2026 was `Application Mail.Read` and
  `Application Mail.ReadWrite` on scope `CollisionSpike-Intake-Prod`; the
  operator, as Microsoft 365 administrator, added `Application Mail.Send` on
  the same scope at about 10:55 UTC. No new registration or scope.
- `Test-ServicePrincipalAuthorization` afterwards lists all three roles
  `InScope True` on `CollisionSpike-Intake-Prod` for both
  `instructions@collisionengineers.co.uk` and `desk@collisionengineers.co.uk`.
  The scope's filter is exactly info@, engineers@, desk@ and instructions@;
  the registration's other scope, `CS-Intake-EngDigital`, is engineers@ and
  digital@. A second secret, `pegasus-test-instance (2026-11-03)`, expiring
  3 November 2027, was added to the registration for the instance; the
  orchestrator's secret is untouched.
- Funnel on at about 11:10 UTC (R676): only
  `https://cemattypc-1.tail432b53.ts.net:8443/hooks/microsoft-graph/mail` is
  public, proxied to the run's Web; the validation handshake returned the
  token with 200 and a malformed POST 202. Port 443 stays tailnet-only.

## Hosted test instance first run - 2 November 2026

- The one hosted test instance (ADR-0088) first ran on the operator's WSL
  machine `cemattypc-1` from PR #1865's head `bdd2f4770`, run id
  `83ec377dd6f249d59c2e8ae8e96459c3`, Web on port 7139. Public origin
  `https://cemattypc-1.tail432b53.ts.net` through `tailscale serve` inside
  WSL (tailnet only; the operator's user set as the Tailscale operator); the
  `/Cases` redirect lands on the `ts.net` host. Smoke passed.
- Opt-ins on: vehicleLookup, boxCustody (local-test root `425169015650`),
  glass, passwordSignIn. Off: graphMail, automationMcp, principalApi. No
  read-only Graph identity exists yet, so the run uses the folder mailbox
  adapters and reads no production mailbox.
- The October run `9d112a34...` was Reset first: its database held the
  pre-Baseline migration chain and could not migrate forward (R484).

## Cutover - 2 November 2026

- The operator ruled 2 November 2026 the cutover date (R603): production
  stops being a disposable test estate and carries live Cases from the wipe
  the operator ran that day. No figures for that wipe were supplied to the
  repository.
- Mailbox state as the operator stated it: desk@, info@ and engineers@ are
  disabled (R590; info@ confirmed disabled on 2 November), and instructions@
  with the staff-forward route is the intake (R586).
- Schema policy from this date is the contained destructive route with a
  recorded restore point and an approved window (R605); ADR-0030 has expired.
- The intake-wipe tooling stays as it is, approval only (R604); a wipe now
  destroys real Cases.
- Sequence seeding from the old system (#1601) stays parked (R606).

## Intake data wipe - 30 October 2026

- Approved ordinary intake wipe: Worker `pegasus-prod-worker-252ow37gij`
  stopped and read back `Stopped` before execution; the Web App stayed
  Running. The dry run immediately before execution found 187 blobs
  (67,104,218 bytes) in `pegcustody252ow37gij/transient-intake` and 88
  non-preserved tables / 2,559 rows in SQL `pegasus` on
  `pegasus-prod-sql-252ow37gij`; the preserve list was 34/34 found (35
  effective). The batch reported 2,567 affected rows including the
  mail-boundary update. Blobs remaining: 0. Wiped tables still holding rows:
  0. Preserved rows after: 7,144. The committed mail cutoff is
  `2026-10-30T11:03:22.1801223+00:00`; mailbox approval and activation times
  were unchanged. `CaseSequences`/`ImageIntakeSequences`/`UnidentifiedSequences`
  were unchanged at 127/15/1. `ValuationPresets` 6/6, `EmailTemplates` 3/3
  and built-in image tags 4/4 before/after. `authentication-ring`,
  `box-links`, `pegtrans252ow37gij`, Outlook and Box were untouched. No
  `-ResetTestEstate` was used. The Worker was resumed and read back `Running`.

## Release proof checklist run - 30 October 2026

The release proof checklist (R525, R526) was run once on Release 130 (`0c2acf91`)
from 09:47Z to 10:21Z. A signed-in `alex` session walked the pages in Chrome, and
read-only App Insights, Log Analytics and SQL queries covered the telemetry items.
Of the 138 items, 46 passed, 34 passed in part, 51 were not run and 7 cannot be
proved until their event happens; none failed. Sends, paid or shared lookups, MCP
and connector work, Principal API submissions, mailbox admission and wipes were out
of bounds (operator, 30 October 2026). Writes were limited to a.QDOS26124, which
was left With Engineer, assigned to alex and Repairable, with its report regenerated
at 10:21, six synthetic images and one export. The owed rows, with their wording,
are #1801. The walk found two defects, #1799 (the viewer draws under the shell after
keyboard input) and #1800 ("report wording is unavailable" on a Total loss that
saved). The classifier called the model once, on 29 October at 12:45Z. This record
names the run, so the checklist file is deleted (R525).

## Brego credential rotation - 29 October 2026

- Brego reset the `digital@collisionengineers.co.uk` valuation account. A new
  device-approval code was verified for the existing `deviceId`, a fresh 1-year
  `brego-session` was minted, and
  `pegcustody252ow37gij/authentication-ring/brego-session.json` was overwritten
  at 09:12Z (105 bytes). Cookie value not recorded.
- Key Vault `pegasusprodkv252ow37g` gained `brego-valuation-password` version
  `fce005f2ba044316935c9501dd3b2bbd`; the old version `8310aab6…` is disabled.
  `BREGO_VALUATION_PASSWORD_SECRET_URI` in `pegasus-prod` and the Web App's
  `Brego__ValuationAccount__Password` reference name the new version (set with
  `az webapp config appsettings set`, not a provision). The reference reads
  `Resolved`, the Web App is Running and `/health/ready` is 200 on `3dec03615`.
- Proof: the local helper's lookup for `SH65HTL` with the new session answered
  Retail high £5,010 and Trade high £3,004. Get valuation in the app was not
  pressed. Secret values are not recorded.

## Intake data wipe - 26 October 2026

- Approved ordinary intake wipe: Worker `pegasus-prod-worker-252ow37gij`
  stopped and read back `Stopped` at 08:46:42Z before execution; the Web
  App stayed Running. The dry run after that read-back and the execute
  inventory both found 304 blobs (223,769,642 bytes) in
  `pegcustody252ow37gij/transient-intake` and 88 non-preserved tables /
  3,028 rows in SQL `pegasus` on `pegasus-prod-sql-252ow37gij` (15 Cases,
  81 documents, 49 retained mails, 34 intake receipts); the preserve list
  was 34/34 found (35 effective with `ApprovedMailbox*`). The batch
  reported 3,036 affected rows including the mail-boundary update. Blobs
  remaining: 0. Wiped tables still holding rows: 0. Preserved rows after:
  6,660. The committed mail cutoff is
  `2026-10-26T08:47:10.4659095+00:00`; mailbox approval and activation
  times were unchanged.
  `CaseSequences`/`ImageIntakeSequences`/`UnidentifiedSequences` were
  unchanged at 116/14/1. `ValuationPresets` 4/4, `EmailTemplates` 3/3 and
  built-in image tags 4/4 before/after. `authentication-ring`,
  `box-links`, `pegtrans252ow37gij`, Outlook and Box were untouched. No
  `-ResetTestEstate` was used. Post-run script verification reported zero
  blobs remaining and zero wiped tables holding rows. The Worker was
  resumed and read back `Running` at 08:48:08Z after verification. The
  Web App read back `Running` at 08:48:11Z.
- Approved ordinary intake wipe, the second on 26 October 2026: Worker
  `pegasus-prod-worker-252ow37gij` stopped and read back `Stopped` at
  09:25:21Z before execution; the Web App stayed Running. The dry run after
  that read-back and the execute inventory both found 26 blobs
  (6,797,499 bytes) in `pegcustody252ow37gij/transient-intake` and 88
  non-preserved tables / 320 rows in SQL `pegasus` on
  `pegasus-prod-sql-252ow37gij` (1 Case, 11 documents, 1 retained mail,
  1 intake receipt); the preserve list was 34/34 found (35 effective
  with `ApprovedMailbox*`). The batch reported 328 affected rows
  including the mail-boundary update. Blobs remaining: 0. Wiped tables
  still holding rows: 0. Preserved rows after: 6,663. The committed mail
  cutoff is `2026-10-26T09:25:44.3222415+00:00`; mailbox approval and
  activation times were unchanged.
  `CaseSequences`/`ImageIntakeSequences`/`UnidentifiedSequences` were
  unchanged at 117/14/1. `ValuationPresets` 4/4, `EmailTemplates` 3/3 and
  built-in image tags 4/4 before/after. `authentication-ring`,
  `box-links`, `pegtrans252ow37gij`, Outlook and Box were untouched. No
  `-ResetTestEstate` was used. Post-run script verification reported zero
  blobs remaining and zero wiped tables holding rows. The Worker was
  resumed and read back `Running` at 09:26:12Z after verification. The
  Web App read back `Running` at 09:26:15Z.

## Page p95 reading - 30 November 2026 (read-only observation)

The after reading for the slowness PRs #1989 to #1992 (#2000), against the
[budgets](engineering.md#page-budgets). The operator chose two windows
([R1354](rulings.md)):

- **2.4.1**: from 2.4.1's smoke at 16:03:22Z on 9 November to 3.0.0's Web
  stop at 14:43:18Z on 11 November. This is the only span that ran those PRs'
  bytes. Staff used Pegasus in it only on 11 November: every Case open, Save
  and report falls between 08:07Z and 12:41Z.
- **Week**: the seven days to 13:00Z on 30 November, on 5.3.0, 5.3.1 and
  5.4.0, with two releases' restarts inside. Ten releases after 2.4.1 changed
  these pages, so this column shows budget status, not the PRs' effect.

Pages use the 28 October query (`AppRequests`, server ms, sampled rows). It
reproduces the 9 November table exactly. Search was not in the earlier
readings, so its 9 and 5 November figures were read now with the same query
over those windows. Each cell gives rows / p50 / p95.

| Page | 2.4.1 | Week | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GET /Index` | 55 / 143 / 812 | 38 / 307 / 2,057 | 1,422 | 3,035 | 500 |
| `GET /Mail/Index` | 49 / 49 / 595 | 31 / 113 / 946 | 459 | 990 | 500 |
| `GET /Cases/Index` | 46 / 32 / 563 | 51 / 71 / 811 | 334 | 2,290 | 500 |
| `GET /Cases/Details` | 124 / 131 / 543 | 428 / 156 / 735 | 448 | 1,157 | 500 |
| `POST /Cases/Details` (all handlers) | 102 / 184 / 1,540 | 223 / 307 / 5,541 | 8,901 | 14,211 | 300 |
| `GET /Mail/Message` | 5 / 114 / 1,684 | 2 / 694 / 2,202 | 2,998 | 3,158 | 300 |
| `GET /Search/Index` | 10 / 52 / 737 | 18 / 101 / 1,663 | 822 | 2,139 | 1,000 |

The handler figures for 2.4.1 come from the unsampled `AppServiceHTTPLogs`
(`TimeTaken`), as on 5 and 9 November. That log has been off since 3.0.0
(R923), so the week's figures are sampled `AppRequests` rows. Over 2.4.1's
span the two sources give Save a p95 of 578 ms unsampled and 714 ms sampled.
Each cell gives requests / p50 / p95.

| Handler | 2.4.1 (unsampled) | Week (sampled rows) | 9 Nov p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `Save` | 110 / 0.21 s / 0.58 s | 119 / 0.28 s / 0.78 s | 1.0 s | 3.4 s | 0.3 s |
| `GenerateReport` | 6 / 9.1 s / 12.1 s | 11 / 6.7 s / 15.8 s | 11.4 s | 42 s | 3 s |
| `SendReport` | 3 / 2.0 s / 5.5 s | 8 / 1.7 s / 3.7 s | 7.3 s | 22 s | 3 s |

The per-request figures come from `AppDependencies` and the timing phases
of the sampled requests. Sampling keeps or drops a request together with its
dependencies and phases. The same count over the 5 November window gives 25
statements per Case open, not the 49 that reading recorded; that reading's
other figures reproduce.

| Per request | 5 Nov | 9 Nov | 2.4.1 | Week |
| --- | --- | --- | --- | --- |
| Case open, SQL statements | 25 | 27 | 31 | 27 |
| Save, SQL statements | 73 | 70 | 58 | 57 |
| GenerateReport, SQL statements | 98 | 98 | 96 | 98 |
| GenerateReport, Box calls and their time | 4.6, 3.5 s | 6.0, 3.7 s | 3.5, 5.9 s | 3.4, 2.9 s |
| GenerateReport, `report.photos.prepare` average (p95) | 4.0 s (15.8 s) | 3.8 s (5.7 s) | 0.9 s (1.0 s) | 3.6 s (10.4 s) |
| Sampled Case opens, Saves, reports | 1,771, 208, 16 | 453, 81, 5 | 123, 50, 2 | 417, 119, 11 |

Each report runs `report.photos.prepare` twice. For each run, the average
and p95 were 1.8 s and 6.1 s on 9 November, 1.8 s and 6.3 s on 2.4.1, and
1.75 s and 6.7 s in the week.

Query Store, read-only ([R1355](rulings.md)), covered the 45 hourly
intervals from 17:00Z on 9 November to 14:00Z on 11 November. The 24 hours
from 16:03Z first chosen held no Case open, Save or report. The comparison
is the 24 h before file, whose 23 intervals end at 15:00Z on 9 November; a
re-read now matches it. The unsampled log counts 102 Case opens, 35 Saves and
4 reports before, and 154, 110 and 6 after. Executions per Case open of the
reference reads #1989 cached:

| Read | Before | After |
| --- | --- | --- |
| Sign-off list | 1.65 | 0.16 |
| Signature | 1.46 | 0.14 |
| Labour-rate list | 1.00 | 0.11 |
| Unroadworthy reasons | 1.00 | 0.10 |

Query Store cannot give a per-Save figure. It does not attribute statements
to requests, and the statements #1990 took out of a Save also run on other
paths. The per-request table above gives the Save's count instead: 70
statements before, 58 after.

In total, the before window ran 370 statements, 112,054 executions and
87.5 s. The after window ran 373 statements, 214,608 executions and 136.0 s,
over about twice the hours. The files are
`artifacts/performance/query-store-2.4.1-before-20261109T1554Z.tsv` and
`query-store-2.4.1-after-20261111T1443Z.tsv`, both on `cemattypc-1`.

On 2.4.1, Save fell from 1.0 s to 0.58 s at p95 with 58 statements, but it
is still over 300 ms. GenerateReport's Box calls fell to 3.5, and its SQL did not
change. Photo preparation time per run did not change. Case open's
statement count did not fall, although the cached reads stopped. These
2.4.1 figures cover one working morning. In the week, every page and handler
in these tables is over its budget. The reading is recorded only, and no
issue is raised ([R1356](rulings.md)).

## Page p95 reading - 9 November 2026 (read-only observation, partial)

The third reading against the [budgets](engineering.md#page-budgets), and the
first on the B2 plan (#1961). By the operator's choice it is partial (R769):
it covers about three days, from Release 2.1.0's smoke at 08:44Z on
6 November to 12:33Z on 9 November, rather than a week. Two of those days are
a weekend. Releases 2.2.0, 2.3.0 and 2.3.1 and their restarts fall inside the
window. The slowness PRs #1989 to #1992 had not shipped; their "after" figures
are owed under #2000. Figures use the 28 October query (`AppRequests`, server
ms, sampled rows).

| Page | Requests | p50 | p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GET /Index` | 56 | 153 | 1,422 | 3,035 | 500 |
| `GET /Mail/Index` | 111 | 60 | 459 | 990 | 500 |
| `GET /Cases/Index` | 106 | 41 | 334 | 2,290 | 500 |
| `GET /Cases/Details` | 464 | 113 | 448 | 1,157 | 500 |
| `POST /Cases/Details` (all handlers) | 179 | 265 | 8,901 | 14,211 | 300 |
| `GET /Mail/Message` | 11 | 288 | 2,998 | 3,158 | 300 |

Per handler, from the unsampled `AppServiceHTTPLogs` (`TimeTaken`):

| Handler | Requests | p50 | p95 | 5 Nov p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GenerateReport` | 17 | 8.9 s | 11.4 s | 42 s | 3 s |
| `SendReport` | 8 | 3.5 s | 7.3 s | 22 s | 3 s |
| `Save` | 165 | 0.3 s | 1.0 s | 3.4 s | 0.3 s |

Phases (average, p95): `report.photos.prepare` 1.8 s, 6.1 s;
`report.pdf.generate` 0.13 s, 0.46 s; `web.workcentre.main` 0.32 s, 0.99 s;
`web.case.main` 0.19 s, 0.45 s. There were 406 slow `db.connection.open`
phases (100 ms or more, p50 561 ms), against 7,613 over four days before
`Min Pool Size` 16 (#1957).

The B2 plan averaged 8.1 % CPU and 61.4 % memory over hourly samples. CPU
peaked at 91 % in one hour.

Cases list, Inbox list and Case page open are now under budget on this
reading. Work Centre, Save and the report handlers are not. The request
counts are low, so the next full-week reading (#2000) is the comparison.

## Page p95 reading - 5 November 2026 (read-only observation)

The second reading against the [budgets](engineering.md#page-budgets). It is
the "before" for issues 982 and 1948 to 1952. The window is the seven days to
about 17:00Z on 5 November and covers the first live week. Releases 140 to
1.0.0 and their restarts fall inside it. Figures use the 28 October query
(`AppRequests`, server ms).

| Page | Requests | p50 | p95 | 28 Oct p95 | Budget |
| --- | --- | --- | --- | --- | --- |
| `GET /Index` | 385 | 398 | 3,035 | 3,431 | 500 |
| `GET /Mail/Index` | 484 | 83 | 990 | 1,391 | 500 |
| `GET /Cases/Index` | 507 | 114 | 2,290 | 1,965 | 500 |
| `GET /Cases/Details` | 1,845 | 163 | 1,157 | 2,043 | 500 |
| `POST /Cases/Details` (all handlers) | 623 | 376 | 14,211 | 2,238 | 300 |
| `GET /Mail/Message` | 62 | 140 | 3,158 | 4,140 | 300 |

Per handler, from the unsampled `AppServiceHTTPLogs` (`TimeTaken`):

| Handler | p50 | p95 | Budget |
| --- | --- | --- | --- |
| `GenerateReport` | 7.3 s | 42 s | 3 s |
| `SendReport` | 8.8 s | 22 s | 3 s |
| `Save` | 0.5 s | 3.4 s | 0.3 s |

GenerateReport's daily p50 went from 6.2 s on 2 November to 23.6 s on
5 November. Static images ran at p95 0.65 to 2 s.

Phases inside GenerateReport, averaged per request: `report.photos.prepare`
4.0 s (p95 15.8 s) and `report.pdf.generate` 0.7 s. Box writes took about
3.6 s and SQL about 0.46 s (about 98 statements).

Other sources of the time:

- **Sends:** SendReport averages about 1.9 s per send in `GetToken`. The
  multi-second calls cluster after each deploy.
- **Case open:** about 49 SQL statements per open.
- **Save:** about 72 SQL statements per save.
- **`web.case.resource`:** its p95 is 25 s because it includes the
  `WatchEditRequest` long polls.
- **Host load:** the B1 plan reached 99 % CPU in 25 working hours and averaged
  80 % memory.
- **SQL:** load averaged 0.7 % DTU.

## Page p95 baseline - 28 October 2026 (read-only observation)

The first recorded page baseline for the budgets in
[engineering](engineering.md#page-budgets) (operator, 28 October 2026, R507).
Read at 21:35Z from `pegasus-prod-appi-252ow37gij` through its workspace
`pegasus-prod-logs-252ow37gij`, over the seven days to the reading: the
operator's test use only, with Releases 124 to 128 and their restarts inside
the window, so every figure includes cold starts (the Work Centre maximum is
a 74 s request after a restart). Server time is `AppRequests.DurationMs`;
the request timing filter's phases are `AppEvents` named
`Pegasus.Document.Read` with `Properties.phase` and `Measurements.durationMs`.

```kusto
AppRequests | where TimeGenerated > ago(7d)
| extend Page = tostring(split(Name, '?')[0])
| summarize Count = count(), P95 = round(percentile(DurationMs, 95)) by Page
```

| Budget line | Page | Requests | p50 ms | p95 ms | Budget |
| --- | --- | --- | --- | --- | --- |
| Work Centre | `GET /Index` | 239 | 741 | 3,431 | 500 ms |
| Inbox list | `GET /Mail/Index` | 376 | 129 | 1,391 | 500 ms |
| Cases list | `GET /Cases/Index` | 174 | 258 | 1,965 | 500 ms |
| Case page open | `GET /Cases/Details` | 530 | 291 | 2,043 | 500 ms |
| Save and handler fetches | `POST /Cases/Details` | 493 | 70 | 2,238 | 300 ms |
| Dialog loads | `GET /Mail/Message` | 51 | 339 | 4,140 | 300 ms |
| Everything else | `GET /Administration/*` (6 to 28 requests each) | | 52 to 330 | 676 to 3,468 | 1 s |
| Report PDF render | phase `report.pdf.generate` | 6 | 59 | 1,416 | 3 s |

Timing-filter phases over the same window (p95 ms): `web.case.resource`
3,026 (921 requests), `web.case.main` 2,165, `web.case.section.resource`
1,169 (427), `web.workcentre.resource` 3,013 (211), `web.workcentre.main`
2,534, `web.workcentre.refresh.resource` 6,330 (62), `web.auth.validation`
54 (2,886); `report.renderer.initialize` 22,092 over 12 cold initialisations.

Every hot page is over its budget on this reading. The reading is a test-use
week with restarts in it, not the week of real use the budget rule names; it
is recorded so the next reading has a comparison, and no efficiency change is
built from it alone.

## Proof debt settled - 29 October 2026

The owed live-proof chain that every record from Release 81 to Release 128
carried ("Release N to M owed items otherwise stand") is settled once
(operator, 29 October 2026, R525 and R526). Its 208 items are classified in
the release proof checklist (run and deleted 30 October 2026): 131 still provable
and 7 re-written for a new Case form one checklist, run on the next release and
recorded once in that release's record; 20 are discharged by the records
themselves, 18 are superseded by later PRs or rulings, 16 are GitHub issues and
16 are operator decisions that come in rounds of four. The 58 "Waiting for the
operator" items that landed in Release 123 are approved as built (R526). No
record is edited: this note supersedes their owed sentences, and the release
record that names the run deletes the checklist.
## Operations record corrections - 22 October 2026 (addendum)

This section adds dated observations to three statements below that lean on
rows the intake data wipes deleted. No dated record is edited: each statement
is quoted as written and its record is linked. The sources are this file, the
wipe [skill](../.agents/skills/pegasus-wipe-intake-data/SKILL.md) and
[script](../scripts/Invoke-IntakeDataWipe.ps1), the retained Query Store files
named below, and one read-only count of 22 October 2026 posted on
[issue 1510](https://github.com/collisionengineers/pegasus/issues/1510#issuecomment-6334098599).

| Record | Observation |
| --- | --- |
| [Classifier agent status](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#classifier-agent-status---21-october-2026-read-only-observation) | Four statements: "it has never called the model"; "no `result`, `classify`, `link` or `closed as failed` line has ever been written"; "`ActionHistory` holds no row whose reason begins `Classifier agent: `"; and, in the last row, "The Function App has never called Anthropic. No mail has been eligible since Release 116". The wipe skill lists `ActionHistory` among the tables a wipe clears and the wipe script's preserve list omits it. The agent had run in write mode since the switch read back at 08:18:28Z on 19 October ([Release 116](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#release-116---19-october-2026-classifier-activation-live)). Four wipes are recorded after it; their committed mail cutoffs are `2026-10-19T08:31:22.0176414+00:00`, `2026-10-19T13:29:39.9462093+00:00` and `2026-10-19T13:36:30.1217128+00:00` ([19 October](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#intake-data-wipe---19-october-2026)) and `2026-10-21T10:24:58.9788633+00:00` ([21 October](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#intake-data-wipe---21-october-2026)); a cutoff is a mail time and no record gives the time the SQL commit landed. Those wipes found 4 retained mails (13:29Z), 3 (13:36Z) and 4 (21 October); the 08:31Z record gives none. The ticks the records list are the dry tick at 08:15:00Z and the first write tick at 08:30:00Z on 19 October, and the six from 11:30:00Z to 12:45:00Z on 21 October; no tick between them is recorded. Release 116 read the `Classifier agent: ` rows at 0 at 08:15:50Z and 08:30:39Z, before the first cutoff. The zero in the status record was read in the pass of 12:00Z to 13:15Z on 21 October, after that day's wipe. The log statement rests on Application Insights, which "answered for about one hour of the classifier's traces on 21 October", and the `reviewed` table was unreadable (403). Whether the Function App called the model before 11:30Z on 21 October is not shown by these records. |
| [Release 117](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#release-117---21-october-2026-deployment-live), Query Store row | Statement: "the one Case on the estate means the registration lookup (PR 1440) and the Open tasks statement (PR 1454) were not exercised, as Release 115's record anticipated". The wipe records give the Case count at four times: 1 Case at the 19 October wipe with mail cutoff 08:31:22Z (`CaseSequences` 104), 4 Cases with 54 documents at 13:29Z (108), 1 Case with 12 documents at 13:36Z (109) and, on 21 October, 2 Cases with 28 documents at 10:24Z (111). Release 117's containment read found 2 `CaseRepairSpecifications` rows at 09:23:34Z. The counts between those times are not recorded. The retained after snapshot (`artifacts/performance/query-store-release-115-after-20261021T0941Z.csv`, 48 h, 357 statements) reads: the Open tasks statement without `ActionHistory` (PR 1454) 1,003 executions, average 289.87 microseconds, total 290,742 microseconds; the candidate-page read that compares `VehicleLookupRequests.Registration` with `NormalizedRegistration` (PR 1440) 2,812 executions, average 144.52 microseconds, total 406,403 microseconds. The file holds no `INSERT` into `VehicleLookupRequests`. Executions count runs and do not show how many rows the tables held. For the earlier Open tasks text, [Release 115](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#release-115---19-october-2026-deployment-live) names a baseline of 485 executions at 31.1 ms; the retained Release 114 after snapshot (`query-store-release-114-after-20261019T0739Z.csv`, 24 h to 07:39Z on 19 October) reads 459 executions, average 112.17 microseconds, total 51,487 microseconds. |
| [Reference-data load (REF-04)](https://github.com/collisionengineers/pegasus/blob/5a7c2b75c5d52c8d73a70e684073bf87369beec7/docs/operations.md#reference-data-load-ref-04---17-october-2026-production-applied), read-back row | Statement: "`ActionHistory` rows of batch `ref04:prod-20261017`: 329 `contact_created`, 39 `contact_saved` and 1328 `inspection_location_created`, 1696 in all", with "`OrganizationAdministrationOperations` holds 1696 `ref04` rows", read at 20:07:31Z on 17 October. A read-only count at 06:11:57Z on 22 October returned 0 `ActionHistory` rows where `CorrelationId` starts `ref04:prod-20261017:` and 1,696 `OrganizationAdministrationOperations` rows where `OperationKey` starts `ref04:prod-20261017:`. The 17 October `ActionHistory` count no longer reproduces; the operations table still holds 1,696 rows for the batch. The wipe skill lists `ActionHistory` among the tables a wipe clears and the wipe script's preserve list names `OrganizationAdministrationOperations`. The wipes this file records after that read are the three of 19 October and the one of 21 October. |

## Release 6.0.0 - 30 November 2026 (deployment live)

Release 6.0.0 deployed `dev` at the merge of #2259. The range runs from #2215 to #2259 (165 commits) and covers: sending rules and the Contact tab; the one-column e-mail dialogue; the Integrations page and table with Brego sign-in; Audatex estimates; Pegasus Desktop sign-in and market research; the classifier's run record; the rejection e-mail from Close case; one send dialogue; imported labour rate; the classifier's Case-or-no-type outcome; attachment filing types; the MP vehicle line; Principal API hardening (#2251, #2256, #2258: R1342 to R1344, R1360 to R1365); the custody upload retry (#2247, R1341); and the page p95 record (#2252, closing #2000). It took the destructive route as MAJOR for two non-additive migrations: `DropPrincipalSalvageMatrix` (0 of 71 rows held a value) and `SendingRulesAreBuilt`. The operator approved it with "Approve, window: now" once #2251's re-run was green. The estate was down from containment at 20:42:20Z to the smoke at 20:48:43Z.

| Observation | Value |
| --- | --- |
| Source | `5335d3d4ff674fb848800a6833f4947f496e86a0`, promoted from `b47e6c87a9fa1806e9200d6bbb1c71797ae7a366` after the smoke; `main` and the annotated tag `v6.0.0` read it back |
| Packages | manifest `48F9B6B845CADB2AEA1B9C637FC6FF10AC1532CC7D3541A9C6EBA55CDF8A3A30`; `web.zip` `9998CBA29460CE1F8D44302691766D3C90646B2F4A9128FD0DBBB8B20358D7F7`; `worker.zip` `6D9C5F83A58468340E261A0BD53E96B793525159CD4C2AAFBDDA94DDD224FEAF`; `classifier.zip` `E65701D31C4C896409687E610D599DF5EE59A0BB86E6645FE3751B6D460DB1C8`; `efbundle` `4807A7548200AC5C2339400BA85AC018607D78101D9AE0AE5B3E326DCB574D5C` |
| Candidate CI | dev push run 46459338563 green; the preflight listed #2215 to #2259, each green. #2251 needed its cancelled run 46438617957 re-run first; it merged by bypass on a docs-only head |
| Containment and restore | classifier, Worker and Web stopped and read back at 20:42:20Z; restore point 2026-11-30T20:42:34Z before SQL (earliestRestoreDate 2026-11-23T20:42:34Z) |
| Migration | head `20261123091500_WorkerRenumbersCaseDocuments` to `20261127120000_ClassifierRuns`: seven new migrations, two non-additive; the ULA and Parkhouse seeds edited without changing what they write |
| Deployment | Web OneDeploy `335aa974-3e0a-49ac-bf30-7d6aacafba6b`; Worker `05f6c4d8-5a58-4c07-ba6a-fe0e0b53385a`; classifier `95bcb65c-4483-4392-9b49-68d4a4695a57`, `Running`; `azd provision --no-state` 84 s (`classifier.bicep`) |
| Smoke | passed at 20:48:43Z; `/diagnostics/version` reads `6.0.0` at the SHA. The test instance served the candidate (R684). Live check: the Principal API answered 404/405 problem documents and no sign-in redirect |
| Evidence | `artifacts/releases/release-6.0.0-5335d3d4` on `cemattypc-1`; Query Store before window `artifacts/performance/query-store-before-6.0.0-20261130.txt` |
| Owed | the Query Store after window (#2260) |

## Release 5.4.0 - 25 November 2026 (deployment live)

Release 5.4.0 deployed `dev` at the merge of #2202. That PR combined #2192 (an AX PDF mailed as `octet-stream` previews, R1246), #2193 (the preflight finds pull requests merged by commit, R1247, closing #2189), #2194 (the release stops the Web App when provision drops a setting the live package needs, R1248, closing #2165), #2195 (a lane green on the identical tree is not run again, R1249, closing #2164), #2199 (the rollback order and the Experian start-up note, R1251 and R1252, closing #2196) and #2201 (Case Notes as Notes and History tabs, R1253 to R1261). The range also carries the 5.3.0 and 5.3.1 records and the market research rulings (#2190). It ran on the normal route with no migration and no provision, as MINOR on the read-only run's proposal and the operator's approval. The Web App restarted at 18:18:19Z and reported started about 93 s later.

| Observation | Value |
| --- | --- |
| Source | `b47e6c87a9fa1806e9200d6bbb1c71797ae7a366`, promoted from `cb15bc18569e38cfe4f9207085a306164302db71` after the smoke; `main` and the annotated tag `v5.4.0` read it back |
| Packages | manifest `C47065E21B256F213877293F5EE8F893B45D5B41B83016AB8ABAD1D65BAC8E5A`; `web.zip` `5F5B48041975E540A5E9FEC0CC7BA59A39E56C11D67F5DF7C970C60DA783E545`; `worker.zip` `7BDF40E07C09D8ED723CE1F77C08FF78A7BD21EB9E6A48F09926348ED1F7535B`; `classifier.zip` `77DF119B5AB0F847BB47983AD56030954F6EEABF6FC246C9F83A5B15BFBF961A`; `efbundle` `BE288210A8AD06AFC02A7806E459AEAE2755C25CDF0966A08B1726918520C749` |
| Candidate CI | push run 45619247287 on the candidate green; the preflight listed #2179, #2190, #2191 and #2202, each green (R1247) |
| Migration | none (head `20261123091500_WorkerRenumbersCaseDocuments`) |
| Deployment | Web OneDeploy `670dcae5-b75b-4fed-b1d2-888e0878ca3b`; Worker `9dad2673-033a-4f54-8fcf-cb45f6d1d7dd`; classifier `df33876a-7365-4eea-b6d1-53c915c32eef`, `Running`; `/diagnostics/version` reads `5.4.0` at the SHA |
| Smoke | passed at 18:24:14Z; intake liveness last poll 18:20:00Z, subscription expires 2026-11-28 00:45Z. The test instance served the candidate (R684). No released journey was walked live |
| Evidence | `artifacts/releases/release-5.4.0-b47e6c87` on `cemattypc-1`; no Query Store window was taken, although #2201 pages the Case history read |
| Owed | none |

## Release 5.3.1 - 24 November 2026 (deployment live)

Release 5.3.1 deployed `dev` at the merge of #2188. That covers four pull requests: #2182 (an unknown plate's Glass's estimate is read from the estimator's sheet, R1233, closing #1928), #2183 (the Glass's window as the navless frame's card, R1234), #2187 (Glass's plastic paint levels K3 and SP and the spot-repair preparation row, R1235) and #2188 (CAP's refusals are "cannot value" notices, R1236, closing #2184). Normal route, no migration, no provision, on the operator's approval ([R1245](rulings.md)). It was named PATCH; the read-only run had proposed MINOR. The Web App restarted at 13:20:44Z and reported started at 13:22:17Z.

| Observation | Value |
| --- | --- |
| Source | `cb15bc18569e38cfe4f9207085a306164302db71`, promoted from `839f81144cd19f372890cec2120575308ff89c42` after the smoke; `main` and the annotated tag `v5.3.1` read it back |
| Packages | manifest `F53AADE4A9D7499AB2F28E423E11B56BD013FB5BACCDBE68E46DFFCDD7A13B4B`; `web.zip` `19CCA230F56FD29D1E3EA1DFBDE01D27DACAF1575B6980112D82E2516345A52A`; `worker.zip` `2F1FD595AC17F3299FE969F823CEE74A2ADCF87F20CCB5D4F209906C8334E199`; `classifier.zip` `03C941F6C98C2C5FFCB98F3512E9B14DDFB14893DA0F1C3F29F6E06324E74EFF`; `efbundle` `785D06237DF563D2C8DBA7AEE4DEAC58BD931439F14707F28CA7B7E6D564B7F2` |
| Candidate CI | push run 45397652931 on the candidate green. The preflight listed none of the four pull requests, because their merge subjects read `Merge PR #N` (#2189); each was green when it merged |
| Migration | none (head `20261123091500_WorkerRenumbersCaseDocuments`) |
| Deployment | Web OneDeploy `7e4df6e8-6308-438a-9d23-bce5f2a55062`; Worker `f7af0dbd-c840-44d4-a0a8-2e6bdd01e450`; classifier `ef8ebf6c-a5d8-40b9-bdc3-abea2c1ca24d`, `Running`; `/diagnostics/version` reads `5.3.1` at the SHA |
| Smoke | passed at 13:26:43Z; intake liveness last poll 13:25:01Z, subscription expires 2026-11-28 00:45Z. The test instance served the candidate (R684), where the QDOS26196 export (K3) and the FW26028 export (plastic SP) were imported as Drafts. No released journey was walked live |
| Evidence | `artifacts/releases/release-5.3.1-cb15bc18` on `cemattypc-1`; no Query Store window (no data-access change) |
| Owed | #2189 (the preflight finds no pull request merged as `Merge PR #N`) |

## Release 5.3.0 - 23 November 2026 (deployment live)

Release 5.3.0 deployed `dev` at the merge of #2175, which combined #2171 (the repository back on GitHub, R1220 to R1224), #2169, #2167 (the Unidentified record's Case record frame, R1213), #2173 (the Worker's role may update `CaseDocuments`, R1227), #2174 (the Word reader reads QDOS's `.doc` letters, R1228) and #2176 (the Brego account linked by its e-mailed sign-in link, R1231). Normal route after one additive migration; no provision; the Web App restarted once.

| Observation | Value |
| --- | --- |
| Source | `839f81144cd19f372890cec2120575308ff89c42`, promoted from `be9eda50a9619f4cb3a2c98bdfa6ab441a12ee8a` after the smoke; `main` and the annotated tag `v5.3.0` read it back |
| Packages | manifest `6E0160DCD6BACD0A9A95C58FA5B7D29F92BBF73E7779EE72C38E2785F9F0D167`; `web.zip` `A8D31468A1E8A369903759AF022CA0FE2CA7BC217B1FEDD88BCB247CDB82473B`; `worker.zip` `BD478B0BA110EFD0915A88AEB7E7A9A16271EB796F277CF3707431649436445F`; `classifier.zip` `660B2358F0E39C392B137005654B20F80556A40D08E3F62DEB3E3DC0772A6643`; `efbundle` `8A50A4009C22D0B531C88769586E9909E3A851CD73D9DBA71FF002200C8B7359` |
| Approval and CI | the operator's "follow steps 1-4 and release", given before the read-only run, whose printed values the approved run used (R1232). Run 45159919969 green on `cf89449b7`, whose tree `9adde375ed05` equals the candidate's. On R1232, #2175 was merged with the administrator override of `dev`'s ruleset while the run on its head was in progress, and the release did not wait for `dev`'s own run 45163397960 (in progress, none failed): a copy of `Invoke-Release.ps1` changed only in `Read-CandidateChecks` took the first run in its place. The script lists no pull request: the merges do not carry GitHub's default subject |
| Migration | `WorkerRenumbersCaseDocuments`, additive; restore point 2026-11-23T11:23:06Z before SQL (earliestRestoreDate 2026-11-16T11:23:06Z); head read back `20261123091500_WorkerRenumbersCaseDocuments`; 742 catalogued permission rows and 523 effective rows verified |
| Deployment | Web OneDeploy `d1f695e0-1424-44ac-8dc6-f5d60b494fb6`; Worker `0be258de-26b8-4231-b85f-1abb374a3fe1`; classifier `a655fe59-069e-475e-afc5-0821309bab84` |
| Smoke | passed at 11:28:58Z; intake liveness last poll 11:25:00Z, subscription expires 2026-11-28 00:45Z. The test instance served the candidate (R684). No released journey was walked live |
| Brego | linked at 11:31 UTC by `scripts/Connect-BregoAccount.ps1` for production and the test instance; the device was approved without a code. A first link was used up when the store write was refused 45 seconds after its role assignment; the assignment was removed after the second run. A Brego valuation answered on production at 11:32 UTC (200 at every step, one Cognito renewal), confirmed by the operator |
| Evidence | `artifacts/releases/release-5.3.0-839f8114` and `artifacts/releases/logs/*5.3.0*` on `cemattypc-1`; no Query Store window (no data-access change) |
| Owed | #2178 (live checks: a `.doc`-only letter, the Unidentified record), #2180 (link Brego from Administration; the removed password route), #2177 (remove the unused Brego password setting), #2164 (the same tree tested three times) |

## Release 5.2.0 - 21 November 2026 (deployment live)

Release 5.2.0 deployed `dev` at the merge of !74: !73 (the history check and CAP each sign in with their own Experian account, R1215; a vehicle with no condition records is clean and a plate change is reported, R1217) and !74 (the Vehicle history wording, R1218). !73 took the unreleased Glass's work of !67 and !69 off `dev` first, so none of it shipped (R1216); it is held on `task/glass-held`. Normal route with provision, no migration, on the operator's approval ([R1219](rulings.md)); named MINOR (R687). Provision restarted the old Web package without its renamed Experian key; it crashed from 18:15:38Z until the new package listened at 18:17:50Z, and the first run stopped at the Web deploy (#2165). The same line run again finished the release.

| Observation | Value |
| --- | --- |
| Source | `be9eda50a9619f4cb3a2c98bdfa6ab441a12ee8a`, promoted from `bd0326dbd77e43873d0660d9e31a535780c52ded` after the smoke; `main` and the annotated tag `v5.2.0` read it back |
| Packages | manifest `6A6A8DDA1924F173F5205CB8EC7A531D5FC0B86E68A0ED98FB55E0ABE68273FA`; `web.zip` `54EF81AAB371E17E41506F9E1B6C38695F68551E3CB686327735504D17EF68A6`; `worker.zip` `B3F00946FA98F7C731D410DBB9DF3964F9DC193422F7F7F00DEBC4DF1D1F5D28`; `classifier.zip` `4C652CD1570348EAC25725F68A8D4A62B53D0520CF3B3385DF3B983F33B39DB9`; `efbundle` `85C72D4C9C0B1B21706F384B40DDD1B7FB0C56E0A6A955406DCB3CE4C78A0381` |
| Candidate CI | !73 (3094381610), !74 (3094749619) and the push pipeline 3096861172 on the candidate green |
| Migration | none (head `20261118100000_ParkhousePrincipalAndRepairer`) |
| Deployment | `azd provision` set the eight `Experian__HistoryAccount__*` and `Experian__CapAccount__*` Key Vault references and removed `Experian__Account__*`; Web OneDeploy `eb276779-54ef-43eb-a006-71c248d21033` (the first run's `d83fdbde-4b27-45ad-8536-a283c3db4895` reported failure); Worker `16b286e6-164f-468e-961d-d85f939ce91a`; classifier `0a8a8ff2-fea9-45c3-a10f-14c80780761e`, `Running`; `/diagnostics/version` reads `5.2.0` at the SHA |
| Smoke | passed at 18:34:49Z; intake liveness last poll 18:30:00Z, subscription expires 2026-11-27 07:50Z. No released journey was walked live; the test instance served the candidate (R684) |
| Evidence | `artifacts/releases/release-5.2.0-be9eda50` and `artifacts/releases/logs/*5.2.0*` on `cemattypc-1`; no Query Store window (no data-access change) |
| Owed | #2163 (retire the old `experian-*` secrets and grants), #2165 (provision before deploy on a renamed required key) |

## Release 5.1.0 - 19 November 2026 (deployment live)

Release 5.1.0 deployed `dev` at the merge of !68: !53 (a garage Audit moves in the save that ends its wait), !57 (the Contacts search finds a Principal by a code it holds), !58 (Parkhouse's mail route, profile and seed), !59 and !61 (Experian: an answer without condition records is unavailable; CAP is valued through Experian) and !62 (Brego's tenant is read from the sign-in token), with !49 and !56 before it. The new Glass's work of !47 and !55 was reverted on `dev` for this release and put back after it by !69, so none of it shipped ([R1211](rulings.md)). Normal route after one additive migration, on the operator's "release approved" ([R1212](rulings.md)); named MINOR (R687). The Web App restarted at 17:43Z.

| Observation | Value |
| --- | --- |
| Source | `bd0326dbd77e43873d0660d9e31a535780c52ded`, promoted from `3a723b35f141cf64a3c36faae46549d667e4e9bb` after the smoke; `main` and the annotated tag `v5.1.0` read it back |
| Packages | manifest `CCC3B3B3545CD9A532019326AACD2573FB4C7CD553ABA8C46D628C49719184F9`; `web.zip` `B2776C6FD0899F0B7929FCE966F63EACB8FEAAD59BD74D17DB971F1C9CEA926F`; `worker.zip` `800E49957CEA99228AA9FE8008C627B629C4F8EC186C9663CAA64282D90C6782`; `classifier.zip` `61240AB005EB76646D0224CC8FB020100887F88A5C6E4322400C77EDF55D2572`; `efbundle` `3D9B11DE11782FB61FBA3A36D5FF059978C4860B67DC2A9062488956B4D751F4` |
| Candidate CI | !47, !49, !55, !56 and !68 green. The push pipeline 3090335507 on the candidate was green after one retry of `sql-integration 1/6`: three tests timed out on SQL while the test instance and the release artifacts were being built on that runner's host, and the same tests had passed in !68's pipeline 3090108828 on the same tree |
| Restore point | `2026-11-19T17:42:31Z` before SQL (earliestRestoreDate `2026-11-12T17:42:31Z`) |
| Migration | `ParkhousePrincipalAndRepairer`, additive (guarded inserts only); head `20261117220000_GarageAuthorisation` to `20261118100000_ParkhousePrincipalAndRepairer`. !68 renamed it from `20261118180000_…` so that it sorts before the three Glass's migrations still to be released. Read back after: the Repairer "Parkhouse Bodyshop" seeded and linked to `PHOUSE`; `PHOUSE` itself unchanged and inactive (R1192); 71 Principals and 28 Cases |
| Deployment | `azd provision` in 10 s with no changes (run because two azd keys for the Automation's Glass's login were set after 5.0.0; this release's templates read neither); Web OneDeploy `c500a827-1ad1-45cc-b87b-6fde720079a9`; Worker `cfb13902-039a-4619-93b2-eeea4e52d902`; classifier `54819182-1ec9-4cfd-b3ec-dda1b5172bc8`, `Running`; `/diagnostics/version` reads `5.1.0` at the SHA |
| Smoke | passed at 17:49:16Z; intake liveness last poll 17:45:00Z, subscription expires 2026-11-21 18:55Z. No released journey was walked live; the test instance served the candidate (R684) |
| Evidence | `artifacts/releases/release-5.1.0-bd0326db`, `artifacts/releases/logs/release-5.1.0-*.log` and the Query Store window before the release, `artifacts/performance/release-5.1.0-querystore-before.txt`, on `cemattypc-1` |
| Owed | #2162 (the live checks of the released changes and the Query Store window after) |

## Release 5.0.0 - 18 November 2026 (deployment live)

Release 5.0.0 deployed `dev` at the merge of !50 (Send report's Case file rows), with !48 (United Legal Assistance, the Garage authorisation and invoice Audit, the CE estimate and External estimate document types), !40 (the Case page run, MCP logic in Core, Experian) and !16 to !25 before it. Destructive route (ADR-0046, R605) for one non-additive migration; the estate was stopped from 13:21:55Z until the smoke passed at 13:29:51Z, in working hours on the operator's "Now" ([R1181](rulings.md)). Named MAJOR for the route (R687). The first release to carry Experian: the Web App started with its six settings.

| Observation | Value |
| --- | --- |
| Source | `3a723b35f141cf64a3c36faae46549d667e4e9bb`, promoted from `427ab1c79d6ae670212d9b6ecadbe5333fea7126` after the smoke; `main` and the annotated tag `v5.0.0` read it back |
| Packages | manifest `3721C9EE73A58958058D1B7D63334DE0094E5F2DB7F85A06C35BA2778A7B5FF2`; `web.zip` `A53B46CC25D899524D7A13C55DEBE386D358988889D8707A3C77573191F6A918`; `worker.zip` `7F613A69193A22283E477F887A8544A3BC0A14ECA72ED2F4471ACAF5A65FF866`; `classifier.zip` `BBBAC2588B83212E8B96452F58285863FF668E2A1F49389852CEDC58E4E0DEBA`; `efbundle` `282198C11C5F6FFC56418644C2FAE30F10FB3EF081B2558A0879C17841448189` |
| Candidate CI | !16, !17, !23, !25, !40 and !50 green. Two readings the script refuses were accepted by the operator for this release (R1181) and judged by a job-local copy of `Invoke-Release.ps1` that differs only in them: no push-to-`dev` pipeline ran on the candidate, whose tree equals !50's head (pipeline 3083827014, green); and !48's own pipeline 3083296165 was cancelled, the push pipeline 3083345448 on its merge commit `971fe34ae` being green |
| Containment and restore point | classifier, Worker and Web stopped and read back at 13:21:55Z; restore point `2026-11-18T13:22:14Z` before SQL (earliestRestoreDate `2026-11-11T13:22:14Z`) |
| Migration | `EstimateDocumentTypes` (non-additive), `AuditWorkflowAndUnitedLegalAssistance`, `GarageAuthorisation`; head `20261113140000_ContactsThreeTypes` to `20261117220000_GarageAuthorisation`. Read before the approval: 27 document occurrences typed Estimate (16 filed by a Glass's session, 11 others), no receipt typed Estimate, no ULA code or name. Read back after: 16 CE estimate, 11 External estimate and none Estimate; the ULA Principal seeded on the Garage authorisation and invoice workflow (71 Principals); 24 Cases before and after |
| Deployment | `azd provision --no-state` in 113 s (the range touches `infra/`); Web OneDeploy `eb23a46a-0d1a-42d4-a964-efd4ebc4a735`; Worker `1551c187-6de8-40ce-8c61-089b8830b6a0`; classifier `71c3d354-4f21-40c0-9108-4c5c1f79d2bf`, `Running`; `/diagnostics/version` reads `5.0.0` at the SHA; the five Worker `Disabled` settings `false` |
| Smoke | passed at 13:29:51Z; intake liveness last poll 13:20:00Z, subscription expires 2026-11-21 18:55Z. No released journey was walked live; the test instance served the candidate (R684) |
| Evidence | `artifacts/releases/release-5.0.0-3a723b35` and `artifacts/releases/logs/execute-5.0.0-3a723b35.log`, `readonly-5.0.0-3a723b35-20261118T130332Z.log` on `cemattypc-1`. No Query Store window was exported before the release |
| Owed | #2159 (the live checks of the ULA Audit, Experian and Send report's Case file rows, and the Query Store windows) |

## Release 4.0.0 - 16 November 2026 (deployment live)

Release 4.0.0 deployed `dev` at the merge of !15, which combined !3 to !12 (Contacts, the Automation MCP review, the Principal API), with !1 (the move to GitLab) and GitHub's #2120 before it. Destructive route (ADR-0046, R605) for three non-additive migrations; the estate was stopped from 09:07:22Z until the smoke passed at 09:15:35Z, in working hours on the operator's "Now" ([R1063](rulings.md)). Named MAJOR for the route (R687), where the read-only run proposed 3.1.0 (R1062). The first release from GitLab.

| Observation | Value |
| --- | --- |
| Source | `427ab1c79d6ae670212d9b6ecadbe5333fea7126`, promoted from `2af9e0c2206ba1174911a49d5915dabb0524bbb0` after the smoke; `main` and the annotated tag `v4.0.0` read it back |
| Packages | manifest `6E4293D730FF7A4AD5CEC3FB49EFF81D1D08B524ABEBF18ECE93E2B8AB2743DC`; `web.zip` `3BACC93CA7EBCD3540EC7138AABA2762FD9243F8BB92200BA43732D6B8538E54`; `worker.zip` `332B8181CBEA3EFAD94A24E74718222D82E630FD34343C3401C5B4AC031784DA`; `classifier.zip` `464DAFE7ADE1D7AC983CCB1226375439DFE78EF003D69B817DBB11E8E9A2224E`; `efbundle` `3C5B2C44F8E81D1926621C1B5EE1C11D77EB738ED541954F6C228D5D9E578A7E` |
| Candidate CI | push-to-`dev` pipeline 3071009987, green on the candidate; !1, !13, !14 and !15 green; #2120 listed as a GitHub-era merge (R1062) |
| Containment and restore point | classifier, Worker and Web stopped and read back at 09:07:22Z; restore point `2026-11-16T09:07:36Z` before SQL (earliestRestoreDate `2026-11-09T09:07:36Z`) |
| Migration | `SendingRulesReadCaseFacts`, `ContactsFollowQuickReference`, `ContactsThreeTypes`; head `20261112120000_PrincipalFeeNoteVatNumber` to `20261113140000_ContactsThreeTypes`. Each guard was read against production before the approval and none refused. Read back after: 44 of 50 Storage contacts are inspection locations with 45 Principal links; the 18 Third Party Engineer contacts, 6 Storage contacts with no address or postcode and 62 contact persons are not kept; contacts are 70 Principals, 47 Claim Sources and 223 Repairers; no rule names a retired condition; FRZ is active; 24 Cases before and after |
| Deployment | `azd provision --no-state` in 111 s, no infra change; Web OneDeploy `7419050c-d6ed-4454-9108-aa9cf85d655b`; Worker `d8495f8c-5dc0-4b87-8f62-7b0389a26c42`; classifier `5af2a590-46d8-4ce0-b46c-db2dd477cdd4`, `Running`; `/diagnostics/version` reads `4.0.0` at the SHA; the five Worker `Disabled` settings `false` |
| Smoke | passed at 09:15:35Z; intake liveness last poll 09:15:00Z, subscription expires 2026-11-21 18:55Z. No released journey was walked live; the test instance served the candidate (R684) |
| Evidence | `artifacts/releases/release-4.0.0-427ab1c7`, `artifacts/releases/logs/release-4.0.0-*.log` and Query Store before `artifacts/performance/query-store-before-4.0.0-20261116T090455Z.tsv` (24 h) on `cemattypc-1` |
| Owed | #2144 (the live checks of !3, !11 and !12, the read of R1044's consent sentences, and the Query Store after window) |

## Release 3.0.2 - 12 November 2026 (deployment live)

Release 3.0.2 deployed `dev` at the merge of PR 2104, which combined #2083, #2089, #2094, #2096, #2098, #2099, #2101, #2102 and #2103, with #2092 (Take snapshot on Case videos, #2081) before it. Normal route after one additive migration; the Web restart was the only outage (R690). Named a PATCH on the operator's "Approve as 3.0.2", where the read-only run proposed 3.1.0 ([R1029](rulings.md)).

| Observation | Value |
| --- | --- |
| Source | `2af9e0c2206ba1174911a49d5915dabb0524bbb0`, promoted from `23ba38779cd259f2317cfc2ab4af4104e84cb14e` after the smoke; `main` and the annotated tag `v3.0.2` read it back |
| Packages | manifest `791BD7F3E35FCC12AB6501B70DADE4627B2639FE72A722F64FF296B9183AE912`; `web.zip` `64179672FE7B9A628A28F3A12EAD3833AD46D9701F6371631D5071EF1F4EBE9F`; `worker.zip` `FF8E0019F3DAF76D1C0D51D83395D2B8F36EC5B22C6A6FE802C9DE233D85BFCC`; `classifier.zip` `5D16385010C854F5E45158B3B40B170660C752247C43BBACBAD594290FB87ED3`; `efbundle` `4D545EE77E5ACF457D2401F8B7B24E91F5CEFAAF870C82B01A196EA006EEDFD5` |
| Candidate CI | push-to-`dev` run 43218372773, green on the candidate; #2092 and #2104 each 13 checks, none unsuccessful |
| Migration | `20261112120000_PrincipalFeeNoteVatNumber` (additive: one nullable column, `Principals.FeeNoteVatNumber`); head read back; restore point 2026-11-12T15:09:32Z before SQL, `earliestRestoreDate` 2026-11-05T15:09:32Z |
| Deployment | provision not run (no infra change, azd environment unchanged); Web OneDeploy `2d52e856-b9aa-48e9-be37-9b583f3af3b0`; Worker `c66b6c94-b21c-4e73-8861-088db7b98ea7`; classifier `49bfee9d-ffe6-4973-8ae7-96a1f2c0a8cd`, `Running`; `/diagnostics/version` reads `3.0.2` at the SHA |
| Smoke | passed at 15:16:47Z; intake liveness last poll 15:15:01Z, subscription expires 2026-11-16 08:30Z. No released journey was walked live |
| Test instance | serving the candidate `2af9e0c22` (R684) |
| Evidence | `artifacts/releases/release-3.0.2-2af9e0c2`, `artifacts/releases/logs/release-3.0.2-*.log` and Query Store before `artifacts/performance/query-store-3.0.2-before-20261112T1505Z.tsv` (24 h) on `cemattypc-1` |
| Owed | none: #2118 (the live checks of #2099, #2101 and #2103, and the Query Store after window) was closed on the operator's word of 16 November 2026 (R1106) |

## Release 3.0.1 - 11 November 2026 (deployment live)

Release 3.0.1 deployed `dev` at the merge of PR 2090 alone: Delete case correspondence now takes a staff forward's original from the mailbox that forwarded it whether or not that mailbox is read for Incoming mail (#2085, R975). Normal route, no migration; the Web restart was the only outage (R690). Released on the operator's "merge to dev and /pegasus-release when able", without awaiting the candidate's push-to-`dev` run ([R976](rulings.md)).

| Observation | Value |
| --- | --- |
| Source | `23ba38779cd259f2317cfc2ab4af4104e84cb14e`, promoted from `55dd3f0c29906e804519b2b2ffc51c46904978a3` after the smoke; `main` and the annotated tag `v3.0.1` read it back |
| Packages | manifest `1787130ABF23F86C134134364BF073F0D01B8A977FB78DDA732DEB6606506B6D`; `web.zip` `9F726FCE4E8035BF7E711CA9A14E49BE36F0290754F031A67CB89A31B04C513C`; `worker.zip` `01F14746F83F98E7A14BA0C701E6A586A9648EBD02C46FA9ED0B7DC3F59D170D`; `classifier.zip` `4E96A7996FF43FA0CA3E959F468D0553B108E467BB37C4D9A1794BB32D32359D`; `efbundle` `A9D9BB179382E1027CFAA4AEB6F80C9DA1B8A74044F56CE52077DBDAED359A63` |
| Candidate CI | pull request run 43046552202, green on `a38bda4b8`, whose tree `f3aa8c19` is the candidate's; the automatic push-to-`dev` run 43049729795 was cancelled; the release ran from a copy of `Invoke-Release.ps1` that checks that equality (R976) |
| Migration | none; head stays `20261111140000_UnroadworthyReasonsOneList` |
| Deployment | provision not run (no infra change, azd environment unchanged); Web OneDeploy `9680edb6-7061-4d71-a005-0ae7a7b1c365`; Worker `2686d831-f6f8-42d6-88f8-1ef458838941`; classifier `7fa23bcb-1387-41e1-a721-b8984ae175f0`, `Running`; `/diagnostics/version` reads `3.0.1` at the SHA |
| Smoke | passed at 15:49:13Z; intake liveness last poll 15:45:00Z, subscription expires 2026-11-16 08:30Z. No ticked send was made: the released move is unproven live |
| Test instance | serving the candidate `23ba38779` (R684) |
| Evidence | `artifacts/releases/release-3.0.1-23ba3877` and `artifacts/releases/logs/release-3.0.1-*.log` on `cemattypc-1` |
| Owed | none: the first ticked send went on 12 November 2026 (R986) and #2087 was closed on the operator's word of 16 November 2026 (R1106) |

## Release 3.0.0 - 11 November 2026 (deployment live)

Release 3.0.0 deployed `dev` at the merge of PR 2082: the range of #2028, from guided photo capture (#2005) through the v51 Photo capture pages (#2075) and #2082. Destructive route (ADR-0046, R605) for #2057's `DropEngineersComments` and #2076's `UnroadworthyReasonsOneList`; production held 0 Engineer's comments rows, 0 Pending generations and 0 unroadworthy reasons before SQL. The outage ran from 14:43:18Z to the smoke at 14:50:39Z, in working hours, on the operator's "approve, run release now (immediate)" ([R974](rulings.md)).

| Observation | Value |
| --- | --- |
| Source | `55dd3f0c29906e804519b2b2ffc51c46904978a3`, promoted from `d12183132e47df31c5e3402def3415190d49a6f6` after the smoke; `main` and the annotated tag `v3.0.0` read it back; GitHub then marked #2028 merged and closed its 22 linked issues |
| Packages | manifest `186F82E92730D09DF262E99046F9699A39A9299D36FD4AF3AD0B65EE590F01C8`; `web.zip` `8E136079F231031E198672619D92D16D09BABB4FC04148D048DD5FE5F39B158B`; `worker.zip` `BDAF6BB658DC20741830EE5A7049307364DC460665B55F35BD203A70E83B269E`; `classifier.zip` `98B40E5E1AF2F1C64F8276964C60035BCA992BB59EFC44F7033FD16A0DA66C84`; `efbundle` `4822E0EFA356037F787D8F19436FF26B6573E2C8BF067CDD0B7FBCEF5E40A033` |
| Containment and restore point | classifier, Worker and Web stopped and read back at 14:43:18Z; restore point `2026-11-11T14:43:33Z` before SQL (earliestRestoreDate `2026-11-04T14:43:33Z`) |
| Migration | ten migrations; head `20261108120000_WorkerReadsMigrationHistory` to `20261111140000_UnroadworthyReasonsOneList` |
| Deployment | `azd provision --no-state` in 117 s, creating `pegasus-prod-acs-252ow37gij` (UK data) with Contributor for `pegasus-prod-web-id-252ow37gij` and dropping `AppServiceHTTPLogs` (R923); Web OneDeploy `20aee70b-ef70-4dfd-8735-f562bcb5b55d`; Worker `d6f886ee-50a4-43fe-890c-3db002ac4a90`; classifier `b6bce07a-0ad6-4336-93bf-bd9753f8d734`, `Running`; `/diagnostics/version` reads `3.0.0` at the SHA |
| Settings read back | `Features__PhotoCapture=true` on Web and Worker; `PhotoCapture__PublicOrigin` the Web's origin; `TextMessages__Endpoint` the ACS host, `TextMessages__From` empty (texting off); the five Worker `Disabled` settings `false` |
| Smoke | passed at 14:50:39Z; intake liveness last poll 14:50:00Z, subscription expires 2026-11-16 08:30Z; photo capture's unknown link answers its designed 404; the test instance served the candidate (R684) |
| Evidence | `artifacts/releases/release-3.0.0-55dd3f0c` and `artifacts/releases/logs/release-3.0.0-*.log` on `cemattypc-1` |
| Owed | #2085 (a forward's original is left where its mailbox is not Incoming; the Exchange grant is in place), #2086 (SMS number and R919 wording), #2087 (live checks; closed 16 November 2026, R1106), #2088 (Standing links budget), #2009, #2054 |

## Release 2.4.1 - 9 November 2026 (deployment live)

Release 2.4.1 deployed `dev` at the merge of PR 2004, which combined #1999 (a Repair Spec's 500-line technical ceiling, R767), #2001 (Release 2.2.0 Query Store after window, R768, R769), the 2.4.0 record (#2002) and the slowness stack #1990 to #1992 (the Case save keeps its lease and projects from its own transaction, one folder proof for report and fee note, report photos prepared two at a time; R770 to R772). Normal route, no migration; the Web restart was the only outage (R690). Released on the operator's approval of 9 November 2026 as 2.4.1, not the proposed MINOR 2.5.0 (R828), with the test instance not serving the candidate (R827).

| Observation | Value |
| --- | --- |
| Source | `d12183132e47df31c5e3402def3415190d49a6f6`, promoted from `d71972b20fabc956ce97a396aeed96d2f6a260a0` after the smoke; `main` and the annotated tag `v2.4.1` read it back |
| Packages | manifest `467102C0AD9CCCBECCB5F618BF236E0B9687663FAF6781FD65E512775D96C52F`; `web.zip` `ACF6E9274C479EA0A0E0F3BD61DA63745A84F0007F71324EE26ACABCCD1F468D`; `worker.zip` `51A9205F38E6A124D65708BC01E10E542570D4D7EB16132292B1809E631DD3B9`; `classifier.zip` `B55D551B77C5692918568EBBA421B366212F5F0E7944E704C092D0E080EE0474`; `efbundle` `105C7F3A860D4CF2786823DD56B824C084240A5A515B208F0B73ACC6EA96F394` |
| Migration | none; head stays `20261108120000_WorkerReadsMigrationHistory` |
| Deployment | provision not run (no infra change, azd environment unchanged); Web OneDeploy `24a10eee-eba1-4ddd-9b23-5c571ab30f22`; Worker `f4d1dc50-f896-4343-bdcb-45e9ceeb98e6`; classifier `b983ae0b-9869-43a1-b155-7c4d3294726b`, `Running`; `/diagnostics/version` reads `2.4.1` at the SHA |
| Smoke | passed at 16:03:22Z; intake liveness last poll 16:00:00Z, subscription expires 2026-11-12 08:30Z. No focused live check beyond the smoke |
| Test instance | serving `d852bff49` (#2005, with its PhotoCapture migration), not the candidate; the preflight's R684 check was skipped in a local copy of `Invoke-Release.ps1` for this release only (R827) |
| Evidence | `artifacts/releases/release-2.4.1-d1218313`, `artifacts/releases/logs/2.4.1-*.log` and Query Store before `artifacts/performance/query-store-2.4.1-before-20261109T1554Z.tsv` (24 h) on `cemattypc-1` |
| Owed | none: #2000's after figures and Query Store after window are the [30 November page p95 reading](#page-p95-reading---30-november-2026-read-only-observation) (R1354, R1355) |

## Release 2.4.0 - 9 November 2026 (deployment live)

Release 2.4.0 deployed `dev` at the merge of PR 1993, which combined #1985 (View images on Damage markers, marker leeway, mileage gate before Review, R757 to R759), #1987 (release route: complete environment before approval, `--no-state` provision, kept record, `config-zip` ids; the `-p` rename pass waits for its migration), #1988 (the six CI and testing issues, R760 to R765), #1989 (Case page reference cache, long-poll phases skipped, R766) and the 2.3.0 record (#1984), beside the 2.3.1 record (#1998); its 13 linked issues were closed on landing. #1965 (Experian) is held. A MINOR version (R687). Normal route after the additive migration `20261108120000_WorkerReadsMigrationHistory` (one `GRANT SELECT` on `__EFMigrationsHistory` to the Worker role); the Web restart was the only outage (R690). Released on the operator's instruction of 9 November 2026 to release PR 1993 to the live estate, with the values the preflight printed.

| Observation | Value |
| --- | --- |
| Source | `d71972b20fabc956ce97a396aeed96d2f6a260a0`, promoted from `827ac16b54636b1ee15e443d42c3d4f757194d31` after the smoke; `main` and the annotated tag `v2.4.0` read it back |
| Packages | manifest `A9A6906B8ECEAB5F0E47388DC81EFD0365CC563A43B4C962B34AAD8C8AF4ACCC`; `web.zip` `F92F50BFDA2CB7879D137FD5AC5868C7F8A4C84650F321F26A027A531DCFB3B6`; `worker.zip` `EFEF70E33AA2A1F12C06E2131313273EA76AF42DA2848B0F8A95C5D9D67B52CC`; `classifier.zip` `81794EF417C12F95B979927FABCD058DC8EF55E515BD694AB07BA841B01F2257`; `efbundle` `866D2BA44F976BDDF6CD67E93ABE12B814703DBD764F00C3AED640B94DCBB568` |
| Migration | head `20261106180000_PrincipalReportNameColumns` to `20261108120000_WorkerReadsMigrationHistory`; restore point 2026-11-09T12:59:18Z before SQL (earliestRestoreDate 2026-11-02T12:59:18Z); 699 catalogued permission rows and 491 effective runtime DML rows verified after it |
| Deployment | provision not run (no infra change, azd environment equals release 2.3.1's); Web OneDeploy `6394d7dd-a31e-44ed-8aea-1fac1e850da4` succeeded 12:59:53Z, read back Running, ready and at the SHA and `2.4.0` on attempt 1; Worker `4f8ce7a1-e3d5-420f-99a3-99e1227b98a6`; classifier `567333ea-48bf-408e-91c0-3d9e6f5d4eb1`, `Running` (ids reported by the script; #1932 closed) |
| Smoke | passed at 13:05:27Z; deployed package SHA equals `web.zip`; intake liveness last poll 13:05:00Z, subscription expires 2026-11-12 08:30Z. No focused live check beyond the smoke: the mileage gate and View images are seen by staff on a live Case |
| Test instance | serving `d71972b20` at `https://cemattypc-1.tail432b53.ts.net/` (R684); its database took the migration and holds the grant |
| Evidence | `artifacts/releases/release-2.4.0-d71972b2` (packages, `release-record.json`) and `artifacts/releases/logs/release-2.4.0-*.log` on `cemattypc-1` |
| Owed | #1997 (200-line estimate bound decision), #1996 (MCP structured output schema), #1981, #1982, #1983 (intake and classifier, from 2.3.0), #1970 (Query Store after window); #1990 to #1992, stacked on #1989's branch, need their R760 to R766 renumbering before they combine |

## Release 2.3.1 - 9 November 2026 (deployment live)

Release 2.3.1 deployed `dev` at the merge of PR 1995 (#1994: the Case page's form value limit is sized for a 200-line Repair Spec, so a commit on a Case carrying a large spec is no longer refused as a bare 400 before any handler runs). Normal route; no migration; the Web App restart was the outage (R690). The focused live check is a field commit landing on `QDOS26172-p` with its 108-line draft in place (operator).

| Observation | Value |
| --- | --- |
| Source | `827ac16b54636b1ee15e443d42c3d4f757194d31`, promoted from `cc9f0a034dc8e1eccc045ba7026383548cd11f4d` after the smoke; `main` and the annotated tag `v2.3.1` read it back |
| Packages | manifest `0A0E5866897A83E6F8F804A693D57A4F0483EB332EC7C445654D1DCC812ED58B`; `web.zip` `A7AB53D3A1A69CD4F474B3BDA6BD5E6A3C8B53253412E8126255030610071C9E`; `worker.zip` `AE0B542BF61E93488CF7C08BABFC0CA37FA8202AB69383723F043AF62FD0A0A0`; `classifier.zip` `DAA0779FD5C4A58A4DA9769E222021993F7BA1C58AAA268C19B693ED814FB0D9`; `efbundle` `DD31C4BAE35F4C7FC59A8A4106792F1BABE2F37277DD0B5A3AE248017648B046` |
| Migration and provision | none; head `20261106180000_PrincipalReportNameColumns` unchanged; provision not run (no infra change, azd environment equals release 2.2.0's) |
| Deployment | Web OneDeploy `f8f05b2b-1f7c-4882-8973-fd6b8b042273` succeeded 10:59:45Z, read back Running, ready and at the SHA and `2.3.1` on attempt 1; Worker `3604a9f7-3dae-4a7f-82ab-b675899728d9`; classifier `a86f849a-1026-40d1-8b71-7f96f942a0ae`, `Running` |
| Smoke | passed at 11:05:11Z; deployed package SHA equals `web.zip`; intake liveness last poll 11:05:00Z, subscription expires 2026-11-12 08:30Z |
| Test instance | serving `827ac16b5` at `https://cemattypc-1.tail432b53.ts.net/` (R684), moved back from PR 1985's head for the release |
| Evidence | `artifacts/releases/release-2.3.1-827ac16b` and `artifacts/releases/logs/release-2.3.1-*.log` on `cemattypc-1` |
| Owed | #1997 (the 200-line estimate bound decision), #1996 (MCP structured output schema), #1932 (Worker and classifier deployment ids not reported by the script) |

## Release 2.3.0 - 7 November 2026 (deployment live)

Release 2.3.0 deployed `dev` at the merge of PR 1979: #1972 (Create audit leaves decisions open, R729, R730), #1975 and #1977 (report names, R740, R755), #1974 (EVA breakdown, R750 to R754), #1973 (classifier issues, R731 to R739), #1968 (no filing waits for an edit lease, R727, R728), #1979 (unroadworthy opening, R756) and the 2.2.0 record (#1971). #1965 (Experian) is held. A MINOR version (R687). Normal route after the additive migration `20261106180000_PrincipalReportNameColumns`; the Web restart was the only outage. Under the operator's "approve" of 7 November 2026, to the request naming the SHA, manifest, version, route, targets and no provision.

| Observation | Value |
| --- | --- |
| Source | `cc9f0a034dc8e1eccc045ba7026383548cd11f4d`, promoted from `b520be66492e0c29a63a47143803efacb7fa145f` after the smoke; `main` and the annotated tag `v2.3.0` read it back |
| Packages | manifest `A44F41344B08E6758C416B25B9A9651E92C9BC7D8AAD1B336823CA10E50ACA3E`; `web.zip` `A9DF23B945C7209DCD67DFD18FBDC5AC44CCDC16427EFBA5DC44161539C89D86`; `worker.zip` `756D96883573438AE6A6E87CE33507AE3A392D974EC7033B556E39E3B67248CC`; `classifier.zip` `3479D33B27DA9D695C6DF39BACD1C465A2EF98841D0ED0C8497525025C99542B`; `efbundle` `D0BAFC83EDEF28F236B8111C12259E322649449877569728FB36DFC7679EFF3B` |
| Migration | head `20261105120000_InspectionReportSendEndsTheWork` to `20261106180000_PrincipalReportNameColumns`; restore point 2026-11-07T17:02:26Z before SQL (earliestRestoreDate 2026-10-31T17:02:23Z). Before SQL only PCH held an attachment name (`{reg} Initial`, `{reg} Supplementary`); after it PCH reads `{REG} Initial` and `{REG} Supplementary` as its Inspection names, its Audit names empty, and no other Principal has a name |
| Deployment | provision not run (no infra change, azd environment unchanged); Web OneDeploy `d4ae4b1e-5a2e-4784-81b4-ad893eab7e33` read back Running, ready and at the SHA and `2.3.0` on attempt 1; Worker `108f252d-f532-459e-b7b9-a04643555ab9`; classifier `fda135f7-17cc-4cb7-a842-656dca3a7208`, `Running` (ids read from the log, #1932) |
| Smoke | passed at 17:09:30Z; deployed package SHA equals `web.zip`; intake liveness last poll 17:05:00Z, subscription expires 2026-11-12 08:30Z |
| Test instance | serving `cc9f0a034` at `https://cemattypc-1.tail432b53.ts.net/` (R684) |
| Evidence | `artifacts/releases/release-2.3.0-cc9f0a03` on `cemattypc-1` (packages, `prepare.log`, `execute.log`) |
| Owed | #1981 (original report under an edit lease), #1982 (R738 lookups), #1983 (R732 quoted body), #1970 (Query Store after window), #1932 (deployment ids not reported) |

## Release 2.2.0 - 6 November 2026 (deployment live)

Release 2.2.0 deployed `dev` at the merge of PR 1967: #1960 (dialog drag R716, RJS instructions R713 and R715, classifier Cases R714, System Actions R717, Web SQL pool 16), #1967 (Graph token warm-up #1948, inline forward original R718, custody document numbers #1964 R719) and the 2.0.0/2.1.0 records (#1946). #1965 (Experian) is held for its credentials. A MINOR version (R687). Normal route; no migration; the Web restart was the only outage.

| Observation | Value |
| --- | --- |
| Source | `b520be66492e0c29a63a47143803efacb7fa145f`, promoted from `4089b220bbadfb6eed9e80e47a50130eb4faba53` after the smoke; `main` and the annotated tag `v2.2.0` read it back |
| Packages | manifest `42452DDB8F89A90E78D8939E46FEE0AF7D5AE1429281F13EF640F209172B1291`; `web.zip` `E27635F5583C76F529AD2B7C19BC02B1C064BD8D7370DB069F184706BDE82317`; `worker.zip` `523F5536608B632E0835C3B6E34076D187A4F1C21D2086E62675B586AEEB22E9`; `classifier.zip` `3BBC8844071B989464C9F0B9DECA12DD538F546A088DDE6ED6F509FFEFA9F357`; `efbundle` `0C7CCAED5F429DDBA49449EAC66E1489FADD8AA572C8FF736CCF85EB545511D0` |
| Migration | none; head `20261105120000_InspectionReportSendEndsTheWork` unchanged |
| Provision | `azd provision` succeeded in 115 s (deployment `pegasus-prod-1793968521`); Web `ConnectionStrings__Pegasus` reads back `Min Pool Size=16` |
| Deployment | Web OneDeploy `5026f42c-656f-400c-bf6e-19951a699997` succeeded 12:37:49Z, read back Running, ready and at the SHA and `2.2.0` on attempt 12; Worker `83e25f90-9a83-4477-8e38-761cc90177fa`; classifier `c4528896-1973-4a71-a545-345be6d5c31a`, `Running` (ids read from the log, #1932) |
| Smoke | passed at 12:43:32Z; deployed package SHA equals `web.zip`; intake liveness last poll 12:40:00Z, subscription expires 2026-11-12 08:30Z; `/diagnostics/version` reads `2.2.0` at the SHA |
| Test instance | serving `b520be66` at `https://cemattypc-1.tail432b53.ts.net/` (R684); there `a.PCH26006-p`'s custody retry confirmed and it moved to Review (#1964) |
| Query Store | `READ_WRITE`; before window `artifacts/performance/release-2.2.0-before-20261106T1234Z.csv` (24 h, 458 statements), after window `release-2.2.0-after-20261107T1243Z.csv` (24 h from 12:43Z on 6 November, all on 2.2.0's bytes, mostly a weekend, 412 statements, read 9 November, R768), both on `cemattypc-1`. The Work Centre load's 19 statements: 4,400 executions, 587 ms (133 µs average) before; 4,563, 545 ms (119 µs) after; about 1.2 ms per load or warm pass, so its time was never statement time (#1957). #1966's custody read and updates ran in neither window |
| Evidence | `artifacts/releases/release-2.2.0-b520be66` on `cemattypc-1` |
| Owed | #1932 (deployment ids not reported); #1970 settled by the after window above |

## Release 2.1.0 - 6 November 2026 (deployment live)

Release 2.1.0 deployed `dev` at the merge of PR 1953: the production Web plan moves from B1 to B2 (R711, #982), with R712 (keep releasing whenever needed) and the 5 November page p95 reading. A MINOR version (R687; #982 is `type:task`). Normal route; no migration; no outage beyond the restart; provision ran because the range touched `infra/`, and the plan read back `B2`, Basic, 1 instance. Under the operator's grant of 6 November 2026 ("approve", to the request naming the SHA, manifest, version, route, targets and provision). The push-to-`dev` run covered the exact SHA after one re-run of a failed SQL integration shard ("Revert Session Security Context cannot be called in this batch", a test that passed on the previous commit; the PR changed no source).

| Observation | Value |
| --- | --- |
| Source | `4089b220bbadfb6eed9e80e47a50130eb4faba53`, promoted from `a6b5cd38798664bf4963a1c8071dca21d7d816c2` after the smoke; `main` and the annotated tag `v2.1.0` read it back |
| Packages | manifest `DFB7230E61399DCB09FCC3824B5E630C45F083E524BA42F3CFB6FD42526BB664`; `web.zip` `7A6D211AC32DECF57A538773928499878FF7817D16480B10C548355B27E4DE88`; `worker.zip` `D7E4B543B9EC1FC8200D49A8741CBB288F8BD465DEE7DD97E51B06A1150CE1F0`; `classifier.zip` `9499A87B53C4C9305FC8C8353E56D2931E5261167547A019F7A98C0A56632DF4`; `efbundle` `F89B47C060FCE6057EC0929D1DC0FF31A0C8D37DC88BF277B187D378789D3428` |
| Migration | none; head `20261105120000_InspectionReportSendEndsTheWork` unchanged |
| Provision | `azd provision` succeeded in 121 s (deployment `pegasus-prod-1793954125`) |
| Deployment | Web OneDeploy `ab20d3e7-d719-4f79-b78f-305a96aa7807` succeeded 08:39:01Z, read back Running, ready and at the SHA and `2.1.0` on attempt 1; Worker `6c1f7dd0-1654-4651-819e-7dbc8070707d`; classifier `5fd7a91c-a896-4328-a555-19be7d4d985a`, `Running` (ids from the log; #1932) |
| Smoke | passed at 08:44:17Z; deployed package SHA equals `web.zip`; intake liveness last poll 08:40:00Z, subscription expires 2026-11-12 08:30Z |
| Test instance | serving `4089b220` at `https://cemattypc-1.tail432b53.ts.net/` (R684) |
| Evidence | `artifacts/releases/release-2.1.0-4089b220` on `cemattypc-1` |
| Owed | #1932 (deployment ids not reported); #1961 settled by the partial 9 November reading (R769) |

## Release 2.0.0 - 5 November 2026 (deployment live, destructive migration)

Release 2.0.0 deployed `dev` at the merge of PR 1944: #1936 (vehicle lookup R698–R701, report attach R702–R704, Inspection + Audit send R705–R707, the test-Case removal record R697), #1938 (R708) and #1939 (R709), which are instance-only, #1941 and #1943 (#1940: report attachments over 3 MiB; Graph's upload host is `outlook.office365.com`), #1942 (Previous total loss starts at −20 %, R710), #1944 (no CI run on the promotion PR) and the Release 1.0.0 record (#1934). Destructive route because the migration rewrites rows (R605), so a MAJOR version (R687); no provision needed. Window "now" during working hours, which departs from R605's "outside typical usage" on the operator's word, under the grant "Approve Release 2.0.0 as listed, window now". The push-to-`dev` run covered the exact SHA. #1857 recurred: after SQL, `azd provision` skipped ("Didn't find new changes"), the five Worker `Disabled` settings stayed `true`, and the smoke failed. On the operator's word they were set `false` at 15:34:57Z. The same line was re-run twice: the first re-run failed on an 18-minute-old poll; the second passed.

| Observation | Value |
| --- | --- |
| Source | `a6b5cd38798664bf4963a1c8071dca21d7d816c2`, promoted from `f41fd034db0551cb608deeac3162192dc6e5619c` after the smoke; `main` and the annotated tag `v2.0.0` read it back; PR 1937 reads merged |
| Packages | manifest `61E8B8D77D2BB3A31A55B69BD832DDA9551C3553EB46E551C1BB94FB675F4FB5`; `web.zip` `C950C1634E91C6FA2975AFA3BBE4C5DD8425E91DF6471B5EB5A6934DD3A19BD6`; `worker.zip` `4BF6B2EB740111E331589BECE52B6E0BA932B185C67116B6D051E336369DA26F`; `classifier.zip` `BB4DB1BE8F0010A8A44E96117DB3E22ABCA9569CA66959E218B6920A71304AFB`; `efbundle` `6E4A9FCC9433D508919E407706F7AFF62A5A6810C8BA6579111227F3403B7B8A` |
| Outage | classifier, Worker and Web stopped 15:24:29Z, 15:24:39Z and 15:24:48Z, read back `Stopped` and unserved; Web started 15:26:36Z; Worker and classifier started 15:29:51Z and 15:29:53Z; Worker functions disabled until 15:34:57Z |
| Migration | `20261105120000_InspectionReportSendEndsTheWork` (data-only UPDATE, forward only); head `20261104170938_BoxDocumentSeries` to it; restore point `2026-11-05T15:25:26Z` (earliest `2026-10-29T15:25:26Z`); 698 permission rows verified; QDOS26162-p read back `ReportSent`, entered 2026-11-04T15:27Z, and 0 Cases still match |
| Deployment | Web OneDeploy `e73f960a-e9aa-470b-979f-5f1facf83e98` succeeded 15:26:04Z (stopped site), read back Running at the SHA and `2.0.0` on attempt 1; Worker staged `5839aa18-37d4-4d55-bec2-02101444734e`; classifier `4973850f-1d5c-4d6e-9fbd-6244f915b6a5`, then `4443ef5d…` and `ea55af5a…` on the re-runs |
| Smoke | passed at 15:51:41Z; deployed package SHA equals `web.zip`; intake liveness last poll 15:50:00Z, subscription expires 2026-11-08 08:25Z |
| Test instance | serving `a6b5cd38` at `https://cemattypc-1.tail432b53.ts.net/` (R684); QCL26006-p's 6.4 MB report sent from it on #1943's head |
| Evidence | `artifacts/releases/release-2.0.0-a6b5cd38` on `cemattypc-1` |
| Owed | #1857 (the destructive route's provision skips; recurred), #1945 (a resumed run's record loses the earlier stages), #1932 (deployment ids not reported) |

## Release 1.0.0 - 5 November 2026 (deployment live)

Release 1.0.0 deployed `dev` at the merge of PR 1879 (release readiness: cutover governance, the hosted test instance's one host and its branch or pull-request serving, the `dev` to `main` process, Semantic Versioning and branch protection; R603–R606, R623–R629, R675–R696) and PR 1925 (#1906 each report counted once, R673; #1908 a capture with no Case is not Unidentified; #1922 the preflight's fetch output; #1924 the Release 142 record; #1873 the Glass's close dialog, R674). The first Semantic Version (R686): the Web App reported `0.1.0-alpha.1` before and `1.0.0` after. Normal route; no migration; no outage; provision ran because the range touched `azure.yaml` and `infra/main.bicep` (the `release` tag left the resource tags); under the operator's grant of 5 November 2026 ("approved, release 1.0.0", to the read-only run's request); the push-to-`dev` run covered the exact SHA. The approved run failed twice at pre-provision validation before any Azure write: this workstation's azd environment lacked seven `*_SECRET_URI` keys and `PEGASUS_CLASSIFIER_ACTIVATION` (#1931), restored from the live apps' Key Vault references with `azd env set` and confirmed by `azd provision --preview` (only `tags.release` removals), and the release worktree's copy of the environment had to be refreshed by hand (#1930).

| Observation | Value |
| --- | --- |
| Source | `f41fd034db0551cb608deeac3162192dc6e5619c`, promoted from `c11bd784cbef41901c00a8d3079eb5110d3ee799` after the smoke; `main` and the annotated tag `v1.0.0` read it back |
| Packages | manifest `FE1238D8690814B8F8CD0C7736B0B8855FD8D6FBDEEDF24EA5A3318D6DC2B7FA`; `web.zip` `504E5136D16E9B419AF450E5D2112DA490B1B96B06A71B1CF646A0D941759F54`; `worker.zip` `2ED22AA816221A9E0B748E8FFEBDF5F995C0CD6CA0F37C120D4F6FB7569166AF`; `classifier.zip` `3C4C72C2C161C880F525570753DA8908CE578A055C508C26AB554E8AA0591160`; `efbundle` `873F41AD55902F34CB6C10B1CCD514CF7D627D4A34B13579A689336604B2CC96` |
| Migration | none; head `20261104170938_BoxDocumentSeries` before and after |
| Provision | `azd provision` succeeded in 126 s (deployment `pegasus-prod-1793872968`) |
| Deployment | Web OneDeploy `75e1ac9c-6da4-482c-b809-544ec7c397dc` succeeded 10:05:15Z, the site read back Running, ready and at the SHA and `1.0.0` on attempt 1; Worker `config-zip` `cf6c5ae2-5068-4076-929f-51efd75ec631`; classifier `7055284c-033a-4d9c-b5d6-598cfed9817b`, `Running` |
| Smoke | passed at 10:13:47Z; deployed package SHA equals `web.zip`; intake liveness last poll 10:10:00Z, subscription expires 2026-11-05 14:00Z |
| Test instance | serving `f41fd034d` at `https://cemattypc-1.tail432b53.ts.net/` when the preflight and the approved run read it (R684) |
| Evidence | `artifacts/releases/release-1.0.0-f41fd034` on `cemattypc-1` |
| Owed | #1930 (the approved run reads the worktree's stale environment copy), #1931 (the preflight checks the environment's keys only in `-Execute`), #1932 (Worker and classifier deployment ids print as not reported), #1933 (the live `dev` ruleset still names the shard checks) |

## Release 142 - 4 November 2026 (deployment live, additive migration)

Release 142 deployed combine PR 1904 (#1868–#1903): a regenerated document files as the next Box version of its earlier file (#1894, R664); the v48 Send report composer dialog and the Original report card (#1903, R665–R672); the classifier agent reads each e-mail on its own and marks reviewed only on a verdict (#1887, R583/R584/R592); a vehicle-capture document never registers an Image Intake (#1889, R585); the Inbox copy of a mailbox's own reply is not intake (#1888, R582/R587); a QDOS Triage subject registration read after a comma (#1885); an Audatex line value with a joined `*` (#1901, R659); the Overview printed again first on the image pages (#1902, R660); the #1801 proof-checklist rows struck (#1884, R661); and the Release 135–141 records. Normal route after the additive migration; no provision; no outage, under the operator's grant of 4 November 2026 ("approved, release", to the read-only run's request); the combine PR's CI covered the merge tree, which equals `dev`'s. The first read-only run failed on uncaptured `git fetch` output in the preflight (PR 1922); it was repeated with that fix applied locally.

| Observation | Value |
| --- | --- |
| Source | `c11bd784cbef41901c00a8d3079eb5110d3ee799`, promoted from `8da7957cead9dc3c50ff30f3845b0d9ecceeb322` with SHA, manifest and route as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `84130BF77AA6C96F1DDF706273453C53177D649BC8B90CE8334F28CA31DBD759`; `web.zip` `4ABE7E7978CEA39B001AECD71705C191C270F7F8995D9C76E3C4A5C3CDD7CCFA`; `worker.zip` `C54457E030234368C8CA399CE5CB4A430DBD34E0F1C4BCFB09AE70D5C7210B0F`; `classifier.zip` `7B2DF7BD703B1F2AAA8DEBDC13A66465948144794CA352E8C58BE39144A6374E`; `efbundle.exe` `349F0E137020DF37E728DF3FF455243D7B7576A6162102503F56CD730089F156` |
| Migration | `20261104170938_BoxDocumentSeries` (nullable `CaseDocuments.SeriesIdentity` and its index) applied with Release 141's bytes live; head read back `20261104170938_BoxDocumentSeries` |
| Deployment | provision not run (no infra change, azd environment equal to Release 141's); Web OneDeploy `51a61d9e-3f37-4ff2-bd68-6044b109657b` succeeded 22:27:25Z, the site read back Running, ready and at the SHA on attempt 1; Worker `config-zip` `4b8e2674-a05f-43f0-b98d-5c903ba201b8`; classifier `cb2a806d-f968-4c22-b2ed-489010b816a6`, `Running` |
| Smoke | passed at 22:36:10Z; package SHA equals `web.zip`; intake liveness last poll 22:35:01Z, subscription expires 2026-11-05 14:00Z |
| Owed | PR 1908 (a mailbox capture with no matching Case becomes Unidentified under #1889, against R663; the fix awaits merge); PR 1922 (the preflight fetch fix); #1923 (the live checks for #1894, #1901 and #1903); the #1905 review's #1907 and #1909–#1921 |

## Release 141 - 4 November 2026 (deployment live)

Release 141 deployed PR 1899 (#1897): the Sent-evidence poll moves its cursor only at a page boundary and replays an item Graph presents again by identity rather than position, so a busy mailbox's Sent poll no longer stalls with `invalid_sent_source_item`; a poll with a failed mailbox is logged at Warning. The range also carried PR 1880 (CI test lanes on Linux, R657/R658), which deploys no code. Normal route; no migration; no provision; no outage, under the operator's grant of 4 November 2026 ("approved", to the read-only run's request); the PR's CI covered the merge tree, which equals the PR head's.

| Observation | Value |
| --- | --- |
| Source | `8da7957cead9dc3c50ff30f3845b0d9ecceeb322`, promoted from `ff91df4b899d5af3452bbf4057d2a9e7106b47e0` with SHA, manifest and route as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `6B42EB4C781F40FBA6C1B4578C909C83829DC80172D090BD56F2E4A378720A6D`; `web.zip` `5B88B6A73C5A9114AE4DC3A5906910E0F667597D20CEA9D787227190FDF056C5`; `worker.zip` `84E1546EF3863EB8F698D692DCC68EE186A805232E359BB9B5164DD50F646986`; `classifier.zip` `7B044DC65D86A9CE7949E1E261416A58D1C7576EEE1E335C81BF27E9784D799A`; `efbundle.exe` `F38AFDE0018397474EA3F3309E3F27A7DF7E0AD29F9BF567332E2541DF021FB4` |
| Migration | none; head `20261104120000_CaseReferenceSuffix` unchanged |
| Deployment | provision not run (no infra change, azd environment equal to Release 140's); Web OneDeploy `64965eb4-1cc3-4549-87f2-d0cd68fb8dc0` succeeded 12:48:12Z, the site read back Running, ready and at the SHA on attempt 1; Worker `config-zip` `c5a430f1-dd20-47b3-b50b-fe81fe795b68`; classifier `bbea7d87-a2a7-4251-95e5-946c8970de1f`, `Running` |
| Smoke | passed at 12:56:26Z; package SHA equals `web.zip`; intake liveness last poll 12:55:00Z, subscription expires 2026-11-05 14:00Z |
| Sent poll | desk@ `LastCompletedAtUtc` 12:57:00Z with no failure code, the first completion since 3 November 20:14Z; the first run under the release recorded six items at 12:54:06Z (one Unmatched, five quarantined re-presentations) and replayed the rest at their new positions. a.QDOS26157-p's 11:11:04Z send had been observed at 12:40:03Z, before the deployment, once Graph's live page shifted. QDOS26159-p's 12:07:49Z send (`51ac6fca…`) stayed Submitted because the stored position cursor had skipped its item: with the operator's approval, desk@'s `Cursor` was set NULL at 13:02:57Z (one row, between runs), the poll re-read from the activation boundary, observed the send at 13:03:06Z and completed at 13:03:20Z. Both Cases read Report sent |
| Owed | none |

## Release 140 - 4 November 2026 (deployment live, destructive migration)

Release 140 deployed PR 1893 alone: the temporary **Add -p to new Case/PO** switch, shipped on, which ends every newly minted Case/PO in `-p`; every existing Case/PO and Audit reference was rewritten once and their Box folders renamed (R656). Destructive route with one destructive migration and a short outage, under the operator's grant of 4 November 2026 ("approved, now"); the PR's CI covered the merge tree, which equals the PR head's.

| Observation | Value |
| --- | --- |
| Source | `ff91df4b899d5af3452bbf4057d2a9e7106b47e0`, promoted from `75152f80c6969eb42ceed628be15c7d91af77e0d`, with SHA, manifest, route and old Web SHA as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `BA1E53C94637A7E66499A8861904A26AB7659AD7A914E126AF3B57C1E1F8C3DD`; `web.zip` `A1855C361D8C8DF57091AB2694E8B41227F701D0E728FDAEF2CBDCB76533C3B1`; `worker.zip` `A421F945759BCE8C7870576FFD379180631413D83A8E20E09BDDD51C1661F825`; `classifier.zip` `5D1C73B6C9C2199E51291A0FD3732874589B6FA09EE86B25D58ABAC0E1AB6716`; `efbundle.exe` `C8EECD608484B9431B8E22121D9BC83103723AB5D6FD90A9B215EA47C0F611A9` |
| Migration | `20261104120000_CaseReferenceSuffix`, applied with the classifier, Worker and Web read back Stopped and unserved: it appends `-p` to `Cases.Reference` and `AuditReference` and to the matching `StaffNotifications` reference and reply link; forward only. Bootstrap census 698/490; head read back at the new id. 3 Cases on the estate, all rewritten |
| Deployment | Worker staged `470db9a7-45b4-4f69-8a52-a9397a764a27` before SQL; Web OneDeploy `0b011175-e2e5-4418-9fe0-7a8128dcc7a5` onto the stopped site at 10:37:09Z, read back Running at the SHA on attempt 1; classifier `f313f6ec-7b8e-41b3-a089-a91f6b094ca6`, again `9a8da9af-284b-45cb-875b-5b0a1a3dbaa9` on the resumed run |
| Provision | skipped as unchanged with the Worker Disabled settings left `true` (#1857), so the first smoke failed; `azd provision --no-state` set them `false` and the same `-Execute` line resumed |
| Smoke | passed at 10:48:31Z; package SHA equals `web.zip`; intake liveness last poll 10:45:00Z, subscription expires 2026-11-05 14:00Z |
| Box rename | the staged Worker ran the one-off pass before SQL and recorded 0 renamed (#1895); with the operator's approval that `ActionHistory` row was deleted and the Worker stopped and started 11:03:37–11:03:55Z (`az functionapp restart` did not recycle it); 11:04:10Z "3 Box folders renamed for 3 Cases", confirmed in Box by the operator |
| Owed | #1857 (provision skip), #1895 (rename pass ordering) |

## Release 139 - 4 November 2026 (deployment live)

Release 139 deployed PR 1883 alone: From is a default on every send, changeable to any send-ready Outgoing mailbox, preselected on the mailbox the message arrived in (for an instructions@ staff forward, the forwarding mailbox), else the Principal's Send from; Forward keeps the holding mailbox (R655). Normal route; no migration; no outage, under the operator's grant of 4 November 2026 ("PR now green, proceed on to merge to dev and release"); the PR's CI covered the merge tree, which equals the PR head's, so dev→main CI was skipped as the operator directed.

| Observation | Value |
| --- | --- |
| Source | `75152f80c6969eb42ceed628be15c7d91af77e0d`, promoted from `ac836fef5d80ce1b772428171b693162edcc8103`, with SHA, manifest and route as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `CD5365B2648EBA127952DA402991759503B6B2213E31C4A5F104C4DD3202699C`; `web.zip` `A301714CB5C4419D2E94AC7C23EE30E6934EE3FF6E200DEA765A2CE928DC6368`; `worker.zip` `49106136022E9A98205B8BCB2DC3109AFF85DDBD85831E023B0D8DA063B5F7BE`; `classifier.zip` `07E7CFCF6FFA9581BE95635AF907D3ED4B104CF35F9E1BB7C64034E61D2A4D05` |
| Migration | none (head `20261103120000_ImpactsEnteredByHand`); provision not run (no infra change, azd environment unchanged) |
| Deployment | Web OneDeploy `a8a1d9d4-1ef3-44f0-a621-9dd4253f9d2d` at 09:10:39Z, read back Running at the SHA on attempt 1; Worker and classifier `config-zip` `5ed42343-e314-42bb-81cf-ae921f2cc6ad` and `6d7083cd-60c8-4799-9b46-59c4bf97dc6f` |
| Smoke | passed at 09:19:25Z; package SHA equals `web.zip`; intake liveness last poll 09:10:00Z, subscription expires 2026-11-05 14:00Z; no send was made |
| Evidence | `artifacts/releases/release-139-75152f80`, logs `artifacts/release-139/` |
| Owed | none; #1881 is superseded by R655 |

## Release 138 - 3 November 2026 (deployment live)

Release 138 deployed PR 1878 alone: a Collision Engineers staff forward held in instructions@ is answered from the mailbox that forwarded it, or from the mailbox staff choose with the Principal's Send from first (R651–R654), with the Fable review's forwarded-recipient parse fix. Normal route; no migration; no outage, under the operator's grant of 3 November 2026 ("authority to deploy this granted and approved within this prompt now"); the PR's CI covered the merge tree, which equals the PR head's.

| Observation | Value |
| --- | --- |
| Source | `ac836fef5d80ce1b772428171b693162edcc8103`, promoted from `7a6a43b92f6db1c22a759d0b58932753c4649183`, with SHA, manifest and route as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `046EB12EAFFA3302D65DCC76C3CE4B19A2501964DDD3380BFB9F2FD2CB53BBA7`; `web.zip` `8D787D87FF7D7B1041A6B800728486DE7693EC2953F71DEA8772A68D056F1F23`; `worker.zip` `2D8877A053FB88559AAB3553C49C1C2ACCB2356BE359BA2362F26389C356F03A`; `classifier.zip` `CEF9EB0C0274C8F441285352CAED59CA56580A32295FA1B2329026B90ADFD009` |
| Migration | none (head `20261103120000_ImpactsEnteredByHand`); provision not run (no infra change, azd environment unchanged) |
| Deployment | Web OneDeploy `dfca3d40-1eaf-4bb7-9307-77861b36d350` at 18:58:10Z, read back Running at the SHA on attempt 1; Worker and classifier `config-zip` `9a4cab54-62c9-4f0c-a623-c7c633fbed12` and `df77d675-6d89-4a94-8163-6705b6c7975a` |
| Smoke | passed at 19:04:46Z; package SHA equals `web.zip`; intake liveness last poll 18:55:00Z, subscription expires 2026-11-05 14:00Z; no send was made (operator: desk@ is send-ready, "dont send anything") |
| Evidence | `artifacts/releases/release-138-ac836fef`, logs `artifacts/release-138/` |
| Owed | #1881 (the store and engine accept a cross-mailbox Reply for any message, not only an instructions@ staff forward) |

## Release 137 - 3 November 2026 (deployment live)

Release 137 deployed PR 1874 alone: v47, where the report needs at least one damage marker (R650) and an impact or a deliberate Skip impacts (R647–R649), and the Case page's Incident narrative spaces its sentences. Normal route; no migration; no outage, under the operator's grant of 3 November 2026 ("Deploy auth granted now"); the PR's CI covered the merge tree, which equals the PR head's, so dev→main CI was skipped as the operator directed.

| Observation | Value |
| --- | --- |
| Source | `7a6a43b92f6db1c22a759d0b58932753c4649183`, promoted from `7231a4b375c46d2a00aa700bdf1dc2f80c3aa453`, with SHA, manifest and route as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `6F58C82E8FA5CBD78B8A6A5424D552360477F2BACB43FAABCE1BEBD2F4CEBBC0`; `web.zip` `452C96FFAE7B02153DC1633A92A503CC0CE3794D43E7889D5AC12511863FA7C8`; `worker.zip` `955EA262A52A1EEA73FCA949C507EC0B205E18C76F2587FEE58330DD9D576F67`; `classifier.zip` `93832031AA201FF284471C937CFEEC08526E689AC6D2D45C53EDED665C53A3CE` |
| Migration | none (head `20261103120000_ImpactsEnteredByHand`); provision not run (no infra change, azd environment unchanged) |
| Deployment | Web OneDeploy `c41250e2-a0a8-4213-8226-45f2ee05a701` at 14:40:29Z, read back Running at the SHA on attempt 1; Worker and classifier `config-zip` `3433fc72-7379-486d-b57c-4a7b58cf6f83` and `390c1c9a-61ba-41f3-b4a6-46e7bd561e65` |
| Smoke | passed at 14:47:44Z; package SHA equals `web.zip`; intake liveness last poll 14:45:03Z, subscription expires 2026-11-05 14:00Z; `/diagnostics/version` and the served Damage script and styles carry the release |
| Evidence | `artifacts/releases/release-137-7a6a43b9`, logs `artifacts/release-137/` |
| Owed | #1876 (live walk of the v47 Damage journey) |

## Release 136 - 3 November 2026 (deployment live, destructive migration)

Release 136 deployed PR 1869 alone: the v46 impact entry, where staff enter each impact by hand (severity, location, note) and the damage markers are the report's picture only, superseding R639 (R642–R646). Destructive route with one destructive migration and a short outage, under the operator's grant of 3 November 2026 ("approved. proceed immediately"); the PR's CI covered the merge tree, which equals the PR head's.

| Observation | Value |
| --- | --- |
| Source | `7231a4b375c46d2a00aa700bdf1dc2f80c3aa453`, promoted from `fb4c5e741436ebfdb90da74bea4aef76056e29b2`, with SHA, manifest, route and old Web SHA as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `08BAB3B06767E4017B1119B03921D59682CA691E1E0F7D19B2D572B7B53D6DD2`; `web.zip` `BCDB7A4DCCF6C9C2666FE33DE0C33A362863DCC26005CBF847C97D82076A669C`; `worker.zip` `77745822B66640C0CB9B4BC18EFDBBF314CACC54FD0F55ACDDE89D5D0A9282A9`; `classifier.zip` `A2728734CCA4A669192651AFE95E408154655FBFF130631A3420111683C9513B`; `efbundle.exe` `7ACFCDE6DBCC3BB9185AA06C8AD686AB3AB52B791A98CDF323EE10534F7FA0D4` |
| Migration | `20261103120000_ImpactsEnteredByHand`, applied with the classifier, Worker and Web read back Stopped and unserved: it rewrites each `damage.impacts` value to marker discs and deletes the `assessment.impact_location` and `assessment.impact_severity` rows; forward only. Bootstrap census 698/490; head read back at the new id |
| Deployment | Worker staged `05b053cf-6987-40a4-9aeb-93c99eac2776` before SQL; Web OneDeploy `deba14e9-5a2c-4bcb-b7b5-c46bd7bf99e4` onto the stopped site at 11:50:32Z, Web read back Running at the SHA on attempt 1; classifier `config-zip` `ad56fdee-8436-468b-906f-360b4f19a842`, again `c2f4e571-89ae-4291-bb36-1a0c9aa96138` on the resumed run |
| Provision | the route's `azd provision` again skipped as unchanged and left the five Worker Disabled settings `true` (#1857), so the first full smoke failed; `azd provision --no-state` at 11:56–11:58Z set them `false`, and the same `-Execute` line resumed at the activated stage |
| Smoke | passed at 12:01:41Z; package SHA equals `web.zip`; intake liveness last poll 12:00:00Z, subscription expires 2026-11-05 14:00Z |
| Owed | #1857 (provision skip), #1870 (live check of the impact entry) |

## Release 135 - 2 November 2026 (deployment live)

Release 135 deployed combine PR 1866 (PRs 1859, 1853, 1855, 1860, 1862, 1861): the Release 134 record; a manual Case's instruction clearing when its last required item lands (R630, R631); the v44 Inbox message settings with the Case / PO picker in the link dialogs (R632–R637); Get valuation choosing its card (R638); touching damage bursts as one impact location (R639); and the v45 Report wording holding every report content choice (R640, R641). Normal route, no migration, no provision; no outage.

| Observation | Value |
| --- | --- |
| Source | `fb4c5e741436ebfdb90da74bea4aef76056e29b2`, promoted from `f6de68d1ad0578c4b3f4d80ff96ef65a575e68f7` under the operator's grant of 2 November 2026 ("the deploy is approved and auth'd"), with SHA, manifest and route as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `4E73CD38ED6AEC155BCF96B3C2424DF54542257C8ECCE811D5FAF3047E11D685`; `web.zip` `BA080ADAB7EB3C56A3806240175167711D4AD7A51E59E0EBEA20B2469AAC4735`; `worker.zip` `4F6CF643C2679A85790B804407AC75A3CFDE8CFCC4E6654CEA5207217F0D6568`; `classifier.zip` `7CC105C352617E86EDB356A10BCFE408C731714EA8686287A7A7662F62EB925C`; `efbundle.exe` `B1641252EAA70AFF894F112DA0D4BB63E06535C4E01F916BFB01427BEF23FD0A` |
| Migration | none; head `20261102154620_RemoveCaseContactAndClientNotes` |
| Deployment | Web OneDeploy `e236c78d-69f6-436a-a1c3-c40e0cf4b37b` at 22:35:31Z, read back Running at the SHA on attempt 1; Worker `config-zip` `31b8154d-cfa1-4b61-9201-31abcd171288`; classifier `config-zip` `cd0873ce-dd9d-4a21-8d9c-c0c9c7abb639` |
| Smoke | passed at 22:41:56Z; package SHA equals `web.zip`; intake liveness last poll 22:40:03Z, subscription expires 2026-11-05 14:00Z |
| Owed | #1867 (live checks of the changed journeys) |

## Release 134 - 2 November 2026 (deployment live, destructive migration)

Release 134 deployed combine PR 1856 (PRs 1843, 1854, 1840): the Release 133 record; the a.QDOS26157 report findings (R607–R616); and the v43 Case details, which bring the Claim source card and the Principal notes panel and remove the Case contact and Notes from client (R617–R622). Destructive route with one destructive migration and a short outage, under the operator's grant of 2 November 2026 ("deploy authorized and approved"); no restore point was recorded (operator: "not needed this time").

| Observation | Value |
| --- | --- |
| Source | `f6de68d1ad0578c4b3f4d80ff96ef65a575e68f7`, promoted from `b78a4f63c922b0a3bbd97079e57111e43e8a4db3`, with SHA, manifest, route and old Web SHA as the read-only run reported them; `main` and `dev` read it back |
| Packages | manifest `9511EDE4C55F4902CBD40898338BE2C5B7A1215F150DAD4961F245C42508AD1E`; `web.zip` `F2BF209C0AC38947E7890309A3AC0E0BF6391F66ED4F993E1C0E2C556A4F5176`; `worker.zip` `D6E53CF92CE2649A6B170B5A5A422AA767DBB48C40383BAC2315E7C6D072AD4C`; `classifier.zip` `843A9FD8DEA587EEBD9DB1D20210BF9EA2FF044C16D44FB4E09027863CC28B01`; `efbundle.exe` `9A378B86B4089887EC0D2571E1193BC8CD87DFFF30807F34C4B74F11D4272CD3` |
| Migration | `20261102154620_RemoveCaseContactAndClientNotes`, applied with the classifier, Worker and Web read back Stopped and unserved: it deletes the `contact_*` and `client_notes` CaseDataFields rows and drops the three `InstructionDrafts.FileHandler*` columns; forward only. Bootstrap census 698/490; head read back at the new id |
| Deployment | Worker staged `8fe0e991-a6b3-4356-b66a-87695a59adb6` before SQL; Web OneDeploy `d54b7cfc-d566-4df2-9ad4-8d46cfba3b25` onto the stopped site at 16:51:11Z, Web read back Running at the SHA on attempt 1; classifier `config-zip` `205a5b78-e3d8-49d1-a880-1884f12b9072`, again `82f43cd9-5d31-4b70-b099-7abec800a582` on the resumed run |
| Provision | the route's `azd provision` skipped as unchanged and left the five Worker Disabled settings `true`, so the first full smoke failed; `azd provision --no-state` at 16:57–16:59Z set them `false` (#1857), and the same `-Execute` line resumed at the activated stage |
| Smoke | passed at 17:02:42Z; package SHA equals `web.zip`; intake liveness last poll 17:00:00Z, subscription expires 2026-11-05 14:00Z |
| Owed | #1857 (provision skip), #1858 (live checks of the changed journeys) |

## Release 133 - 2 November 2026 (deployment live, additive migration)

Release 133 deployed combine PR 1841 (PRs 1815, 1817, 1818, 1823, 1824, 1825, 1832, 1838, 1839): one-off Cases for private customers under the PRIVATE record, which may also be an Audit `a.REG` on a shared repeat (R574–R581, R600, R601); Create case takes files, offers Audit and suggests Principal codes without PRIVATE (R594–R597, R602); every Case starts at a Good pre-incident condition (R598); the Unidentified record tidy (R599); no sender CSS or signature placeholders in message bodies; the MCP staff roster (R593); the combine-prs renumber script; and rulings R582–R592. Normal route after two additive migrations, no provision; no outage; the ordinary intake wipe followed.

| Observation | Value |
| --- | --- |
| Source | `b78a4f63c922b0a3bbd97079e57111e43e8a4db3`, promoted from `826c2aed70555ac68fd4d2ce0bde032901db206d` under the operator's grant of 2 November 2026 (SHA, manifest and route as the read-only run reported them); `main` and `dev` read it back |
| Packages | manifest `4F1F982BCCBB63F8AC3DAF63F3910A3C0C07662AC9C687A6D4C8EB0ABAD39A3D`; `web.zip` `5B4F16D8ABED2D46FE8803F7E78B226A5B6A92713C21DC6EA5511A2DA4C4D7C9`; `worker.zip` `036C031F73BB96988BEBF69D93C93BBF0530D316D9E60DC1D4AAF80242670CFB`; `classifier.zip` `904E7703CCBF0CFA879B94A02CE9B8A3D6DD32E737A9A863CFC2D90B787BC711`; `efbundle.exe` `829147FCEBA98A9482564378C13A79647A384248207A37D5FCD7FD9F000FEC4F` |
| Migration | the bundle applied `20261101120000_PrivateCustomerPrincipal` (column with default, check, PRIVATE seed) and `20261102120000_PreIncidentConditionDefaultsGood` (insert-only backfill) with the Release 132 bytes live; bootstrap census 698 permission rows and 490 effective runtime DML rows verified; head read back `20261102120000_PreIncidentConditionDefaultsGood` |
| Deployment | provision not run (no infra change, azd environment equal to Release 132's); Web deployment `204d5937-2932-419d-ab25-48f6b129f3a5`, the site read back Running, ready and at the SHA on attempt 1; Worker `config-zip` deployment `ae452745-f6ae-406c-bcd5-4118cc914e53` and classifier `92bb7730-4a0e-4f96-8742-084b98b664be`; classifier `Running` |
| Smoke | passed at 12:25:38Z; package SHA equals `web.zip`; intake liveness last poll 12:25:00Z, subscription expires 2026-11-05 14:00Z |
| Intake wipe | approved ordinary wipe right after the smoke. The Worker read back `Stopped` before execution and `Running` after it. The dry run just before execution found 1,048 blobs (1,038,989,001 bytes) in `pegcustody252ow37gij/transient-intake` and 84 tables / 6,568 rows in SQL `pegasus`, with the preserve list 39/39 found. The batch reported 6,576 affected rows including the mail-boundary update. Blobs remaining: 0; wiped tables still holding rows: 0; preserved rows after: 7,516. The mail cutoff is `2026-11-02T12:28:29.2816818+00:00`. Sequences were unchanged at 156/18/1, and presets, templates and image tags at 6/6, 3/3 and 4/4. `authentication-ring`, `box-links`, `pegtrans252ow37gij`, Outlook and Box were untouched; no `-ResetTestEstate` |
| Owed | #1842 (live checks of the changed journeys) |

## Release 132 - 30 October 2026 (deployment live)

Release 132 deployed PRs 1811, 1812 and 1813, merged into `dev` one after another: a new repair spec's first save keeps editing that spec (1811); the Inbox All tab lists every message, and unlinked mail with no category reads No Case Found (1812, R570, R571); and a Case-page commit carries the report wording only when it changed, so a quick second edit after Total loss is no longer refused (1813, #1800, R572, R573). Normal route, no migration, no provision; no outage.

| Observation | Value |
| --- | --- |
| Source | `826c2aed70555ac68fd4d2ce0bde032901db206d`, promoted from `e70e57bf334641c9bdcac24284c4b86aa430ae27` under the operator's grant of 30 October 2026 for the normal route with no migration and no provision (SHA and manifest as the read-only run reported them); `main` and `dev` read it back |
| Packages | manifest `5490A9C94C131505FF7D4B332865383328F2A766C4E8BC70EA51116441909A10`; `web.zip` `C8D0A002EAA0DF05CD420D306999F92F21753873D5A00D450D4F8102F2D6C168`; `worker.zip` `EF396D3B3CB712B37D579C9AD9DCEB5C83C8108A7E93F915FFD3A85B7D84BEDB`; `classifier.zip` `F78F360974FFDC2A51217BB8A9C4215B59392AD1FACEEA4E988866E016247D74`; `efbundle.exe` `27478843F64653723B336225478AA2F4EBD52E5AE6FEE5EB709B3BC65DA3AB63` |
| Migration | none; head `20261030120000_DeclaredUploadDocumentType` |
| Deployment | provision not run (no infra change, azd environment equal to Release 131's); Web deployment `05819026-a235-4347-89f4-59e1be6fefb4`, the site read back Running, ready and at the SHA on attempt 1; Worker `config-zip` deployment `22ac5fc8-da99-44d9-9ba4-83549e04f149` and classifier `7bf38b31-b53f-41c3-a46c-31c3af2df37c`; classifier `Running` |
| Smoke | passed at 20:14:13Z; package SHA equals `web.zip`; intake liveness last poll 20:10:00Z, subscription expires 2026-11-04 08:25Z |
| Owed | #1816 (the live checks of the three changed journeys); #1814 (the refusal message's wording, R573) |

## Release 131 - 30 October 2026 (deployment live, additive migration)

Release 131 deployed combine PR 1808 (PRs 1793 to 1796 and 1802 to 1806 over the merged lease PR 1798): requests to edit a Case with Accept, Deny and Take over anyway and the Automation Actor asking through `pegasus_edit_begin` (R550 to R558), the Inbox Type-column chips and one message view (R559, R560), the Pre-Pegasus case category with the two read-only old-system lookups and `Box__OldSystemRootFolderId` (R561), the Documents-tab Change type and the type chosen at upload (R562 to R565), the proof checklist run recorded and its file deleted, and the release skill rewritten around `scripts/Invoke-Release.ps1` (R566 to R569). First release run by that script: normal route after two additive migrations, provision once; no outage.

| Observation | Value |
| --- | --- |
| Source | `e70e57bf334641c9bdcac24284c4b86aa430ae27`, promoted from `0c2acf91bf57e9f11916b536a41478e684dc48e0` under the operator's standing grant of 30 October 2026 (SHA and manifest as the read-only run reported them); `main` and `dev` read it back |
| Packages | manifest `8381614EAA639AAD3CD13897D333C4C93D2B56D534F673D0FF6ADA64FB1786B8`; `web.zip` `62C9F6D977539ED5F02289BDF2BF20954279AD3C4C19B5C6BED7DF6C049FA77D`; `worker.zip` `9D9046608C13E03402BCB14AF4931B2DBDB22ECA1D34F9359D8C963B2FDAE7EE`; `classifier.zip` `9EFF6649514BDA8DDF89D2DDCFED436C2BA7C80E84935CBE3FC968495E614FBF`; `efbundle.exe` `CE4CA3CCE7DE3F2E0A35815D4E15F8C4B0F6541292F9BEB46162599982109F68` |
| Migration | head read `20261029200000_EditScopeRetainsItsClaim`; the bundle applied `20261030101326_CaseEditRequests` and `20261030120000_DeclaredUploadDocumentType` with the Release 130 bytes live; bootstrap census 698 permission rows and 490 effective runtime DML rows verified; head read back `20261030120000_DeclaredUploadDocumentType` |
| Deployment | `azd provision` in 127 s (adds `Box__OldSystemRootFolderId`); Web deployment `7362b61c-9a35-4ff2-8b25-fa1b854913a9`, the site read back Running, ready and at the SHA on attempt 12; Worker and classifier `config-zip` deployments (ids not reported by the CLI); classifier `Running` |
| Smoke | passed at 13:31:19Z; package SHA equals `web.zip`; intake liveness last poll 13:30:00Z, subscription expires 2026-11-04 08:25Z |
| Owed | #1809 (the live checks that need a signed-in session or a second client, the classifier dry run against folder `3220448509`, Exchange RBAC for the three unadmitted mailboxes, the Release 130 connector re-add); #1712 now walks this release's ledger |
| Evidence | `artifacts/releases/release-131-e70e57bf` (packages, `azd-env.sha256`, the read-only and approved run logs) |

## Release 130 - 30 October 2026 (deployment live, additive migration)

Release 130 deployed the edit-authority collapse to three concepts (PRs 1753, 1757, 1780, 1787, 1788, 1791, 1792; R514 to R524), the Administration walk fixes by page (PRs 1758 to 1760, 1762, 1765, 1767, 1769 to 1772, 1774, 1779, 1783; R527 to R543), the intake and Case fixes and features (PRs 1754, 1761, 1763, 1766, 1778, 1781), the automatic Glass's valuation at Case creation with its Administrator switch (PR 1786; R545, R546), one Automation MCP server at `/mcp` (PR 1789; R547 to R549, ADR-0087), the wipe fix (PR 1768), the rulings and records (PRs 1764, 1773, 1777, 1782, 1784, 1785) and a focus-ring style (PR 1790). Normal route after an additive migration identity; no outage.

| Observation | Value |
| --- | --- |
| Source | `0c2acf91bf57e9f11916b536a41478e684dc48e0`, promoted from `da599ad33b37adfc86b0363f91123fdf839ea794` after `MERGE AUTH GRANTED`; `main` and `dev` read it back; CI on the `main` push green |
| Packages | manifest `F670ADDBDE425FDA926BF24490F81F92DF4840B549FA37584927A601E0DC3EFE`; `web.zip` `370CFE550218F9232888C5B8CFB1614ADADAEE623B4F5D4C50027263528FA022`; `worker.zip` `7991664C01646349B44DC49E617B11489D55D30DEDFC28D4DA89052D1B4274E2`; `classifier.zip` `83C23BAC6D074832CE231DF97485CA629D02B657B4D0B3580F360FFF01D6D070`; `efbundle.exe` `8D008A0E5F71A2DCC34E83AE347937235F4196846897103532F740E1BB4BDDFF` |
| Migration | history read 245 rows at `20261028171919_Baseline`; the bundle applied `20261029120000_RemovedValuationPresetFreesItsLabel`, `20261029160000_WorkerReadsAutomaticValuationSwitch` and `20261029200000_EditScopeRetainsItsClaim` (248 rows); bootstrap census 698 permission rows and 490 effective runtime DML rows verified (the Worker's `SELECT` on `SendToAiControl`) |
| Deployment | `azd provision` in 1 min 38 s (deployment `pegasus-prod-1793349199`); the classifier's `PEGASUS_MCP_URL` read back `https://pegasus-prod-web-252ow37gij.azurewebsites.net/mcp`; Web OneDeploy `8571ee76-4a4d-4f51-9103-1d71a71cd538` (site started in 127 s, `/diagnostics/version` read back the SHA on attempt 1); Worker `4b1c9a9c-e50f-4e10-9f1f-593b98ad3028`; classifier `2d013809-bd83-408a-ab17-c39d992ad788` |
| Smoke | passed at 08:43Z; package SHA equals `web.zip`; intake liveness last poll 08:40:01Z, subscription expires 2026-11-04 08:25Z |
| Web start | `model build 18554 ms, first connection 1420 ms`; warm-up finished in 33,977 ms (key-ring 17,452 ms and oauth-certificates 19,432 ms alongside); figure added to #1775 |
| Owed | an Administrator removes the seven old connectors and adds one at `<origin>/mcp` with one consent (ticked scopes); the classifier read-back on `/mcp` with one connecting tick; `tools/list` sizes (classifier 7, full connector 69); the proof checklist not run (no signed-in session): #1776 |
| Evidence | `artifacts/releases/release-130-0c2acf91` (packages, build and route logs) |

## Release 129 - 29 October 2026 (deployment live, Baseline adopted)

Release 129 deployed the 28 October simplicity run: the one `Baseline` migration (PRs 1725, 1726) with production adopting it by history rows, the compiled model removed (PR 1727, R480), the index key-size rule (PR 1729), 38 Core use-case interfaces removed (PRs 1741 to 1745), one in-process cache mechanism (PRs 1748, 1750), the telemetry consolidation (PR 1749), the Triage-thread reply link (PR 1751), the three alert rules (PR 1752, #1355) and the documentation shrink (PRs 1734 to 1740, 1747, 1755, 1756). Normal route after an additive migration identity; no outage.

| Observation | Value |
| --- | --- |
| Source | `da599ad33b37adfc86b0363f91123fdf839ea794`, promoted from `3dec03615836fbe7cff29414b3b33286ab6a9ff4` after `MERGE AUTH GRANTED`; `main` and `dev` read it back |
| Packages | manifest `924570054EDE127457D579063016309E60DB94EAA011047C97D8573DC876F709`; `web.zip` `A25067DD33FC3E91790BEFF1F5DA56DEB26CADB3936DE64F00CEE5E139DB0A17`; `worker.zip` `83AB82270D4FF5A233E3256BE038BB97E5F1B2A4CCD1E3C58CB39FABE4093EDA`; `classifier.zip` `86AD7E834E235E12751F290D60AF2866FC2E4F9AAFD356B514CEAA87CEBB3B17`; `efbundle.exe` `B47148B5AD826E543F657D08A1474C1F3ECAB11DD717F9F845755E15EF599C47` |
| Migration | history read 243 rows at `20261028090000_ExternalWorkSourceCase` (not the 244 the recipe expected: the squashed denials migration never ran there and its four denials were already held, PR 1755); the adoption inserted `20261028160000_DenyApprovedMailboxSubscriptionsWrites` and `20261028171919_Baseline` (245 rows); the bundle printed "No migrations were applied"; bootstrap census 697 permission rows and 489 effective runtime DML rows verified |
| Deployment | `azd provision` in 2 min 1 s created `pegasus-prod-matching-failures` (sev 2, PT15M/PT15M), `pegasus-prod-chasing-failures` (sev 2, PT15M/PT1H) and `pegasus-prod-web-readiness` (sev 1, PT15M/PT15M), all enabled beside the two existing rules; Web OneDeploy `97dfde12-9f65-48d7-bdf6-6dcbd708ad3f` (the CLI reported Kudu 502 during the container recycle while Kudu recorded success; `/diagnostics/version` read back the SHA at 11:32:14Z); Worker `e77c2e93-3ecb-45a7-a86f-2549dd0592b0`; classifier `3350fc65-b523-488e-abce-71ace71f1c3f` |
| Smoke | passed at 11:37Z; package SHA equals `web.zip`; intake liveness last poll 11:35:03Z, subscription expires 2026-11-04 08:25Z |
| Web start | first start on the new package: `model build 17156 ms, first connection 1003 ms` (the release workstation built it in about 450 ms), warm-up finished in 46,818 ms, `case-page` left running at 16,020 ms; issue #1775 |
| Owed | the release proof checklist was not run (terminal release, no signed-in session): issue #1776; no alert has fired yet, so the three rules are provisioned, not proved |
| Evidence | `artifacts/releases/release-129-da599ad3` (packages, build and route logs) |
## Release 128 - 28 October 2026 (deployment live, additive migration)

Release 128 deployed the one Case combination model (PR 1689) and the one photograph rule (PR 1697), with the wipe and skill-script fixes (PRs 1705, 1704) and the simplicity rules and rulings register (PR 1710). Normal route after the additive migration `20261028090000_ExternalWorkSourceCase`; no outage.

| Observation | Value |
| --- | --- |
| Source | `3dec03615836fbe7cff29414b3b33286ab6a9ff4`, promoted from `5746b248864f331092f82b663c35e62f229e2df4` after `MERGE AUTH GRANTED`; `main` and `dev` read it back |
| Packages | manifest `512C98D2B557CD6E00BD70ABA970B42530551DF0DBEDC28332930EFA8E0010B4`; `web.zip` `92816878C1D9591253C8701AA229B2B76EBE5B4CE754A6B783F9DC4B4C95C5C7`; `worker.zip` `6F4855B81CF4993B2725D11DFC736C9E49072E8835905367227B745F49EC2338`; `classifier.zip` `64B24F7D5E9FBB8DE02A5F316E3E544184AF9F9367DFAE044335598EC8024B96`; `efbundle.exe` `320F43FE6589F5D39A7DCAB547A9E51596EF48D6B776F1721D05FF029BE43385` |
| Migration | head `20261027200000_RetainedMailReplyIdentityIndex` (242) to `20261028090000_ExternalWorkSourceCase` (243); bootstrap census 697 permission rows and 489 effective runtime DML rows verified |
| Deployment | `azd provision` found no changes (no deployment id); Web OneDeploy `665dc936-8062-4972-b73f-01bab7f377f0`, `/diagnostics/version` read back on attempt 1; Worker `cc0eccba-e0aa-418c-a4f2-77878544dac6`; classifier `99e9ecc9-d757-4948-86e3-c679c4814e13` |
| Smoke | passed at about 09:36Z; package SHA equals `web.zip`; intake liveness last poll 09:35:00Z |
| Live checks | a.QDOS26120 re-upload and Triage image merge on first reconcile: not run, issue 1711 |
| Owed | issues 1711, 1712 (Release 127's 1580/1100 px Inbox walk), 1713 (Release 126's Query Store after-window) |
| Evidence | `artifacts/releases/release-128-3dec0361`; driver `artifacts/releases/release-128-driver` |

## Release 127 - 28 October 2026 (deployment live)

Release 127 deployed [PR 1708](https://github.com/collisionengineers/pegasus/pull/1708): the Inbox
ledger row drawn as the v42 mockup draws it. After Release 126 the operator reported the ledger's
tick, Case and Type cells stacked on each other: `inbox.css` still carried v41's absolutely
positioned row tick, so the tick left the grid and every cell sat one column to the left. The row
had also been flattened against the mockup's row builder; it now carries the unread dot, the mono
Case link with the vehicle beneath, the category as its status chip with the work type beneath (or
the purple Query chip with its assignee, or plain Correspondence), the subject with its attachment
pill and one-line excerpt, the sender with the Principal, the received date with its clock, and
Reply beside Dismiss where the mailbox can send. The range from Release 126's `main` `5bc665966` is
2 pull requests and 7 files: the Release 126 record
([PR 1707](https://github.com/collisionengineers/pegasus/pull/1707)) and PR 1708 (`ccb5d7bd8`,
merged into `dev` as `5746b2488`).

The route was the normal one (release skill section 8). The migration identity was unchanged at
`20261027200000_RetainedMailReplyIdentityIndex` (242 applied) and no migration ran. Web, Worker and
the classifier are Running on the approved release and the full production smoke passed.

| Observation | Value |
| --- | --- |
| Source and packages | Version `0.1.0-alpha.1`, application source `5746b248864f331092f82b663c35e62f229e2df4`, the merge of PR 1708 into `dev`; `main` and `dev` both read it back. Manifest SHA-256 `61A32A373F63A966077DC4E213BAA186C534B75FDB58ED31EB7E720D3A6657D8` (schema 3, clean, Windows x64: `efbundle.exe`, rid `win-x64`, created 01:30:50Z); `web.zip` `8DABC048A1651769A06934E1F1BD3C5C4D1D8ACFC6C323B09712033EF98A9ED3` (113,784,077 bytes); `worker.zip` `72CDE85B6D6433311B1546139F0CD946B3BCE7398D4D7829318A7AAB17FA6ABC` (67,325,858 bytes); `classifier.zip` `A394CFCB619A04443EA678C743ECD94E4730F8E8B15CD5BF1DFCAE4BCECD67CA` (137,787,872 bytes); `efbundle.exe` `0A5ADEABBDC2C0653927D582ECD83735C58F68949BF01F3F794298909B92B6A2` (265,060,303 bytes). Built in a detached worktree at `../pegasus-worktrees/release-5746b248`; `Local`, `Artifact` and `PreDeploy` plan validations passed. Tools: .NET SDK `10.0.302`, Node `v24.15.0`, npm `11.14.1`, Azure CLI `2.88.0`, azd `1.34.1`. |
| Review and promotion | PR 1708 passed all 10 active CI checks (`changes`, `invariants`, `unit`, six `sql-integration` shards and `sql-integration-coverage`); its 63 `MailWorkspaceWebTests` also ran locally. One atomic leased promotion from `main` `5bc665966e89a5e884fe7cc46f1136bc348259e1` to `5746b248864f331092f82b663c35e62f229e2df4` after fresh `MERGE AUTH GRANTED` on that SHA; `main` and `dev` both read `5746b248864f331092f82b663c35e62f229e2df4`. |
| Migration | None ran. Identity unchanged at `20261027200000_RetainedMailReplyIdentityIndex` (242 applied). |
| Deployment | Azure CLI account `digital@collisionengineers.co.uk`. Serving Web before: `5bc665966e89a5e884fe7cc46f1136bc348259e1`, `0.1.0-alpha.1`; Web Running on `DOTNETCORE\|10.0`, Worker Running, classifier Running. The operator approved the manifest and the three targets. `PreProvision` passed and `azd provision` succeeded with no infrastructure change. `web.zip` deployed with `--clean true --restart true` (OneDeploy record `267f7416-d61c-4b94-a536-6c6f23162863` succeeded 01:34:58Z, package `20261028013435.zip`; the site started in 175 s under the CLI's tracker) and `Wait-PegasusExpectedWebSite` read back `Running`, `/health/ready` 200 and `5746b248864f331092f82b663c35e62f229e2df4` / `0.1.0-alpha.1` on attempt 1. `worker.zip` deployed (deployment `1c5be6f2-b797-46f1-893f-9234d5ed3ff1`); `classifier.zip` deployed (deployment `8aff845f-7cb1-44d7-bb8f-bb6c03e89f02`). |
| Smoke | Full smoke passed at about 01:40Z: Worker activation `approved-live-worker` (census all `false`); Web Running on `DOTNETCORE\|10.0`; active package `20261028013435.zip` SHA-256 equals the approved `web.zip`; intake liveness passed (last poll 01:35:00Z; Graph subscription expires 2026-10-31 08:25:00Z). |
| Behavioural check | None beyond the smoke: the ledger needs a signed-in staff session. The operator's view of `/Inbox` after this release is the proof; the browser walk at 1580 and 1100 widths named in PR 1708 is still owed. |
| Still owed | Release 108 to 126 owed items otherwise stand; Release 126's Query Store "after" window is still to be re-read. |
| PR states | PR 1707 and PR 1708 read Merged with their heads in `main` and `dev`. |
| Evidence | Exact artifacts retained at ignored `artifacts/releases/release-127-5746b248`; the driver scripts at `artifacts/releases/release-127-driver` (`release-preflight.ps1`, `release-promote-127.ps1`, `release-build-127.ps1`, `release-common.ps1`, `release-normal-127.ps1`). |

## Release 126 - 27 October 2026 (deployment live, destructive migration)

Release 126 deployed the signed-off v42 design round (`pegasus-design-archive` `v42_planning` at
`342e78b`; operator rulings of 27 October 2026) as six pull requests: assignable Case queries
([PR 1700](https://github.com/collisionengineers/pegasus/pull/1700),
[ADR-0085](adr/0085-mail-is-instructions-or-correspondence-and-queries-are-assignable.md)),
mail linking v2 with reply-header and claim-reference signals
([PR 1701](https://github.com/collisionengineers/pegasus/pull/1701)), the three mail categories,
the Inbox ledger and the message record's cog menu
([PR 1702](https://github.com/collisionengineers/pegasus/pull/1702)), the Work Centre's Design A
views computed on read ([PR 1703](https://github.com/collisionengineers/pegasus/pull/1703),
[ADR-0086](adr/0086-work-centre-views-are-computed-on-read.md)), the Upload record sheet
([PR 1699](https://github.com/collisionengineers/pegasus/pull/1699)) and the lead's review
follow-ups ([PR 1706](https://github.com/collisionengineers/pegasus/pull/1706)). The classifier
agent's prompt and tools changed with the categories. The range from Release 125's `main`
`e9b69340c` is 7 pull requests, 205 files, 8,791 insertions and 5,749 deletions, including the
Release 125 record ([PR 1695](https://github.com/collisionengineers/pegasus/pull/1695)).

The route was the destructive one (release skill sections 6, 7, 9 and 10) in a window the operator
opened at about 22:20Z. Four migrations were applied over `20261023160000_AppliedValuationCalculationRows`
(238 applied): `20261027120000_RetainedMailReplyIdentities` and
`20261027200000_RetainedMailReplyIdentityIndex` (additive), `20261027140000_AssignableCaseQueries`
(additive) and `20261027160000_ThreeMailCategories` (destructive, forward-only: every
`IntakeMailClassificationDecisions` row and `IntakeMailClassificationHistory` snapshot in the
categories `pre-instruction`, `images-received`, `case-update`, `query`, `billing`, `general`,
`not-client-related` and `internal-cc` became Unclassified with no category; `OpensQuery` was added
with default `false`, so no pre-existing decision carries it; `CaseQueries` rows were left alone).
The classifier, the Worker and the Web App were stopped and read back before SQL; the old package
was never started against the new schema. Web, Worker and the classifier are Running on the
approved release and the full production smoke passed.

| Observation | Value |
| --- | --- |
| Source and packages | Version `0.1.0-alpha.1`, application source `5bc665966e89a5e884fe7cc46f1136bc348259e1`, the merge of PR 1695 into `dev` on top of the six v42 merges; `main` and `dev` both read it back. Manifest SHA-256 `183E96AA8A4A9EA23F88C4F8DAE60988380AF20FB358996FF08B89F071F451D5` (schema 3, clean, Windows x64: `efbundle.exe`, rid `win-x64`, created 21:18:10Z); `web.zip` `2AB0CFA2547014786E5DEE3686A63A987B8AF494F4226497E59CEB5A47511CC6` (113,778,892 bytes); `worker.zip` `05EA867A93ED73F823E1A231313A3E3AC9CC02F8EBFF30059D8757FEFD954F14` (67,325,684 bytes); `classifier.zip` `ECFB7A44435BA6A085AEC37F1342F87B6F7FF6A4C5D3D755571E5447AAB803B5` (137,787,872 bytes); `efbundle.exe` `CAA11426D8FD076814F0AD3B110DFAD150C6E18E02960614A2B4184019987C5D` (265,055,183 bytes). Built in a detached worktree at `../pegasus-worktrees/release-5bc66596`; `Local`, `Artifact` and `PreDeploy` plan validations passed. Tools: .NET SDK `10.0.302`, Node `v24.15.0`, npm `11.14.1`, Azure CLI `2.88.0`, azd `1.34.1`. |
| Review and promotion | Each of the six v42 PRs passed review (reviewer-beam, and the lead's own line-by-line read, which found and fixed before merge: an untranslatable New cases read in PR 1703, an images-paired read of a payload the store never writes in PR 1703, the Inbox ledger rows leaving the arrow-key roving selector in PR 1702, and test fixtures whose removed categories had been renamed to `Cancellation` in PR 1702) and all active CI checks; one shard of PR 1703's final run was re-run after a runner LocalDB pre-login timeout. PR 1695 (docs only) was merged into `dev` first at the operator's agreement so this record stacks on Release 125's. One atomic leased promotion from `main` `e9b69340c8901daf04708dfdda2777e3bc9165cf` to `5bc665966e89a5e884fe7cc46f1136bc348259e1` after fresh `MERGE AUTH GRANTED` on that SHA; `main` and `dev` both read `5bc665966e89a5e884fe7cc46f1136bc348259e1`. |
| Approval | The operator approved the destructive route, this manifest, the targets (`pegasus-prod-web-252ow37gij`, `pegasus-prod-worker-252ow37gij`, `pegasus-prod-classifier-252ow37gij`, SQL `pegasus-prod-sql-252ow37gij`/`pegasus`), the old serving Web source SHA `e9b69340c8901daf04708dfdda2777e3bc9165cf` and a window starting at once ("now", about 22:20Z). |
| Containment | Azure CLI account `digital@collisionengineers.co.uk`. Section 6 precondition: Web Running on `DOTNETCORE\|10.0` at `pegasus-prod-web-252ow37gij.azurewebsites.net`, `/diagnostics/version` reporting `e9b69340c8901daf04708dfdda2777e3bc9165cf`, equal to the approved old SHA. The five-member Worker Disabled census (`PendingWorkRecoveryFunction`, `UnifiedWorkFunction`, `UnifiedWorkPoisonFunction`, `StagedArtifactReconciliationFunction`, `SentEvidencePollFunction`) was set `true` and the Worker-only smoke passed `disabled`; the approved `worker.zip` was staged (deployment `76415222-57a2-43d0-885b-cdd9e47e1327`) and the smoke passed `disabled` again. Classifier stopped and read back `Stopped`; Worker stopped and read back `Stopped`; Web stopped and read back `Stopped` with `/health/live` answering 403 on the first poll. The fresh pre-SQL read-back repeated all three (Worker `Stopped`, smoke `disabled` with classifier `Stopped`, Web `Stopped`, `/health/live` 403). |
| Migration | `PreMigration` gate passed. `efbundle.exe` (SHA-256 equal to the manifest's) ran from `src/Pegasus.Web` against `pegasus-prod-sql-252ow37gij.database.windows.net`/`pegasus` under the migration host environment and applied `20261027120000_RetainedMailReplyIdentities`, `20261027140000_AssignableCaseQueries`, `20261027160000_ThreeMailCategories` and `20261027200000_RetainedMailReplyIdentityIndex` (exit 0). `Invoke-AzureDatabaseBootstrap.ps1` verified 697 catalogued permission/denial rows and 489 effective runtime DML rows. Live head read back `20261027200000_RetainedMailReplyIdentityIndex`, 242 applied, equal to the manifest's `migrationIdentity`. |
| Staging and provision | azd environment guard: `AZURE_RESOURCE_GROUP` `rg-pegasus-prod`, all 21 secret URIs in `pegasusprodkv252ow37g`, `PEGASUS_WEB_LOCATION` unset. With the site read back `Stopped`, `web.zip` (hash re-verified) was deployed with `--clean true --restart false --track-status false` and the site read back `Stopped` again. `PEGASUS_WEB_ACTIVATION=approved`, `PEGASUS_WORKER_ACTIVATION=disabled`; `PreProvision` passed against the disabled Worker; `azd provision` succeeded in 1 min 26 s (deployment `pegasus-prod-1793140850`, 22:42:04Z); the Worker-only smoke passed `disabled`; the site was still `Stopped`. |
| Activation | `PEGASUS_WORKER_ACTIVATION=approved-live-worker`; `PreProvision` passed against the observed disabled Worker; `azd provision` succeeded in 2 min 6 s (deployment `pegasus-prod-1793140987`, 22:45:00Z). `az webapp start`; `Wait-PegasusExpectedWebSite` read back `Running`, `/health/ready` 200 and `5bc665966e89a5e884fe7cc46f1136bc348259e1` / `0.1.0-alpha.1` on attempt 6. Worker read back `Running` without a separate start. Classifier started and read back `Running`; `classifier.zip` deployed (deployment `5ba1a1b3-285e-4f2a-931e-b93e803e36c7`). OneDeploy record for the Web package: `5e1b2e6f-385d-470b-9db0-68a96e2c6602`, 22:40:04Z to 22:40:06Z, package `20261027223948.zip`. |
| Smoke | Full smoke passed at about 22:51Z: Worker activation `approved-live-worker` (census all `false`); classifier `Running`; Web Running on `DOTNETCORE\|10.0`; active package `20261027223948.zip` SHA-256 equals the approved `web.zip`; intake liveness passed (last poll 22:50:00Z; Graph subscription expires 2026-10-31 08:25:00Z). Worker `Graph__ChangeNotificationUrl` and classifier `PEGASUS_MCP_URL` read back the Web App origin (`/hooks/microsoft-graph/mail`, `/mcp/mail`); no MCP server path moved. |
| Behavioural check | None beyond the smoke's liveness line: the changed journeys (Inbox ledger, cog menu, Work Centre views, query assignment) need a signed-in staff session, which the release terminal does not hold. The first office use is the live proof; the Query Store "after" window below is to be read then. |
| Query Store | `READ_WRITE`. Read-only windows saved under ignored `artifacts/performance/`: `release-126-before.csv` (24 h to 22:20Z, 274 statements) and `release-126-after.csv` (from 22:40Z; 0 statements at 22:58Z because the runtime-stats interval had not flushed — to be re-read after the first day of use). The before window was read after the release, from Query Store's retained intervals, not snapshotted beforehand. |
| Consequences | Mail in the eight removed categories is now Unclassified; linked it is Case correspondence, unlinked it waits in No Case Found. Existing PAV-dispute decisions do not carry `OpensQuery`. Mail delivered during the window (about 22:20Z to 22:40Z) was carried by the five-minute recovery poll once the Worker resumed. |
| Still owed | Release 108 to 125 owed items otherwise stand. Operator questions left open at review: whether an empty VRM signal set should veto linking under v2 (it no longer does, D16). |
| PR states | PRs 1695, 1699, 1700, 1701, 1702, 1703 and 1706 read Merged with their heads in `main` and `dev`. |
| Evidence | Exact artifacts retained at ignored `artifacts/releases/release-126-5bc66596`; the driver scripts at `artifacts/releases/release-126-driver` (`release-preflight.ps1`, `release-preflight2.ps1`, `release-readback.ps1`, `release-promote.ps1`, `release-build.ps1`, `release-common.ps1`, `release-contain.ps1`, `release-migrate.ps1`, `release-stage-web.ps1`, `release-activate.ps1`, `release-querystore.ps1`). |

## Release 125 - 27 October 2026 (deployment live)

Release 125 deployed [PR 1694](https://github.com/collisionengineers/pegasus/pull/1694) (persists
and reuses the 1-year `brego-session` cookie in `authentication-ring/brego-session.json` across Web
host restarts and 24-hour AWS Cognito `USER_SRP_AUTH` token refreshes so Brego's browser
device-approval challenge is not re-triggered on container recycles or subsequent days;
[ADR-0084](adr/0084-brego-valuation-account-and-valuation-report.md)). The range from Release 124's
`main` `373dcc81a` is 5 commits and 8 files: the Release 124 record
([PR 1692](https://github.com/collisionengineers/pegasus/pull/1692), `f80c4c150`) and PR 1694
(`97fb9ffc3`, merged into `dev` as `e9b69340c`).

The route was the normal one (release skill section 8). Before deployment, the active 1-year
`brego-session` cookie (`sessionId: 5e51b371-4c5f-44f9-808c-b7911bbc2573`, expires
`2027-10-27T08:55:59.412Z`, minted after verifying OTP `355228`) was seeded to
`pegcustody252ow37gij/authentication-ring/brego-session.json` (`105 bytes`, `09:51:57Z`). The
migration identity was unchanged at `20261023160000_AppliedValuationCalculationRows` (238 applied),
and no migration ran. Web, Worker and the classifier are Running on the approved release and the
full production smoke passed.

| Observation | Value |
| --- | --- |
| Source and packages | Version `0.1.0-alpha.1`, application source `e9b69340c8901daf04708dfdda2777e3bc9165cf`, the merge of PR 1694 into `dev`; `main` and `dev` both read it back. Manifest SHA-256 `45576CDF261CC007265D586BAE231555849E5C85F32A797783908BCB4AD5AB64` (schema 3, clean, Windows x64: `efbundle.exe`, rid `win-x64`, created 09:39:34Z); `web.zip` `B114B14AA39FD0E8616099F755E4B6A6E53321EF6C4E5D4EA63F861532673689` (113,519,876 bytes); `worker.zip` `EC06A87201220DACC546F37BB0489D1EB7DAB2BDE2BA887DE5A565E606A66F23` (67,275,465 bytes); `classifier.zip` `3EC6084CEEE4CBFB71B5B911AA8671D30BB353F529FB759AEE0B9D6A2CBAF1FC` (137,787,687 bytes); `efbundle.exe` `3875158C50910D16475EF07EE289A422CD0612C0B639581145912C4A1A6964B8` (264,835,023 bytes). Built in a detached worktree at `../pegasus-worktrees/release-e9b69340`; `Local`, `Artifact` and `PreDeploy` plan validations passed. Tools: .NET SDK `10.0.302`, Node `v24.15.0`, npm `11.14.1`, Azure CLI `2.88.0`, azd `1.34.1`. |
| Review and promotion | PR 1694 passed independent code review (`correct`, 0 blocking findings) and all 10 active CI checks (`changes`, `invariants`, `unit`, six `sql-integration` shards and `sql-integration-coverage`), and merged into `dev` as `e9b69340c` at 09:29Z on 27 October. One atomic leased promotion from `main` `373dcc81aedd7ff1415090b4fb50486652ebc595` to `e9b69340c8901daf04708dfdda2777e3bc9165cf` at 09:30Z; `main` and `dev` both read `e9b69340c8901daf04708dfdda2777e3bc9165cf`. |
| Session seed | `pegcustody252ow37gij/authentication-ring/brego-session.json` seeded at 09:51:57Z (`105 bytes`) with the active 1-year `brego-session` cookie (`sessionId: 5e51b371-4c5f-44f9-808c-b7911bbc2573`, valid until `2027-10-27T08:55:59.412Z`) for `digital@collisionengineers.co.uk`. Cookie value is not recorded. |
| Migration | None ran. Identity unchanged at `20261023160000_AppliedValuationCalculationRows` (238 applied). |
| Deployment | Azure CLI account `digital@collisionengineers.co.uk`. Serving Web before: `373dcc81aedd7ff1415090b4fb50486652ebc595`, `0.1.0-alpha.1`; Web Running on `DOTNETCORE\|10.0`, Worker Running, classifier Running. `PreProvision` passed 09:52:51Z; `azd provision` succeeded 09:53:04Z (no infrastructure changes). `web.zip` deployed with `--clean true --restart true` (OneDeploy record `2a22a5a3-359b-40b7-9984-34d464ead415` succeeded 09:53:35Z, package `20261027095313.zip`), site started and `Wait-PegasusExpectedWebSite` read back `Running`, `/health/ready` 200 and `e9b69340c8901daf04708dfdda2777e3bc9165cf` / `0.1.0-alpha.1` on attempt 1 at 09:57:16Z. `worker.zip` deployed 09:59:18Z (deployment `4dc4b33f-1454-465a-9cd4-8d1fbb0b9d07`); `classifier.zip` deployed 10:01:24Z (deployment `8efb3208-bafa-42e6-801b-ec5ae49c11d5`). |
| Smoke | Full smoke passed 10:02:13Z: Worker activation `approved-live-worker`; Web Running on `DOTNETCORE\|10.0`; active package `20261027095313.zip` SHA-256 equals the approved `web.zip`; intake liveness passed (last poll 10:00:03Z; Graph subscription expires 2026-10-27 13:35:00Z); Worker disabled census all `false`. |
| Still owed | Release 108 to 123 owed items otherwise stand. |
| PR states | PR 1692 and PR 1694 read Merged with their heads in `main` and `dev`. |
| Evidence | Exact artifacts retained at ignored `artifacts/releases/release-125-e9b69340`; the driver scripts at `artifacts/releases/release-125-driver` (`build-and-validate.ps1`, `seed-brego-session-blob.ps1`, `stage-normal.ps1`). |

## Release 124 - 26 October 2026 (deployment live)

Release 124 deployed [PR 1688](https://github.com/collisionengineers/pegasus/pull/1688) (Brego's
Get valuation signs in to the Brego platform through the dedicated Brego valuation account, answers
`retail.high` and `trade.high`, fills an empty Case VIN, and files the **Brego Valuation Report**
PDF on the Case in the background with studio stock-image repair for broken 14×16 listing image
placeholders), which [ADR-0084](adr/0084-brego-valuation-account-and-valuation-report.md) records.
The range from Release 123's `main` `0ad8c6855` is 5 commits and 32 files: the Release 123 record
([PR 1680](https://github.com/collisionengineers/pegasus/pull/1680)), the two 26 October intake
wipe records on `docs/operations.md` (`109f71729`), and PR 1688 (`ed4516c45`, merged into `dev`
as `373dcc81a`).

The route was the normal one (release skill section 8). Provision added
`Brego__ValuationAccount__Email` and `Brego__ValuationAccount__Password` as versioned Key Vault
references without removing any setting required by the serving Release 123 package, followed by
`web.zip`, `worker.zip`, `classifier.zip`, and the full production smoke. The migration identity
was unchanged at `20261023160000_AppliedValuationCalculationRows` (SQL head read before deployment:
238 applied), and no migration ran. Web, Worker and the classifier are Running on the approved
release and the full production smoke passed.

| Observation | Value |
| --- | --- |
| Source and packages | Version `0.1.0-alpha.1`, application source `373dcc81aedd7ff1415090b4fb50486652ebc595`, the merge of PR 1688 into `dev`; `main` and `dev` both read it back. Manifest SHA-256 `F93155C925F3AA1B034B03D4B6B62142F90ED6C74B9734CD4BAC5A1B38907A59` (schema 3, clean, Windows x64: `efbundle.exe`, rid `win-x64`, created 15:26:24Z); `web.zip` `88220A8E9EFC6D233478CD2C5EB6D0D46A4314A00B0F05B2F20CA6CC29E25E9E` (113,511,423 bytes); `worker.zip` `BF4D3337A8CF37B0E2BEA7A6E4E707D1A315189802C1A3B394616D8C2F68EC1D` (67,271,611 bytes); `classifier.zip` `0C910A005AF40DF5156C28C679DB7AEAC6847117585CACC729A64417DF3EAED2` (137,787,687 bytes); `efbundle.exe` `EF10F9D7B7E5662B429030E52DA070D5AA9ED0B6E79351A2197164766825D3BA` (264,826,319 bytes). Built in a detached worktree at `../pegasus-worktrees/release-373dcc81`; `Local`, `Artifact` and `PreDeploy` plan validations passed. Tools: .NET SDK `10.0.302`, Node `v24.15.0`, npm `11.14.1`, Azure CLI `2.88.0`, azd `1.34.1`. |
| Review and promotion | PR 1688 passed an 8-reviewer `/review` pass with 0 findings and all 11 active CI checks (`changes`, `invariants`, `infrastructure`, `unit`, six `sql-integration` shards and `sql-integration-coverage`), and merged into `dev` as `373dcc81a` at 15:15Z on 26 October. One atomic leased promotion from `main` `0ad8c6855b62922c25f210f6b2e90b684cc34ee9` to `373dcc81aedd7ff1415090b4fb50486652ebc595` at 15:18Z; `main` and `dev` both read `373dcc81aedd7ff1415090b4fb50486652ebc595`. |
| Secrets and grants | Key Vault `pegasusprodkv252ow37g` gained `brego-valuation-email` (version `d4d6bd1ed65d4f1f8142544bf2688d2c`) and `brego-valuation-password` (version `8310aab6586744d8979905e2b655edcd`) at 15:31:04Z. The Web user-assigned identity `pegasus-prod-web-id-252ow37gij` (`f3b032cc-7591-4ea8-bd68-d165578c576f`) was granted `Key Vault Secrets User` at each secret's scope at 15:31:14Z. The `pegasus-prod` azd environment carries `BREGO_VALUATION_EMAIL_SECRET_URI` and `BREGO_VALUATION_PASSWORD_SECRET_URI` with those versioned URIs (15:31:16Z). Secret values are not recorded. |
| Migration | None ran. Identity unchanged at `20261023160000_AppliedValuationCalculationRows`; SQL head read before deployment: 238 applied. |
| Deployment | Azure CLI account `digital@collisionengineers.co.uk`. Serving Web before: `0ad8c6855b62922c25f210f6b2e90b684cc34ee9`, `0.1.0-alpha.1`; Web Running on `DOTNETCORE\|10.0`, Worker Running, classifier Running. `PreProvision` passed 15:32:07Z; `azd provision` succeeded 15:35:02Z (2 min 53 s, deployment `pegasus-prod-1793028736`), adding `Brego__ValuationAccount__Email` and `Brego__ValuationAccount__Password` as Key Vault references. `web.zip` deployed with `--clean true --restart true` (OneDeploy record `cefd5671-db6c-4a06-8aa8-ef54eee5ccb9` succeeded 15:36:21Z, package `20261026153534.zip`; the CLI's default 600 s startup tracker timed out on the client side while the site restarted, and `Wait-PegasusExpectedWebSite` read back `Running`, `/health/ready` 200 and `373dcc81aedd7ff1415090b4fb50486652ebc595` / `0.1.0-alpha.1` on attempt 1 at 15:47:50Z). `worker.zip` deployed 15:49:30Z (deployment `9374e43b-8418-4906-809c-f775b502ae0b`); `classifier.zip` deployed 15:51:40Z (deployment `46d15e58-597d-4fb8-a054-daffa08b302d`). |
| Smoke | Full smoke passed 15:52:36Z: Worker activation `approved-live-worker`; Web Running on `DOTNETCORE\|10.0`; active package `20261026153534.zip` SHA-256 equals the approved `web.zip`; intake liveness passed (last poll 15:50:02Z; Graph subscription expires 2026-10-27 13:35:00Z); Worker disabled census all `false`; Web `Brego__*` settings afterwards: `Brego__ValuationAccount__Email` and `Brego__ValuationAccount__Password`. |
| Live proof | After verifying the initial device-approval OTP (`067939`, [issue 1691](https://github.com/collisionengineers/pegasus/issues/1691)) for `deviceId` `c1e1ff9f-5081-4eb6-a94f-2567cfd88e8b` on `digital@collisionengineers.co.uk`, pressing Get valuation on Case `a.QDOS26120` (`a49c2f3b-a373-4985-9632-64eab119c303`, registration `SH65HTL`) recorded `CaseValuations` row `69c2c474-6eac-4f97-b88c-7e1fa05fe58d` (`Source=Brego`, `RetailValue=5005.00`, `TradeValue=2999.00`, `GuideMonth=2026-10-01` at 16:00:18Z) and filed `Brego valuation SH65HTL 2026-10.pdf` (3,079,413 bytes, SHA-256 `5f2bbc58477abe595ac2f933529e1d015f3e0e3bf493c0fefb38eeb9729c7861`, occurrence `guide-valuation-report:Brego:brego-valuation:5b270c21-4b51-42f9-b673-099f3a4d3d91`, Box file `2550663443078`) in Box custody at 16:00:33Z. |
| Still owed | Release 108 to 123 owed items otherwise stand. |
| PR states | PR 1680 and PR 1688 read Merged with their heads in `main` and `dev`. |
| Evidence | Exact artifacts retained at ignored `artifacts/releases/release-124-373dcc81`; the driver scripts at `artifacts/releases/release-124-driver` (`setup-keyvault-and-azd.ps1`, `stage-normal.ps1`, `finish-stage-normal.ps1`). |

<a id="approved-box-integration-test-target"></a>

## Approved Box custody root

Box folder `405543781910` ("pegasus") is the production custody root: all case
folders are created only under it, and the deployed configuration carries it.
Folder `392761581105` is the only eligible controlled integration-test
boundary, confined to an approved disposable test subtree. Folder
`425169015650` is the local-test custody root a hosted `DevelopmentOffline`
run writes under when `Features:LiveBoxCustody` is on (approved 2026-10-07);
its holding folder is created by the operator beneath it. None of these
folders is standing write authority. The exact-target approval and invocation checks are
owned by the [runbook's operational authority](runbook.md#operational-authority).
The activated production caller is confined to case-scoped objects under the
configured root and has no move, copy, or share operation, and no delete
except the abort of an upload session that was not committed (operator ruling
of 16 October 2026). Failed attempts remain visible for authorised staff
retry; there is no automatic business retry.

Production server authentication uses the retained `box-config-json` JWT
configuration and `box-client-secret` Key Vault secrets. The Box SDK obtains and
refreshes short-lived authorization headers at runtime; a static access token is
not an accepted setting or deployment input. Since release 3 both hosts resolve
their own copy of these secrets server-side only — the Worker through app
setting Key Vault references and the Web through Key Vault-backed Container
Apps secrets, each via its own managed identity (see the
[production environment Secrets record](operations.md)) — never
client-side.

The intended application staff accounts are Pegasus Identity accounts. The DevelopmentOffline profile authenticates its deterministic local Administrator fixture and enforces its Administrator role. Application staff identity initialization remains a separately controlled application operation; Entra users must not be assumed. Third-party credentials must never enter tracked settings, command-line arguments, prompts that may be retained, terminal output, telemetry, or business history.


## Support and incident response

Alex provides first-line application support and initially receives security,
availability, failure and cost alerts. Additional recipients are configuration,
not code changes. Critical incidents are acknowledged immediately while Alex is
in the staffed office; outside staffed hours, response is as soon as reasonably
possible. This records the support arrangement, not an invented 24/7 SLA.

Three Azure Monitor rules page the action group (`infra/modules/platform.bicep`):
`pegasus-prod-web-http5xx` (Sev1) fires when the Web App returns more than
one HTTP 5xx in a five-minute window, and `pegasus-prod-application-exceptions`
(Sev2 since 15 September 2026) fires on a correlated Web or Worker exception
signature in a fifteen-minute window. The first two auto-resolve. Before the tuning
each fired on a single event and paged several times a day on transient
faults.

The third rule, `pegasus-prod-telemetry-daily-cap` (Sev3, added 11 October
2026), fires when billable ingestion since 00:00Z reaches 80 percent of the
daily cap, which `telemetryDailyCapGb` sets for the component and the
workspace. It watches the component cap that resets at 00:00Z, not the workspace
cap that resets at 03:00Z, and does not auto-resolve. It fires daily until the
`AppTraces` volume is cut. The portal 90 percent warning email stays as it is.

Read-back on 11 October 2026 (18:52Z), read-only,
`az monitor app-insights component billing show`: cap 0.5 GB, `resetTime` 0,
`warningThreshold` 90, `stopSendNotificationWhenHitCap` false.

Causes seen in the 7–14 September window and their disposition: the Case
list's "Confirmed vehicle fields exist without a confirmed vehicle
registration" throw was removed by `6d51c993d` (Release 44) and last fired on
10 September before that release; the content cache's `409 BlobAlreadyExists`
on a concurrent preview, the Intake Source and Asset `500` while Box custody
was still pending, and unretried transient SQL faults are fixed by the
alert-causes change (15 September). Transient SQL faults retry only outside a
store transaction; inside one they surface as before.

Emergency production access is Alex initially, plus specifically designated
Administrators or Azure operators. Exact credentials and grants are not stored
in this file. Read-only inventory and external mutation have different authority.

## Retained evidence and recovery basis

[The baseline operations record](https://github.com/collisionengineers/pegasus/blob/af1625fae8ac8018054c95e988907f6c44fa4639/docs/operations.md)
retains the prior release ledger, failed attempts, hashes, rollout limitations,
rollback artifacts and old cost observations through release 38. The dated
historical release-39 entry above supplements that ledger with PR #676-recorded
evidence and its explicit limitations; neither record is a fresh observation.
Use the exact applicable release evidence when selecting recovery; do not infer
rollback compatibility or a deployed repair from a later source fix.

A new observation records UTC time, environment, artifact/revision, migration,
observed activation and the checks actually performed. A release can change
deployable infrastructure, dependencies, schema or runtime configuration even
when no file under `src/` changes. Update this summary with observations, not
future requirements or a second ticket-status ledger.

No fresh full-day workload, excluded capacity/soak run, external-provider
acceptance or disaster-recovery exercise is claimed by this documentation change.
Historical evidence remains historical; an unresolved incident stays explicit
until an observation establishes its disposition.

## Current estate choices

The current Web warm settings are the operator's chosen configuration, not an
architectural minimum. That supplies no permission to change settings or
clear an estate outside the current task's authorization.
