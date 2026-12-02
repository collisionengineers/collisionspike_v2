# Estimates

The repair estimate on a Case: its repair specs (lines, labour rate, VAT and
totals) and their versions, estimate imports, the Worker's reading of filed
Audatex estimates, and estimating in Glass's from the Case page. Staff and
Engineers work in the Case page's Repair Spec section; the Automation Actor
and the Pegasus Desktop assistant only propose drafts.

## In short

- Each work of a Case has at most one Current repair spec. A spec a member of
  staff types in, imports or brings back from Glass's is Current at once;
  **Use repair spec** switches to another live spec.
- Figures come only from typed lines, the deterministic Audatex and Glass's
  readers, or AI drafts. An estimate is never OCR'd, and an unreadable or
  ambiguous source refuses the whole import.
- An import is keyed by Case and source hash; the same file replays the same
  spec.
- A Glass's estimate belongs to the spec its return landed: **Glass's** on
  that spec reopens it, and its return updates the same spec.
- A Glass's answer that was lost stays Unknown and holds the account until
  the owning staff member closes the session with a reason.

## Repair specs

### Current spec and drafts

- A Case holds any number of live specs and at most one Current spec, shared
  by every report projection of its work.
- A spec created by **New repair spec**, a staff import or a Glass's return
  is Current when it is created. The spec it replaces stays in the list.
- An AI draft only proposes. It stays a Draft until a member of staff presses
  **Use repair spec**, whoever it is recorded under: what the Pegasus Desktop
  assistant types in or imports for a member of staff is recorded as theirs,
  typed as an AI draft. Any import through MCP stays a Draft.
- The Automation Actor may edit any live spec in place, the Current one
  included, but never puts a spec in use.
- The Current spec stays editable while the Case is writable. Each change to
  it, including a scaling, restore or removal of scaling, marks a generated
  report stale.
- **Duplicate** copies a spec as "<name> copy", which is not Current and
  belongs to no Glass's estimate.
- **Discard** deletes a spec that is not Current, with its lines and
  versions; the Case history keeps who discarded it, when and why. The
  Current spec cannot be discarded. A report already generated or sent keeps
  its own copy.
- A Case with no Current spec, or a Current spec with no lines or no labour
  rate, cannot generate a report.

### Audits

Create audit copies every live spec, with its lines, into the Audit;
numbered versions and supplements are not copied. After a Repairable, Cash
in lieu or Contract repair outcome no copy is Current and staff press **Use
repair spec** on the Audit; otherwise the Current choice is copied too
([cases](cases.md)). From then on the Inspection and the Audit each have
their own Current spec, feeding their own report. The Case page's Audit view
and every MCP act work on the Audit's specs; the Inspection view still reads
and writes the Inspection's ([case-workspace](case-workspace.md)), and offers
no Glass's.

### What a spec holds

- A stable identity, ordered lines, its source route (manual, AI draft,
  Glass's, Audatex PDF, JSON), the source document's
  identity, version and hash, the labour-rate card and version if one was
  chosen, its VAT status, and who created it and when. These routes are
  provenance, never authorities.
- Totals are calculated from the lines and header whenever they are read.
- A spec holds at most 500 lines on every path that records one (Case save,
  MCP, AI draft, every import). This is a technical ceiling of the Case form
  and the printout, not a business rule. Anything over it is refused whole.
- One line vocabulary and one calculation basis. An imported line keeps the
  values its source printed beside any amendment.
- Hours are stored at full precision. The editor shows them to two decimals;
  the rollup, gross, scaling and Versions draft use the stored figure, and the
  statement and Compare sheet show two decimals like the report.
- What the report's new parts, repairs and additional operations lists take
  from the lines is [reports-and-sending](reports-and-sending.md)'s.

### VAT status

The repairer's VAT status is recorded on each spec and nowhere else on the
Case; report readiness reads it from the Current spec. The default is
Registered and does not block **Use repair spec**; Not registered is a choice.
Core refuses Unknown for every caller. An MCP save that omits the status over
a stored Unknown records Registered, and a version frozen as Unknown restores
as Registered. How VAT reads on the report is
[reports-and-sending](reports-and-sending.md)'s.

### Labour rate

- **New repair spec** starts on the Standard card.
- A spec an import creates (a dropped or filed estimate, or a Glass's return
  that starts a spec) starts on the rate its document prints: the panel or
  labour rate per hour, never the paint rate when the two differ. An Audatex
  report that prints no labour rate gives its paint rate; a Glass's sheet
  gives its Body rate.
  - A card's rate takes that card, Standard before Prestige/Aluminium.
  - A card's rate plus the 15% regional uplift, to the penny, takes that card
    with the uplift ticked.
  - Any other rate is Custom at the printed rate.
  - A document that prints no usable rate starts on Standard.
- A return or import that updates an existing spec keeps that spec's rate.
- Staff can change the rate: Standard, Prestige/Aluminium or a typed Custom
  rate, and a 15% regional uplift on a card (suggested when a repairer,
  claimant or storage postcode is in London and the Home Counties). A typed
  rate is Custom and turns the uplift off. The spec records the card and its
  base rate, or the typed rate alone. Card rates are set in
  [administration](administration.md).

### Saving and replay

- The editor has no save of its own: the Case's one Save carries the spec
  with the rest of the Case, and a spec it leaves unchanged is not rewritten.
- The Save keeps the Case version and line identities submitted. A retry of
  the same operation returns the same spec in its current state and never
  reapplies an older edit. Changed intent under the same operation key is
  refused, as is a new operation against a stale Case version.

### Versions, scaling and compare

Every import, scaling, removal of scaling, restore and sent report freezes a
numbered version recording how it came about; the version a sent report used
is marked.

- An import onto a spec freezes the grid it replaces first, then the import.
- **Restore** freezes the outgoing content, then makes a frozen version the
  spec's content.
- An import's two freezes reuse the latest version when its content is
  unchanged; a scaling, restore, removal of scaling or sent report always
  adds a number.
- **Target % of value** lowers a spec. Staff with the casework right and the
  Automation Actor may scale. One factor lowers every part price, every
  materials figure and the labour rate, each to its floor (£50 an hour and
  65% of price unless other floors are set); hours never move. The scaled
  rate lands on a whole pound or 50p, never below its floor or above the
  starting rate, as a typed rate with no card or uplift. The range runs from
  the lowest share the floors allow, rounded up to a whole percent, to the
  spec's own share, so scaling only lowers prices. A contract repair's agreed
  sum below that share is the starting target.
- Moving the slider previews: nothing is recorded until **Apply**, which
  saves any pending change, freezes the saved spec, saves the scaled spec and
  freezes it as the scaled version. **Remove scaling** returns the spec to
  the version frozen before, and is refused once a later import has changed
  the spec. The readout says "as estimated" or "scaled from estimate", and
  ends `labour at floor` when the rate stops at its floor.
- Recording a contract repair's agreed sum sets the outcome to Contract
  repair and previews scaling to that sum; see
  [findings-and-settlement](findings-and-settlement.md).
- **Compare** sets any two specs or frozen versions side by side, line by
  line, each valued at its side's rate, starting from More at the last sent
  version against the working draft. It prints on its own sheet.
- A spec that an import changed supplements the version the last sent report
  used (else the grid it replaced), with the reason "Supplementary estimate
  received"; no statement is composed against a version with no lines. The
  composed supplementary statement prints on the report only when the
  Engineer says so; **Dismiss** clears what the spec supplements, recorded by
  the next Case Save.
- Send to AI proposes only.

## Importing an estimate

The estimate import reads Audatex full-report PDFs, Glass's calculation sheet
PDFs, Glass's XML exports and Pegasus's own JSON estimate format through
their own deterministic readers. The reader is found from the registered
types; an ambiguous file is refused, never guessed.

### Where it lands

- A file imported from the Repair Spec section lands on the spec the section
  shows; one imported from its Files row lands on the spec in use; with no
  spec, the import creates one.
- Landing on a spec replaces its lines and source and keeps its name,
  labour-rate card and VAT. Its discounts are kept unless the document
  carries one: an Audatex parts deduction replaces the discount set (parts at
  the deduction, the others at zero). The updated spec is Current.
- An import through MCP always creates a new spec, which stays a Draft.
- A Files row offers the import only for a confirmed file Pegasus did not
  generate that the Worker has recognised as an estimate.

### Source and replay

- A staff upload stores the source as a Case document first (type External
  estimate; see [documents](documents.md)), then parses it in the same
  Import action. The stored source stays in Case Files even when the parse
  refuses it.
- An import is keyed by Case and source hash. The same Case and hash is a
  replay: it returns the existing live spec and leaves the spec in use as it
  was. When the returned spec is not Current the page says "This file was
  already imported. Its repair spec is shown; the repair spec in use is
  unchanged." An import onto the spec in view replays only to that spec's
  own source; another spec holding the same hash does not stop it. A retry
  after an interrupted or refused parse reuses the stored document without
  uploading it again. A discarded spec is gone with its source, so importing
  that file again creates a new spec.
- Before reading a replay or parsing, the import proves the actor, the Case
  version and the edit lease (holder, token, expiry), and the Case must be in
  an assessment-writable state: Not ready, Review, With Engineer or Report
  sent. The save transaction checks again. A file occurrence must name the
  exact confirmed, non-removed version.
- A replay of the original operation does not revive its old lease or assume
  another Case version increment.

### Readable text only

Estimate PDFs need readable embedded text. A scan-like page, an unusable font
map, an unsupported or ambiguous file, missing required evidence or any
reconciliation mismatch refuses the whole import with an explicit reason.
There is no OCR request and no partial spec.

### VIN

The VIN a Glass's export or calculation sheet, or an Audatex report, names
fills the Case's VIN in the import's own transaction, only where the Case has
none. Its history line is "Glass's VIN filled the Case's empty VIN." for
Glass's and "The estimate's VIN filled the Case's empty VIN." for any other
estimate.

### Audatex full reports

- Each LABOUR and PAINT WORK section prints its own `Time Basis N WU = 1 HR`,
  which can differ between the two. The section's work units reconcile to its
  printed total and are then divided by its basis, so every line carries
  hours. A section with no readable basis refuses the import.
- A line value printed with its `*` joined (`3.0*`) reads as the value.
- The printed Total Paint And Material Cost lands on the first paint line,
  or on an added "Paint materials" line when there is none. Extras are fixed
  Specialist sums at their printed price.
- A LABOUR line whose description starts with "Specialist" is a Specialist
  line by hours, costed at the labour rate.
- The parts footer is read past Sub Total: `Deduction from RRP`,
  `Sundry Parts` and `Total Parts`. A Sundry Parts amount above zero becomes
  one New part line named "Sundry Parts" at the printed amount. A deduction
  above zero becomes the estimate's parts discount. The footer must reproduce
  `Sub Total × (1 − deduction) + Sundry = Total Parts`, or the import is
  refused. A report that prints no footer imports without it.
- Audatex works the sundry out after the deduction while Pegasus discounts
  every part line, so an estimate with a deduction totals a few pence below
  the document's parts total.
- An imported Audatex line is tagged "imported · Auda".

### Glass's calculation sheets and XML exports

Both routes land the same spec.

- The sheet's rows come from its operation sections (Body, Mechanical,
  Electrical, Auxiliary work, Upholstery, Dent repair, Mechatronics, Special
  work; at least one), Paint (required) and Additional costs, with included
  operations, guide codes, unambiguous part numbers, notes and printed
  amounts. An unknown summary row refuses the import.
- Sheet labour hours are already net of overlap and are not reduced again by
  the XML's gross-time rule. The sheet's time unit (`1 Hour` or N work units
  to the hour) converts every printed time to hours; the XML's `TimeUnit`
  does the same, 60 being the hour.
- Parts and position appendices are evidence for existing rows, never extra
  charges. Repeated charges and clipped text stay as printed.
- Whole-row, section and document reconciliation is required. Section labour
  must equal the printed rate × section hours, and the Body and Paint rates
  must agree. Additional costs prints no rate, so its labour is checked at the
  Body rate (else Paint's); its hours stay out of the Total Labour hours while
  its cost is in. The document's Total Labour must equal either the sum of
  the section labours or the one rate × total hours, rounded once, plus
  Additional costs.
- An additional operation (the XML's Extra costs, Glass's own set-up time
  included; the sheet's Auxiliary work or Additional costs `EC` row) is a
  Specialist line: priced by hours at the spec's rate, or a fixed sum when it
  has no hours.
- An included operation is a no-charge Other line, with no hours or price,
  noted as included in its row. It is never a new part.
- A part's side prints after its description, `(L)` or `(R)`.
- A guide time or price the engineer changed in Glass's, Glass's reason for
  it (XML only), and a row's annotations and selected criteria are the line's
  note.
- A paint row's level is its line type, from one table both routes share. A
  level the table does not name refuses the import.

| Line type | Sheet level | XML material and level |
| --- | --- | --- |
| New paint | `I`, `K1R`, `K1N`, `K1G` | B 3, K 2, K 3, K 4 |
| Blend | `B` | B 4, K 5 |
| Paint repair | `II` (inner surface), `III`, `IV`, `SP`, `K2`, `K3`, plastic `SP` | B 0, B 1, B 2, B 6, K 0, K 1, K 6 |
| Preparation | no level, for the listed preparation rows only (preparation, spot-repair preparation, colour mixing, sample, clear-coat surcharge); any other paint row with no level refuses the import | no level |

- Glass's marked-up paint material (the sheet's `Z`, the XML's
  `PaintMatExtraAppl`) is the note "Markup material".
- A non-zero discount, surcharge, small-material, sourcing, disposal or
  environmental fee the XML prints is noted on the first line with room,
  beside Glass's net. It changes no line and no total.
- The source's rates select the labour-rate card only for a new spec
  ([Labour rate](#labour-rate)); its VAT never sets the repairer's VAT
  status.

## Filed Audatex estimates

The Worker reads each newly filed Case file once to record whether it is an
estimate and in which format. Files Pegasus generated are not read. When a
file is newly recognised as an Audatex estimate, the Worker records what it
states on its Case, on a Case of any type:

- the document type its header gives ([documents](documents.md));
- its odometer reading in the Case's empty mileage, with its unit (miles when
  none is printed);
- its VIN in the Case's empty VIN.

Rules:

- Page one prints the producing company above the assessment number, and
  the vehicle details print `VIN Number:` and `Odometer:` (a reading with its
  unit, or `Not Known`). A value is read only from the details' own column,
  never from the Model Specs beside it, and a value printed twice differently
  is not read.
- Neither value replaces one the Case holds, a lookup's included. A filled
  mileage moves a Not ready Case waiting only for mileage on to Review, as an
  original report's does ([cases](cases.md)).
- The type and mileage are one history line, "Estimate read: <file>", with
  what it set in the row's before and after; the VIN has its own line.
- The reading is system work. It waits while a member of staff is editing
  the Case, records nothing on a closed or archived Case, and records once
  per version. A version already recorded as an estimate is never read again
  for these values.
- A Garage authorisation and invoice Audit waits for a confirmed External
  estimate before Review ([cases](cases.md)).

## Glass's estimating sessions

A Glass's session is one member of staff's one visit to Glass's from a Case,
under their own Glass's login. An estimate's lasting identity is its Glass's
stock vehicle, recorded on the spec its return landed with the estimate id
and the vehicle facts it was proved against.

### The Glass's button

The Repair Spec section offers one **Glass's** button and no Resume. It is
shown only in edit mode, with an enabled Glass's login, on a host with
Glass's configured; elsewhere a press is answered "Glass's is not available."
What it does depends on where it is pressed:

- While the staff member's own session on the Case still holds the account,
  it continues that session: an interrupted preparation carries on, an open
  estimate reopens, and a held return lands.
- On a spec that belongs to a Glass's estimate, it reopens that estimate in a
  new session under the pressing staff member's own login. No vehicle is
  made.
- On any other spec, on **New repair spec**, or with no spec, it starts a new
  estimate on a new stock vehicle. This is how a Case holds a second Glass's
  spec.

A launch is refused when the Case records no registration, no mileage or an
unrecognised mileage unit. A press against a Case that changed after the page
was drawn, or whose edit lease ended, is refused with "The Case changed.
Reload it and retry."

### Reopening a spec's estimate

- Any member of staff holding the Case edit may reopen a spec's estimate.
  The reopen ends a colleague's live session on the same vehicle and frees
  its account. While that session is landing a return, the reopen is refused
  and can be retried. Work the colleague saves in Glass's later arrives with
  the next return.
- On a real stock vehicle the Case must still record the registration the
  estimate was started for. A changed registration is refused before Glass's
  is contacted and before a session is recorded, and holds nothing. A
  corrected mileage, or any change on a placeholder, reopens.
- A reopen proves the vehicle, then starts with estimate id 0 as the portal
  does, and accepts only an answer naming one of the session's recorded
  estimate ids or the spec's. Any other answer leaves the session Unknown
  without opening the estimator.
- Whatever else stops a reopen of a spec's estimate is a plain Failed that
  frees the account, and the next press reopens again.
- A fresh estimate for a spec comes from clearing its lines inside the
  estimator, or from discarding the spec. The portal's own Reset Repair
  Estimate is not supported: the reopen of such a vehicle is refused.

### The return

- A later return for an estimate updates its spec in place, as an import onto
  a spec does: the grid replaced is frozen first, the return after it, the
  spec supplements the version the last sent report used, and it becomes
  Current. Edits made in Pegasus after the last return are overwritten.
- If that spec was discarded, the return lands as a new spec belonging to the
  same estimate. Create audit copies the tie, so the Audit's copy belongs to
  the same estimate.
- The same export replays to its spec; another spec holding the same hash is
  not it. A replayed return reports its estimate as recorded.
- The session's XML export and calculation sheet are filed as CE estimates,
  as the next Box version on a later return ([documents](documents.md)).
- The return lands under the returning staff member's own edit authority.
  When that authority has lapsed (a Case save, a hand-off, a fresh edit
  session or an expired lease while Glass's was open), it lands under their
  live lease, or a fresh lease taken for them when nobody holds the Case,
  without ending their session. While another member of staff holds the Case
  the result waits, held, for its owner to press **Glass's**. A callback
  replay creates no second spec or change.

### Background work and the window

- A launch, reopen or continued session checks the Case authority, account
  and vehicle, records the session and answers at once. The provider work
  runs on a bounded queue in the Web host (never the Worker), one session's
  work at a time; with the queue full it runs in the staff member's own
  request and is never dropped.
- A return is checked and claimed at once: an unknown callback or a stranger
  is refused before the one-use token is spent. The same return delivered
  again while its import runs waits on the same work.
- While work runs the session cannot be closed: Close is absent and a posted
  Close is refused with a reason. A second click of the same launch waits on
  the first click's work.
- Only the owning staff member sees the window or its progress. The
  estimator address is never in the page or a progress answer.
- The window, whenever it is on Pegasus, is a navless frame with one card
  titled "Glass's" that names the Case by its reference and registration. Its
  one status line reads "Preparing Glass's…" or "Bringing the estimate
  back…", with "Still" in front after five seconds, and under it
  "Keep this window open." It has no link and no control, and moves on by
  itself (a timed reload without script). The Case page opens the window on
  this card. As it hands its outcome to the Case it says
  "Returning to the Case…" without the line under it, and closes.

### Placeholder vehicles

A plate Glass's does not know launches on a placeholder vehicle.

- The launch's plate search is made once. An answer without a type number
  settles nothing. The launch then inserts a placeholder (the portal's "Add
  Unqualified Vehicle") with the Case registration as its model text, one per
  launch and never reused, proves it, selects it and opens the estimator. The
  Engineer identifies the real vehicle inside the estimator. The host log
  says the launch is on a placeholder.
- Glass's publishes no export for an estimate on a placeholder. Its export is
  asked for once; when there is none, Pegasus proves and selects the
  placeholder, starts the estimate as a reopen does, opens the estimator and
  takes the calculation sheet PDF it prints. Nothing is saved there. The sheet
  is read by the Glass's sheet reader, kept as the session's calculation sheet
  and imported as the export would be.
- A placeholder's export or sheet may name no plate and no mileage, or the
  Case's own; any other vehicle's is refused. The type number it names is
  recorded on the session, not compared.
- Get valuation on such a plate is not valued
  ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)).

### Proving the vehicle

Before selecting a vehicle or reopening an estimate, Glass's detail form must
identify the expected vehicle id, registration, mileage and type number, and
show the configured repair profile. A placeholder's form must show the
recorded vehicle id, a numeric type number (the recorded one, once there is
one) and an empty registration, with the profile; it has no mileage to prove.
Missing or contradictory controls refuse the action.

- A launch reads the form of a real vehicle it has just created once more,
  500 ms later, when the first reading does not identify it, and settles on
  the second refusal. No other proof is read again.
- The repair profile is one deployment setting, the same for every login.
  Before a start the profile control is enabled and offers it; after a start
  the form must show exactly one disabled profile control with it selected. A
  vehicle whose first start went unanswered is proved as whichever it shows.

### Continuing a session

- A launch records its callback and account before contacting Glass's.
  Vehicle and estimate ids are kept as soon as they arrive.
- A continued session presents the current Case version and live edit lease,
  and its login's credential generation must match the launch's. On a real
  stock vehicle the Case's registration (ignoring spacing and case) must match
  the one the vehicle was made with; a mismatch refuses further provider work
  and leaves the account held until staff restore the registration or close
  the session. A corrected mileage does not stop it: the vehicle keeps its
  original mileage. A placeholder, or a session with no vehicle recorded yet,
  continues on what the Case records now.
- A start whose answer was lost is asked again on the recorded vehicle, which
  answers the estimate it holds, so no second vehicle or estimate is made. A
  vehicle whose creation went unanswered is never made again.

### When the estimator does not open

Glass's editor sometimes stalls at start-up; Pegasus patches none of its
code. The Case page watches only how deep the estimator window's frames nest
and whether it is closed. If the frames have not grown past Glass's skeleton
within 30 seconds, the page presses **Glass's** once itself, continuing the
session. If that stalls too, or the window closes without a return while the
session is open, the page says so and the next press is the staff member's.

### Interrupted work

A session found waiting with no work running for it (after a host restart or
a work time limit) is settled when the window next asks:

- Prepared never reached Glass's. It stays Prepared and can be continued, and
  the Case says the estimate did not start.
- Launching, or an import that was claimed, may have reached Glass's. It
  becomes Unknown and keeps the account.
- A claimed import keeps Glass's return. If the relay back to Glass's had not
  begun, continuing makes it once; if it had begun, continuing looks the
  export up again and never relays again.

### A return that does not land

- If Pegasus's reader refuses the export, the session is Failed
  (`glass.export.unreadable`) and the downloaded XML is kept on the Case first
  as a rejected Glass's export. The host log names the refused position or
  field without the registration, a token or a URL. An export refused for
  another vehicle's registration, mileage or type number, or for carrying no
  estimate, is kept the same way. The kept XML is a generated file and is not
  offered for import from Files.
- A session that failed only because the export could not be read, or could
  not be fetched after the relay succeeded (the export list or download
  refused, more than one export, an export off Glass's own origin, or over the
  size cap), offers **Fetch again**. It signs in, selects the recorded vehicle
  and fetches the export for the same estimate, or a placeholder's sheet. It
  makes no vehicle and no estimate, and is refused while the account holds
  another live session. An export refused for another vehicle is not offered
  Fetch again.
- A placeholder sheet that cannot be fetched or read fails under the export's
  own codes and offers Fetch again; whatever stops its proof or start leaves
  the session Unknown.
- A relay answered by a redirect (the sign-in page) may have been acted on,
  so the session is Unknown, and continuing looks the export up without
  relaying again.
- If custody throws while storing the export, the session is Unknown
  (`glass.custody.failed`), holds the account and can be continued, which
  fetches the export again without relaying Save & Exit again. If custody
  answers that a file failed, the session is Failed with the same code and
  cannot be continued.

### Unknown, the account and Close

- A Glass's write whose answer was lost stays Unknown and keeps the account.
  It never creates another vehicle or calculation and is never released
  because time passed.
- A login holds one live session. While a member of staff's own session is
  live on another Case, every Case they open names that Case instead of
  offering a launch. A second launch on a held login is refused before
  Glass's is contacted.
- The owning staff member can close any session that holds the account,
  except one in the middle of an import, with a reason. The small Close
  session button opens the dialog "Close Glass's session" with the prompt
  "Only close this once Glass's is closed and no estimate is open. The
  Glass's account is then free for another estimate." There is no checkbox:
  the press is the confirmation. Stale versions and closure by anyone else
  are refused.
- A session has no lifetime: a saved return lands, and a press continues the
  staff member's own session, however long ago it was launched. Replacing or
  clearing a staff member's Glass's credential cancels their unfinished
  sessions and frees the account; a return under a disabled credential is
  Expired.
- Every estimate id a session was launched under is kept. Checkpoints and
  closures are audited without credentials, callback tokens or document
  content.

### Session states

| State | Shown as | Meaning |
| --- | --- | --- |
| Prepared | Prepared | Recorded; work not yet at Glass's, or interrupted before it got there. Can be continued |
| Launching | Starting | Provider work under way |
| Active | Open | The estimator is open |
| Importing | Recording | The return is being brought in; cannot be closed |
| AwaitingImport | Waiting | The return is held until its owner presses Glass's |
| Completed | Recorded | The return landed as a spec |
| Failed | Failed | Stopped; frees the account. Fetch again where the export alone failed |
| Unknown | Unknown | An answer was lost; holds the account until continued or closed |
| Expired | Expired | A return under a disabled credential |
| Cancelled | Cancelled | Closed by its owner, ended by a colleague's reopen, or cancelled by a credential change |
