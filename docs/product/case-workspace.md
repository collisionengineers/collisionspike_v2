# Case workspace

The Case page at `/Cases/{id}` is where staff read and work one Case: its
facts, the Engineer's findings, the report, files, notes, tasks and queries.
The Automation Actor, and staff through a connector or signed in from Pegasus
Desktop, change the same record through the same Core commands and the same edit lease. This doc
says what the page does and how the edit lease guards every change.
Lifecycle is in [cases](cases.md), findings in
[findings-and-settlement](findings-and-settlement.md), estimates in
[estimates](estimates.md) and sending in
[reports-and-sending](reports-and-sending.md).

## In short

- One scrolling page of sections, Queries last; every section can always be
  read.
- Editing is one page-wide session over one edit lease; every change saves
  as it is made, and Done ends the session.
- One Actions menu offers only what Core permits; Next action names the one
  next step.
- A second editor asks the holder to hand over; after 45 seconds unanswered
  the member of staff who asked may Take over anyway. Staff take over an
  Automation lease at once. A Vehicle images record is asked for the same
  way.
- Every change carries the lease token and the version loaded; a superseded
  lease, or a save over a value the system filled after the page loaded, is
  refused and nothing is overwritten.

## Sections

A Triage Case at the same address renders the Triage Case page instead
([intake](intake.md)).

| Section | Domain rules |
| --- | --- |
| Case details: Case, Claim source and Principal cards, Accident circumstances | here |
| Claim: the Claimant card | here |
| Original report | here |
| Inspection details | here |
| Vehicle, with Damage and Valuation inside it | [vehicle-checks-and-valuations](vehicle-checks-and-valuations.md), [findings-and-settlement](findings-and-settlement.md) |
| Repair Spec | [estimates](estimates.md) |
| Decisions | [findings-and-settlement](findings-and-settlement.md) |
| Report | [reports-and-sending](reports-and-sending.md) |
| Files: Documents, Images, Correspondence | [documents](documents.md) |
| Notes: Notes and History tabs | here |
| Queries | here; query lifecycle in [cases](cases.md) |

- Damage and Valuation have no section-row link of their own; Vehicle's
  covers them. Original report appears only on a standalone Audit of an
  original engineer's report, never on a Garage authorisation & invoice
  Audit. Tasks is a dialog, not a section ([Tasks](#tasks)).
- `?section=` jumps to a section in one movement, made at once, with the
  section under the section row. A jump to a blocker's field outlines the
  field and centres it only when it lies more than half a screen down its
  section, so the page never backs into the section before.
- Reading and editing show the same fields in the same places. Each value
  carries its source tag (Extracted, AI, E-mail, Lookup, Principal,
  Principal API, Automatic, Photo link, Triage) in both modes, a staff value none, and keeps it until staff
  change the value ([intake](intake.md) owns provenance).

A Case save lands only in Not ready, Review, With Engineer and Report sent;
there every section edits under the lease, the Engineer sections (Damage,
Valuation, Repair Spec, Decisions, Report) by every enabled staff role. Core
refuses a save in Held, in a closed state and on an archived Case ("The Case
cannot be saved in its current state."), and no lease can be claimed on an
archived Case. On a closed or archived Case, **Edit Case** and section-head
**Edit** are absent. On a Held Case, an edit session is for Files (documents,
tags and **In report**) and scheduled chases only: Case fields, Engineer
sections, section-head **Edit**, image preparation (Crop, Rotate, order, drag
and Full page) and the DVLA/MOT lookup are absent or read-only. An open query
is a mark, not a state.

## Ribbon and aside

The ribbon shows the Case/PO as the heading, the
registration, claimant, Principal and Engineer; chips for the state ("Held ·
review on {date}" when a hold has one), the Case type, "{name} is editing"
while a colleague holds the lease, and the Engineer's recorded outcome,
roadworthiness and repair cost as a share of the Engineer's Value; Original
case or Replacement case on a corrected Case ([cases](cases.md)); Edit Case,
or Editing with its status word (Saving…, Saved {time}, or why the last
change failed) and Done; Send photo link, absent on a closed or archived
Case and while photo capture is off ([photo-capture](photo-capture.md));
and the Actions menu.

- With no Engineer an open Case reads "Unassigned" and a Report sent or
  closed Case "Not recorded"; the Cases list's quick detail reads "Not
  assigned".

The aside holds **Pinned notes** first while a note is pinned
([Notes](#notes)); **Views** once an Inspection + Audit Case has its
Audit; **Linked cases** while a Triage Case is linked (its `t.` Case/PO,
state and current finding); **Figures** (Repair cost inc VAT, Engineer's
Value, Repair cost of value); **Original report** on the Audit view;
**Next action**; and **Report not ready** while anything is outstanding.

### Next action

AI drafts ready on the Case come first, each with its action. Then one step.
On the [Inspection view](#inspection-and-audit-views) it is the Inspection
report's own, a Held Case included; otherwise the first that applies:

1. Closed or archived: none, and no card unless something else shows.
2. An open task that takes over Next action, except on a Held Case, whose
   step stays the hold: the task is the step in place of every step that
   follows, its description with Complete (when tasks may change; returns to
   the Case without opening the Tasks dialog) and a link to the Tasks dialog.
   With several, the oldest is the step; on Report sent the open-tasks list
   below omits the task already drawn as the step.
3. Review, or With Engineer with no Engineer: Assign Engineer, opening the
   Actions menu's dialog, with Take beside it while Unassigned; named with
   no control where the menu does not offer it.
4. Not ready: the first outstanding Case requirement, else the state's
   own step. Held: the hold, whatever requirement is outstanding: the state
   chip's text with its review date ("Held · review on 24 Sep"), the reason
   the hold was placed with beneath it, and Release Hold, opening the
   Actions menu's dialog (named without it while a colleague edits). The
   [repair invoice hold](cases.md#garage-authorisation--invoice-audits)
   also offers Upload after it, opening Upload for this Case as Add evidence
   does, where the Repair invoice that releases it is filed.
5. An open query: Answer query, whose control is Reply (composer opened with
   Mark query done ticked) when the oldest open query came by e-mail and
   staff mail is available, else Mark done.
6. Report not ready: its first blocker. On a Garage authorisation & invoice
   Audit With Engineer with an Engineer, Authorise garage comes first, with
   one Mark done that posts at once with no dialog or reason (named without
   it while a colleague edits).
7. Generate report until the report is stored; "Waiting for the report to
   be stored" while it files to Box. It reads Generate initial report while
   the report the Case would make next is an
   [initial report](reports-and-sending.md#the-initial-report).
8. Stored, not sent: on an Inspection + Audit Case with no Audit, Create
   audit with Send report beside it; otherwise Send report, which reads Send
   initial report while the stored report is one. While editing
   Send report opens its dialog; reading, it jumps to Report. Where the
   Case's Claim Source withholds the Audit ([cases](cases.md#create-audit)),
   Create audit is not the step: Send report is, with one line beneath it,
   "Audit not produced — {Claim Source} rule (no audit on Total loss)." or
   "(no audit on any Case).".
9. Once a send is accepted (Pegasus's own send record, not the Sent poll):
   none.

- A requirement or blocker step shows what is missing, its source and why,
  with one control to where it is cleared. A blocker naming one field
  outlines it and focuses it while editing.
- The Damage markers step has **View images** beside its control once an
  image can be read, opening the window Pop out opens.
- Once Report sent is recorded, open tasks follow the step, oldest first,
  each opening the Tasks dialog. A cancellation message linked to an open
  Case adds Cancellation received with Open message.
- A stale generation adds the dismissable warning "A newer fact changed
  after this generation. Generate again before delivery."
- The Cases list's Current work names the same step
  ([work-centre](work-centre.md)).

### Report not ready

- Lists everything outstanding, the step's item included: every outstanding
  Case requirement, then every report blocker under the section that clears
  it, each as a link with its source and why. Never a count or percentage.
- Headed "Report not ready" while a blocker remains, else "Outstanding
  requirements".
- Rows run in page order, section by section, then by where the clearing
  field sits; a blocker no section clears comes last under Accounts (a link
  only for an Administrator).
- Original report missing and External estimate incomplete link to Files; Vehicle registration and mileage incomplete to
  Vehicle; other Case requirements to Case details. A missing Overview or
  report image opens Files on Images; the fee lines open Report on Fee.

## Actions menu

- Offers only what Core permits for the state and viewer, in and out of a
  session. Create audit alone is always listed on an Inspection + Audit
  Case, greyed with Core's refusal on hover when refused (the Claim Source's
  rule reads as that same line).
- Inside a session an item keeps it: the page holds the next lease and stays
  editing, unless the action closed or archived the Case. Outside one it runs
  under a lease claimed for that action and consumed by it; a refused or
  abandoned action frees it.
- While a colleague holds the lease only Export case, Tasks, Log query, Send
  chaser and Send photo link remain.

| Item | Offered | Asks |
| --- | --- | --- |
| Assign Engineer | Review, With Engineer | Eligible enabled staff (the viewer first, "Name (you)") or Unassigned |
| Export case | Always; no lease ([documents](documents.md)) | |
| Tasks | Always | |
| Case alerts | Not closed or archived, and no colleague editing; no lease ([Case alerts](#case-alerts)) | Alert text |
| Mark report sent | With Engineer with detected or linked Sent evidence; any state on the Inspection view | |
| Log query | Report sent | Channel (E-mail, Phone, WhatsApp, Other), details |
| Return to Review | With Engineer, Report sent | Reason |
| Return to Engineer | Report sent | Reason |
| Undo garage authorisation | Authorised Garage authorisation & invoice Audit, not closed or Held; a current initial report goes stale | Reason |
| Return to work | Closed other than Created in error, not archived | Destination stage, reason |
| Archive | Closed, not archived; greyed "Complete or cancel every open task first." while a task is open | |
| Unlink report evidence | With Engineer with Sent evidence recorded, as Core allows ([cases](cases.md)) | Reason |
| Send chaser | Not closed or archived, staff mail available; no lease ([reports-and-sending](reports-and-sending.md)) | |
| Record chase | While editing, with a chase scheduled ([cases](cases.md)); recording it ends the edit session | Recipient, channel, content, outcome |
| Place on Hold / Release Hold | Not closed | Reason; optional Review on date |
| Correct principal | Not closed, where the Case's origin allows | |
| Create audit | Inspection + Audit Case; lands on the Audit view | Nothing |
| Close case | Outcomes Core permits | Outcome, reason; "E-mail the Principal" for Collision Engineers rejected |

## Editing and saving

- Edit Case, or an editable section head's Edit, enters one page-wide edit
  mode without moving the page.
- A cell saves when it is left; a composite editor (Repair Spec grid,
  Damage plan, Valuation calculator and cards, Report wording) when focus
  leaves it or after a short pause. Ctrl S saves now; without script the
  ribbon's Save now is the save.
- Each save is the one Case save: Case fields, Repair Spec, guide cards and
  valuation calculation together under one version. Nothing else has a save
  of its own, and an unchanged spec or card is not rewritten.
- One save is in flight at a time; a change made meanwhile saves when it
  lands. An action (Done included) or a link away waits for it; Refresh
  during a save is declined; a refused or lost save stops what waited. A
  value the browser cannot accept is not sent; the status word says so.
- A save's answer redraws the ribbon, notices, aside and dialogs and carries
  the version, token and key the next save sends; nothing reloads.
- Done ends editing and releases the lease; there is no Save or Cancel.
  Leaving the Case by a link lands any unsent change, ends edit mode and
  releases the lease; a link within the Case keeps editing. Closing the tab,
  Back or a typed address sends an unsent change as the page hides, with no
  prompt, and the lease lapses by server time.
- A Case save needs no reason; holds, releases, corrections and a return to
  engineering record one. A session leaves one History entry naming every
  field it changed.
- A document action (tag, New tag, In report) posts in place and redraws its
  tile; the other sections follow as after a save.

### Refusals

- A refusal refuses the whole save, keeps every typed value, says why in
  the status word and a notice, and the next change tries again.
- A save over a newer value shows "Your change was not applied" with each
  proposed value beside what the Case now holds; nothing is merged or
  forced.
- A refused value shows Core's sentence, prefixed by the field's label when
  it names none ("Vehicle registration: The value cannot exceed 20
  characters."). An unreadable value reads "{Field} is invalid." ("Mileage
  is invalid."), after "The mileage unit is invalid." for the unit.
- A decision's partner field (salvage category and value, the unroadworthy
  reason, the contract sum) is a readiness item, never a save refusal.
- Changed report wording saved while the report cannot be projected refuses
  that whole save and stays on screen; later saves leave it out, so they
  land, until the Engineer changes it again
  ([reports-and-sending](reports-and-sending.md)).

### Catching up

- System work moves the version under the session without ending it. When
  a save's answer or the heartbeat shows the Case moved on, or a save is
  refused or unconfirmed, the page catches up once nothing is in flight.
- It redraws the ribbon, notices, aside, closed dialogs and every section
  holding no unsent value, keeping the place, focus, typing, open menus and
  the aside's scroll. If a colleague now holds the Case, every section stays
  as it is so typing can be copied.
- A guide card's notice survives a redraw. It goes when Get valuation is
  pressed again, a calculation succeeds or editing ends, or when the redrawn
  card holds figures or the save recorded the calculation.

### Field rules

- The page and the Automation tool share the Case save: an omitted value is
  unchanged, an empty one clears. The page posts every field it shows.
- A control posted as an untouched Case reads it, over no recorded value,
  records nothing and is not named in the save's history line: the damage
  markers and impacts empty, Skip impacts off, and each report content
  switch at its default (Disclose guide source, PAV commentary and
  Include unrelated damage off; FAO The Court and Include statement of truth
  on). A switch staff change is recorded.
- Emptying a box records that staff cleared it: it stays empty, and the
  extracted or looked-up value is then neither shown nor used (mail linking,
  Recent cases search and the estimate fallback included), though history
  keeps it.
- Due by is the exception: staff's override of the instruction's deadline;
  emptying it brings the instruction's deadline back.
- A system fill never overwrites a value staff or the Automation Actor
  recorded and never fills a box staff emptied. A field still showing its
  value from before a fill keeps the fill; a different value typed over it is
  refused until the page catches up.

## Section rules

### Case details

- Case card: Claim reference (the Principal's claim number; Our ref is the
  immutable Case reference on the ribbon), Incident date, Received, Due by,
  Sign-off Engineer, the mailbox and time a report was sent, and the derived
  Matter line (nature of incident, claimant, incident date).
- Received is a date, with no time ([Received date](cases.md#received-date)).
  Staff change it in the Case form; a Case always has one, so an emptied box
  changes nothing. In the Inspection view of a Case that has its Audit it only
  reads.
- Due by shows staff's date, else the instruction's deadline. Overdue shows
  beside it only on an open Case (Not ready, Review, With Engineer, Held),
  from the persisted due instant under the Work Centre's rule, so it can
  show beside a future Due date.
- Sign-off Engineer shows who will sign the report, the default signer
  included, even on an untaken With Engineer Case; it edits with the Report.
- Claim source card: the Claim source, chosen from active Claim Sources with
  those linked to the Case's Principal first under its code and the rest
  under "Other claim sources"; nothing is hidden, and Create case orders it
  the same way. An inactive recorded source keeps its option.
- Contact phone and e-mail are copied from the chosen source; Contact name
  is typed on the Case, and a name a Case already copied stays. A page save
  changing the source ignores the posted contact boxes (they are the old
  source's); an Automation call naming a source and a contact applies that
  contact, and refuses a contact when the Case has no source.
- The Claim source's every-case notes (read-only, absent when none) stand
  beside this Case's Claim source notes; a panel headed "Principal" holds
  the Principal's every-case notes beside this Case's Principal notes. The
  Triage Case page shows the Principal's notes too. Accident circumstances
  closes the section.
- There is no Case contact and no Notes from client. A Principal form's
  "Contact details if not client" stays extracted and fills no Case field.

### Claim

The Claimant: name, contact, address and Claimant VAT status (the
instruction's words, not the repairer's), with the Engineer's decision on the
claimant's VAT registration beside them, and **In hire**: whether the
claimant's vehicle is in hire. Staff set it with the other Case facts (Not
told, Yes or No); it carries no source tag, a Case never set reads Not told,
and it is read-only wherever Case facts are. Sending rules read it
([reports-and-sending](reports-and-sending.md)).

**Third party insurer** is filled by intake alone, with a recognised
insurer's name (Hastings is the one recognised) and the source tag of the
instruction it came from. An insurer not recognised, or none, leaves it empty.
Staff neither type nor change it, in or out of an edit session, and no tool
writes it; `pegasus_case_get` reads it ([automation](automation.md)). Nothing
else uses it: no report prints it and no workflow depends on it.

### Original report

- Author, date, roadworthiness and repairable status of the original report,
  edited in the session. Authors are offered from Core's third-party report
  profiles, others typed; a new firm is a code change.
- A filed report fills them, read from the file, never the e-mail: at
  acceptance from intake's reading of the retained report; when files reach
  an open Audit listing Original report missing and exactly one is a
  recognised report (none, several or an unreadable one records nothing);
  for a scan once its OCR completes; and on Mark as original report.
- A fill is tagged Extracted, lands only on a cell nobody recorded on
  purpose and never clears one. A cell stays blank when the report prints
  nothing, two values, or a word its list lacks. Repairable status never
  reads Cash in lieu or Contract repair, and alone falls back to the intake
  verdict (literal wording or the Principal API's declared verdict) when the
  report prints no outcome; when the two disagree a later report fills
  nothing.
- The report's date is also the Audit's
  [Inspection date](cases.md#inspection-date), tagged Extracted: the same
  readings fill it, in place of a date the instruction or an earlier report
  gave, never one staff typed, set or cleared.

### Inspection details

- Inspection type is Image Based Assessment on every Case; nothing posts it.
- Inspect at offers Image Based Assessment, Claimant address, Repairer
  location, Storage location, the Principal's reviewed locations, previous
  addresses for this Principal and Manual entry; an option with no value on
  the Case is not listed. The pick is not stored: the page matches the
  recorded address, the first match winning.
- Manual entry focuses the address box with its text selected and saves
  nothing until an address is typed.
- Inspect at stays empty when no place came with the instruction unless
  logic can fill it; an always-Image-Based-Assessment Principal fills it
  ([principals](principals.md)). Changing it is an ordinary edit, recorded
  in history, with no reason.
- Repairer: those linked to the Principal first under its code, the rest
  under "Other repairers". While a directory Repairer is linked its name and
  address boxes save as this Case's own; a save keeps the link without
  recopying, and an inactive linked Repairer keeps its option.

### Vehicle, Damage, Valuation and Decisions

- A mileage with no stated unit is in miles, shown as Miles and recorded as
  the default; only a change to Kilometres is staff's. A unit chosen with no
  mileage saves nothing but stays chosen; a typed mileage saves both, and a
  reload before then returns to Miles.
- Lookup-only facts are read-only, and a save changing the registration
  clears them
  ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)).
- Damage's Incident narrative is read-only. A markers blocker jumps to the
  plan, an impacts blocker to the impact rows.
- Get valuation fills its card in place. Clicking a card holding a retail
  (or Enter or Space on it) chooses it, and the next save records the
  calculation and writes Retail and Trade from it; there is no Use or Apply.
  A save is refused when the Engineer's Value does not match the chosen
  card's figure. Adopting Brego or a prior total loss deduction automatically
  ticks and fills PAV commentary (source tag Automatic, updated or cleared when
  later adoptions or Engineer's Value changes supersede it) while staff or
  Automation have not edited, emptied or unticked it; an Experian write-off pre-selects −20 %
  Previous total loss when no valuation has been saved yet and clears on a
  registration change
  ([findings-and-settlement](findings-and-settlement.md),
  [reports-and-sending](reports-and-sending.md)). AI market research returns
  without the lease and never ends the edit.
- While editing, the unroadworthy reason shows the sentence's fixed opening
  greyed before the box; reading shows the whole sentence; a bank wording
  put into an empty box is not capitalised.

### Repair Spec

- Import (keyboard-reachable) or a file dropped on the section takes exactly
  one supported PDF, XML or JSON. From read mode the server claims the lease
  against the posted version first. A dropped file already in Files, and a
  Documents row's Import as repair spec, import the stored file with no
  second copy.
- Glass's opens its window only after any unsent change has landed; a
  refused or lost save makes no provider request.
- Send to AI creates an Estimate job; it is disabled without an Engineer's
  Value.

### Report

- Image use, order, rotation and crop live on the image tiles in Files.
- The card reads "No generation yet.", then "Generated" with date and time
  and one chip: Stored, Storing, Storage failed, Not confirmed or Not
  generated. Once stored it offers Open report (opened in the viewer by
  itself once after Generate report) and, once confirmed, Open fee note.
  While filing it warns "The report is still being filed to Box."
- Generate report is offered in and out of edit mode when nothing blocks;
  while something blocks the head reads "Not ready".
- For an [initial report](reports-and-sending.md#the-initial-report) the
  card is headed "Initial report", and Generate and Send, with the Send
  dialog's title and button, read Generate initial report and Send initial
  report.

### Files

- Documents, Images and Correspondence tabs, all in the page; when WhatsApp is
  configured, a fourth **WhatsApp · N** tab loads linked messages and the
  **All from contact** feed lazily ([whatsapp](whatsapp.md)). Add evidence
  opens Upload for this Case ([intake](intake.md)).
- Documents, while editing: remove; Change type (type and reason, posted at
  once under the session's lease); Mark as original report on an Audit
  listing Original report missing; Import as repair spec on a confirmed file
  read as an estimate.
- Images: while the lease is held a tile offers In report (posted at once,
  so readiness reads it without a save), order, Tag, Crop, Rotate and Print
  on its own page. Crop is never offered on an archived Case.
- Take snapshot: on a Case that is not closed or archived, a confirmed MP4
  or MOV in the viewer offers Take snapshot, in or out of Edit mode, without
  waiting on or ending any lease. The frame files as a JPEG Image, in the
  report by default, named `{video-stem}-frame-{mm}m{ss}s.jpg`; the video
  stays open, and the page says "Snapshot added to Images." or "The video
  snapshot could not be saved."
- Pop out opens the images in one window per Case, `/Cases/{id}/Images`; it
  holds no lease and posts nothing.
- Correspondence lists every e-mail linked to the Case; the subject opens
  the message dialog over the Case, where Reply, Reply all and Forward
  compose. Once the report is sent a received row with no query offers Open
  query ([mailbox](mailbox.md)).

### Notes

- A Notes tab (every Case note) and a History tab (every other history
  entry, report downloads and previews included), each with its count. The
  note box sits above the tabs, needs no session, is offered unless
  archived, and the section opens on Notes. A chase reads back on History.
- Newest first, a heading per day, each entry's time, actor and words. A
  reason equal to its label is printed once; no label is rewritten. An entry
  by the Automation Actor carries the AI tag; actor names are unchanged.
- 50 entries a page, Newer and Older, no ceiling. Both lists are in the
  page; script shows one, the `#` part remembers it, and without script both
  show.
- Notes has no Record chase button: it is an
  [Actions menu](#actions-menu) item.
- A note can be pinned as it is added (**Pin to sidebar**, beside Add Case
  note), or pinned and unpinned by the pin at the end of its row, without a
  session. The pin is filled while the note is pinned; its word, **Pin** or
  **Unpin**, names it and shows when it is pointed at or focused. A pinned row
  carries a navy bar and the word **Pinned**. A closed or archived Case takes
  no pin or unpin. History records each, with the note's text.
- While a note is pinned, **Pinned notes** is the first card in the right
  sidebar, standing out by a navy edge and a pale navy heading (no amber and
  no warning triangle, which are the alerts'), newest pinned first. Each note
  is headed by its writer and when it was written, beside the pin that unpins
  it. A note longer than five lines (three once the sidebar folds) is cut,
  with **Show more** and **Show less**; without script it reads whole. A list
  longer than the card scrolls inside it. At 1440px and narrower the card
  takes the full width. With nothing pinned the card is absent.
- A pin or unpin is said by a toast alone; a page without script shows the
  notice. Unpinning offers **Undo** for eight seconds, longer while it has the
  focus or the pointer; Undo pins the note again, so it goes to the top. For
  one second after an unpin from the card another mouse press on a card pin
  does nothing, so a double click cannot unpin two notes. A keyboard unpin
  lands on Undo from the card, and stays on the row's pin in Notes.

| History entry | Words |
| --- | --- |
| Assign Engineer | "Taken by {name}", "Assigned to {name}" or "Set to Unassigned" |
| Document type set | "Document type changed" |
| Original report recorded | Its reason alone: "Original report: {file}" |
| Sent-mail tidy | "Case e-mails moved to Deleted Items", "Case e-mails not moved", "Instruction moved to Deleted Items", "Instruction not moved", each with its count sentence, also on a Triage Case's page ([mailbox](mailbox.md)) |
| Take over | "Edit lease taken over from {name}." ("from AI." for the Automation Actor) |
| Hand-over | "Edit lease handed over to {name} at their request." |

### Case alerts

- Any member of staff raises, acknowledges or cancels an alert (up to 500
  characters); none takes a lease. An active alert is owed to each person,
  the raiser included, until that person acknowledges it. Cancel removes it
  for everyone, on one press.
- Opening a Case with an active alert the signed-in person has not
  acknowledged opens the **Case alert** pop-up on page load (oldest first,
  initial focus on the heading, amber banner, **Cancel alert** and
  **Acknowledge**). Closing the pop-up dismisses it until the page is next
  loaded; in-place redraws, commits and catch-up polls do not reopen it. The
  raiser is shown their own on their next load, not as they raise it.
- **Generate report** and **Send report** first show **Check the Case
  alerts**: every active alert, acknowledged or not, oldest first, read at the
  press, with **Go back** and a button reading as the one pressed does. It
  warns and never blocks; going on records nothing and acknowledges nothing.
  - Send report is checked before the e-mail is composed, from the Report
    head and from either Send report in Next action; a composer reopened
    after a refused send is not asked about again.
  - Generate report is checked each time it is pressed, once any change not
    yet sent has been saved; **Go back** generates nothing.
  - With no active alert, or when the alerts cannot be read or are not
    answered within five seconds, the press goes straight on.
  - Not checked: Generate Repair Spec, Generate images, Preview draft, Mark
    report sent, Send chaser and replies. Automation sees no check. The check
    is the page's own: without script, Generate report posts unasked.
- **Actions → Case alerts** (carrying the active count `Case alerts (n)` when
  non-zero) opens the lazy-loaded **Case alerts** dialog with the compose row,
  the active alerts table (`Alert`, `Raised`, `Acknowledged` as "{n} of {m}
  staff" over enabled staff accounts that can open Cases), and the past alerts
  table (`Alert`, `State` with cancellation actor and time). No ribbon mark is
  shown.
- A closed or archived Case takes none of these and shows no pop-up. While a
  colleague is editing, an alert can be acknowledged only (**Cancel alert** is
  omitted from the pop-up and **Case alerts** is omitted from Actions).
- History records raise, acknowledge and cancel, with the alert's text.

### Tasks

- The Actions menu's Tasks dialog (each open task in Next action opens it
  too). Tasks belong to the Case, so both views show one list; a post
  returns with `?dialog=tasks`.
- Open tasks first, then Scheduled ones (amber for Open, navy for Scheduled,
  green for Completed, neutral for Cancelled). Each row names the task (with
  a **Next action** chip while Open or Scheduled and set to take over), its
  **When**, its assignee and its state. An open task offers Complete, Cancel
  task and Assign (enabled named staff); a Scheduled task offers Cancel task
  and Assign only. Add task adds one. Each records a fixed reason. In a
  session they post under its lease; outside one each claims the lease for
  one command.
- Add task asks When: **Ordinary task** (the default), **Current stage
  (takes over Next action)**, or **When {Stage} is reached** for a stage the
  Case moves through (Not ready, Review, With Engineer, Report sent). A stage
  task also has **Take over Next action when stage is reached**, unticked by
  default and revealed when a stage is chosen. A Scheduled row reads
  "Scheduled task · {when}". The toast after adding a Scheduled task is
  "Task scheduled.". The When select posts `ordinary`, `current` or
  `stage:{Stage}` (the handler also accepts `stage` with a separate stage
  name) and whether the task takes over.
- Held, closed or archived Cases, and a Case a colleague is editing, show
  the list without actions. A task held by a disabled account reads
  Unassigned and has no option of its own.

### Queries

- Every non-withdrawn query, open first. With none open: "No active queries
  on this case".
- Each row shows State (Query or Done), Raised, Raised by, Channel, Message,
  Assigned to (opening the assign dialog, with Take when the viewer does not
  hold it) and Done.
- Reply and Mark done on an open mail query while staff mail is available;
  Mark done on any other open query; Reopen on a Done query unless the Case
  is archived or closed. No edit session is needed.

## Inspection and Audit views

Only an Inspection + Audit Case whose Audit exists has two views; any other
Case ignores a `view` value.

- The Views card's rows are "Inspection · {Case/PO}", with a "Report sent"
  chip (dot included) when the Inspection report was sent, and "Audit ·
  a.{Case/PO}" with the Case's state chip ("Report sent" with the dot too).
  `?view=audit` (the default) and `?view=inspection` address them.
- Every write names its view, writes that view's work and returns to it.
  One lease and one version serialise both.
- The Audit view edits the Audit; Actions, Next action, readiness and Report
  follow it.
- The Inspection view edits the Inspection's own values before and after its
  report is sent, changing nothing of the Case's state, due date,
  completeness or matching. Its Report generates and sends the Inspection
  report, and Mark report sent takes its evidence, without moving the Case;
  a sent Inspection report may be sent again. Its Next action is that
  report's step, gone once a send is accepted unless the report goes stale.
- Files, Notes and Tasks are shared.
- The Original report card reads the newest Inspection generation's frozen
  snapshot: Repair cost inc VAT; Salvage value and Settlement (pre-accident
  value less salvage) only for a Total loss; Engineer's Value with, when it
  came from a card, its guide in brackets. Until an Inspection report exists
  every figure is the absent glyph.

## Edit leases

### Holding a Case lease

- One server-owned lease per Case. Edit Case claims it at the current
  version, so a page drawn before system work or a colleague's save still
  enters edit, redrawn; only a claim expecting a newer version is refused.
- It lasts five minutes; the open page heartbeats every minute. A heartbeat
  or save finding the holder's lease lapsed, nobody having claimed it,
  carries on with the same token. Only heartbeats keep a lease; there is no
  Renew and no token rotation, and the Automation renew tool is a heartbeat
  returning the same token. Others see who holds it, never a time.
- The lease is the person's, not the window's: opening the Case again or
  pressing Edit resumes it, same token, nothing recorded. Nobody takes over
  their own lease.
- Only the Case page resumes. A one-off change from elsewhere claims the
  lease for that command and always releases it, so it is refused while any
  lease is live. A failed release never changes the command's outcome.
- Every staff change carries the token and the version loaded, checked in
  the transaction, and ends its token, so a matching token proves no staff
  change landed meanwhile.
- A Case save from the holder's session renews the lease and issues its next
  token inside the save. Actions-menu items, estimate commands and document
  actions end it, and the page claims the next. A write that closes the Case
  ends it.
- A holder's second window shares the lease; a save in one makes the other's
  next heartbeat fail, and it catches up keeping its typing. Leaving by a
  link from either ends edit mode in both.
- Create audit is a staff change: a change prepared before it is refused.
- Disabling an account leaves its Case leases to lapse.

### Asking to edit and taking over

| Holder | A member of staff | The Automation Actor |
| --- | --- | --- |
| Member of staff | Asks; Take over anyway after 45 seconds unanswered | Asks and waits; never forces |
| Automation Actor | Take over at once | Refused |

- The ribbon offers Ask to edit, then reads "Waiting for {name} to answer…",
  or "{name} declined." with Ask to edit again.
- The holder's page shows "{name} has asked to edit this Case." with Accept
  and Deny only: no close control, Escape does nothing. A hidden tab flashes
  "{name} asks to edit" in its title and raises a desktop notification where
  permitted; permission is asked once, on the first gesture in edit mode.
- Pages learn of requests and answers by a long poll of up to about 25
  seconds per editing or waiting tab, woken by an in-process per-Case signal
  and read from the database; no server push.
- Accept lands unsent changes and hands the lease over in one transaction;
  the holder's page redraws read-only, "Case locked - {name} is editing."
  Deny closes the dialog; the requester gets nothing until it asks again.
- After 45 seconds the requester's ribbon offers Take over anyway, only to
  the member of staff who asked, only while the asked holder still holds
  and has not answered, with no time cap and no reason.
- One request per Case: others are refused while it is pending, and one
  whose window passed gives way to the next. It ends when the holder
  changes, the lease lapses or the holder presses Done; the holder's saves
  leave it standing.
- With two holder tabs the first answer wins. A leaving requester withdraws
  by beacon. A lapsed lease ends the request and the requester is offered
  Edit.
- An Automation lease otherwise lapses within five minutes or ends when an
  Administrator stops the automation client ([automation](automation.md)).
- A hand-over or takeover is history and never moves the version. The old
  holder's next heartbeat or save is refused, their typing stays to copy,
  and they reload to edit. No Administrator-only path exists.

### The Automation Actor, connectors and Pegasus Desktop

- The Automation Actor never resumes: each session claims and is refused
  while a lease is live unless it asks. A write without a token claims for
  one command; a write under its lease keeps it until released or lapsed.
- A connector's lease is its person's and follows the staff rules: a call
  resumes the lease they hold or claims a free Case, is refused while someone
  else holds it, and asking waits for the colleague with no Take over anyway
  and no Automation takeover. A write through it keeps the lease, so one token
  carries several, until it is ended or lapses, which ends the person's own window's
  edit too. That window, when
  it read the Case before the connector's last write, is refused as changed
  and reloads. Stopping the automation client refuses the connector and leaves
  its person's leases alone.
- Staff signed in from Pegasus Desktop follow the staff rules: a call
  resumes their own lease or claims a free Case for one command, is refused
  while someone else holds it, and asking waits for the colleague with no
  Take over anyway and no Automation takeover. A write ends their lease, so
  a token carries one write; a refused command leaves a resumed lease as it
  was. Stopping the automation client leaves their leases alone.

### System work

- System work (custody, filing, a video snapshot, a lookup filling empty
  fields, a mail correction or association raising a query, a reply
  resolving one, an automatic link) advances the version and leaves the
  lease standing. Automatic processing never holds a staff lease.
- No filing waits for a lease: staff association (Add evidence, Create case,
  Link to Case) and the pipeline's filing land at once.
- Automatic association, the image merge and recording an original report
  from filed material yield to a live lease; the recording retries once the
  lease ends.
- Append-only records (receipts, dispatch, document processing) cannot
  change Case state around the version check.

### Triage and Image Intake scopes

- An Image Intake record opens read-only; Edit claims a scope on that
  record, five minutes with a one-minute heartbeat. Save checks token and
  version, applies and releases in one transaction; Cancel releases and
  changes nothing; leaving releases by beacon. A new record has no scope.
- A Triage Case has no Edit and no Case lease: each change claims its Triage
  scope for that one save, wherever a Case would need a lease (custody and
  upload association included), and releases it. A save posted against a
  version the Triage has moved past is refused. Triage system work never
  yields to the scope and leaves the Triage version alone.
- A scope covers its record only; a command touching a Triage Case and an
  instruction Case checks both.
- Scopes follow the Case rules: a lapsed matching token carries on; a claim
  or write is refused only for a newer expected version; your own claim
  resumes with the same token; a claim replayed with the same operation key
  and details returns the same token while live and expired after (Case
  claims replay the same way).
- A Triage Case's scope is taken over at once: staff or the Automation Actor
  take a staff-held scope; only staff take an Automation-held one;
  Automation never takes Automation's. It is history.
- A Vehicle images record's scope is asked for as a Case lease is (above):
  the second editor's bar offers Ask to edit, then "Waiting for {name} to
  answer…" or "{name} declined." with Ask to edit again; the holder's page
  shows "{name} has asked to edit this Vehicle images record." with Accept and
  Deny, and its long poll, title flash, notification and 45-second window are
  the Case's. The scope row holds the one request standing against it; it
  ends when the holder changes, the scope lapses or is released, or the
  holder's own save ends the scope, and the holder's heartbeat leaves it
  standing. Accept hands the scope over in one transaction (a new token, the
  hand-over in the record's history) and the requester's page resumes it. After
  45 seconds unanswered the requester's bar offers Take over anyway. Staff
  take an Automation-held scope at once; the Automation Actor asks and waits
  and never forces; staff through a connector or Pegasus Desktop ask and wait
  with no Take over anyway.
- A vehicle-images record's Principal change, closure or staff merge checks
  holder, token and lifecycle version in its own transaction.
- Disabling an account or revoking its sessions clears its scopes.

### History and refusals

- Holders are named by staff account name, the Automation Actor as "AI", an
  unreadable one as another member of staff, never by an identifier.
- History: takeovers, hand-overs, deliberate recoveries and failed saves
  that matter. Telemetry: renewal, expiry, heartbeats, polling, requests,
  denials, withdrawals and silence.
- Core refuses a change whose lease is missing, released, held by someone
  else or superseded, or which would overwrite a value the system filled
  after the page loaded it. The editor keeps their values and reloads to
  carry on. A lost leaving beacon costs nothing: the holder's next claim
  takes the lease back, and otherwise it lapses within five minutes.
- There is no Administrator bypass, merge, bulk Case edit, lifecycle edit
  from a queue row, Principal Case-edit route or external direct edit.
