# Reports and sending

This area covers the documents Pegasus generates from a Case's accepted facts
(the report, its fee note, the Principal's own invoice and companion
documents) and every e-mail sent from Pegasus, with the Sent evidence that
proves it went. Staff use it from the Case page and the Inbox, the Automation
Actor through the same commands; Administrators set each Principal's report
names and sending rules.

## In short

- Core picks the outcome and computes every figure; the renderer only draws.
- Generating, sending and Report sent are separate recorded events.
- Only staff with casework rights or the Automation Actor send, from a
  send-ready Outgoing approved mailbox; nothing sends on its own.
- A Principal's sending rules plan the report's recipients and files; the
  sender reviews them. Only the exact Sent item proves a send.

## Who sends

- Only a signed-in member of staff with casework rights, or the Automation
  Actor under the `automation.send` scope ([automation](automation.md)),
  starts a send. The Worker, the system and a Principal never send.
- The sender must stay current (enabled casework account, or enabled
  Automation registration) at every provider step, or the send fails. A
  staff send always opens a dialogue first; no button sends on its own.
- There is no automatic or scheduled send, chasers included. The Worker's
  chaser drafts for due work ([cases](cases.md)) are never sent.
- The send and the Case's Notes record whether staff or Automation sent it.

## Report outcomes and content

| Outcome | Recommended settlement | Needs |
| --- | --- | --- |
| `total_loss` | Engineer's Value less salvage value | Salvage category and value (Category N/A prints neither) |
| `repairable` | Calculated repair cost | |
| `cash_in_lieu` | Calculated repair cost, as cash in lieu | |
| `contract_repair` | Agreed contract sum, a cap that cannot rise, beside Core's VAT-inclusive repair total | Agreed contract sum |

- Core selects the outcome from the accepted finding; no caller or renderer
  picks one or supplies a settlement. Missing, unknown or conflicting outcome
  data fails before rendering. Labour hours are panel plus paint hours, the
  same number on the headline, the Labour Hours row and the Case page.
- Every heading, label and sentence is the template's
  (`reference/rendererref1`) or the old case manager's wording, never a
  placeholder; the one exception is the `TOTAL LOSS` badge without a
  category. Every page carries the template's header, footer and type.
- **Report For** is the Principal's name, address lines and postcode (printed
  once; no address prints the name alone). While **FAO The Court** is on,
  the assessment report alone prints `FAO The Court` above it. A one-off Case
  under the Private customer record is addressed, on the report and the fee
  note's Bill To, to the Claimant's name and address (name alone without
  one), with no Your Ref when there is no claim number.
- The statement of truth is Core's accepted wording; no Case edits it. Its
  Glass's guide sentence prints only with **Disclose guide source** on and a
  Glass's guide used. **Include statement of truth** off leaves out its
  heading and the two court declarations; the parts-price caveat, fee-note
  paragraph and sign-off still print.
- Vehicle Details prints the template's eight facts; unprinted facts
  (transmission, colour, MOT expiry, equity) stale nothing. Every report
  carries the Desktop Assessment section; "Vehicle located at:" prints the
  place, or Image Based Assessment.
- Repairs Required lists Repair lines only; Audatex "Specialist …" labour
  lines print as Specialist by hours under Additional Operations.
- The sign-off is the Case's Sign-off Engineer: name and signature image
  (required) and qualifications (optional) from that account, never typed
  identity. Who may be chosen is in [cases](cases.md); the account's data in
  [contacts-and-access](contacts-and-access.md).
- The report date is the Case's Report date, else the generation day, never
  written back. Instructions received is the Received date. Dates are London.

## Report wording

The narrative is a list of blocks, in this order until the Engineer moves
one: Nature of Incident, Engineer's Comments, Supplementary damage, PAV
commentary, Unrelated damage, Vehicle History Check, Pre-Incident Condition,
Settlement (Contract Repair on a contract repair) and Salvage.

- A block composes from the Case's facts until the Engineer writes its
  wording. The Engineer may rename, move, take off and put back blocks and
  add a paragraph ("New paragraph" until named). Wording equal to the
  composed sentence or heading is no change.
- The settings list ticks each offered block, then Disclose guide source,
  FAO The Court and Include statement of truth (the last two start on). The
  PAV commentary tick reads "PAV commentary"; it and Unrelated damage print
  exactly while ticked.
- PAV commentary prints the PAV commentary text (up to 4,000
  characters), else the applied valuation's reason, never "Engineer's Value
  applied."; readiness accepts either.
- When a valuation calculation is adopted against Brego or with a prior total
  loss deduction, Pegasus automatically ticks PAV commentary and fills
  `"Value based on Brego"` and/or `"10% deducted for previous total loss."` /
  `"20% deducted for previous total loss."` (Brego first, then the deduction
  on a second line when both apply), carrying the source tag Automatic, while
  staff (or Automation) have neither typed their own commentary, unticked the
  switch nor emptied previously filled commentary (ticking the switch with no
  text typed does not block the fill). While it still holds that fill, a later
  adoption or change to the Engineer's Value
  (via the Case form save or `pegasus_assessment_update`, including typing a
  manual override, clearing it, or restoring the applied figure) updates the
  wording or unticks and clears it when no matching calculation applies. Once
  staff or Automation write, empty or untick it, Pegasus leaves
  both alone; Create audit on a Total loss Inspection omits the auto-filled
  rows when opening valuation for the Audit work.
- Nature of Incident is one sentence per impact naming a severity and a
  location, in small letters ("The vehicle has suffered moderate
  collision/impact damage to the right rear."), one to a line in entry
  order; with none the block is not offered. The Case's Incident narrative
  reads this block.
- Engineer's Comments composes the mileage sentence for the recorded source
  (an estimate prints "The mileage has been calculated from online data.")
  and, when unroadworthy, "Please note the vehicle is unroadworthy" then the
  reason and one full stop. The Engineer's comments are its wording; there
  is no separate field.
- Supplementary damage is the Current repair spec's statement, Vehicle
  History Check the recorded check verbatim, Salvage the category's
  paragraph. A value the wording does not cover fails before rendering.
- Changes are held per work, saved only when changed, and frozen by each
  generation. A save carrying wording while the report cannot be projected
  is refused whole: "The report is not ready, so its wording cannot be saved
  yet. Nothing in this save was stored. Your wording is still on the page."
  The page leaves that wording out of later saves; once the Case draws its
  blocks again it sends what the Engineer wrote, once, and if that is
  refused it waits for the Engineer.

## Images on the report

- The Overview prints on page 1 beside the damage diagram and again first on
  the image pages, then the Close-up, then the rest in the Engineer's order.
  Full page gives an image its own page; on the Overview it applies to the
  image-page copy only.
- Images print two to a row, rows never split, whole after the Engineer's
  crop and rotation, as print-resolution copies; none is refused for size.
- The renderer opens a source only when printing it, at most two at a time,
  and returns the page count, so nothing reopens a PDF to count pages.
- A Principal whose "Report carries vehicle images" is off gets reports
  without images (frozen per generation); the images document has them.

## Generating a report

**Generate report** on the Report section is offered to every enabled staff
role while the Case is writable and nothing blocks. Outside edit mode it
takes the edit lease for that one generation (a colleague's live lease
refuses it); in edit mode it saves first. The Automation Actor's
`generate_report` runs the same command. In order it makes:

1. the report, which ends with its fee note in the same file (an
   [initial report](#the-initial-report) has none);
2. once the report is confirmed, the separate fee note from the same frozen
   date and fee, except for an initial report;
3. the ULA Invoice where due ([below](#the-ula-invoice));
4. each companion the Principal's sending rules would require at send, the
   images document before the figure breakdown.

Each later step stands or fails alone, and Generate report is offered again
while one is outstanding (a report still being filed leaves them to the next
one, which replays the report). The section menu's Generate makes the Repair
Spec or images alone. A fee note failing after its report shows beside the
report's success; the Automation call fails.

- **Companions.** The Repair Spec (figure breakdown) is drawn from the
  estimate the generation pinned and fails closed if that has moved on. The
  images document is the report's images alone, in its rows and page style.
- **Fee note VAT number.** A fee note prints "VAT No: " and the Principal's
  fee note VAT number (free text, at most 20 characters, as typed) in its
  company block and footer, else 262 0937 10. It is frozen with the
  generation and stales nothing ([principals](principals.md)).
- **Freeze.** A generation freezes the Case version, signatory, Current
  estimate, Engineer's Value and applied valuation (with its guide), content
  switches, report date, wording, fee, VAT number, source documents and each
  image's order, rotation and crop.
- **Staleness.** A generation goes stale only when an accepted report fact,
  its source evidence or its signatory changes; notes, no-op saves and
  recipient edits do not. A stale generation cannot be sent or given a
  separate fee note. Generation refuses a Case version the browser no
  longer holds.
- **Storage.** A stored report opens once in the viewer. The section reads
  Stored, Storing, Storage failed, Not confirmed or Not generated; "The
  report is still being filed to Box." is never a confirmation. The Worker
  marks a late-filed file stored (leaving the last three minutes alone); a
  retry never redraws a held file; regenerations are Box versions
  ([documents](documents.md)).
- **Failures** read one sentence naming the document: "… took too long to
  generate.", "… could not be stored in Box just now.", the refusal's reason,
  or "… could not be generated.".
- **Views.** A preview stores nothing (`case_report_draft_previewed`);
  opening a stored file records `case_report_artifact_downloaded` once per
  file, staff member and London day.
- **Approval** is a separate act of the Automation Actor's report tool, not a
  send; state changes are in [cases](cases.md). An issued file keeps its
  identity and hash; a correction is a new generation.

**Print Repair Spec** prints any saved estimate version as an unretained
Estimate document (`case_estimate_document_previewed`). It and the figure
breakdown reproduce the EVA breakdown example, whose layout
[the renderer](../../src/Pegasus.Infrastructure/Reports/EstimateDocumentLayout.cs)
owns. Its Labour, Materials, Parts and Other (Specialist) boxes print amounts
before discount, each discount box the category's own discount plus its share
of the overall one, Total Disc their sum, and the Labour rate 0.00%.

### The ULA Invoice

A Principal whose "Principal's own invoice" setting is ULA Invoice gets it
after the fee note, from the same generation, on a Repairable or Contract
repair outcome with a claim reference and something to bill; an initial
report has none. A failure leaves the report standing: "The ULA Invoice
could not be generated."

- It reproduces the draft invoice's layout, logo and footer banner as
  `ULA_Invoice_{claim reference}.pdf`; Invoice No and Ref print the claim
  reference, Invoice Date the report date (dd/MM/yyyy). Invoice VAT number
  and payment terms print only when set; the addressee is the Claimant's name
  and any address lines; the Subject bar prints make and model in capitals.
- Rows are the report's Total Labour, Parts, Paint / Materials and
  "Additional Operations" (its Specialist figure), taxed as the Current
  repair spec taxes them; £0.00 rows are dropped and the rest numbered; a
  rounding penny goes on the largest taxable row so totals match the report.
- A Contract repair prints one Contract Repair row for the agreed sum. Where
  VAT is not charged on every category, the row carries VAT in the report's
  share (report VAT ÷ report total), VAT % prints that rate, and the total
  carries the report's label, "VAT (20% — parts & paint only)".

### The initial report

A Garage authorisation & invoice Audit whose garage is authorised, with no
confirmed Repair invoice, no waiving Outcome and no initial report sent,
generates its **initial report**: the ordinary Audit report from the Current
repair spec, frozen as any generation is, with no fee note page, no separate
fee note and no ULA Invoice. Nothing on its face says initial. The next
report after a Repair invoice is confirmed, or after an initial report has
been sent, is the real report, which makes them.

- **Not counted.** Its send shows only in the Case's history and
  correspondence. It is not a report sent in any figure or list, it is not
  Report sent evidence, it creates no after-send tasks and it is not a
  Previous job. Reports sent, agreed fee, outcome, sender credit, turnaround
  and the Report sent stage come from the real report, which is named and
  counted as a first send.
- **Staleness.** Changing a file's type to or from Repair invoice stales the
  work's current generation; Undo garage authorisation stales it when it is
  initial.
- **History.** Each accepted send of it adds the line "Initial report
  sent.", in the sender's name.
- **The hold.** An accepted send of it holds the Case awaiting the repair
  invoice, in the sender's name, until a confirmed Repair invoice releases
  it ([cases](cases.md#garage-authorisation--invoice-audits)).

## Report readiness

Readiness names every fact the report prints and cannot print without, and
nothing else. Each blocker says what is missing, its source, why, what clears
it, and links its section. The page, preview and Generate check the whole
list before anything is recorded; the preview ignores images and the
switches' commentary and unrelated damage.

| Fact | Recorded in |
| --- | --- |
| Claimant name | Claim |
| Claim reference, incident date, a chosen Sign-off Engineer | Case details |
| The Sign-off Engineer's name and signature | Accounts |
| Registration, vehicle type, pre-incident condition, history check | Vehicle |
| Inspect at (a place or Image Based Assessment), Inspection date | Inspection details |
| A damage marker; an impact or Skip impacts; unrelated damage when ticked | Damage |
| The Engineer's Value with the values the report prints | Valuation |
| A Current repair spec with lines, labour rate and a wordable VAT set | Repair Spec |
| Outcome, roadworthiness and reason, salvage on a total loss, contract sum | Decisions |
| Agreed fee; PAV commentary when ticked | Report |
| An Overview image; every report image matching its source | Files |

- Empty Inspect at reads "Inspection address — No inspection address is
  recorded for the report to print. Choose Inspect at on the Inspection
  details section."
- The Engineer blocker alone names no section, because the Engineer's
  signature and qualifications print: Requirement "Engineer", Source "Case
  record", "Report preparation requires an assigned Engineer.", cleared by
  "Assign Engineer", linking the ribbon's action here and in the Report not
  ready card.
- The PAV commentary and unrelated damage blockers offer turning the
  tick off "under Report wording on the Report section".
- With no Sign-off Engineer chosen it reads "Choose the Sign-off Engineer on
  Case details."; with no complete account it sends an Administrator to
  Accounts.
- A Garage authorisation & invoice Audit, unless Total loss or Cash in lieu,
  also waits for "Authorise garage" ("Case record · The garage has not been
  authorised.", cleared by the Next action's Mark done). Once an initial
  report has been sent, Generate is refused with "Repair invoice" ("Case
  files · No Repair invoice is filed on the Case.") until one is filed. Not
  ready names "External estimate incomplete". They hold Generate, not the
  preview.
- The agreed fee starts as the Principal's default fee
  ([principals](principals.md)). No blocker names a value for who recorded
  it (a lookup, an extraction or the Automation Actor).

## VAT on the report

VAT status and categories belong to the estimate ([estimates](estimates.md)).
The report words the VAT row with the estimate's own percentage: VAT on
Labour, Parts, Materials and Specialist prints `VAT (20%)`; on Parts and
Materials only, `VAT (20% — parts & paint only)`. Any other set blocks the
report as Repairer VAT status, cleared by Reset to repairer status. Each
printed figure is computed alone: Parts are prices × quantity; Labour is
panel, paint and Specialist hours × the selected rate (fixed-price Specialist
hours shown, not priced); VAT is the selected discounted categories × VAT %;
Net sums the rounded components; Gross is Net plus VAT.

## Inspection and Audit reports

An Audit report uses the Inspection report's template, wording and layout;
only reference and provenance differ ([cases](cases.md) owns references).

- Each report belongs to one work and is generated, staled and sent on its
  own, with its own fee note and fee; image choices are shared. Both print the
  Case's [Received date](cases.md#received-date), so changing it stales both.
- Once the Audit exists, the Inspection report is generated and sent from
  the Inspection view on its own work, without changing the Case's state,
  while the Case is Not ready, Review, Report preparation or Report sent.
- One e-mail may carry both: either view offers the other work's confirmed
  report as its own tick, each keeping its own name and send count.
- On the Audit view the Send report dialog is headed "Report · a.{Case/PO}",
  and an "Original report" card shows the original repair cost, the salvage
  value on a total loss and the Engineer's Value with its frozen guide in
  brackets (an older generation shows its one guide, or no brackets).
- Each report counts once, at its first send ([work-centre](work-centre.md),
  [administration](administration.md)).

## Report names

A report's name is fixed at generation and names both the filed copy and the
attachment.

- **Standard name**: `{Case/PO} {REG} {Outcome} report.pdf`, one dot added
  per earlier send of that work's report; an initial report's send is not
  one. The registration prints once: it is dropped whenever the Case/PO
  already contains it, so a one-off reads `AB12CDE-p Repairable report.pdf`
  (likewise its repeats and its `a.` Audit).
- **Initial report**: `{Case/PO} {REG} {Outcome} initial report.pdf`, the
  registration dropped likewise, never dotted.
- **Principal's names** (Report generation settings): an Inspection and an
  Audit name, each with First send and Re-send patterns, and the Audit an
  Initial pattern for its initial report, using `{REG}`, `{CASE REF}` (the
  report's Our Ref, `a.` and `-p` included) and `{OUTCOME}` in any case. An
  empty token leaves nothing; an empty pattern, or one whose tokens are all
  empty, gives the standard name (the standard initial name for Initial). A
  report made after its work was sent is filed under Re-send, and the
  attachment takes Re-send whenever its work was sent before. PCH's Audit
  report takes the standard name.
- Unfileable characters become `_`; a pattern that could pass 120 characters
  or uses another token is refused on save. The hint reads "Use {REG}, {CASE
  REF} and {OUTCOME}. Empty: the standard name.", the buttons' group
  "Placeholders", and refusals "Inspection report name: use only {REG},
  {CASE REF} and {OUTCOME}." and "Inspection report name: too long to name a
  file." (Audit likewise).

## Sending a report

**Send report** opens only in the viewer's edit session with the report
stored, and stays offered after a send. A Case with active alerts shows them
before Generate report and before this dialogue opens
([Case alerts](case-workspace.md#case-alerts)). The dialogue holds From, To, Cc,
Subject, the covering message, Files and the Delete case correspondence tick.
`pegasus_report_send` runs the same command.

- **Files.** A row per document (tick, name opening a preview, Rename):
  each work's generated documents, then the filed estimates the rules
  attach, then the offered Case files, unticked; an initial report's send
  also offers each confirmed current CE estimate, ticked. Required
  companions are ticked and fixed; the send is refused while one is not
  generated.
- **Choice.** No choice (Automation only) sends every confirmed document; any
  choice, an empty one included, sends the report plus exactly the chosen
  documents and the required companions.
- **Renames** hold for that send only. Generated documents keep `.pdf`, Case
  files their own extension; Reset restores the name. Unfileable characters
  become `_`; over 120 characters is refused with "A file name cannot exceed
  120 characters." Clashing names (case ignored) gain " (2)", " (3)" and so
  on within 120, never on a file keeping its filed name.
- **Subject** starts as "Re:" the instruction's subject (a staff forward's
  "FW:" dropped), or "{REG} Report" for a new message. Sent as derived or
  blank, it keeps the derived subject; a changed one over 500 is refused
  with "A subject cannot exceed 500 characters."; line breaks become spaces.
- **Message** starts as the Case report delivery template
  ([administration](administration.md)); not blank, at most 5,000 characters.
- **Recheck.** Just before sending, readiness, the generation, every
  attachment (byte for byte), the sender and the mailbox are rechecked. A
  file no longer offered refuses with "One or more selected attachments
  changed or are no longer available. Review the attachments and try
  again." A report stale at this check is recorded Failed (not sent).
- The send uses the Case's edit lease and its generation's version; no other
  unfinished message on the instruction holds it up.

### Recipients

The dialogue opens on the rules' plan; the sender may change To and Cc, and
what is submitted is sent, less removals.

1. To is the applying Send to addresses (a later one replaces an earlier),
   else the instruction's original sender: for a staff forward in any
   mailbox, the external sender it forwarded; never a later reply's.
2. Cc is the instruction's own Cc when Reply all applies (for a staff forward
   in instructions@, the original's Cc from the forwarded header, less the
   forwarding mailbox), then On every Case's, then each applying rule's.
3. Send to only leaves no Cc.
4. Never cc addresses are removed wherever they came from, typed ones
   included, and the dialogue says why.
5. Duplicates go (case ignored); an address in To is not copied.

Each address shows its source: Original sender, Instruction Cc, "On every
Case" or "Rule N: …". A Claim Source is copied only by a rule.

## Report sending rules

Each Principal's rules are edited on its Sending rules tab
([administration](administration.md); each Principal's own rules are
[principals](principals.md)'s): an "On every Case" list of actions and
numbered rules, each "If … Then …". Send from,
"Report carries vehicle images" and report names are separate settings.

- **Conditions.** An If is groups joined by "or", each of conditions joined
  by "and"; a condition is a fact, "is" or "is not", and alternative values.
  Facts: Claim Source, Repairer, Outcome, Case type, Sender (the original
  sender), Reference prefix (letters before the report reference's dot:
  `a.PCH26118` has `a`; "A reference prefix is letters only.") and Previous
  job (another Case of the Principal with this registration has a sent
  report; read "Previous job" or "No previous job") and In hire (the Case's
  In hire fact, [case-workspace](case-workspace.md): Yes, No or Not told).
  A Case where staff have not set In hire is Not told, so a condition "In
  hire is Not told" holds for it and "is not Yes" does too.
- Case type Inspection or Audit reads the report being sent (on an
  Inspection + Audit Case, the view sent from); Inspection and audit holds
  for either.
- Rules read only what the Case holds; the dialogue asks nothing. An unset
  fact fails "is" and meets "is not" (In hire is never unset: it reads Not
  told). There is no "Instruction mentions": the
  instruction fills Claim Source or Repairer at Case creation
  ([intake](intake.md)).
- **Actions**: Send to, Send to only, Reply all, Cc, Never cc, Attach, Do not
  attach, Hold, Stop, Add a Case task. **Files**: Separate fee note,
  Estimate, Audatex, Vehicle images document, Figure breakdown, External
  estimates (offered, unticked), Repair invoices (offered, unticked).
- **Order.** On every Case first, then applying rules in order. Addresses and
  tasks add up, Never cc beats any addition, the later wins on a file or Send
  to, and the first Stop is shown. Nothing happens unless an action says so.
  A new Principal starts with Reply all and Attach Separate fee note.
- **Files.** Vehicle images document and Figure breakdown are required
  companions. Audatex attaches recognised filed estimates read as Audatex,
  Estimate the rest; none filed warns "No recognised estimate is filed on
  this Case." The offered files list each confirmed current External
  estimate or Repair invoice not already attached, and on an initial report
  each CE estimate, Glass's files included. A confirmed separate fee note
  and ULA Invoice are offered ticked; Attach Separate fee note with no fee
  note confirmed warns "This Principal expects the fee note as a separate
  document and none is confirmed.", except on an initial report.
- **Hold** must be ticked Done or the send is refused. **Stop** refuses it
  unless staff with casework rights give a reason. Both are recorded.
- **Add a Case task** becomes a Case task once the report is sent
  ([cases](cases.md)), unlisted in the dialogue. The box suggests "Send the
  figures to the garage." (as If Outcome is Repairable) and "Check the
  report's estimate against the Connexus Repair Rate Card.".
- **Changes.** A send carries the rules and facts its dialogue showed
  (instruction, sender, Claim Source, Repairer, outcome); if any changed it is
  refused. The Automation tool plans from the rules as they are, ticks no
  Hold and overrides no Stop.

## The From mailbox

Only a send-ready Outgoing approved mailbox ([mailbox](mailbox.md)) sends,
never a person's own address. One rule,
[`CaseMailSender.cs`](../../src/Pegasus.Core/Operations/CaseMailSender.cs),
decides From:

- From is a default, not a rule: every send but Forward may leave any
  send-ready Outgoing mailbox (Automation: `fromMailbox`).
- The default is the mailbox holding the message replied to; for a Case's
  report, chaser, rejection or photo link e-mail, the mailbox its instruction
  e-mail arrived in.
- A Collision Engineers staff forward held in instructions@ counts as having
  arrived in the forwarding mailbox, which is the default. A staff forward
  held anywhere else is answered from that mailbox like any message.
- With none of these able to send, or no instruction e-mail, the default is
  the Principal's Send from ([principals](principals.md)); else staff must
  choose ("A From mailbox is required.").
- A reply leaving another mailbox than the one holding the message goes as a
  new "Re:" message to the same recipients, still recorded as that reply.
- Forward leaves the holding mailbox and shows only while it can send; Reply
  and Reply all show while any Outgoing mailbox can.
- Every Outgoing mailbox sends at most 36,700,160 encoded bytes.

## Other sends

All sends share one dialogue (From, To and Cc as editable boxes, each after
the first To removable, Subject, Message, attachments), each with its own
rules. There is no Compose: nothing
starts that is not a reply, forward, chaser, report, photo link e-mail or
rejection e-mail.

- **Reply** starts on the Reply-To addresses, else From (an unusable
  Reply-To refuses it); **Reply all** adds the original's To and Cc less the
  sending mailbox. A staff forward in instructions@ is answered to its
  external original sender, Reply all adding the forwarded header's To and
  Cc less both our mailboxes, the subject without "FW:".
- **Mark query done**, on a Reply or Reply all to a message holding an open
  query, marks that query done when the Sent item is seen
  ([cases](cases.md)). AI-drafted replies: [automation](automation.md).
- **Send chaser** opens over the Case: a reply to the instruction e-mail, or
  a new message. To starts on the instruction's sender, paired image-intake
  senders and the repairer's directory e-mail; Subject "Re:" the
  instruction's, or registration and claimant; Message the Case chaser
  template. Sent, it records the chase on a Not ready Case.
- **Triage reply** answers the e-mail the Triage came from (a staff forward
  anywhere to its original sender, without "FW:"): the chaser until a finding
  is recorded, then Reply with finding on the Triage outcome template. Its
  Sent item is the Triage's response evidence, never a completion condition.
- **Rejection e-mail.** Close case as Collision Engineers rejected offers a
  tick that reopens the page with the dialogue: a Reply to the instruction
  e-mail, or a "New message" To the report's addresses with Subject the
  registration and claimant. Its template reads "Good {greeting}," /
  "Unfortunately we are unable to accept this instruction for
  {registration}." / "Reason: {reason}" / "Kind Regards", `{reason}` being
  the close's. Principal cancelled sends nothing ([cases](cases.md)).
- **Photo link e-mail**: see [photo-capture](photo-capture.md).

## Send operations

Each send is one durable operation keyed by sender, mailbox and operation
key with a server payload hash; a reused key with another payload fails.
Progress survives a restart without a second send.

| State | Meaning |
| --- | --- |
| Submitted | The provider accepted it; not yet sent |
| Sent | Its exact Sent item was matched |
| Failed | Refused; nothing was sent |
| Unknown | Ambiguous answer (server error, 408, 429, time-out) |

- Unknown stays Unknown until the Sent Items check finds it. Nothing
  settles, lists or counts it, and it is never resent; its key replays it.
- Staff stay on the page they sent from and see "The send result is not yet
  known." with the send's status; Automation tools return the operation.
- An Unknown send blocks nothing: staff send again under a new key. A send
  still under way does block. Send status lines show the newest send.

## Sent evidence

Only the exact Sent item proves a send; a draft, preview, export, chaser
draft or staff note never does.

- Sent needs the item to match the send's Message-ID
  (`<operation id>@pegasus.invalid`), mailbox and attachment hashes. Evidence
  keeps Outlook's `sentDateTime` and who linked it, never the body.
- The Sent item links to the Case named at send. On an Inspection + Audit
  Case it belongs to the report carried; a send of both links to both works.
  What a link does to the Case is in [cases](cases.md). An initial report's
  Sent item marks its send Sent and is not kept or linked as evidence.
- A report counts as sent only when sent through Pegasus; a report sent from
  Outlook outside Pegasus is not detected as Report sent evidence. A Pegasus
  report send whose Sent item cannot auto-link waits unlinked for staff.
- Staff link, unlink and relink with a reason; history keeps every link, and
  a confirmed link survives Outlook moving the item. The Sent Items poll is
  [mailbox](mailbox.md)'s.
- Each report send observed Sent writes one `management_event` on the Case
  (sender, report kinds, distinct recipients), read only in Action logs.

## Delete case correspondence

Send report, a Reply or Reply all answering a query (where Mark query done
is) and Reply with finding carry an optional **Delete case correspondence**
tick, ticked on Send report and unticked on the others, on every open and
after a refused send; any other send naming it is refused (Automation:
`deleteCaseCorrespondence`, off unless the caller sets it).

- Once the Sent item is confirmed, the Worker's every-minute run moves the
  Case's received e-mails to Deleted Items, recoverably, changing nothing in
  Pegasus. They are the Inbox-scope messages linked when the send was
  prepared (and a Triage's request e-mail), dismissed ones included, in a
  mailbox still activated with at least one use ticked; our Sent items,
  uploaded `.eml` files and later mail stay.
- A staff forward in instructions@ (or the test instance's mailbox) takes its
  original (named by its In-Reply-To, else its last References entry), found
  in the forwarding mailbox by Message-ID wherever filed, if a move may run in
  that mailbox; its Sent copy stays. Earlier thread messages go
  only if linked; an original linked to another Case stays; a forward sent
  as an attachment goes alone.
- If the query was resolved before Send, the Inbox reply still goes without
  either tick; the Automation tool refuses.
- One failed move leaves the rest moved; later runs retry, stopping after
  three failed runs. Throttling and a Graph server error are not failures
  ([mailbox](mailbox.md) says what each leaves).
- Outcomes show on the Case's Notes (the Triage Case's for Reply with
  finding) with their counts, as "Case e-mails moved to Deleted Items" or
  "Case e-mails not moved". The answered-instruction move is
  [mailbox](mailbox.md)'s, shown as "Instruction moved to Deleted Items" or
  "Instruction not moved".

## Return by the Principal API

A report can also go back to its Principal by the Principal API, as part of
the send staff make; [principal-api](principal-api.md) owns when and how.
