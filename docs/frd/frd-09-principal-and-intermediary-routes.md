# FRD-09: Principal and intermediary routes

> Owner capabilities: API-01 to API-04, INT-04 · Source PRD: [Pegasus product requirements](../prd/pegasus-product.md) · Design: [design](../design/README.md)

## Short version

- Who sent it, which route it came by, and which Principal it is for are
  separate facts. A matching domain never picks a Principal on its own.
- The Principal API is create-only. A Principal states its instruction in JSON
  with its files attached; Pegasus does not read the values back out of a
  document.
- Twenty-four Principal email routes are accepted, each tied to exact domains
  or mailboxes. No wider domain matching is allowed.
- A message links to an existing Case automatically only when exactly one
  Case matches and nothing contradicts it. Several matches fail closed.
- Route rules never overlap. An overlap is a defect, not a tie-break.

## Purpose

This document owns how work reaches Pegasus from Principals and
intermediaries: the Principal API contract, the accepted email routes, the
QDOS Triage tells, and the rule that routes must not overlap. It serves the
PRD outcomes for safe, attributable intake from every accepted Principal.

A route reaches Unidentified only with image material that is kept but whose
unique owner or destination cannot be shown; a reasoned refusal of it is a
closed Unidentified item. An e-mail with no Case waits in the Inbox's No
Case Found scope and is refused by Dismiss; other non-image material gets
no item
([FRD-02](frd-02-intake-and-source-identity.md#unidentified-destination-and-reference)).
A technical failure that can be retried stays in processing.

## Principal and intermediary routes

Principal identity, intermediary identity, route identity and Principal or
domain-suffix association are four separate facts. The versioned
Principal/domain package is evidence under `reference/` only; the database
snapshot of it was dropped (operator, 13 October 2026). Its presence
does not switch on a route, choose a Principal or define an API client.

Direct-Principal and intermediary policies may differ, but both call the same
Core intake contract. Both fail closed when route identity, an enabled
policy, the Principal or mandatory evidence is missing. The
[capability inventory](../capabilities.md) owns the exact targets for extra
Principal routes and Principal APIs.

### Principal API and contract boundary

The security boundary is the stable Pegasus Principal, not an email domain
or an external tenant. A Principal client gets a separately issued,
Principal-scoped client ID and an opaque secret. Only the secret's hash is
stored. Issue, reset, revoke, pause and resume are supported, as the Contacts
page has them (operator ruling, 15 October 2026).

The client may submit instructions and attachments idempotently, and read
only its own Principal's receipt, processing status and resulting Case/PO.
It gets no staff access, no general Case search or read, and no Case workflow
changes.

Principal operations use the same Core intake and authorisation policies as
Web and Worker callers. Receipt, submission, status, result, source custody
and idempotency identities stay separate per Principal. The Principal client
is the recorded actor. Any cross-Principal query or disclosure fails closed.
The transport channel never changes extraction, instruction eligibility or
automatic allocation: a definitive Principal API instruction follows the same
Case-creation path as an equally definitive email. API-01 is create-only. It
never links material to, or changes, an existing Case.

API-01 owns the supported routes, schemas, limits and Principal credential
contract. Extra tenancy or identity fields need a concrete accepted consumer
requirement; supplied Principal-domain evidence does not invent one.

No Principal route is live until its exact capability allocation, accepted
contract, credentials and scopes, failure and recovery proof, real caller and
operator acceptance all exist.

### Accepted API-01 submission contract

The Principal's Pegasus API key is the Principal API credential, delivered
with the submission endpoint. Live activation for a named Principal still
needs exact-target approval before any credential is issued.

The surface is a versioned machine surface. It exists only where the
`Features:PrincipalApi` gate is on; otherwise it is absent (404). It accepts
no cookie and no staff identity. A Principal credential is accepted nowhere
else. Every answer under `/api/principal/` is the contract's JSON or a
problem document, with the gate on or off: a route that matches nothing is
404 (405 for a method the route does not take), a rate-limited request is
429 with `Retry-After`, and a fault is 500. Nothing there answers with a
sign-in redirect or an HTML page (30 November 2026, [R1342](../rulings.md),
[R1364](../rulings.md)).

**Accepted or rejected.** A Principal API submission is either accepted,
becoming a Case or a Triage Case under the credential's Principal, or
rejected: refused at the door, or failed in processing with a `failureCode`.
It is never kept for staff to sort. Staff do not create a Case from it,
correct its draft or Principal, link or unlink it, open a Triage for it by
hand or register images from it; evaluating it again and the reasoned
allocation retry keep the credential's Principal. A source with no retained
submission binding fails rather than waiting for sorting (30 November 2026,
[R1360](../rulings.md), [R1361](../rulings.md)).

**The Principal states its instruction.** Pegasus does not read it back out
of a document; the one exception is an Audit's original report, below. An
earlier draft took files only and relied on the
Principal's extraction policy, which recognises QDOS email and so could not
serve the Principals this route is for. A Principal integrating over HTTP
already holds the fields, so it states them.

- **Credential.** `Authorization: Bearer pgs_<key id>_<secret>`, the secret
  API-04 issued once. An unknown key, wrong secret, revoked credential or
  inactive Principal is refused with 401 and a recorded security event. The
  event names the key id when one was well-formed, and never the secret.
  Requests are rate-limited per calling address. The limiter runs before
  authentication, because a presented key id is only a claim; partitioning
  on it would let a caller spend another Principal's budget or mint a fresh
  budget per request.
- **Submit.** `POST /api/principal/v1/submissions` as `application/json`,
  with a required `Idempotency-Key` header (at most 200 characters, unique
  per Principal). The key is what makes a retry safe: a request sent again
  under it returns the first receipt rather than a second submission (13
  November 2026, R1052). The contract advises a fresh key per instruction,
  such as the Principal's own instruction id or a UUID, and never a bare
  claim number, which a later instruction on the same claim would reuse (30
  November 2026, [R1366](../rulings.md)). The body declares the instruction
  and carries any files inline as base64. An instruction with no files is
  accepted.
- **Principal.** The credential establishes it. Nothing in the body names
  or selects a Principal.
- **Case type.** One of `inspection`, `audit`, `auditreport` or `triage`,
  mapping to `Inspection`, `Audit`, `InspectionAndAudit` and `Triage`.
  `triage` opens a Triage Case with a `t.` Case/PO under the credential's
  Principal ([FRD-03](frd-03-triage.md)).
- **Audit.** A standalone `audit` states `originalReportVerdict`
  (`repairable` or `total-loss`). It may carry the original report as
  `originalReport`, beside `files`. The declared verdict records the assessment and
  fills Repairable status when the Case is created, with or without the
  report. Without it, the Audit Case shows **Original report missing**
  until the report is filed; the filed report then fills its other Original
  report cells and never clears the verdict already there. The Audit Case's
  reference is the `a.` value itself, and the verdict never changes it
  ([FRD-01](frd-01-case-identity-and-lifecycle.md#principal-reference-organisation-and-case-party-identity)).
  `auditreport` is Collision Engineers auditing its own report and carries
  neither. Every type but `audit` is refused (400) for either one (13
  November 2026, R1056).
- **Files.** Optional: zero or more, each a leaf `fileName` and base64
  `contentBase64`. The extension is the file type, as it is for every other
  intake route, and must be one the intake reader opens. Nothing else is
  declared about a file: Pegasus sorts its role as it sorts an email
  attachment's. Limits, counting the original report: at most 20 files, each
  at most 10 MiB, at most 30 MiB decoded in total, and at most 42 MiB of
  request body. A larger envelope is 413. A `fileName` containing `/`, `\`,
  `:` or a control character, or one that is `.` or `..`, is refused (400),
  by explicit rules that are the same on every host (30 November 2026,
  [R1343](../rulings.md), [R1365](../rulings.md)).
- **Retention.** One submission is one intake receipt. The retained source
  is the request exactly as it arrived, and the files are that receipt's
  attachments, the same shape an email instruction has. That is what lets an
  Audit find its original report, when attached, among its own evidence. The
  receipt enters the same durable intake path as a staff upload, on the
  `principal_api` source channel, bound to the authenticated Principal. The
  submission is the recorded actor in permanent history. If a process crash separates the
  accept writes, the existing reconciliation timer writes the initial
  `Accepted` history row once intake retention exists.
  A submission is accepted once: whichever of the request and the repair
  records it first is the one row, and a repaired row states when the
  submission was received and that recovery completed it.
- **Repairer and Claim Source.** The body may name the `repairer` (`name`,
  `address`) and the `claimSource`. They are stated as the review fields
  e-mail intake prints for them, so the same rule decides the link: a name
  that is an active Repairer's or Claim Source's, ignoring capitals, links
  the Case to it. A repairer name and address that match none are still the
  Case's facts; a claim source that matches none is not recorded (13
  November 2026, R1053; R1014, R1017, R1027).
- **Mileage unit.** `vehicle.mileageUnit` is miles or kilometres, in the
  spellings the Case odometer reads, stored as `miles` or `kilometres`;
  anything else is 400 (13 November 2026, R1056).
- **Provenance.** Every declared value is written to the Case with its own
  provenance, Principal API, distinct from extraction and from staff entry,
  and shows as such on the Case. The Principal is recorded from the
  authenticated submission binding with Principal API provenance.
- **Notes.** `notes` becomes a note on the Case timeline in the Principal's
  name, once the Case exists, on every route that creates it: automatic
  allocation and a reasoned retry. One note is written whichever route
  succeeds (13 November 2026, R1054). Staff creation from a submission
  kept for sorting no longer exists for this route (30 November 2026,
  [R1361](../rulings.md)). A Triage request's note is not written to the
  Triage.
- **Receipt.** 201 with `submissionId`, `receivedAtUtc`,
  `principalReference` and `replayed: false`, the moment the submission is
  durably received and before any processing. A replay of the same key with
  the same body is 200 with the same receipt and `replayed: true`. The same
  key with a different body is 409 and retains nothing new. Until a
  submission's body is retained, a retry is compared on its declaration, so
  one whose earlier attempt was not retained may resend its files.
- **Validation.** A malformed or out-of-bounds field is 400, naming the
  field. The identity-critical field, the vehicle registration, is required
  for every case type, `triage` included: without it the submission is 400
  on `vehicle.registration` and nothing is retained (30 November 2026,
  [R1360](../rulings.md)). A missing claimant name or claim number, and
  ordinary detail missing from a declaration, leave the Case `Not ready`,
  exactly as for an email (operator, 27 November 2026,
  [R1331](../rulings.md)). The body is read strictly: a number sent as a
  string, or a member sent twice, is refused with 400 on `body` (30
  November 2026, [R1344](../rulings.md)).
- **No instruction date.** The Case's Received date, which is its
  instruction date, is the day Pegasus received the submission
  ([FRD-23](frd-23-case-draft-fields-provenance-and-global-checks.md#instruction-field-meanings)).
  The body has no `instructionDate` member; a member the contract does not
  name is ignored, not refused.
- **Existing-Case rejection.** The Case-match policy runs on the declared
  claim number, vehicle registration, claimant and incident date, for every
  Principal: one with no e-mail instruction profile is matched, and its
  Cases indexed, by the full-reference normalization (13 November 2026,
  R1055). A unique
  or ambiguous existing-Case match fails with
  `principal_existing_case_match`; Pegasus allocates no Case or PO and
  neither links material to nor changes an existing Case. With no match, the
  submission follows the ordinary creation path. Principal updates are a
  separate deferred capability.
- **Pause.** A paused credential is refused for submission before Pegasus
  reads the request body (403, recorded), but can still read its own
  receipts and results. A revoked credential is refused everywhere.
- **Result.** `GET /api/principal/v1/submissions/{id}` returns the
  submission's `status` (`Received`, `Processing`, `Complete`, `Failed`, the
  intake work vocabulary), the intake `decision`, `allocationFailure` and
  `failureCode`, and the `caseReference` once processing allocated a
  Case/PO. A submission that does not exist, or belongs to another
  Principal, is 404; the two are indistinguishable. The result names a Case
  or Triage only when it is the credential's Principal's, and names none
  once its Case was unlinked (30 November 2026, [R1361](../rulings.md)).
- **Fail closed.** A source with no retained submission binding fails with
  `principal_submission_unreadable` rather than being allocated or kept for
  sorting ([R1361](../rulings.md)). A custody failure is 503 and the caller
  retries with the same key.

### Accepted principal email routes and automatic association

**Twenty-four routes.** The twenty-four existing instruction profiles are
active through the ordinary email path. Principal API credentials and mailbox
onboarding are separate capabilities.

`PrincipalMailRoutePolicy.AcceptedIdentities` is the single runtime catalogue
of the direct routes' evidenced exact domains and mailboxes. Principal
Settings displays it. It
covers ABRAHAMS, ALISON, ALS, AMS, AX, BC, BLACK, DFD, FW, KBS, KERR, KMR,
MP, OAK, PCH, PHOUSE, QCL, QDOS, RJS, SBL, SWAN, TEN, ULA and YML. YML accepts only its evidenced
mailbox, never the shared Gmail domain. HDUK-branded instructions in the
supplied YML samples belong to the confirmed YML route; HDUK is recorded as
document issuer, separately from the instructing Principal. Branding never
creates a Principal or widens an accepted sender. No suffix or subdomain
widening is allowed. ABRAHAMS accepts the whole of
`abrahamssolicitors.co.uk`, though every instruction seen came from one
mailbox (operator, 12 November 2026, [R980](../rulings.md)). PHOUSE is
Parkhouse, its own Principal and no alias of PCH, and accepts both of its
domains, `parkhouseassist.com` and `parkhousebodyshop.com` (operator, 18
November 2026, [R1191](../rulings.md)).

**One sender.** Exactly one consistent transport sender is required. A
Collision Engineers staff forward must also prove one external original
sender. When the forward's body has a forwarded-message header, that
header's sender is the one original, and an e-mail the forwarded message
carried as an attachment is just an attachment (operator, 6 November 2026,
[R718](../rulings.md)). An intermediary is a Claim Source linked to a Principal. Mail from
the exact domain of its e-mail needs one agreeing instruction profile of that
Principal; an intermediary is not a direct identity (operator, 15 October
2026). On a shared mail domain only the Claim Source's own mailbox matches,
and a sender that is both a direct identity and an intermediary fails closed
(operator, 16 October 2026;
[ADR-0078](../adr/0078-intermediaries-are-linked-claim-sources.md)). A Case
made from an intermediary's mail takes that Claim Source, unless its
instruction names another
([FRD-04](frd-04-parties-accounts-and-access.md#contacts-administration);
operator, 12 November 2026, [R1014](../rulings.md), [R1017](../rulings.md)).
When neither gives one, the Case takes the one Claim Source linked to its
Principal that the instruction's text names, and its Repairer the same way
(operator, 25 November 2026, [R1264](../rulings.md)). An accepted sender on
its own classifies and allocates nothing.

**One document.** A profile is chosen from its signals within one physical
current document, not assembled across attachments. Separate reports cannot
disqualify an instruction. A proved forwarded original stays current;
arbitrary nested messages and quoted history do not. A conflicting or
ambiguous profile fails closed. Automatic instruction extraction for a
non-QDOS Principal needs one profile that agrees with the sender. Existing
QDOS route-bound body and Triage shapes stay accepted when no competing
profile matches. Fairway's profile is known by its `New INSTRUCTIONS:`
heading with the registration and make and model labels, not by the firm's
name in an e-mail footer, which an instruction sent without its footer does
not carry; whether the sender is Fairway stays the route's question
(operator, 11 November 2026, [R973](../rulings.md)).

**Classification.** The one `PrincipalMailClassificationPolicy`
implementation is bound to each extraction registration. QDOS keeps its
generated Inspection, Audit, combined and Triage tells (below). Other
profiles need the evidenced explicit inspect or examine request, or a
Principal's evidenced template tell: DFD's `Engineer instruction request`,
FW's `New INSTRUCTIONS:`, Baker & Coleman's letter sentence `prepare a
desktop report` (operator, 9 November 2026, [R829](../rulings.md); their
earlier letters ask to inspect the vehicle and pass the generic request),
and Parkhouse Assist's letter sentence `will be doing a DESKTOP INSPECTION`
(operator, 18 November 2026, [R1193](../rulings.md)).
A DFD instruction is the attached form titled
`Engineer instruction request`, sent from the `dfd-solicitors.co.uk` route;
it classifies `new-instruction` for an Inspection (operator, 9 November
2026, [R825](../rulings.md)). PCH's explicit Audit request beats its generic
inspection footer; a separate credit-repair inspection request stays
distinct. Replies, unknown work and competing work types cannot allocate a
new Case. Missing ordinary fields do not withhold an otherwise definitive
Case's reference. A Blackstone Legal instruction is the attached letter from
the `blackstone-legal.co.uk` route, under either of its subjects ("Our ref:
N / New instructions" or "Our Client - name / Our Reference - N"), whose
body says "Please accept this correspondence as formal instructions to
inspect our clients vehicle and prepare a report"; that explicit inspect
request classifies `new-instruction` for an Inspection (operator, 9 November
2026, [R832](../rulings.md)). An Abrahams Solicitors instruction is the
attached letter headed `URGENT VEHICLE INSPECTION REQUIRED` from the
`abrahamssolicitors.co.uk` route, which asks to "arrange an inspection of my
client's vehicle". The letter gives the firm's reference, the client and
sometimes the accident date, and never a vehicle registration; the
instruction still creates its Case, which starts `Not ready` (operator, 12
November 2026, [R981](../rulings.md)). A United Legal Assistance instruction
is the Word letter attached to mail from the `united-legal.co.uk` route,
recognised by that domain in its contact block and its `Our Reference:`,
`Our Client`, `Vehicle:` and `Accident:` rows, whoever it is addressed to. It
gives the claim reference, the client, the registration and vehicle, the
accident date, the VAT status, the circumstances and the repairer ULA has
instructed. Every such letter is a standalone Audit: it carries no wording
that proves the work, so the letter itself does, and it has no original
report to read (operator, 17 November 2026, [R1145](../rulings.md),
[R1155](../rulings.md);
[FRD-01](frd-01-case-identity-and-lifecycle.md#principal-reference-organisation-and-case-party-identity)).
A Parkhouse instruction is the Word letter `Instructing_Repairer.docx`
attached to mail from the `parkhouseassist.com` route, addressed to the
repairer and copied to Collision Engineers. It is recognised by its
`Instructing repairer:` heading, its `Our Ref:`, `Our Client:`, `Vehicle:`
and `Accident Date:` rows and the name Parkhouse Assist it signs with. It
gives the claim reference, the client with an address and telephone, the
registration and vehicle, the accident date, the VAT status and the repairer
it instructs, and no inspection address. The letter is a new instruction for
an Inspection when it says the engineers "will be doing a DESKTOP
INSPECTION"; a letter without that sentence waits for staff (operator, 18
November 2026, [R1193](../rulings.md)). The repairer's name fills the Case's
Repairer when it is an active Repairer's; a fresh database is seeded with
PHOUSE, active, and with the Repairer "Parkhouse Bodyshop" linked to it. A
PHOUSE record a database already holds is left as it is: while it is
inactive every Case for it is refused, until staff tick Active on the
contact. Its inspection mode stays a physical address ([R1192](../rulings.md),
[R1194](../rulings.md), [R1195](../rulings.md)).

**Case matching.** `PrincipalCaseMatchPolicy` is bound the same way. Its
non-QDOS keys come from the profile's typed role-labelled fields and keep the
full Principal reference, including Fairway's `-01` suffix. QDOS alone uses
its settled claim-tail grammar. A field with conflicting values withdraws its
key. Reads and Case-index writes share one normalisation.

**The QDOS grammar and the shared association rules.**

1. **Route identity.** QDOS direct sender identity keeps its three accepted
   domains in the shared catalogue (`principal_mail_route` v1).
2. **QDOS match keys** (`principal_case_match` v1). Extracted only from
   labelled fields with a required separator, never from free text: the
   claim reference normalised to its durable token (the `NNNNN/N` tail for
   `qdosassist` references, full or bare; the letters grammar for `qdoslaw`
   references); the client-vehicle registration compacted to `[A-Z0-9]`
   (TP-prefixed labels are never harvested); and the claimant name as
   title-stripped surname plus first initial. Several distinct values for
   one key withdraw that key. The incident date (labelled fields plus the
   generated subject `on DD/MM/YYYY`) is never a positive key.
3. **Shared eliminator.** Candidates are every Case for the established
   Principal that matches any key, in every lifecycle state. A candidate is
   eliminated if the message's incident date, or another identity key
   present on both sides, contradicts it. Exactly one survivor is an
   automatic association. Zero is no match, and an instruction proceeds to
   the normal creation gates. Several survivors fail closed as the recorded
   Ambiguous outcome with the competing candidates visible: the e-mail
   waits in No Case Found, and image material becomes `Unidentified`. A `Created in error` survivor redirects to its linked
   replacement Case and is never associated itself. `NoKeys` stays distinct
   from `NoMatch`. There is no numeric confidence score, threshold or
   display anywhere.
4. **Recording and reversal.** Every evaluation stores a decision record
   (keys, per-candidate hits and eliminations with reasons, outcome, policy
   key and version), one per intake receipt. An automatic association is
   written once by the system-worker identity with the match policy
   stamped, does nothing when any active association exists, and staff can
   reverse it through the ordinary unlink with full history.

Automatic association after the match is a separate, wider policy
(`mail_case_association` v2). It reads the message's exact conversation
thread, its `In-Reply-To` and `References` headers, a bounded claim-reference
token in its subject or current body, and its registration narrowed by
incident date; the shared eliminator above still outranks all of them. The
"never from free text" restriction above belongs to the instruction match
keys (`principal_case_match`), not to this association read.

The Core policies are versioned in code. The derived match index is kept in
the same transaction by every existing Case-data writer through one shared
projector. There is no new rule engine, rule table, admin editor or parallel
matcher; intermediary identities come from the Contacts directory (operator,
15 October 2026). A new direct identity needs genuine evidence and an
agreeing supported extraction profile, not a guessed company domain.

### Accepted QDOS automatic Triage predicates

Triage behaviour is owned by
[FRD-03](frd-03-triage.md#normal-workflow-and-completion-evidence). This
section records which tells are accepted and what they may not do.

QDOS sends Triage requests in two disjoint generated templates. Both are
tells of the same one category (`principal_mail_classification` v2): the
body phrase `Triage Only Request`, and a subject opening with
`Engineer Triage` after any forward or reply prefix. Both are matched
case-exactly, because the casing is part of the generated tell; a human
sentence mentioning either is not the tell. Two tells feed one Triage
candidate. A second candidate for one category would make the message
Unclassified with the candidates named, so a message carrying both would
classify worse than one carrying either.

Garage allocation, repairs authorised, report chase and automatic replies are
plain correspondence. They are not categories. The pre-accident-value dispute
sentence is a query criterion: it sets `OpensQuery` and is not a category
(`principal_mail_classification` v5, which adds R713;
[QDOS profile](../principal-profiles/qdos.md)).

The classification decision is itself the Triage-match evidence, stamped with
that policy's key and version. There is no separate Triage matcher.
Message-type classification has one route-owned owner
([ADR-0008](../adr/0008-separate-direct-provider-and-intermediary-email-policies.md)),
and FRD-03 names that owner as what begins a Triage. Exclusions and outcomes
are the classification policy's own: more than one matching category is
Unclassified with the candidates named and opens no Triage, and no numeric confidence
score or threshold exists here either.

The registration that decides FRD-03's branch is read by the ordinary
label-anchored extraction: from the letter's `Registration:` line in the
body template, and from the subject's `Vehicle Registration` label in the
subject template, which states it nowhere else.

### Triage result contract

A Principal API Triage submission returns the same result shape, with the same
Principal-scoped access, as a regular Case submission. Its Case/PO is the
Triage Case's `t.` Case/PO, read from the Triage the submission's receipt
opened. The receipt is not linked to the Triage Case as a Case instruction
source, and no other Case is allocated to fill that result. The result's
`decision` reads `CaseCreated` once the Triage Case exists; the receipt and
the Intake log keep their own words (30 November 2026,
[R1362](../rulings.md)). A result is not proof that a
response was emailed
([FRD-03](frd-03-triage.md#normal-workflow-and-completion-evidence)).

### Non-overlapping route rules

Accepted route predicates must be mutually exclusive for their intended
input. A concrete audit request is not a generic footer match; the predicates
make that distinction, not a precedence score. Staff are never asked to
choose a winning rule. An unexpected overlap fails closed with visible
evidence. It is a defect to fix, not a supported ambiguous mode and not
permission to guess.

## States and transitions

| Thing | States |
| --- | --- |
| Principal API submission | `Received`, `Processing`, `Complete`, `Failed`; a replay returns the same receipt |
| Principal credential | active, paused (read-only on its own receipts), revoked (refused everywhere) |
| Automatic association | one survivor associates; zero proceeds to creation; several is the Ambiguous outcome (No Case Found for an e-mail, Unidentified for image material; for non-image Principal API or Automation material it is recorded in the Intake log only, operator, 13 October 2026) |
| Route outcome | allocated Case, Triage opened, No Case Found (an e-mail), Unidentified with a reason (image material), or retryable processing failure |

## Edge cases and fail-closed behaviour

- Wrong or missing credential: 401, recorded.
- Same idempotency key with a different body: 409, nothing retained.
- Envelope over the limits: 413.
- Existing-Case match, unique or ambiguous: `principal_existing_case_match`,
  nothing allocated or changed.
- Two matching classification categories: Unclassified with the candidates
  named, no Triage, no Case.
- Overlapping route predicates: fail closed with evidence.
- No retained submission binding: fails with `principal_submission_unreadable`,
  not allocated and not kept for sorting (R1361).
- No vehicle registration: 400 on `vehicle.registration`, nothing retained
  (R1360).

## Acceptance evidence

Core tests cover the submission contract (credential, replay, validation,
existing-Case rejection), the twenty-four-route catalogue, the QDOS match keys
and eliminator, and the two Triage tells. Integration tests cover the
Principal API over real HTTP with the feature gate on and off. Live activation
for a named Principal needs exact-target approval and its own evidence tier
([engineering](../engineering.md#required-evidence-tiers)).

## Links

- Capabilities: `API-01`–`API-04`, `INT-04` in
  [capabilities](../capabilities.md).
- Related FRDs: [FRD-01](frd-01-case-identity-and-lifecycle.md),
  [FRD-02](frd-02-intake-and-source-identity.md),
  [FRD-03](frd-03-triage.md),
  [FRD-08](frd-08-email-mailbox-and-background-processing.md),
  [FRD-18](frd-18-manual-upload.md).
- Technical constraints:
  [ADR-0004](../adr/0004-provider-api-and-staff-mcp-authentication.md),
  [ADR-0008](../adr/0008-separate-direct-provider-and-intermediary-email-policies.md),
  [ADR-0078](../adr/0078-intermediaries-are-linked-claim-sources.md).
