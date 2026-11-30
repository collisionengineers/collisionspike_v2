# FRD-02: Intake and source identity

> Owner capabilities: EXT-17, INT-01, INT-03, INT-08, INT-09, INT-18, INT-23, INT-26, INT-33 · Source PRD: [Pegasus product requirements](../prd/pegasus-product.md) · Design: [design](../design/README.md)

## Short version

- Receiving material is not creating a Case. Pegasus keeps the original
  bytes and their identity first, then works out what the material is.
- Only images become Unidentified: image material safely kept but not
  placed becomes one Unidentified item with a permanent `U<n>` reference and
  one of six reasons. An e-mail with no Case waits in the Inbox's No Case
  Found scope. This document owns what Unidentified means.
- Receipt is acknowledged only after the bytes, the receipt and one
  processing-dispatch record have committed. The Worker alone processes it.
- The gates before a Case exists, and matching, are in
  [FRD-22](frd-22-pre-case-gates-matching-and-association.md). Case fields
  and provenance are in
  [FRD-23](frd-23-case-draft-fields-provenance-and-global-checks.md).
- Manual upload is in [FRD-18](frd-18-manual-upload.md). Image-only
  material is in [FRD-19](frd-19-image-led-intake-and-pairing.md).

## Purpose

This document says how Pegasus receives material, proves it was received,
processes it once, and holds images it cannot place as Unidentified. It serves
the PRD outcomes for durable intake and no invented identity. The gates
before a Case is created, matching and association are owned by
[FRD-22](frd-22-pre-case-gates-matching-and-association.md). Case fields
and provenance are owned by
[FRD-23](frd-23-case-draft-fields-provenance-and-global-checks.md). Manual
upload is owned by [FRD-18](frd-18-manual-upload.md) and
image-only material by [FRD-19](frd-19-image-led-intake-and-pairing.md).

## Behaviour

### Intake and source identity

Every intake path must:

- keep the original source bytes and the message or file identity before
  deriving any text or classification;
- keep sender, recipients, subject, message identifiers, timestamps,
  attachment names, content types, byte lengths, hashes, and parent or
  placement relationships where they exist;
- treat the same source occurrence the same way every time, without
  collapsing distinct visible placements into one;
- record unsupported, incomplete, corrupt, encrypted, oversized, ambiguous,
  or technically failed input as an explicit decision, never a silent drop
  or a silent accept;
- record the actor, time, caller, source, policy version, and structured
  before and after values for every transition, plus a reason where that
  transition needs one;
- never let untrusted content become an instruction, a policy, an identity,
  or an authority;
- seed a standalone Audit's Original report cells at acceptance from the
  reading intake already recorded of that report, reading the report again
  only when none was recorded (operator, 11 October 2026; see
  [Original report](frd-16-case-record-workspace.md#original-report)).

### Ways intake starts

Intake can start from staff-forwarded email, Principal material, manually
supplied files, images, correspondence, or a future approved API route. Receiving something does not create a Case.

**Tractable capture (`EXT-17`).** Tractable is a capture service outside
Pegasus and a way information arrives, like WhatsApp or email. Pegasus has no
Tractable integration. A completed capture makes Tractable email a PDF whose
format is the same whichever Principal used the service. That PDF is a
document type, not a Principal, and it is ordinary inbound mail: it follows
the same receipt, classification and extraction rules as any other
attachment. Pegasus reads the vehicle identity from it (registration, make
and model, VIN, mileage and accident date) and nothing else, and takes the
vehicle images from the PDF itself. Its photographs are the JPEGs on its
"Submitted Vehicle Images" page that pass the photograph rule
([FRD-19](frd-19-image-led-intake-and-pairing.md) Photograph selection); the
letterhead logo and page icons are not photographs, and a repeated
photograph is kept once. The
printed registration, not a plate read, pairs the photographs with the Case
holding that registration
([FRD-19](frd-19-image-led-intake-and-pairing.md#image-initiated-case-projection)).
A capture is images for an existing Case, never new work: with no Case
holding the printed registration nothing registers, for the e-mail or for a
staff forward of it, and it waits in No Case Found with its photographs,
where Link to case and Register images stay staff's and the classifier agent
may set Pre-Pegasus case ([FRD-08](frd-08-email-mailbox-and-background-processing.md#mail-categories-and-correction));
the rule is the capture document's, not a sender's (operator, 2 and
4 November 2026, [R585](../rulings.md), R662, R663). On
the Case the photographs join, the reading fills the make, model, mileage and
accident date only where the Case holds none, and the VIN only where the
work holds none; nothing already recorded is replaced (operator, 12 October
2026).

**Photo link (`INT-34`).** Pegasus's own guided capture is a way information
arrives too: each photo, document or video a photo link sends is its own
receipt on the Photo capture channel, shown as **Photo link**. Its receipt
is never Unidentified and never held in Box holding; it files on its Case
or waits for its capture to settle
([FRD-28](frd-28-guided-photo-capture.md#routing-and-filing); operator,
9 November 2026, [R776](../rulings.md)).

**Direct Case creation** is a staff path that the Automation Actor also
takes, through `pegasus_case_create`
([ADR-0064](../adr/0064-automation-actor-staff-casework-parity.md)). It uses
the same permanent Case/PO allocator as intake acceptance. It creates an
Inspection, an Audit, an Inspection and Audit or a Triage; an Audit created
this way starts with **Original report missing** until a filed document is
recorded as the original report
([FRD-01](frd-01-case-identity-and-lifecycle.md#principal-reference-organisation-and-case-party-identity);
operator, 30 October 2026, [R595](../rulings.md)). The creator must
supply the identity-critical Case facts
([FRD-22](frd-22-pre-case-gates-matching-and-association.md)); a Case for a
Principal created without its claimant name or claim number starts with its
instruction incomplete (operator, 27 November 2026, [R1331](../rulings.md)). The principal code box offers the
active Principals' codes as completions while it is typed; a code it does not
offer can still be entered and is checked on create (operator, 30 October
2026, [R597](../rulings.md)). The standing Private customer record is not
offered there; a one-off is reached by its tick (operator, 2 November 2026,
[R602](../rulings.md)). The action is recorded in the
creator's name. No intake receipt and no invented source provenance are
created. Its Received date, which is the Case's instruction date, is the
date it was created
([FRD-23](frd-23-case-draft-fields-provenance-and-global-checks.md#instruction-field-meanings)).
Files chosen on the form at creation are staff uploads for the new Case,
filed through the declared-Case upload with the Type chosen for each
([FRD-18](frd-18-manual-upload.md#upload-for-a-declared-case)); none is the
Case's Original source (operator, 30 October 2026, [R596](../rulings.md)).
When the Principal inspects by images, the Case takes image-based
assessment as its inspection mode, as an accepted intake does.
Ordinary detail may still be missing, so the new Case starts in `Not ready`
until its normal requirements are met. A Triage created this way needs only
its Principal and registration, starts `Open` and follows the Triage states
([FRD-03](frd-03-triage.md#normal-workflow-and-completion-evidence)). A
one-off Case for a private customer created this way names no Principal: it
belongs to the Private customer record, needs the claimant's name and the
registration, may carry the claimant's address, and its claim number plays
no part in its identity, its completeness or its report
([FRD-01](frd-01-case-identity-and-lifecycle.md#principal-reference-organisation-and-case-party-identity))
(operator, 31 October and 1 November 2026; R574, R577, R578).

A Case created directly, and any other acceptance by staff or the
Automation Actor with no accepted mail route or Principal API credential to
name the Principal, records `principal_code` as a Confirmed value from the
accepted Principal with source kind case acceptance. Match indexing and the Case export then name the
Principal instead of an empty value.

**Image-only material** with a usable registration becomes an
Image-initiated Case, not an Unidentified item. That lifecycle is owned by
[FRD-19](frd-19-image-led-intake-and-pairing.md#image-initiated-case-projection).
Image material with no usable registration enters Unidentified with a
reason.

### Unidentified destination and reference

Unidentified is the one place for images that Pegasus has safely kept but
cannot place (operator, 13 October 2026,
[ADR-0072](../adr/0072-only-images-become-unidentified-and-no-case-found-mail.md)).
There is no separate "blocked" outcome anywhere.

**What becomes Unidentified.** Only images: image-only material from any
channel (mailbox photographs, uploaded images, image groups), or an uploaded
image file that could not be read. Such material whose identity, meaning,
owner, or destination cannot be established becomes one `UnidentifiedItem`
(`ProcessIntake.BecomesUnidentified`). E-mails and documents that are not
image-only material (photographs with no instruction fields) get no
Unidentified item or U-reference:

- an e-mail with no Case waits in the Inbox's No Case Found scope
  ([FRD-20](frd-20-mailbox-workspace.md#inbox-scopes-and-filters)), and is
  refused by Dismiss;
- a manual-upload document that cannot become a Case reports Could not
  become a case on its upload, and is refused by its upload
  ([FRD-18](frd-18-manual-upload.md#upload-confirmation-surface));
- non-image material from other channels (the Principal API, Automation)
  that cannot be placed gets no item. A Principal API submission never
  reaches this: it is accepted or rejected when it arrives
  ([FRD-09](frd-09-principal-and-intermediary-routes.md#accepted-api-01-submission-contract),
  R1360, R1361).

A PDF the third-party report profiles recognise as an engineer's report is
correspondence or evidence, never photographs; its embedded images are not
Image Intake candidates. A PDF is always stored to the Case's documents; if
there are viable images in it they are extracted as Case images, the known
graphics left out (operator, 28 October 2026, R477). A PDF with a readable
text layer never itself becomes an Image Intake or Unidentified item,
whatever its issuer; on a manual upload with no declared Case its photographs
are still read for a registration that offers the matched Cases for staff to
confirm (R472, R473). On an e-mail, the plate its photographs read, those
inside its PDF, text layer or images only, and those attached beside it, or,
for a classified e-mail with no Case and no document, its photographs alone,
is a mail-linking signal
([FRD-08](frd-08-email-mailbox-and-background-processing.md#automatic-case-association-of-retained-mail);
operator, 28 October 2026, R474; 6 November 2026, R733). The photographs of a
Triage request that opened no Triage are read and recorded too, for the
classifier agent's Open the Triage; the pipeline still leaves the request in
No Case Found (operator, 6 November 2026, R734; R588). An image-only PDF attached to an
e-mail is treated as a document too, never Unidentified. An e-mail carrying a
PDF is a document carrier: its loose photograph attachments open no Image
Intake or Unidentified item and are filed with it once the Case is matched;
with no Case the e-mail waits in No Case Found. The PDF's images become Case
images after filing (operator, 22 October 2026). An e-mail carrying a Word
document is a document carrier in the same way, and the photographs inside
the Word document are read with those inside a PDF (operator, 11 November
2026, R940).

One item covers one source occurrence or one inseparable submission group.
Group membership is permanent: the group gets one `U<n>` reference, and each
member keeps its own filename, receipt identity, custody, and chronology.

**The reference.** `U` followed by positive, unpadded decimal digits,
allocated atomically from its own sequence and never reused. A U-reference
is never accepted where a Case/PO, Audit reference, Image reference, or
Principal identifier is required. Work that can still be retried does not
get a reference.

**The six reasons.** Every item stores exactly one Core-owned reason and
bounded safe detail:

| Reason | Meaning |
| --- | --- |
| Unreadable or corrupt | The bytes cannot be opened. |
| Unsupported | The file kind is not accepted. |
| No usable identification | Nothing in the material identifies a Case, vehicle, or owner. |
| Conflicting identification | The material names two different identities, for example two valid registrations in one image group. |
| Terminal technical processing failure | Processing failed after custody and cannot be retried (`TechnicalProcessingFailure`). |
| Could not be read (with the file kind) | Unsupported, failed OCR, or a technical failure on the file itself. |

**Per route.** Mailbox photographs that become Unidentified keep their
message's classification record and link to the same item rather than a
second queue row. A Principal or intermediary route reaches Unidentified
only with image material that is kept but whose unique owner or destination
cannot be shown; a reasoned refusal of an image is an Unidentified item
closed with that reason. Triage is separate: a Triage Case follows the
Triage states and never gets a U-reference just because it is waiting for
information. The Principal is identified before a request is classified as
a Triage, and a Triage Case is created only for an established Principal. An
e-mailed Triage request whose Principal is not established, or that has no
registration yet, is not held in Unidentified: it shows in the Inbox's No
Case Found scope, and staff open the Triage from the message once both are
known ([FRD-03](frd-03-triage.md)). Grouped vehicle images are judged
as one group: one usable registration follows the Case or Image-initiated
route, no usable registration is one Unidentified item with every file, and
two different valid registrations are the Conflicting identification reason.
Automation may list and look up items by exact U-reference, and resolves,
closes with reason and reopens them through the same Core commands as staff
([FRD-10](frd-10-mcp-automation-and-actor-boundary.md)).

**Open, closed, resolved.** An item is open or resolved. Staff, or the
Automation Actor, may **Close with reason** (free text) any readable item
that must not become a Case.
The closed item is resolved, listed under Closed items with its reason, and
**Reopen** (with a reason) returns it to open with a "Resolved to Open"
history row. Resolving an item to a destination needs an operation key, the
expected version, a reason, and one supported destination. Each resolution
appends permanent history with actor, time, target, and before and after
state. A replay returns the original result. Reusing an operation key for a
different change fails closed.

**Automatic resolution.** If an open item's origin receipt later reaches a
real destination, a formal Case or a registered Image intake, Pegasus
resolves the item to that destination itself: in the receipt's own
processing pass, in the staff link request that gave it the destination
([FRD-22](frd-22-pre-case-gates-matching-and-association.md#matching-conflicts-and-reversible-association)),
or by a sweep for receipts promoted outside both. The
destination is written to the item's history. A receipt that is still
genuinely unidentified is never force-closed. An upload whose Case was
declared before the upload never becomes Unidentified
([FRD-18](frd-18-manual-upload.md#upload-for-a-declared-case)).

**What the operator sees.** When no category can be determined, the record
shows the U-reference, the reason, the bounded safe detail, the source or
group, the custody state, and the next permitted action. It never shows the
positive rationale for some other category.

### Source occurrence and dispatch identity

A source occurrence is the channel-scoped identity of one visible receipt or
placement. It is not the content hash, the extracted evidence, the processing
dispatch, or any accepted Case projection.

- Replaying the same occurrence with the same bytes returns the existing
  receipt.
- Reusing an occurrence identity for different bytes is a visible identity
  conflict. It creates no receipt, association, Case, or reference.
- Equal bytes received under different permitted occurrence identities stay
  separate evidence with separate provenance.

Pegasus acknowledges receipt only after the original bytes, the source
receipt, and one durable processing-dispatch record have all committed. Each
dispatch has its own stable idempotency identity tied to the occurrence. A
queue carries only the stable work identifier, never the payload. The
acknowledgement means "durably received for processing". It does not mean
classified, associated, accepted as a Case, completed, or closed.

The Web receipt path stages work as pending and never processes it. The
Worker is the sole processing owner: it dispatches pending work, claims
queue deliveries once, recovers expired leases, and records a completed or
failed outcome. A duplicate delivery must not duplicate an evaluation, Case,
reference, or downstream side effect. Staff can see Received, Processing,
Complete, or Failed by the staged receipt identifier. Failure wording is
bounded and never shows exception or infrastructure detail.

An evaluation is recorded before its destination is written, but the work is
not complete until every required association, allocation, Triage, and
Unidentified write has finished. A transient destination failure keeps a
retryable work item with the same evaluation identity and never allocates a
second Case. A recorded unique Case match withholds new-Case allocation even
before its association is persisted. Staging is cleaned after durable
completion. An orphaned or unmatched staging blob is also deleted 24 hours
after it was first seen; a completed item whose source is not retained
elsewhere keeps its staging blob (operator, 16 October 2026).

A multi-image submission has one group-level destination and, when
unresolved, one Unidentified reference with the group's reason. The bounded
sweep recovers pending groups oldest first before applying its page limit.
Groups with an Unidentified outcome leave that recovery set, so newer
unrelated receipts cannot starve a pending image group.

For email and manual upload alike, the durable commit is followed at once by
a best-effort publication of the work identifier. Publication never precedes
the commit, and a failed publication never rolls it back. Pending work that
was not published, including work marked dispatched whose queue delivery
never became claimable, is eligible for idempotent recovery within one
minute. The recovery sweep is a safety net, not the scheduler. The same rule
covers external or custody work created by a completed intake pass: commit,
publish immediately, and reconcile a missed publication without repeating an
accepted downstream side effect.

The ordinary path records correlated timings for durable receipt,
publication, queue claim, source reading, identification, classification,
extraction, association or allocation, Case creation, custody hand-off, and
terminal state. Timings carry identifiers and bounded outcome data, never
source content. From durable receipt, ordinary supported principal email and
manual-upload work reaches its Case destination, or its truthful terminal
non-Case outcome, within five seconds at p95, excluding time spent waiting
for a manual staff decision. Case custody confirmation is measured as the
final best-effort segment, and any Box or provider delay is attributed
separately. A large, retrying, or legitimately incomplete item stays
Received or Processing; no older terminal outcome is shown over it.

### Received file history and technical actions

There is no received-file page. A received file is shown where it matters:
on its message, on the upload that brought it, and on the record it became
(Case, Triage Case, Image-initiated Case, or Unidentified item). Each of those
offers **Open file** for the retained original and, for email, **Open
message**; the message dialog offers **View** and **Download** on each
attachment instead
([FRD-20](frd-20-mailbox-workspace.md#message-dialog-and-message-detail)). A retained email is named by its subject with `.eml`, or
`Message.eml` when it has none or when the subject is a name Windows keeps for
a device, and its download carries that name. Two emails
may share a name, because the receipt is the identity.

The receipt's history is in Administration › Logs › **Intake log**,
Administrators only. One row per received file shows source, item, outcome
(Case created, Linked to Case, Vehicle images, Triage, Unidentified, No Case
Found, Could not be read, Closed, Processing failed, Allocation failed, OCR
failed), what
it became, and its attempt counts. A row dialog shows the retained original
and the processing evidence: decision, failure, registration readings,
suggested fields, decision evidence, and allocation attempts. The head-line
Failed files count is the number of files whose outcome is a retryable
failure (Allocation failed, OCR failed, or Processing failed). The Intake
log alone owns that set and its actions
([v41 A24](https://github.com/collisionengineers/pegasus-design-archive/blob/main/v41_planning/notes/v41-notes.md)).

Three technical actions live in the Intake log row dialog, Administrators only.
Each needs a reason
and is offered only where it applies:

- **Retry allocation** when the last allocation attempt failed and can be
  retried.
- **Retry OCR** when the last OCR attempt failed. It re-queues that attempt
  for the Worker once, with a fresh attempt budget, and is not offered again
  once queued.
- **Re-evaluate** a processed file under the current policy, for any other
  processing failure.

Each records the actor, reason, time, and before and after state, and
replays by operation key. The Automation Actor retries an allocation,
settles a received item's inspection address, turns the item into a Case
as **Create case** does, and opens the Triage as **Open the Triage** does
(operator, 22 October 2026; R223), through `pegasus_intake_action`
([FRD-10](frd-10-mcp-automation-and-actor-boundary.md#queue-and-intake-tools)).

A retained message states its outcome once, in operator words: Case
created, Linked to Case, Vehicle images, Triage, Unidentified, Could not be
read (with its reason and its Unidentified item where one exists), or
Processing failed. Its attachments carry no outcome of their own (operator,
25 November 2026, R1275).

Box custody follows Case/PO allocation and never precedes it; the custody
rules, including what happens when Box filing fails, are owned by
[FRD-05](frd-05-documents-extraction-and-custody.md#staging-and-custody).

## States and transitions

- A receipt is Received, Processing, Complete, or Failed. Failed splits into
  retryable (Allocation failed, OCR failed, Processing failed) and terminal.
- Its destination is one of: Case created, Linked to Case, Vehicle images
  (an Image-initiated Case, [FRD-19](frd-19-image-led-intake-and-pairing.md)),
  Triage, Unidentified, Could not be read, or Closed.
- An Unidentified item is open or resolved. Close with reason and Reopen
  move between them. Reaching a real destination resolves it.
- Whether a Case may be created, and the state it starts in, are owned by
  [FRD-22](frd-22-pre-case-gates-matching-and-association.md#mandatory-pre-case-gates).
  A Triage Case starts `Open` under [FRD-03](frd-03-triage.md).

## Edge cases and fail-closed behaviour

- Same occurrence, different bytes: an identity conflict, nothing created.
- Destination write fails after evaluation: the work stays retryable with
  the same evaluation identity; no second Case is allocated.
- Publication of the work identifier fails: the commit stands and recovery
  picks the work up within one minute.
- An image file that cannot be read: Unidentified, reason Could not be
  read, with the file kind, so it still ages and falls due. Any other file
  that cannot be read gets no Unidentified item.
- No operation may reuse a U-reference, a Case/PO, or an occurrence identity.

## Acceptance evidence

Acceptance proves, through the real Worker and Web callers: durable receipt
before acknowledgement; idempotent replay of the same occurrence; visible
conflict on reused identity; the Unidentified reasons, Close, Reopen, and
automatic resolution; the Intake log outcomes and the three technical
actions; and the p95 five-second target from durable receipt. Deployment
and live evidence are separate tiers
([engineering](../engineering.md#required-evidence-tiers)).

## Links

- Capabilities: `EXT-17`, `INT-01`, `INT-03`, `INT-08`, `INT-09`, `INT-18`,
  `INT-23`, `INT-26`, `INT-33` in [capabilities](../capabilities.md).
- Related FRDs: [FRD-01](frd-01-case-identity-and-lifecycle.md),
  [FRD-03](frd-03-triage.md),
  [FRD-05](frd-05-documents-extraction-and-custody.md),
  [FRD-06](frd-06-vehicle-and-engineering-evidence.md),
  [FRD-08](frd-08-email-mailbox-and-background-processing.md),
  [FRD-09](frd-09-principal-and-intermediary-routes.md),
  [FRD-10](frd-10-mcp-automation-and-actor-boundary.md),
  [FRD-13](frd-13-case-lifecycle-and-workflow.md),
  [FRD-14](frd-14-record-edit-leases.md),
  [FRD-18](frd-18-manual-upload.md),
  [FRD-19](frd-19-image-led-intake-and-pairing.md),
  [FRD-22](frd-22-pre-case-gates-matching-and-association.md),
  [FRD-23](frd-23-case-draft-fields-provenance-and-global-checks.md).
- Technical constraints:
  [ADR-0044](../adr/0044-mail-occurrence-and-business-identity.md) (mail
  identity), [ADR-0029](../adr/0029-image-initiated-case-projection.md)
  (Image-initiated projection),
  [ADR-0072](../adr/0072-only-images-become-unidentified-and-no-case-found-mail.md)
  (only images become Unidentified).
