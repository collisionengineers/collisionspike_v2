# Principal API

The Principal API is the machine surface a Principal's own systems use to
send Collision Engineers new instructions, with their files, and to read
back what became of each one. It is create-only: it never changes, links
material to or reads an existing Case. Administrators issue and manage each
Principal's credential. The wire contract Principals integrate against is
[`principal-api.openapi.yaml`](../engineering/principal-api.openapi.yaml).

## In short

- One credential per Principal; the credential decides the Principal, and
  nothing in a request can name another.
- A submission is accepted, becoming a Case or a Triage Case under the
  credential's Principal, or rejected. Staff never sort it.
- The Principal states its instruction in JSON; Pegasus does not read the
  values back out of its files, except an Audit's original report.
- Every answer under `/api/principal/` is JSON or a problem document, never
  a sign-in redirect or an HTML page.
- A Principal reads only its own submissions; another Principal's is
  indistinguishable from one that does not exist.

## The surface

| Method and path | Does |
| --- | --- |
| `POST /api/principal/v1/submissions` | Submit one instruction |
| `GET /api/principal/v1/submissions/{id}` | Read one submission's result |

- The surface exists only where `Features:PrincipalApi` is on; deployed
  estates turn it on. With it off, every path under `/api/principal/` is a
  404 problem document.
- It takes only a Principal credential as a bearer token: no cookie, no
  session and no staff identity. A Principal credential is accepted nowhere
  else. It gives no staff access, no Case search or read and no workflow
  change.
- Every answer under `/api/principal/` is the contract's JSON or an RFC 9457
  problem document:

| Situation | Answer |
| --- | --- |
| No route matches (unknown path, another version, an id that is not a UUID) | 404 |
| A method the route does not take | 405, with `Allow` |
| Request unreadable by the server (truncated, malformed, too slow, too large) | 400, 408 or 413 |
| Rate limit reached | 429, with `Retry-After: 60` |
| Fault | 500 |

- Requests are limited to 60 a minute per calling address, shared by POST
  and GET. The limiter runs before authentication: a presented key id is
  only a claim, so partitioning on it would let a caller spend another
  Principal's budget or mint a fresh budget per request. A refused request
  is recorded as `principal_api_rate_limited`.

## Credentials

A credential is `pgs_<key id>_<secret>`, presented as
`Authorization: Bearer pgs_<key id>_<secret>`.

- An Administrator manages it on the Principal's record in Administration ›
  Contacts: Generate (first issue), Reset, Pause, Resume and Revoke. Each
  acts on the click and goes into permanent history.
- The secret is shown once, at issue or reset, and never again, even on an
  exact replay. Only its hash is kept; the secret never goes into history,
  URLs or temporary page state, and the response is not cached.
- Issue is refused for an inactive Principal. A reset replaces the key, so
  the old secret stops working the moment it commits; resetting a paused
  credential makes it active again, and a revoked credential may be issued
  afresh, which clears the revocation.

| State | Submit | Read own results |
| --- | --- | --- |
| Active | Allowed | Allowed |
| Paused | 403, recorded as `principal_credential_paused` | Allowed |
| Revoked | 401 | 401 |

- An unknown key, a wrong secret, a revoked credential or an inactive
  Principal is refused with 401 and a security event,
  `principal_credential_rejected`; a request with no credential is recorded
  as `principal_credential_missing`. The event names the key id when one
  was well formed, and never the secret.
- A paused credential is refused before Pegasus reads the request body.

## Submitting an instruction

`POST /api/principal/v1/submissions` takes `application/json` (anything
else is 415) and a required `Idempotency-Key` header.

**Idempotency.**

- The key is 1 to 200 characters after trimming, never expires and is
  scoped to the Principal; the submission's identity is derived from the
  Principal and the key.
- A repeat under the same key with the same body returns the first receipt
  (200, `replayed: true`, no `Location`). The same key with a different body
  is 409 and retains nothing new. Once the submission's body is retained the
  comparison is on the exact bytes; before that, on the declaration, so a
  retry after a failed retention may resend its files.
- A key names one instruction, so a Principal uses a fresh key for each new
  instruction and the same key only to retry that request. The contract
  suggests a UUID or the Principal's own instruction id, not a bare claim
  number, because one claim can be instructed more than once.

**The body.** The Principal states its instruction; Pegasus records each
declared value as stated.

- **Principal.** The credential establishes it. Nothing in the body names
  or selects a Principal.
- **Case type** (`caseType`, required):

| `caseType` | Becomes |
| --- | --- |
| `inspection` | An Inspection Case |
| `audit` | An Audit Case (another firm's report) |
| `auditreport` | An Inspection and Audit Case (Collision Engineers audits its own report) |
| `triage` | A Triage Case with a `t.` Case/PO ([intake](intake.md)) |

- **Audit.** An `audit` must state `originalReportVerdict` (`repairable` or
  `total-loss`) and may carry the report itself as `originalReport`, beside
  `files`. The verdict records the assessment and fills Repairable status
  when the Case is created, with or without the report. Without the report
  the Audit shows **Original report missing** until one is filed; a filed
  report fills its other Original report cells (and the mileage when none
  was declared) and never clears the declared verdict. The Audit's
  reference is the `a.` value, which the verdict never changes
  ([cases](cases.md)). Every other type is refused (400) for either member.
- **Vehicle registration** (`vehicle.registration`) is required for every
  type, `triage` included: without it the request is 400 on that field and
  nothing is retained.
- **Other details** (claim number, claimant, vehicle, incident, inspection,
  VAT status) are optional. A missing claimant name or claim number, or
  other missing detail, leaves the Case Not ready, as for an e-mail
  instruction ([intake](intake.md)).
- **Mileage unit.** `vehicle.mileageUnit` takes miles or kilometres in the
  spellings the Case odometer reads and is stored as `miles` or
  `kilometres`; anything else is 400.
- **Repairer and Claim source.** `repairer` (`name`, `address`) and
  `claimSource` travel as the review fields e-mail intake prints for them,
  so the same rule decides the link: a name that is an active Repairer's,
  ignoring capitals, or an active Claim Source's, by name key, links the Case
  to it ([contacts-and-access](contacts-and-access.md)). An unmatched
  repairer name and address stay the Case's own facts; an unmatched claim
  source is not recorded ([contacts-and-access](contacts-and-access.md)).
- **Notes.** `notes` becomes one timeline note on the Case in the
  Principal's name once the Case exists, whichever route creates it
  (automatic allocation or a reasoned retry), under the receipt's operation
  key so it is written once. A Triage's note is not written.
- **No instruction date.** The Case's Received date is the day Pegasus
  received the submission. The body has no `instructionDate`.
- **Files** (optional, zero or more): each a `fileName` and base64
  `contentBase64`. The extension is the file type, as on every intake
  route, and must be one the intake reader opens. Nothing else is declared
  about a file; Pegasus sorts its role as it sorts an e-mail attachment's
  ([documents](documents.md)). A `fileName` that is blank, too long, holds
  `/`, `\`, `:` or a control character, or is `.` or `..`, is refused with
  400 on `files[n].fileName` (or `originalReport.fileName`), by the same
  explicit rules on every host.

**Reading the JSON.** The request is read strictly: a number sent as a
string, or a member sent twice, is 400 on `body`. A member the contract
does not name is ignored. A malformed or out-of-bounds field is 400 with
`field` naming it; text is normalised and bounded as the Case stores it.

**Limits** (counting the original report):

| Limit | Value | Over it |
| --- | --- | --- |
| Request body | 42 MiB | 413 |
| Files | 20 | 413 |
| One file, decoded | 10 MiB | 413 |
| All files, decoded | 30 MiB | 413 |
| `Idempotency-Key` | 200 characters | 400 |

**Receipt.** 201 with `submissionId`, `receivedAtUtc`, `principalReference`
(the declared claim number) and `replayed: false`, and a `Location` header,
the moment the submission is durably received and before any processing.
If the submission cannot be retained the answer is 503 and the Principal
retries with the same key.

## What happens to a submission

- One submission is one intake receipt on the `principal_api` source
  channel, bound to the credential's Principal. The retained source is the
  request exactly as it arrived, and its files are the receipt's
  attachments, the same shape as an e-mail instruction, which is how an
  Audit finds its original report among its own evidence. It enters the
  same durable intake path as a staff upload ([intake](intake.md)).
- The Principal is the recorded actor in permanent history. A submission is
  accepted once: if a crash separates the accept writes, the reconciliation
  timer writes the `Accepted` history row once intake retention exists, and
  that row says when the submission was received and that recovery
  completed it.
- Every declared value is written to the Case with the provenance Principal
  API, distinct from extraction and staff entry, and shown as such. The
  channel never changes extraction, eligibility or allocation: a definitive
  declaration follows the same Case-creation path as an equally definitive
  e-mail.
- **Existing Case.** The Case-match check runs on the declared claim
  number, registration, claimant and incident date, for every Principal (a
  Principal with no e-mail instruction profile is matched, and its Cases
  indexed, by the default full-reference normalisation). A unique or
  ambiguous match fails the
  submission with `principal_existing_case_match`: no Case or PO is
  allocated and no existing Case is linked to or changed. Updating a Case
  through the API is not offered.
- **Accepted or rejected.** A submission is never left for staff to sort.
  Staff and the Automation Actor may not create a Case from it, correct its
  draft or Principal, link or unlink it, open a Triage for it by hand or
  register images from it. Evaluating it again and the reasoned allocation
  retry keep the credential's Principal. A source with no retained
  submission binding fails with `principal_submission_unreadable` rather
  than waiting for sorting. A technical failure that can be retried stays
  in processing.
- **The Case keeps the Principal.** A Case that came in through the API is
  not offered Correct principal; a mistaken instruction is closed or
  rejected ([cases](cases.md)).
- A `triage` submission opens a Triage Case under the credential's
  Principal. The receipt is not linked to the Triage Case as a Case
  instruction source, and no other Case is allocated for it.

## Reading the result

`GET /api/principal/v1/submissions/{id}` returns:

| Member | Meaning |
| --- | --- |
| `status` | `Received`, `Processing`, `Complete` or `Failed` (the intake work vocabulary) |
| `decision` | The intake decision; `CaseCreated` once a Case or Triage Case exists |
| `allocationFailure`, `failureCode` | Why processing did not allocate, for example `principal_existing_case_match` |
| `caseReference` | The Case/PO once allocated, or the Triage Case's `t.` reference |

- A submission that does not exist, or belongs to another Principal, is a
  404; the two cannot be told apart.
- The result names a Case or Triage only when it is the credential's
  Principal's, and names none once its Case was unlinked.
- For a `triage` submission the result reads `CaseCreated` with the `t.`
  reference once the Triage Case exists; the receipt and the Intake log
  keep their own words.
- A result is not proof that any reply was e-mailed.

## Returning reports to a Principal

- Each Principal has an Administration setting for how its report goes: by
  e-mail, by API, or both. The same setting decides how a rejection from
  Close case goes. The API return is off by default and on for PCH only;
  each further Principal is an explicit decision.
- The return is part of the send staff make: it goes when staff send the
  report, so it is not an automatic send.
- For a Principal whose setting is API only, API delivery is the Report sent
  evidence. Pushed, the Principal's success answer moves the Case to Report
  sent, and a refused or failed delivery leaves it short of Report sent and
  visible to staff. Pulled, publishing the result when staff press Send
  counts, as an e-mail's Sent item does
  ([reports-and-sending](reports-and-sending.md)).
