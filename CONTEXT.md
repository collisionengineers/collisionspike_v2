# Pegasus glossary

The business terms of Collision Engineers' case-management and reporting
domain. Each entry says what a term means and which words to avoid; the
rules for it are in the area docs listed in the
[product overview](docs/product/README.md).

## Language

**Case**:
A permanent record of Collision Engineers work. An instructed Case is the
formal record created once its Principal, Case type and identity-critical
facts settle; a Triage Case is a Case whose request is not a definitive
instruction; an Image-initiated Case is a separate image-first record with
no Case/PO (see Image intake).
_Avoid_: Job

**Principal**:
The organisation that instructs Collision Engineers and pays for the work.
A Principal may also submit instructions through the Principal API. The Case
export names the field `Work Provider`.
_Avoid_: Client, Provider, Work Provider, sender

**Case/PO**:
Collision Engineers' immutable internal reference for a Case, allocated from
its Principal's sequence: no prefix for an Inspection or Inspection + Audit
Case (`QDOS26001`), `a.` for a standalone Audit (`a.QDOS26002`) and `t.` for
a Triage (`t.QDOS26003`). The Audit reference of an Inspection + Audit Case
(`a.QDOS26001`) names its Audit report; it is not a Case/PO and consumes no
number. A one-off Case for a private customer is referenced by its vehicle
registration instead: `AB12CDE`, `AB12CDE.2` for a later one-off of the same
vehicle, and `a.AB12CDE` for a standalone Audit.
_Avoid_: Claim number, external reference

**Private customer**:
The standing Principal record, code `PRIVATE`, that holds Collision
Engineers' one-off work for a private individual with no instructing
organisation. A one-off Case belongs to it and is referenced by its
registration.
_Avoid_: one-off Principal, no Principal

**Received date**:
The Europe/London date a Case was received: its instruction's receipt, or
its creation when staff create it directly, unless staff set another on the
Case. It is the Case's only instruction date: the Case export's
`Instruction Date` and the date the report says instructions were received.
_Avoid_: Instruction date (as a separate fact), processed date

**Image intake**:
A durable Image-initiated Case record for image-only material with a usable
normalised registration. It carries an Image Intake Reference, may merge
into one eligible instructed Case, and otherwise awaits a definitive
instruction or is closed by staff with a reason. It never becomes a formal
Case/PO.
_Avoid_: Image Case, temporary Case

**Image Intake Reference**:
The registration-based identity of an Image intake,
`{normalised VRM}-{sequence}`, with at least two digits (`-01`), growing
past `-99` and never reused. It is not a Case/PO; association with a Case
keeps it permanently as linked history.
_Avoid_: Case/PO, external reference

**Intermediary**:
An organisation that routes work without thereby becoming the Principal.
_Avoid_: Principal, client

**Repairer**:
A reusable organisation with a name, full address and contacts that may
relate to several Principals and is deliberately associated with a Case as
its vehicle holder or repair organisation.
_Avoid_: Principal, image sender

**Image Source**:
The actual supplier of a Case's images, whether a Principal, Intermediary,
Repairer or individual, including the person who sent them on a photo link.
_Avoid_: Sender

**Photo link**:
A link Collision Engineers gives one person for photos of one vehicle. It
opens the guided capture app on their phone with nothing to install, shows
only the registration, and is add-only until it expires. Its photos file on
the Case or become a Vehicle images record.
_Avoid_: upload link, portal

**Standing photo link**:
The lasting link of a Principal, Claim Source or Repairer contact, kept on
WhatsApp or printed as a QR code, or the one website link for private
customers. It only starts photo links and never takes a photo itself.
_Avoid_: profile, QR link

**Photo capture**:
The guided capture surface as a whole, and the staff page of that name where
Direct links, sent for a Case, and Standing links are followed with what
they bring in.
_Avoid_: guided capture tool

**Inspection images / Additional information**:
The two baskets of a photo link's items. Inspection images (the overview,
damage, number plate, VIN and dashboard) arrive In report; additional
information (the accident scene, the other vehicle, paperwork and video)
arrives not In report and never goes into the report by itself. A basket is
the In report toggle, not a folder: the Case's Box folder stays flat.
_Avoid_: folders

**Third-party vehicle evidence**:
Source evidence of a vehicle other than the Case vehicle, identified from
reliable image detail and recorded by staff as the Third party image tag. It
stays in the Case but is excluded from Case-vehicle selection and the Case
export's images.
_Avoid_: Wrong image, unrelated evidence

**Audit**:
An Audit Case is instructed work to review another engineering firm's
original report. A standalone Audit Case's Case/PO is `a.` plus its own
number from the Principal's sequence (`a.QDOS26002`). It is created with or
without that report; until a filed document is recorded as the original
report it shows **Original report missing**. Its assessment outcome is
recorded on the Case, not in its identity. A Principal's standalone Audits
may instead follow the **Garage authorisation & invoice** workflow: the
Audit of a garage's repair, which has no original report. The Audit of an
Inspection + Audit Case is part of that Case, not an Audit Case.
_Avoid_: Triage, sorting

**Inspection + Audit**:
One Case holding an Inspection and, where one is needed, its Audit.
Collision Engineers completes its standard Inspection on the Case
(`QDOS26001`); **Create audit** adds the Audit to the same Case as a separate
copy of the Case's values that only the Audit edits, with its own report
under the Audit reference (`a.QDOS26001`), its own fee note and an `a.` Box
subfolder. The Case keeps one state, one Files and one Notes; no second Case
and no second number is created.
_Avoid_: Combined report, two-spec Inspection, linked Audit Case

**Triage**:
A Case type for an assessment request that is not a definitive instruction.
Its Case/PO is `t.` plus the next number from the Principal's sequence
(`t.QDOS26003`). It follows its own Triage states and ends with a decided
outcome; a later definitive instruction is a separate Case with its own
number. Generic sorting of mail or files is never called Triage.
_Avoid_: pre-Case Triage record, T-reference, Triage (for generic sorting)

**Unidentified**:
Safely retained image material, or an inseparable image submission group,
that has not become a Case or an Image intake: its identity, meaning,
ownership or destination cannot be established, or the uploaded image file
could not be read. Only images become Unidentified; a non-image e-mail with
no Case waits in the Inbox's No Case Found scope instead. An item has an
immutable U-reference and a reason. Readable material that must not become a
Case is closed with a reason, and a closed item can be reopened. Cases lists
the items under Unassigned Images. Unidentified is distinct from Triage, a
missing Audit original report, Image intake and a Case in Not ready, and it
is not a mail category.
_Avoid_: Triage, Blocked, Blocked intake

**Mail category**:
The one category a retained received message may have, from four: New
instruction (with a Case type of Inspection, Audit, or Inspection and
Audit), Triage request, Cancellation, and Pre-Pegasus case (mail about a
case still run in the old system, with no Case in Pegasus). Every other
message has no category: linked to a Case it is Case correspondence;
unlinked it waits in No Case Found. A classification may also set Opens
query, which is not a category. Sent items carry no category.
_Avoid_: family, subtype, destination, Other, Ambiguous, Unclassified (as a
category), Query (as a mail category)

**Held**:
A Case state that pauses progression and recurring chasers until staff
decide. A hold records a reason and may carry a Review on date, when it is
next due for a decision. Pegasus places two: sending an Initial report
holds the Case, in the sender's name, until a confirmed Repair invoice
releases it; and a Principal's rule may hold a Case with a reason.
_Avoid_: Cancelled, closed

**Created in error**:
A reasoned disposition for a Case created against the wrong Principal. Its
immutable reference stays consumed and links to its replacement; the Case
reads Closed and never returns to work.
_Avoid_: Delete, reopen

**Closed**:
What every screen shows for a Case in any of its four closed dispositions:
`Principal cancelled`, `Collision Engineers rejected`, `Created in error` or
`Source email unlinked`.

**Associated**:
The settled outcome for an Image intake whose evidence has been linked to
one eligible instructed Case before its report. It becomes final at report
delivery; before then authorised staff may reverse it with a reason. The
intake reference, Case identity, source evidence and relationship history
remain permanent.
_Avoid_: Merged, delete, erase

**Report sent**:
The Case's last stage, entered when the report's Sent evidence is linked
(for an Inspection + Audit Case with no Audit included, the Inspection
report's). The Case stays editable; Report sent is never a closure, and
there is no Completed state.
_Avoid_: Completed, Complete, Post-report, Closed

**Query**:
A record on a Case, opened once the report is sent: a linked e-mail, or a
query staff logged with its channel and details. While any query is open the
Case reads Query, whatever its stored state. A dispute (a challenge to a
delivered report or finding) and an amendment request are queries; there is
no separate dispute type.
_Avoid_: Query state, Dispute as its own category

**Repair spec**:
One named repair specification on a Case: its lines, labour rate, VAT and
totals. A Case may hold several; the Current one feeds the report. A spec
brought back from Glass's belongs to that Glass's estimate. "Estimate" names
a repairer's or provider's source document.
_Avoid_: accepted estimate, Use estimate, Resume (as a button)

**CE estimate**, **External estimate**, **Repair invoice**:
Three document types. A CE estimate is an estimate Collision Engineers
produced, a Glass's session's files included. An External estimate is a
repairer's or another provider's. A Repair invoice is the repairer's invoice
for the repair it carried out.
_Avoid_: Estimate (as a document type), garage estimate, garage invoice

**AI Proposal**:
An immutable model-generated candidate repair specification, never a report
document, kept apart from the Case until an authorised staff member
explicitly accepts or applies it.
_Avoid_: AI assessment, automatic repair specification

**Estimate document**:
The non-retained PDF presentation of one saved estimate version and its
Core-owned calculations. It is not a report, approval, delivery or source
estimate.
_Avoid_: Estimate report, generated report

**Automation Actor**:
A named non-human principal that performs one explicitly authorised set of
Pegasus actions through Core use cases, with its own permanent history.
_Avoid_: Service account, staff impersonation, background task

**Send to AI**:
The staff-triggered handoff of work on a Case to an AI client through the AI
job list, its one transport. It may return proposals and make the attributed
casework writes staff make through Core, professional findings included,
each the Case's value shown with its AI source tag. Outward correspondence
and report sending stay with staff or the Automation Actor.
_Avoid_: Send to Claude, AI assessment, automatic report

**First sent to Engineer**:
The Case's first entry into With Engineer, recorded once per Case by its
first `state_ReportPreparation` workflow event. A Case export is not a
handoff and records no such event; the event is not delivery or report-sent
evidence.
_Avoid_: Sent to Engineer (the activity count), report sent

**Sent to Engineer today/week**:
The Work Centre activity count of Cases whose First sent to Engineer falls
within the Europe/London day or Monday-based week. A Case that returns to
With Engineer is not counted again.
_Avoid_: First sent to Engineer (the per-Case event), reports sent

**New cases today/week**:
The Work Centre count of instructed Cases created within the Europe/London
day or Monday-based week, whatever became of them later, a cancellation or
rejection included. Image intakes, Triage Cases and Unidentified items are
not counted.
_Avoid_: In today, Due today, received today

**Reports sent**:
The count of reports first sent, on the Work Centre and in Management
Reports alike: each report once, at the first Pegasus report e-mail that
carried it. An Inspection + Audit Case's Inspection report and Audit report
are two reports, even when one e-mail carried both. Generating a report is
never counted, and an Initial report's send is not counted at all.
_Avoid_: Reports produced, Cases sent, report e-mails, Report sent (the Case
stage)

**Re-send**:
Any later send of a report already sent. It is counted on its own, never as
another report sent.
_Avoid_: Second report, duplicate

**Initial report**:
The report a Garage authorisation & invoice Audit generates once its garage
is authorised and before its repair invoice is filed: the ordinary Audit
report with no fee note and no ULA Invoice, named with "initial" before
"report". Its send is counted nowhere and proves no Report sent; the real
report after the repair invoice is the Audit's report, named and counted as
its first send.

**Not ready**:
A Case state for an instructed Case whose ordinary business details,
required source images or other progression requirements are incomplete.
Image quality and coverage assessments are advisory and never make a Case
Not ready; a pre-Case Image intake is not a Case state.
_Avoid_: Unidentified

**Review**:
The Case state reached automatically when every required instruction item
and image is present. Staff hand a Review Case to an Engineer; there is no
separate act of reviewing instructions or images.
_Avoid_: Reviewed checkbox, staff review gate

**Field provenance**:
The current evidential origin of a Case datum: a direct value names its
source, and a derived value names its accepted inputs and calculation.
_Avoid_: Source label, value status

**Always-image-based Principal**:
A Principal whose inspection-mode setting fills in Image Based Assessment
at Inspect at and as the inspection address when a Case is created (staff
may still set an explicit location on a Case).
_Avoid_: Image-based client, provider exception

**Image Based Assessment**:
The inspection type of every Case, and the exact report value recorded at
Inspect at instead of a physical inspection address; always written out in
full in staff-facing surfaces and documents.
_Avoid_: IBA, image-based mode, desktop assessment value

**Report sending rules**:
A Principal's standing instructions for sending a Case's report: where it
goes and from, who is copied or never copied, what goes with it, what holds
or stops it, and which Case tasks follow it. They are an "On every Case"
list of actions and numbered "If … Then …" rules. In dispatch, a **Hold** is
a text staff tick as done before Send, and a **Stop** refuses Send until
staff with casework override it with a recorded reason; neither is the Held
Case state.
_Avoid_: Sending SOP, dispatch rules, Held (for a dispatch hold)

**Vehicle enrichment**:
Vehicle observations from external sources gathered after intake to enhance,
but never silently replace, Case data.
_Avoid_: Vehicle-data integration, automatic correction

## Interface vocabulary

The domain names above are the language of the code. Several are not what
an operator reads: the interface maps them through
`Pegasus.Web.Presentation.OperatorLabels`, and both layers are correct in
their own place. Internal identifiers (`Intake*`, `ImageIntake*` and the
rest) are unchanged by the mapping; the ban is on what an operator sees.

| Domain term | Interface term |
| --- | --- |
| Intake receipt | A row of the Intake log ("Files received", "Received files") |
| Image intake | Vehicle images |
| Image Intake Reference | Image reference |
| State (case filter) | Case stage |

The word "intake" never appears in operator-facing text except the
Administrator's **Intake log** tab name. `Review` and `Ready to review` name
the Case stage only.
