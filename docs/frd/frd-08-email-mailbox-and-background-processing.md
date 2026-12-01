# FRD-08: Email, mailbox, and background processing

> Owner capabilities: MAIL-01 to MAIL-04, MAIL-09, MAIL-21, MAIL-22, MAIL-26, UI-14 · Source PRD: [Pegasus product requirements](../prd/pegasus-product.md) · Design: [design](../design/README.md)

## Short version

- Every retained message keeps its mailbox, folder, item, Message-ID,
  conversation and content hash as separate facts. Mailbox plus Message-ID
  is what makes a message unique.
- Every received message gets one of four mail categories — New instruction,
  Triage request, Cancellation or Pre-Pegasus case — or no category. No category is Case
  correspondence when the message is linked, and No Case Found when it is not.
  A decision may also set Opens query. Sent items carry no category.
- A received message linked to no Case waits in the Inbox's No Case Found
  scope ([FRD-20](frd-20-mailbox-workspace.md#inbox-scopes-and-filters)).
  An e-mail becomes an Unidentified item only when it is image-only material
  (photographs with no instruction fields).
- Every decision and every correction stays in history. Sending is the only
  mailbox write.
- The Worker alone reads mailboxes. Which mailboxes it reads, when each one
  starts and how it is woken are in
  [FRD-26](frd-26-mailbox-allowlist-activation-wake-up-and-recovery.md).
- Automatic Case association happens only when the registration or the exact
  thread points at exactly one Case.
- Interrupted intake work is resumed by the reconcile sweep within a minute
  (operator, 11 October 2026).

What Unidentified means, and which material goes there, is defined in
[FRD-02](frd-02-intake-and-source-identity.md#unidentified-destination-and-reference).

## Purpose

Instructions, cancellations, queries and images mostly arrive by email. This
document says how Pegasus identifies, retains, classifies and routes that
mail, and how retained mail is associated with a Case. The mailbox
allowlist, activation, wipe cutoff, Graph wake-up and recovery are in
[FRD-26](frd-26-mailbox-allowlist-activation-wake-up-and-recovery.md). The
screens are in [FRD-20](frd-20-mailbox-workspace.md). Sending mail and
proving a report was sent are in
[FRD-21](frd-21-outbound-correspondence-and-sent-evidence.md).

## Email, mailbox, and background processing

The product covers the whole approved mailbox estate and full source
messages. The first mailbox is only the first caller. The PRD owns the
mailbox target; [operations](../operations.md) owns dated observations of
deployed mailboxes.

### Inbound mailbox identity

Every retained inbound message keeps these identities separately, and none
stands in for another:

- the durable Pegasus mailbox identity and mailbox address;
- the exact folder identity;
- the provider's immutable item identity;
- the RFC Internet Message-ID;
- the provider conversation identity, when supplied;
- the SHA-256 of the retained source.

Sender, recipient, attachment and received-time facts are evidence, not
identity keys.

**Mailbox plus Message-ID is the duplicate boundary.** Pegasus keeps the
transport value exactly as received and derives one comparison key from it:
trim surrounding whitespace, apply Unicode compatibility normalization, then
invariant uppercase. That key drives the intake receipt, retained-message
comparison and a binary-collated database uniqueness constraint. So values
that differ only in case, normalization form or surrounding whitespace are
one message, and distinct keys stay distinct. Both the raw value and the key
must fit the 500-character identity limit; if normalization pushes it past
that, the message fails closed before anything is stored.

The provider's immutable item identity is a separate coordinate used to read
the item. A change in that coordinate cannot create a second business
occurrence of the same mailbox and Message-ID. The same Message-ID may
legitimately occur in two approved mailboxes. A retained message with no
Message-ID, or an item, Message-ID and content combination that contradicts
a message already retained, fails closed. Pegasus never guesses or
overwrites.

**Thread identity is evidence only.** A thread view may join only retained
messages that share a conversation identity inside the same mailbox and
folder scope. It never reaches into another mailbox or fetches an
unretained item. `In-Reply-To` and `References` help classify and correlate;
they do not loosen this rule.

### Mail categories and correction

A received message has one of four categories, or none. None is
correspondence: linked, it is Case correspondence; unlinked, it waits in
No Case Found. A message nothing has decided yet is Unclassified, not a
category. Unidentified is not a category. Sent items carry no category.
This section is the only owner of the list (operator, 27 October 2026).
[ADR-0069](../adr/0069-one-flat-mail-category.md) records the earlier flat
list and is historical. The decision dossier in git history
(`docs/history/plans/mailbox-categorisation-and-email-matching/`) keeps the
research context and is not a competing owner.

Classification may use mailbox and message identity, direction, headers,
sender and domain, fresh body text, attachment and document evidence,
Principal-route tells, reply and thread signals, and a separately produced
Case correlation. `In-Reply-To` and `References` establish reply context.
`RE:` is a fallback. A `RE:` subject on a message that carries neither header
does not stop a selected Principal instruction that proves its work, as on
Robert James's `Re:<file number>/<client>` instructions (operator, 5 November
2026, [R713](../rulings.md)). `FW:` or `FWD:` alone does not make a reply. A reply is
not a category of its own. Quoted or attached old content is not evidence of
fresh work. A deterministic rule names its policy, version and predicates.
Otherwise an authorised staff member records the decision and the reason.
The history rules below keep the evidence, actor, time, policy version and
later corrections.

| Category | Positive criteria and exclusions | Method | What it does |
| --- | --- | --- | --- |
| New instruction | Accepted Principal Audit, diminution or Inspection instruction evidence; initial work from a client with no accepted route; website-origin evidence meeting the accepted independent fingerprints. A body keyword or quoted old instruction is not enough | route predicate or staff | Carries a work type: Inspection, Audit, or Inspection and Audit. Offers **Create case**; automatic case allocation goes by the work type |
| Triage request | Accepted Triage request; with a missing VRM it waits in No Case Found under FRD-03. A request for a report is not one, nor is a website enquiry (R967, R972) | route predicate or staff | No automatic case: opens the Triage workflow on its accepted Triage match evidence ([FRD-03](frd-03-triage.md)); it gets no Unidentified item |
| Cancellation | Explicit cancellation; it wins over quoted old instructions. The classifier agent gives it only with the Case it cancels linked; a cancellation of a job Pegasus holds no Case for, with other mail about the job in the approved mailboxes or an old-system folder for it, is a Pre-Pegasus case (operator, 27 November 2026, [R1333](../rulings.md); 1 December 2026, R1414) | route predicate or staff | The Case aside's Cancellation received row and the Cancellation received staff notice |
| Pre-Pegasus case | Mail about a case still run in the old system, which has no Case in Pegasus: the e-mail chases or refers to a case Pegasus does not hold, and other mail about it in the approved mailboxes, in its own conversation or another, or an old-system Box folder for the job, is evidence enough (operator, 30 October, 2 and 11 November and 1 December 2026, [R561](../rulings.md), R583, R968, R1414) | staff, the Automation actor or the classifier agent; no predicate assigns it | Leaves No Case Found and is listed in All with its Type chip; the message record's outcome chip reads Pre-Pegasus case; Link to case, Create case and the other acts are unchanged ([FRD-20](frd-20-mailbox-workspace.md#inbox-scopes-and-filters)) |
| Correspondence | Everything else. Not a category. Garage allocation, repairs authorised, report chase and automatic replies are correspondence | route predicate or staff | Linked, it is Case correspondence. Unlinked, it is No Case Found, and its Type reads No Case Found until it is linked (operator, 30 October 2026, [R571](../rulings.md)). Register images is offered only while the message is unlinked, image-only and has no category ([FRD-19](frd-19-image-led-intake-and-pairing.md)) |

Unclassified is the explicit abstention when no accepted predicate matches
or evidence is missing or conflicting. Several matching candidates are
Unclassified too, with the candidates named; no winner is invented. Any
classified message blocks automatic image registration: only Unclassified or
undecided mail is eligible.

Mail from every approved mailbox is classified by the one policy,
`IMailClassificationPolicy`, built per Principal, whichever mailbox received
it (operator ruling, 15 October 2026).

Every retained received message carries a classification decision. A
message whose sender matches no accepted route, or whose route has no
classification policy, is recorded Unclassified under the
`no_mail_classification_policy` rule with the route's reason, so staff can
correct it and the workspace lists it; nothing is left without a decision.

Linking a message does not classify it. A query is not a category.
`OpensQuery` is a deterministic criterion on the classification decision.
When a retained message whose decision has `OpensQuery` joins a Case whose
report is sent, and that message does not already hold a query, the link
opens one. The actor is `system-worker:query-criteria` and the reason is
`Matched query criteria`. A missing retained message opens nothing. A
classification correction does not open or withdraw a query. The query rule
is [FRD-13](frd-13-case-lifecycle-and-workflow.md#report-sent-and-queries).

A body that merely says "audit", a forwarded old instruction, two accepted
matches at once, or incomplete route evidence must never be promoted by
guesswork. A chase may mention several Cases but stays one unlinked
correspondence. Pegasus neither copies it nor links it to many Cases. An
informational summary is retained as correspondence and creates no intake,
Triage or Case work.

Accepted predicates must not overlap. An unexpected overlap is a defect: the
message is Unclassified with the candidates named, and no confidence score or
invented winner resolves it.
[FRD-09](frd-09-principal-and-intermediary-routes.md) owns the route
predicates.

**Correction.** Staff, or the Automation actor, may correct a message to one
of the four categories or to correspondence, with a reason; the history is
kept. A removed code is refused. A
correction to New instruction names the work type the instruction carries,
Inspection, Audit or Inspection and Audit, which Create case preselects and
allocation reads. A correction to or from Triage request writes or removes
the receipt's accepted Triage match, so Open the Triage reads one fact. A
re-evaluation reads a corrected classification in place of the classifier and
never removes or overwrites it or its history.

The mail classifier agent is an Automation MCP client under `automation.mail`
and `automation.intake`; it classifies, links and creates Cases only for mail
that is Unclassified or has no Case and was decided by the pipeline, and leaves
a decision by staff, an Automation caller or a Principal alone (operator,
15 October 2026). It searches Cases to link as the staff Link to case dialog
does (`pegasus_mail_link_destinations` with a query). For an unlinked e-mail it
classifies New instruction, it creates the Case as staff **Create case** does on
the received item (`pegasus_intake_action` `accept`), with the classified work
type, the Principal the item established, and identity facts the instruction
states only where the draft lacks them; it accepts the inspection address
Pegasus suggested and never supplies or corrects one. When Pegasus refuses
the Case, or knows no Principal for the e-mail, the agent takes the type
away: every type but Pre-Pegasus case belongs with a Case, so the e-mail
waits in No Case Found as correspondence, its reason naming the refusal, and
staff create the Case (operator, 27 November 2026, [R1332](../rulings.md),
superseding R714's "stays New instruction"). A missing claimant name or
claim number does not refuse the Case ([R1331](../rulings.md)). An
unsettled inspection address does not refuse the Case: it starts Not ready
with Inspection address named as missing (operator, 11 November 2026,
[R965](../rulings.md)). The Principal is never the model's choice. Where the
item established none, the agent gives `accept` the one active Principal
Contact the sender belongs to by the Contacts directory, as
`pegasus_intake_get` names it; where that names none, the e-mail waits for
staff with no type (operator, 11 November 2026, [R969](../rulings.md);
R1332). An enquiry from
the firm's website form that asks for work is a New instruction and never a
Triage request. When it writes the customer's name and the vehicle's
registration the agent creates the private customer's one-off Case with
`pegasus_case_create` and links the e-mail to it; an enquiry without both
waits for staff (operator, 11 November 2026, [R972](../rulings.md)). An
e-mail that asks for a report is not a Triage request: reports come from
standard Cases, never from a Triage (operator, 11 November 2026,
[R967](../rulings.md)). It may set Pre-Pegasus case
when the e-mail chases or refers to a case Pegasus does not hold, and it has
two read-only lookups for that: `pegasus_mail_mailbox_search` over the
approved mailboxes and `pegasus_old_system_folder_search` under the
old-system Box folder (operator, 30 October 2026, R561;
[FRD-10](frd-10-mcp-automation-and-actor-boundary.md#tool-inventory)). The
mailbox search reads every folder of each approved mailbox that holds mail,
Deleted Items and Sent Items included, because Graph's mailbox-wide search
answered from Sent Items alone; the mailboxes' In-Place Archives are out of
its reach, as Graph v1.0 cannot read them (operator, 1 December 2026, R1416,
R1415). An e-mail that chases or refers to a case by reference,
registration, claimant or claim number, matches no Case, and has other mail
about it in the approved mailboxes is a Pre-Pegasus case; the lookups are
supporting evidence, not a precondition (operator, 2 November 2026, R583).
An old-system folder for the job is evidence on its own: when the mailbox
search finds no other mail about the job, the agent searches the
old-system folders with the reference, claim number or registration the
e-mail names, and a folder found is a Pre-Pegasus case named in its reason
(operator, 1 December 2026, R1414). When none of those finds a folder, it
searches once more with the claimant's full name as the e-mail writes it; a
name can be on more than one job, so where several folders come back it uses
one only when the e-mail plainly points to it (operator, 1 December 2026,
R1424). Other mail
about the job counts wherever it sits, the e-mail's own conversation
included; the e-mail itself and text quoted inside it are not evidence
(operator, 11 November 2026, [R968](../rulings.md), which supersedes R737's
exclusion of the conversation). The
old-system folders are named by the firm's own Case reference, which for a
PRIVATE one-off is the registration, and a reference-shaped term matches a
folder by its own name only as a whole token (operator, 2 November 2026,
R592; 6 November 2026, R736); the search filters by that token before it
caps its hits. The folder search also matches the term, as an exact phrase,
in the names and text of what is filed in a folder, and answers with that
folder, so the saved instruction or the report finds the job's folder by the
Principal's reference or claim number (operator, 1 December 2026, R1413). Every
Unclassified e-mail the agent reviews and leaves is recorded as
correspondence with its one-sentence reason (operator, 2 November 2026,
R584); the agent's never-guess rule, correspondence when evidence is missing
or only quoted text supports a category, decides Unclassified mail only, and
an e-mail that already has a type keeps it unless another clearly fits its
fresh text (operator, 6 November 2026, R739). An Unclassified e-mail the
agent cannot decide because both lookups are unavailable is left unchanged
and looked at again on the next run, with no attempt counted (operator,
6 November 2026, R738). Both means both of that e-mail's own lookups: when
its mailbox search is unavailable the agent searches the old-system folders
with the reference or registration the e-mail names, and one unavailable
lookup, or another e-mail's, defers nothing (operator, 10 November 2026,
R885). For a Triage request with no Case, the agent opens
the Triage as staff **Open the Triage** does (`pegasus_intake_action`
`open_triage`) with the registration written in its subject, body or an
attachment's extracted text, or the one Pegasus's plate reader agreed on in
its photographs (`pegasus_mail_photo_registrations`); it never reads a plate
from a photograph itself, and a request with no such registration waits for
staff (operator, 4 and 6 November 2026, R731, R732, R734;
[FRD-03](frd-03-triage.md)). The body is the fresh text only: the agent
refuses a registration that appears only in the history quoted beneath it,
read from the fresh body `pegasus_mail_get` returns (operator, 16 November
2026, [R1076](../rulings.md)). The agent reads each listed e-mail in full
before deciding it, may read the text the intake reader extracted from an
attachment, or for a scanned PDF the text intake's OCR read from it
(operator, 1 December 2026, R1423) (`pegasus_mail_attachment_text`,
[FRD-10](frd-10-mcp-automation-and-actor-boundary.md#tool-inventory)), and
counts an e-mail reviewed only once it has given it a verdict, which may be
to leave an e-mail that already has a type; a run that decides nothing is
retried, and an e-mail with no verdict in three completed runs while
unchanged is not looked at again until it changes. A write whose answer is
lost is settled by reading the e-mail again: the write's own effect there is
a done write. The list's first page carries Pegasus's count of Inbox mail
the pipeline decided that is Unclassified or has no Case, computed outside
the list's filters; a run that lists no candidate while that count is above
zero logs `warning: candidates hidden`, and four such runs in a row end
`failed: candidates hidden` (operator, 4 November 2026, R735).

**Run record.** The agent records each of its runs in Pegasus (operator, 27
November 2026; [R1318](../rulings.md)). Once Pegasus answers it opens the run
through `pegasus_classifier_run_record` with the settings it runs with (dry
run or write, model, batch, list pages read, spending cap and its version),
and it closes the run with how it ended, the e-mails it had, Pegasus's count
of mail awaiting a decision and whether the list hid it, its verdicts, failed
and deferred e-mails, turns, cost, duration, any error, the model's closing
summary, and one row for each e-mail of its batch: what it did (classified,
linked, created a Case or a one-off Case, opened a Triage or a query, left it
as it is, left it for staff, left it until the next run, failed, set it aside
or did not reach it), the type it gave, the Case, its reason and Pegasus's
refusal. A dry run's acts are what it would have done. A run with nothing
eligible, or whose list hid mail, is recorded too; a run that finds Pegasus
unavailable records nothing. Only the Automation Actor writes a run, a
repeated open or close changes nothing, and a record that fails is logged
while the run goes on. In production the agent also keeps each run in the
`runs` table of its own storage account, which the hosted test instance
reads (R1319). A run's calls are found in Action logs by its window, from its
open to its close: its operation keys carry no run id, because Pegasus
replays a write by its key and a later run's retry must meet the write an
earlier run made (a query opened, for one). The runs are shown
on Administration › Mail classifier
([FRD-17](frd-17-administration-workspace.md#mail-classifier)); how long they
are kept is an [open decision](../open-decisions.md).

**History.** Every automated or human classification decision keeps the
source identity, policy key and version, outcome, evidence references,
confidence or ambiguity facts, the actor or automated identity, and the
time. A correction, override, reversal, link, unlink or relink keeps the
original decision and adds the reason, structured before and after values,
actor, time, outcome and policy or evidence references to permanent history.
Queues, routes, counts and events are recalculated from that history without
deleting anything.

A rule change never silently reinterprets old decisions. Re-evaluating a
cohort needs an explicit approved operation. A technical replay is
idempotent and is not a new business decision. A wrong Case allocation
follows the reasoned `Created in error` replacement route in
[FRD-01](frd-01-case-identity-and-lifecycle.md) and never reuses a
reference. Message and file bodies, credentials, tokens and secrets never go
into action history. Polling, retry, lease and adapter mechanics stay in
telemetry.

### Automatic Case association of retained mail

Automatic association of inbound mail is deliberately cautious. Every linking
signal that has any candidate contributes its whole candidate set, and the
message is linked only when their intersection is exactly one Case that can
take an association — current and not archived. A reply into a thread that
holds a Triage links to the Triage as a reply links to a Case (operator,
28 October 2026; R469, superseding R455). The signals are:

- the Cases the other messages of its exact mailbox-and-conversation thread
  stand linked to; a message is never thread evidence for itself, so the link
  an earlier attempt wrote cannot become evidence for its own redelivery;
- the Cases of the retained received messages and Pegasus Sent items, in any
  approved mailbox, that its `In-Reply-To` and `References` headers point at;
- the Cases whose indexed durable claim token its subject or current body
  names, across every Principal; or
- the Cases carrying its normalised vehicle registration, narrowed by the
  message's incident date first: candidates with a different date are dropped,
  and an equal date wins when exactly one remains. A date that leaves no
  candidate removes the registration from the decision; it never vetoes
  another agreeing signal. A message that names no registration of its own
  has the one its photographs read: those inside its PDF, text layer or
  images only, and those attached beside it, or, for a classified message
  with no document, its photographs alone (operator, 28 October 2026,
  R474; 6 November 2026, R733).

Pegasus abstains when no signal has a candidate, when the intersection is not
exactly one Case — signals that disagree, or a set that stays several — or when
the evidence changes before the serializable write. Mail
association never re-decides a Case the message's case match eliminated, or an
`Ambiguous` match
([FRD-09](frd-09-principal-and-intermediary-routes.md#accepted-principal-email-routes-and-automatic-association)).
A claim reference is read only as a bounded token compared with the indexed
durable claim token; the message's free text is never matched as an unbounded
subject or body. So a first message may qualify by its unique registration
before its thread is linked, and a later message with no registration may
qualify from the exact thread, from the message it answers, or from the claim
reference it names. The system-worker association is append-only and
idempotent, follows the ordinary current-association and staff-reversal
precedence, and never changes the mailbox.

Two messages of one conversation can be processed together, so one may read
its thread before the other's Case is recorded. A message that ends in No Case
Found is therefore decided again, on the same signals, when another message of
its exact mailbox-and-conversation thread comes to stand linked to a Case or to
open a Triage within two hours of its own processing; after that it stays No
Case Found for a person. A message with any association row, a staff unlink's
included, is never decided again this way (operator, 10 November 2026; R884).

### Mail identity and repeated receipts

Provider coordinates identify a mailbox occurrence for reading and polling;
they are not the business duplicate identity. The shared intake identity
policy recognises the same message within its durable mailbox while keeping
each receipt, its mailbox, folder and item identity, and its received and
discovery times. Equal content alone never erases an occurrence or creates a
new Case. [ADR-0044](../adr/0044-mail-occurrence-and-business-identity.md) records the
technical separation.

A query received for or attached to a Report sent Case, and the reply
that resolves it, follow
[FRD-13](frd-13-case-lifecycle-and-workflow.md#report-sent-and-queries). The
received query and the actual reply are retained as Case correspondence.

## States and transitions

| Thing | States |
| --- | --- |
| A retained message | Processing (sender not yet established); one of four categories, correspondence, or Unclassified; Case-associated or not |

Case states are owned by
[FRD-13](frd-13-case-lifecycle-and-workflow.md#states-and-labels). Approved
mailbox and Graph subscription states are owned by
[FRD-26](frd-26-mailbox-allowlist-activation-wake-up-and-recovery.md#states-and-transitions).

## Edge cases and fail-closed behaviour

- A message with no Message-ID, or one that contradicts a retained message:
  refused, never guessed.
- An Inbox message whose sender is the receiving approved mailbox itself,
  the copy of the mailbox's own reply: not intake, no receipt, no retained
  Inbox record; the Sent copy is the record
  ([FRD-26](frd-26-mailbox-allowlist-activation-wake-up-and-recovery.md);
  operator, 2 November 2026; R582, R587).
- A comparison key over 500 characters: refused before storage.
- Two accepted predicates matching one message: a defect; the message is
  Unclassified with the candidates named.
- A registration with zero or several Case candidates, or thread and
  registration disagreeing: no automatic association.
- A reply with no registration in a thread that holds a Triage: linked to
  the Triage as a reply links to a Case, never a processing failure
  (operator, 28 October 2026; R469, R468).

## Acceptance evidence

- Core tests for the Message-ID comparison key, the 500-character limit and
  the duplicate boundary across two mailboxes.
- Classification predicate tests for each mail category, including the
  refused promotions.
- Deployment and live acceptance are separate evidence tiers
  ([engineering](../engineering.md#required-evidence-tiers)).

## Links

- Capabilities: `MAIL-01`–`MAIL-04`, `MAIL-09`, `MAIL-21`,
  `MAIL-22`, `MAIL-26`, `UI-14` in
  [capabilities](../capabilities.md).
- Related FRDs: [FRD-02](frd-02-intake-and-source-identity.md)
  (Unidentified, intake receipts),
  [FRD-03](frd-03-triage.md) (Triage requests),
  [FRD-09](frd-09-principal-and-intermediary-routes.md) (route predicates),
  [FRD-13](frd-13-case-lifecycle-and-workflow.md) (Case states),
  [FRD-20](frd-20-mailbox-workspace.md) (mail screens),
  [FRD-21](frd-21-outbound-correspondence-and-sent-evidence.md) (sending
  and Sent evidence),
  [FRD-26](frd-26-mailbox-allowlist-activation-wake-up-and-recovery.md)
  (mailbox allowlist, activation, wake-up and recovery).
- Technical constraints:
  [ADR-0044](../adr/0044-mail-occurrence-and-business-identity.md) (mail identity
  separation), [ADR-0036](../adr/0036-outbound-mail-via-approved-mailbox.md)
  (approved mailbox sending),
  [ADR-0052](../adr/0052-dismiss-by-logical-folder.md) (no Delete control),
  [ADR-0069](../adr/0069-one-flat-mail-category.md) (one flat mail
  category).
