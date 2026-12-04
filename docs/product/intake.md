# Intake

Intake is how material reaches Pegasus and finds its place. The original is
kept first, the Worker processes it once, and it then creates a Case, joins
one, opens a Triage, waits in No Case Found (an e-mail) or, for images only,
becomes Unidentified. Staff work it from Upload, the Inbox, Create case and
the Triage Case page, Administrators from the Intake log, and the Automation
Actor through the same Core rules.

## In short

- Receiving is not creating a Case. Bytes and identity are kept before
  anything is read from them.
- A Case/PO is allocated only when the Principal and the Case type are
  certain. Missing detail makes a `Not ready` Case, not a refusal.
- Automatic association needs every signal to agree on exactly one Case;
  anything else waits for a person.
- Only images become Unidentified. An e-mail with no Case waits in No Case
  Found. A manual upload never makes or joins a Case without staff.
- Triage is a Case type for an assessment request, opened only for an
  established Principal and a known registration.

## Receiving material

Every intake path keeps the original bytes and their identity (sender,
recipients, subject, message ids, timestamps, attachment names, content
types, lengths, hashes, placement) before deriving anything. It records
unsupported, incomplete, corrupt, encrypted, oversized, ambiguous or failed
input as an explicit decision, never a silent drop or accept, and records
actor, time, caller, source, policy version and before and after values for
every transition. Untrusted content never becomes an instruction, policy,
identity or authority. A source that breaks a reader bound, or cannot be
read, is kept and allocates nothing; how files are read is
[documents](documents.md)'s.

**Source occurrence.** An occurrence is the channel-scoped identity of one
visible receipt, not its content hash. The same occurrence with the same
bytes returns the existing receipt; with different bytes it is an identity
conflict and nothing is created. Equal bytes under different occurrences
stay separate evidence. Repeated e-mail is [mailbox](mailbox.md)'s.

**Durable receipt.**

- Receipt is acknowledged only after the bytes, the receipt and one
  processing-dispatch record have committed. It means "durably received",
  nothing more.
- Web stages work and never processes it. The Worker alone dispatches,
  claims each delivery once, recovers expired leases and records the
  outcome. A queue message carries only the work id, published right after
  the commit; unpublished work is recovered within one minute.
- A duplicate delivery never duplicates an evaluation, Case, reference or
  side effect. A receipt reads Received, Processing, Complete or Failed, and
  failure wording never shows exception or infrastructure detail.
- The evaluation is recorded before its destination. Work is complete only
  when every association, allocation, Triage and Unidentified write has
  finished. A transient failure stays retryable under the same evaluation,
  from 30 seconds out to two hours, and never allocates a second Case. A
  recorded unique Case match withholds a new allocation.
- Staging is cleaned after completion; aged staging blobs follow
  [documents](documents.md).
- Ordinary e-mail and upload work reaches its outcome within five seconds
  at p95 of durable receipt, excluding staff waits; Box delay is separate.

Each channel's own rules live with its owner: e-mail polling and categories
in [mailbox](mailbox.md) and routes in [principals](principals.md); the
Principal API, accepted or rejected on arrival, in
[principal-api](principal-api.md); Automation submissions in
[automation](automation.md); photo links, never Unidentified or held, in
[photo-capture](photo-capture.md); loose images and capture documents in
[image-intake](image-intake.md). New case makes a Case with no receipt
([cases](cases.md)).

**Staff forwards.** A staff forward is routed by its proved original sender:
the forwarded-message header in its body names it, and an e-mail it also
carried as an attachment is then just an attachment. With no such header,
the e-mail staff attached is the original. A malformed sender address, or a
sender matching both a direct identity and an intermediary, needs sorting
([principals](principals.md)).

## What material becomes

**Only images become Unidentified.** Image-only material that cannot be
placed, and an uploaded image that could not be read, become an Unidentified
item ([image-intake](image-intake.md)). Nothing else does: an e-mail with no
Case waits in [No Case Found](#no-case-found), a manual-upload document that
cannot become a Case reports Could not become a case on its upload, and
non-image Automation material that cannot be placed gets no item.

**Document carriers.** A PDF is filed as a file and never itself becomes an
Image Intake or Unidentified item, whatever its issuer or text layer; its
photographs are still vehicle images ([image-intake](image-intake.md)). An
e-mail carrying a PDF or a Word document (.doc, .docx) is a document carrier,
even when its read stopped at a bound: its loose photographs open nothing and
file with it once a Case is matched, and with no Case it waits in No Case
Found.

**Plate reads.** The Worker reads and records plates at intake from
photographs inside a mailed PDF (text layer or images only) or Word document,
those attached beside or instead of one, a classified e-mail with no Case
that carries only photographs, and a Triage request that opened no Triage.
Mail linking uses these reads, and the classifier only reads what was
recorded. On Upload, a plate read from a filed PDF's photographs offers the
matched Cases as suggestions; nothing attaches on its own. The types a new
Case's files take are [documents](documents.md)'s.

## Gates before a Case

Before creating a Case or allocating a reference, Pegasus must have a
persisted source with its extraction and classification receipts; an
authenticated Principal, and the staff actor where the route needs one; the
route and an enabled policy where relevant; an unambiguous Case type and
Principal; limits met; and no unresolved wrong-Principal, duplicate,
integrity or custody ambiguity. An automatic route (an accepted mail route or
a Principal API submission) then allocates the Case/PO. A manual upload waits
for staff. Extraction alone never allocates or reserves a reference, and a
route that cannot establish a fact keeps only what is safe.

**Established Principal.** A received item's Principal is its draft's
suggested Principal; with no draft, the accepted mail route's, unless the
instruction profile selected for it conflicts with the route or is
ambiguous. No route, no Principal. Open the Triage, Create case on the item,
the Automation `accept` and automatic allocation use this one answer.

**Sender Principals.** For an item with no established Principal, the
Automation read names the one active Principal contact the sender belongs to
(exact domain, or the whole address on a shared mail domain) unless the sender
is also a Claim Source linked to another Principal. A sender the directory ties
to several Principals, its own contact's and those it is a Claim Source for,
has them all listed in code order instead, and `accept` takes one of exactly
those, never another. Accident Specialists' own Principal is accepted only
when the e-mail's own text (not the history quoted beneath) asks for a
"private report"; Claim Specialists' own Principal is never accepted from an
e-mail, because its work does not arrive by e-mail. The refusal leaves the
item for staff. The website form's sender never has a Principal.

**Identity-critical fields.** The vehicle registration, and for a private
one-off the customer's name, must be given where a person or caller creates
the Case: New case, Create case on a received item, a corrected draft, the
Automation `accept` and a Principal API submission. An instruction read on an
accepted e-mail route is not held to it: its Case is created and stays
`Not ready` naming Vehicle registration until staff enter one, even with a
mileage.

**Claim facts never refuse.** A missing claimant name or claim number refuses
nothing on any path. The Case starts `Not ready`, its instruction incomplete
with the field named, held by the instruction gate under the Require
instructions setting ([cases](cases.md)). Other missing detail or images
likewise make a `Not ready` Case.

**Inspection address.** Create case on a received item asks staff to settle
the inspection address (accept the suggestion or type one) unless the
Principal inspects by images. The Automation `accept` is never refused for an
unsettled address: the Case starts `Not ready` naming Inspection address, and
the classifier takes Pegasus's own suggestion when there is one and supplies
none itself. Nobody may type "Image Based Assessment" as an address; that
mode comes only from an exact extracted instruction.

**Other gates.** A Triage needs an established Principal and a known
registration ([Triage](#triage)). A standalone Audit's missing original
report is a Case requirement, not a gate ([cases](cases.md)). A Principal API
instruction matching existing Case work of its Principal is refused, never
allocated or associated; a Principal with no e-mail instruction profile is
matched, and its Cases indexed, by the default full-reference normalisation.

**Index rows for older Cases.** A Case gets its match-index row when a writer
saves it, so a Case written before its Principal had matching rules, and never
edited since, has none. At every start the Worker gives each non-Triage Case
without a row the row a save would make, from its current case data, in
batches. It adds rows only: a Case that has a row is not read, so a second run
changes nothing. It logs the Cases without a row before and after; a Case with
no Principal code recorded stays without one.

## Matching

Matching uses only evidence it can explain, with no numeric confidence;
arrival-time proximity never associates anything, and a weak, ambiguous or
contradictory signal never attaches material to a Case.

**The Principal-scoped case match.** The candidates are the Principal's
Cases matching any key (claim reference, registration, claimant surname and
initial). A candidate contradicted by the incident date or another present
key is eliminated. One survivor is an automatic association, none is no
match, and several are Ambiguous, recorded with the candidates.

- A `Created in error` survivor is replaced by its replacement Case, judged
  on its own keys.
- Keys use each Case's current value: Confirmed, else Suggestion, else Fact.
  An Inspection + Audit Case is matched on its Inspection values. A Triage
  Case is never a match target.
- The route chain and profiles are [principals](principals.md)'s: sender and
  selected profile must agree, and document identity alone never allocates.

**Incident date.** The incident date only excludes. Two different dates mean
a different Case; an equal date never confirms one; a date missing on either
side excludes nothing.

### Automatic association of e-mail

A received e-mail is first linked by its recorded unique case match. One that
still has no Case is decided on four signals:

- **thread**: what other messages of its exact mailbox conversation id stand
  linked to (a message is never evidence for itself);
- **reply headers**: the Cases of the received messages and Pegasus Sent
  items, in any approved mailbox, its In-Reply-To and References point at;
- **claim reference**: a bounded token in its subject or current body against
  each Case's indexed claim token, across every Principal;
- **registration**: the Cases carrying its registration: the
  instruction's, else the one its subject names, else the plate its
  photographs read. Among several, those with a different incident date drop
  and an equal date wins if one remains; a date leaving none removes this
  signal.

Every signal with candidates contributes its whole set, and the message is
linked only when the intersection is exactly one current, unarchived Case.
Pegasus abstains when nothing has a candidate, the signals disagree or leave
several, the evidence changes before the write, the case match was
Ambiguous, or the target is a Case the case match eliminated.

- The subject's registration is read for every sender, so a follow-up with
  no instruction (an insurer's report forwarded under "Your Reg: …") files on
  the one Case that carries it. It is a current, prefix or suffix plate,
  written whole or with one hyphen between its two parts, and a current plate
  may also use one space ("AB12 CDE"); a space inside a prefix or suffix plate
  is not read, because it matches vehicle models and ordinary words ("BMW
  320D"). A dateless shape, a token inside a longer reference, and a token
  that is the claim reference of a Case still open to the message are not
  read. A subject naming two or more registrations names none. A
  registration two Cases share files nothing, and a thread or reply header
  that names one of them decides between them.
- The thread is the exact mailbox conversation id, with no
  Principal-and-registration refusal.
- Thread and reply headers can name a Triage: a reply into a thread that
  holds a Triage links to it, whichever Triage. Claim reference and
  registration never name one. An automatic link to a Triage files nothing
  and raises no notice.
- The write is append-only and idempotent; any earlier association row, a
  staff unlink included, stops it. It writes only the receipt's records, so
  it never waits for a staff editor; it yields to an archived Case.
- A No Case Found e-mail is decided again on the same signals when another
  message of its conversation comes to stand linked to a Case or open a
  Triage within two hours of its processing. After that, or once it has any
  association row, it stays for staff.

### Associations

- Definitive intake creates exactly one Case, and a replay none. A
  re-sent or forwarded instruction for a job that lives only in the old
  system may create a duplicate, which staff close as created in error; no
  old-system list is checked.
- A source occurrence has at most one current association, recording source
  and Case, evidence, actor, time, policy version and reason. Staff may
  unlink or re-associate with a reason; history keeps the earlier one and
  dependent facts recompute. Linking never rewrites the source or its origin.
- **Staff linking** (Add to an existing case on an upload, Link to Case on an
  Unidentified item or a message) offers every Case and Triage Case in any
  state. It is a Case mutation taking the Case's edit lease, or a Triage
  Case's edit scope. It files the source, its documents and selected
  photographs at once and resolves the Unidentified item to that Case (a
  multi-file upload's item once, at its last link); filing continues in the
  Worker and the request never touches Box.
- **Principal API submissions** are never sorted by staff: Create case,
  correction, link and unlink, Open the Triage and Register images are not
  offered and are refused. Re-evaluate and Retry allocation keep the key's
  Principal, an unbound submission fails, and a result names a Case or Triage
  only when it is the key's Principal's.

### Filing what is associated

- A member of staff's association (a link or a declared upload) files on any
  Case or Triage Case in any state; an archived Case never files.
- The pipeline's own association files only while the Case is `Not ready`,
  `Held`, `Review` or `Report preparation` with no report sent, and never on a
  Triage Case except paperwork following a photo link's merged record
  ([photo-capture](photo-capture.md)). No filing waits for an edit lease
  ([documents](documents.md)).
- A failed filing is replayed up to five times, from 30 seconds out to two
  hours; a non-transient fault stops at once. Then `replay_exhausted` is
  recorded and the work item stays completed, so a later replay, a staff
  link's included, still runs.
- A pipeline association is replayed only within two hours of being made; a
  staff one has no window. An e-mail whose Case becomes eligible later stays
  No Case Found for a person.
- One Core rule owns the two-hour window
  ([IntakeEscapeWindow](../../src/Pegasus.Core/Intake/IntakeEscapeWindow.cs))
  and measures it on the SQL server's clock, read through one port: the
  Case-filing replay, the thread re-decision, the photo capture settle and an
  image group's close all judge it there. An image group's runs from its
  stored receipt time; the others from the time the association was made or
  the e-mail's processing completed.

**One combination model.** Automatic combination (an Image-initiated Case
merging into a Case, or a Triage linking to one) needs a Case that has not
sent its report: `Not ready`, `Held`, `Review` or `Report preparation`, no
report-sent evidence, not archived
([CaseAssociationEligibility](../../src/Pegasus.Core/Intake/CaseAssociationEligibility.cs)).
Image pairing is [image-intake](image-intake.md)'s. Every record keeps its
own reference and history.

## Claim Source and Repairer on a new Case

At Case creation, on every route:

1. **Claim Source**: the one the instruction names ("Claim source" or
   "Introducer") when its name key equals an active Claim Source's; else, for
   mail through an intermediary, the one active Claim Source linked to the
   route's Principal that the sender matches; else the one active Claim
   Source linked to the Principal that the instruction's subject, body or
   attachment text names, by name key
   ([contacts-and-access](contacts-and-access.md)).
2. **Repairer**: the repairer the instruction names, else the Introducer
   when it is a garage held as a Repairer, else the instruction's text;
   there is no sender step.

Several matches or none leave it blank. New Cases only; no contact is ever
created; staff can change the result. Sending rules read the contact, not
the instruction's words ([reports-and-sending](reports-and-sending.md)).

## Triage

Triage is a Case type for an assessment request that is not a definitive
instruction. Its Case/PO is `t.` plus the next number of the Principal's
shared sequence ([cases](cases.md)), its only reference. Its Principal is
fixed with it: there is no Set principal or Correct principal.

### How a Triage opens

Only for an established Principal and a known registration, in one of four
ways:

1. **Route classification** of a received Triage request: Pegasus allocates
   the `t.` Case/PO, opens it, records its origin receipt and history and
   starts custody in one transaction. The classification, with its policy key
   and version, is the match evidence; there is no approval step.
2. **Principal API declaration**, opened exactly like a classified one.
3. **Open the Triage** on a message classified, or corrected to, Triage
   request, by staff or the Automation Actor (`open_triage`); not offered
   without an established Principal. A correction opens nothing by itself.
4. **Create case** choosing Triage with only the Principal and registration,
   the only Triage with no source material.

- A request in reply form (RE:, FW: RE:) opens no Triage when its thread
  already holds a Case or Triage; it links there. Other requests open as
  usual.
- A request whose registration intake cannot read waits in No Case Found.
  Staff open it from there, or the classifier does with a registration
  written in the e-mail or agreed by the plate reader
  ([automation](automation.md)).
- Material whose route or category is not accepted never becomes a Triage or
  any other Case by fallback.

### States

| From | To | Trigger |
| --- | --- | --- |
| (none) | `Open` | One of the four ways above |
| `Open`, `Finding recorded` | `Awaiting information` | Automation only, no reason |
| `Open`, `Awaiting information` | `Finding recorded` | A finding is recorded |
| `Finding recorded` | `Completed` | The outcome is recorded, no reason |
| any open state | `Completed` | Linked to its instruction Case with a finding |
| any open state | `Cancelled` | Cancel with a reason, or linked with no finding |
| `Completed`, `Cancelled` | `Open` | Reopen with a reason |

Sending a message is never required, and correspondence is never a finding
or completion evidence.

### Working a Triage

- **Findings** have Roadworthiness (`Roadworthy`, `Unroadworthy`) and
  Assessment (`Repairable`, `Total loss`); at least one, with a reason. A
  correction supersedes the current finding with a reason and keeps the
  earlier one; a `Cancelled` Triage is reopened first.
- **Notes** and events form one chronological history. Notes from staff and
  the Automation Actor are append-only, never edited or deleted. Case Notes
  do not apply.
- A `Completed` or `Cancelled` Triage takes no note, assignment or new
  finding until reopened. Reopen keeps the earlier finding, reply and history.
- **Assign** sets or removes the assignee with no reason: any enabled staff
  role, or the Automation Actor naming an enabled member of staff, never
  itself.
- **Files**: standard Case custody and a Box folder with the request and its
  attachments; a failed custody job retries as any Case's does. A Triage
  made by Create case has no source.
- **Editing**: each change is one action under the Triage edit scope
  ([case-workspace](case-workspace.md)).
- **Due**: a Triage with no finding is due the Triage target (Workflow
  configuration, whole days, default 1) after opening
  ([work-centre](work-centre.md)).
- **Reply with finding and chaser** are offered when the Triage came by
  e-mail and a mailbox may send; neither is a gate. The outcome reply is not
  offered again once sent until Reopen and a fresh completion
  ([reports-and-sending](reports-and-sending.md)).

### The Triage Case page

A Triage Case's page is its Case address, `/Cases/{id}`, headed by its `t.`
Case/PO. It shows none of a Case's sections and has no Edit step: each
action posts once.

| State | Next step | Other actions |
| --- | --- | --- |
| `Open`, `Awaiting information` | Record finding | Assign, Send chaser, Open file, Link case or Unlink case, Cancel Triage |
| `Finding recorded` | Complete Triage | Assign, Record finding (a correction), Send chaser, Open file, Link case or Unlink case, Cancel Triage |
| `Completed` | Reply with finding, until it is sent | Record correction, Open file, Reopen |
| `Cancelled` | Reopen | Open file |

- An action shows only where it applies: Send chaser and Reply with finding
  while a reply can be sent and no send is in flight (a failed or cancelled
  send leaves them offered); Open file when the request did not come by
  e-mail; Assign while staff can be chosen; Link case, or Unlink case once
  linked, while the Triage is open and its linked Case can be read and is
  not held under an edit lease. On the page a closed Triage is reopened
  before it is unlinked.
- **Record finding** takes Roadworthiness, Repair outcome and a reason. Its
  Complete Triage tick completes the Triage in the same post; its Reply with
  finding tick, offered when a reply can be sent, also ticks Complete Triage
  and opens the composer once the Triage completes. A repeated post replays
  both saves. With more than one active finding Record finding is withheld
  and the page names the reconciliation needed.
- **Record correction** on a `Completed` Triage supersedes its finding.
- Complete asks no reason; Cancel Triage, Reopen, Link case and Unlink case
  each ask one.
- **Assign** lists the staff who may be chosen, the signed-in person first
  and nobody preselected, with Unassign once someone is assigned.
- **Images** are the request's photographs and the Case's own image
  documents, merged vehicle images included. A Triage takes no crop and no
  tag.
- **Files** offers Add evidence (the declared upload), the documents with
  view and download and no type change, and the Correspondence: the request
  e-mail and every retained e-mail associated with the Triage. While the
  Triage is open, staff may link an approved-mailbox reply as its exact
  response evidence, or unlink one, with a reason.
- The composer, its From, To and subject are
  [reports-and-sending](reports-and-sending.md)'s.

### Linking to the instruction Case

A Triage links to at most one current instruction Case, which has its own
number; a Case may have many Triages.

- Linking closes an open Triage, `Completed` with a finding and `Cancelled`
  without, with a history reason naming the Case/PO; a closed one stays as
  it is. Both histories record it; the Triage is never converted.
- **Files**: the Triage Case's current photographs, documents and
  correspondence are copied onto the Case in document order, skipping content
  the Case holds. Photographs keep crop, rotation, tags and report choice and
  complete the Case's images. The copy is system work that waits for the
  Triage's own filing and merges and never copies twice. The Triage keeps its
  files.
- **Finding**: fills the Case's roadworthiness and repair outcome once, on a
  link with a finding or a linked Triage's first finding; only empty cells,
  never on a closed or archived Case, tagged Triage. A superseding finding,
  later link or unlink changes nothing.
- **Manual link** needs a reason, the Triage edit scope and the Case's own
  edit lease. Any staff role may unlink or relink with a reason; an unlink
  undoes nothing, and Reopen is the way back.
- **Automatic link**: when the Triage's registration is accepted and its
  source identity agrees, the principal-scoped case match may find exactly
  one Case of the same Principal under the combination model. It is withheld
  for a contradictory registration, a competing identity, a cancelled Triage,
  an incompatible target or a live staff lease on the Case. A `Created in
  error` replacement must match on its own and keep the Principal. A
  `Completed` Triage links without reopening.
- It is tried whichever record arrives first, on replay and by a timer,
  oldest first, rechecked in one transaction; it allocates nothing and never
  reverses a staff unlink.

## Manual upload

Staff upload on `/Upload`. One upload is one submission with one decision;
each file reports its own outcome, and an unreadable file never vetoes the
others.

| Limit | Value |
| --- | --- |
| Per file | 100 MB (100,000,000 bytes) |
| Files per upload | 20 |
| Per upload | 200 MB (200,000,000 bytes) |
| Kinds | PDF, DOCX, DOC, MSG, EML, JPEG, PNG, MP4, MOV |

- `IntakeEnvelopeLimits` in Core owns these figures; host limits may tighten,
  never raise them. Actual bytes are counted, and the page checks the same
  limits before posting.
- A video's extension, declared type and header must agree.
- An uploaded image shows its preview at once, while it processes. An upload
  is still processing while any file is still working; single-file and group
  pages follow one rule.

### Upload for a declared Case

**Add evidence** on a Case or Triage Case page opens Upload for that Case:
the destination is the staff decision, made first.

- Any Case or Triage Case in any state may be declared; an archived or
  unknown one is refused and the page falls back to an ordinary upload. The
  declaration travels with every file and is read again at post; the same
  upload presented for another Case is refused. A replay keeps the Case and
  types first recorded.
- Each file row has its own type select; a file with no type chosen files as
  Other, and a photograph is an Image whatever was chosen
  ([documents](documents.md)).
- Processing runs no route, match, OCR or registration work. It records the
  association in the uploader's name and files straight to the Case's Box
  folder, never through holding; no Unidentified item or Vehicle images
  record is made. An unreadable file's original still files.
- The uploader returns to the Case's Files panel, where the files appear
  within seconds, also while someone holds the Case's lease.
- If the Case is gone or archived by processing time, the file stays
  unlinked; an image becomes Unidentified.
- Create case's Files panel is this declared upload ([cases](cases.md)).

### Choosing a destination after the upload

A manual upload never associates itself, never allocates a Case/PO and never
treats a unique match as consent. Each file reaches one row:

1. **Already associated**: reported with the Case and its reversal path.
2. **Images**: a registration matching no Case registers an Image-initiated
   Case at once. A registration matching one or more Cases registers nothing
   and makes no folder while it waits; the matched Cases are offered. Leave,
   or two hours undecided, registers it then. While it is Awaiting instruction, Add to an
   existing case still merges it ([image-intake](image-intake.md)). Images
   left in an Unidentified item are offered Register images on the review.
3. **A non-image file that could become a Case**: confirm an existing Case
   or open the editable new-Case proposal. Reject or cancel changes nothing;
   accepting runs allocation.
4. **Could not become a case**, or failed: reported with Open file and, for
   an image only, its Unidentified item.

**Add to an existing case** offers the retained candidates (a sole one
too), the Cases a recognised third-party report's registration and claim
reference match, and those a filed PDF's photograph plate matches; search
adds every Case and Triage Case. Nothing is preselected. Confirming links
through the staff link and is bound to the page operation id and the
reviewed receipt and target versions; a typed reference shows its exact
target first. A replay succeeds only for the identical decision; a stale
version, competing lease, unavailable target or incomplete group changes
nothing. A group gets one choice, and failed or elsewhere-linked members are
reported, not counted as success.

**Leave** is offered only while the upload awaits its decision and every file
is a possible match and image-only. Pages, handlers and the Automation tool
share that Core rule: a new Leave where it is not offered writes nothing and
returns to Upload; a repeat of one already recorded is answered as done.
**Discard upload** is offered once every file has completed and keeps the
source and its processing record.

## No Case Found

An e-mail that no Case or Triage takes waits in the Inbox's No Case Found
scope ([mailbox](mailbox.md)); it is not an Unidentified item.

- One Core rule decides what a received item offers, the same on its message
  and its Unidentified record: Create case while no Case has taken it and it
  can become one; Open the Triage for a classified Triage request with an
  established Principal; Register images for unlinked image-only material
  still awaiting sorting.
- It is decided again automatically only as set out in
  [Automatic association of e-mail](#automatic-association-of-e-mail) and
  [Filing what is associated](#filing-what-is-associated).
- Staff sort one message at a time; the Inbox's only bulk actions are
  Dismiss and Restore ([mailbox](mailbox.md)).

## Case fields and provenance

Every Case datum keeps its current provenance with its identity, version and
time. Showing provenance never confirms a value.

- A value's kind is Fact, Suggestion or Confirmed; its source kind is intake
  evidence, mail route, case acceptance, staff correction, vehicle lookup,
  Principal setting, Principal API or Photo link. A Confirmed value wins for
  current use; earlier values stay in history.
- A value shows one source word (Extracted, AI, E-mail, Lookup, Principal,
  Principal API, Automatic, Photo link, Triage); a value staff typed shows
  none.
- `principal_code` names the Principal for matching and the Case export. An
  acceptance by staff or the Automation Actor with no mail route or API key
  to name the Principal records it Confirmed, source kind case acceptance.
- A derived value names its inputs and calculation, never a raw source.
- Photo link fills are [photo-capture](photo-capture.md)'s; Original report
  cells are [documents](documents.md)'s.

**Emptied box.** Emptying a box whose value was extracted, looked up or
filled records an empty Confirmed value in the staff member's name. The box
stays empty and the earlier value is not shown or used: on the Case,
report, export, lists, readiness, mail linking by registration, Recent cases
search and the estimate's vehicle description (which falls back to the
instruction's only where staff emptied neither make nor model). History
keeps it; only staff retyping brings a value back. Emptying a staff-only
value removes it. A box still showing its pre-fill value was not emptied, so
the fill stands. Due by is not covered ([case-workspace](case-workspace.md)).

**What the draft shows.** The Case draft shows its section blockers, missing
values and contradictions. Missing values are the empty fields the report
needs; contradictions are field-provenance conflicts where two sources
disagree on a field.

### Instruction fields

| Field | Rule |
| --- | --- |
| Claim number | The Principal's external reference |
| Vehicle registration | One set of UK registration shapes for extraction and lookup |
| Source vehicle description | Kept whole with its locator; never split into make and model by guesswork; a third-party vehicle is never the claimant's |
| Vehicle make, model | From the instruction, else an authorised lookup |
| Claimant name, circumstances, date of incident | From the instruction |
| Inspection address | [contacts-and-access](contacts-and-access.md) |

- The instruction date is the Received date: the Europe/London date the
  instruction was received, or the date staff created the Case. It is never
  read, typed or stated over the API; the export and the report print it.
- A one-token QDOS vehicle description is read as the registration in any UK
  plate shape; the unlabelled sole-registration fallback reads the current
  format only.
- A QDOS instruction letter (the PDF named `*_LtrtoEngineerIn.pdf`) fills the
  Case's [Third party insurer](case-workspace.md#claim) with Hastings from two
  places: its "TP Representative Name:" row where the whole value is "Hastings
  Direct", and the page-1 sentence "Please note this is a Hastings Insurance
  case." The sentence fills it whatever the row says, and the fact's source
  names the place. Nothing else fills it: no other row label or value, no other
  mention of Hastings, no other document and no e-mail text, also where no
  instruction letter is identified. Nothing is reported missing.
- AX and ALS wrapped Name and Telephone values join contiguous lines only;
  the Report Due date is not read across lines.
- KBS and YML "Our Client's Vehicle" labels accept straight, left and right
  single quotes. Other per-Principal reading is [principals](principals.md)'s.

### Mileage evidence

Vehicle lookup and valuation are not gates. Mileage evidence ranks: a
staff-entered value; the instruction's text, including a third-party report
sent with it; OCR of a scanned instruction; a photo link's typed mileage; the
DVSA-derived estimate. The estimate fills only when nothing higher exists;
a photo link mileage replaces the estimate and nothing else; an original
report or filed Audatex estimate fills only an empty mileage
([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md),
[photo-capture](photo-capture.md), [estimates](estimates.md)).

## Intake log and technical actions

There is no received-file page: a received file shows on its message, its
upload and the record it became, with Open file. A kept e-mail is named by its
subject with `.eml`, or `Message.eml` when it has none or the subject is a
Windows device name.

The **Intake log** (Administration › Logs, Administrators only; the page is
[administration](administration.md)'s) lists one row per received file with
its outcome: Case created, Triage, Vehicle images, Unidentified, No Case
Found, Could not be read, Closed, Processing failed, Allocation failed or OCR
failed. Failed files counts the last three. Three technical actions, each
with a reason and offered only where it applies:

- **Retry allocation** when the last allocation attempt failed and can be
  retried;
- **Retry OCR** when the last OCR attempt definitely failed: the Worker runs
  it once more with a fresh attempt budget;
- **Re-evaluate** a processed file under the current policy, while it has not
  become a Case and its Unidentified item is not closed.

Each records actor, reason, time and before and after state, and replays by
operation key. The Automation Actor accepts an item as a Case, settles its
inspection address, retries an allocation, opens its Triage and registers its
images through `pegasus_intake_action` ([automation](automation.md)).
