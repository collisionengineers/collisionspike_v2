# Findings and settlement

This area is the Engineer's judgement on a Case: the Roadworthiness and
Assessment findings, the damage record (impacts and markers), the valuation
figures and the Engineer's Value, market research, and the settlement
decisions the report prints. Engineers and other staff record it on the
Case's Vehicle, Damage, Valuation and Decisions sections; the Automation
Actor records it through the same Core rules. The vehicle evidence
underneath it (DVLA/DVSA data, mileage, the Experian check, guide
valuations from providers) is in
[vehicle-checks-and-valuations](vehicle-checks-and-valuations.md).

## In short

- Roadworthiness and Assessment are separate findings; neither is derived
  from the other. Findings are edited in place and every save keeps its
  before and after values in Case history; only an issued report is
  immutable.
- Staff enter each impact by hand. The damage markers are the report's
  picture only; nothing is derived from them.
- Retail value and Trade value are the chosen guide card's figures and are
  never typed. The Engineer's Value is one box, typed or filled by the
  calculation.
- AI market research only proposes: it never becomes the Engineer's Value by
  itself.
- Settlement saves with the Case's single workspace Save, and nothing
  pre-fills a Case's salvage value.

## Who records findings

- Every enabled staff role with casework rights, and the Automation Actor,
  may record or correct findings under the Case's state, edit lease and
  version rules ([cases](cases.md), [case-workspace](case-workspace.md)).
  The Automation Actor's writes go through the same refusals as staff's
  ([automation](automation.md)).
- A system fill (the vehicle lookup, an original report's reading, a
  provider's VIN, a vehicle capture document, the Principal's default fee)
  lands only on a value nobody recorded on purpose, or one another system
  fill recorded. A value a person recorded is never replaced.
- A linked Triage's finding fills Roadworthiness or Assessment once, only
  where the Case holds nothing, and has no other effect on the Case
  ([cases](cases.md)).
- On an Inspection + Audit Case with an Audit, findings, damage, valuation
  and settlement are recorded on the Audit's values; what an Audit starts
  with after its Inspection is in [cases](cases.md).
- Automated or AI-assisted work may propose facts, figures or evidence, but
  only a person or the Automation Actor, through Core, records a finding,
  figure, outcome or value. A skill, prompt or model never becomes valuation
  authority or policy by existing.

## Roadworthiness, Assessment and corrections

- Roadworthiness is Roadworthy or Unroadworthy. Assessment (the outcome) is
  Total loss, Repairable, Cash in lieu or Contract repair. Outcome meanings
  on the report are in [reports-and-sending](reports-and-sending.md).
- Each save of a finding is recorded in Case history
  (`case_assessment_saved`) with its before and after values.
- A report already issued is never edited. A correction is an ordinary edit
  of the finding, and the next report generation supersedes the earlier one
  ([reports-and-sending](reports-and-sending.md)). Report sent stays
  editable.
- Betterment figures and estimate guide codes recorded on a source or an
  estimate version are evidence only: no finding, figure, outcome or
  deduction is derived from them.
- The report's narratives (value, deductions, outcome, salvage,
  roadworthiness) are composed from these figures, never retyped
  ([reports-and-sending](reports-and-sending.md)).
- There is no separate Engineer's comments field. The Engineer's Comments
  block composes the mileage sentence and, when the vehicle is unroadworthy,
  the unroadworthy sentence, and the Engineer writes any comments as that
  block's wording. A report already issued keeps what it printed.

### Pre-incident condition

Pre-incident condition is Poor, Below average, Average, Good or Excellent.
Every new Case records Good, shown untagged as if picked; there is no Not
recorded choice. Staff pick another condition when the vehicle's differs.

## Damage

### Impacts

Staff enter the impacts by hand.

- Each impact is a row with a **severity** (Light, Light to moderate,
  Moderate, Moderate to heavy, Heavy), a **location** and a free-text
  **note** of up to 200 characters. There is no damage type.
- The locations are Front, LH Front, RH Front, LH Side, RH Side, Rear, LH
  Rear, RH Rear, Underside, Interior and Mechanical. There is no Multiple:
  each impact is its own row.
- Rows are added as needed ("Add impact"); a new row starts with nothing
  chosen, and each row's × removes it.
- A row naming both a severity and a location is an impact the report
  prints. A row missing either is kept as entered but is not an impact and is
  not printed. A row with nothing chosen or written is not kept.
- The note never prints.
- The report prints each impact on its own line in Impact Magnitude, and
  Nature of Incident composes one sentence per impact, one to a line, in the
  order entered ([reports-and-sending](reports-and-sending.md)).

**Skip impacts.** The report needs an impact or a deliberate skip.

- **Skip impacts** is a tick on the Damage section, offered only while no
  impact row exists. While it is ticked, Add impact is unavailable.
- A save that would leave it ticked beside any row, complete or not, is
  refused, for staff and the Automation Actor alike: "Skip impacts can be
  ticked only while no impact is entered."
- A skipped Case prints no Nature of Incident and its Impact Magnitude reads
  `—`. The skip itself prints nothing, does not by itself make a sent report
  out of date, and is recorded in assessment history like any field.
- Until there is a complete impact or the skip, report readiness names
  **Impacts**: "No impact is entered." resolved by "Enter an impact, or tick
  Skip impacts, on the Damage section."

### Damage markers

The markers are the report's picture and nothing else.

- A marker is a disc on the plan: its centre and radius, within the plan's
  smallest and largest disc, kept as drawn. It records no area, severity or
  note, and no impact location or severity is derived from markers.
- While the Damage section edits, pressing and dragging on the vehicle draws
  a marker and dragging a marker moves it; **Clear markers** removes them
  all.
- A press within 12 plan units of the drawing's outline counts as on the
  vehicle, and a marker's centre may sit up to 12 plan units past the body
  box (12/156 across, 12/394 along), so damage at the edge can be marked.
- The plan is the recorded Vehicle type's drawing: a van as the van, a
  motorcycle or scooter as the motorbike, anything else or nothing as the
  car. All three share one body box, so a marker stands in the same place on
  each. The vehicle is seen from above, front at the top; x runs from the
  nearside (left) to the offside (right).
- Staff mark damage around the edge of the vehicle: a row of small markers
  along the outline over the damaged extent. The marker format the
  Automation Actor reads says so, with the drawings' landmarks.
- The report prints the Case page's own marked plan, and no damage or tyre
  table.
- The report always needs at least one marker, Skip impacts or not. Until
  one is drawn, readiness names **Damage markers**: "No damage marker is
  drawn." resolved by "Draw a marker on the plan on the Damage section."
  Markers beside a ticked Skip impacts are a complete damage record.

Unrelated damage is recorded as text and prints as its own paragraph when
its report switch is on ([reports-and-sending](reports-and-sending.md)).

## Valuation

### Cards and the report's three values

The Valuation section holds one card per guide source (Glass's, Brego, Super
CAP, CAP, Cazana), the AI market research card, the calculation and the
Engineer's Value box. Guide cards and Get valuation are in
[vehicle-checks-and-valuations](vehicle-checks-and-valuations.md).

- Every valuation entry keeps its date and time, and the retail, trade and
  guide month it was given; a guide card may hold any of them blank.
- An Engineer's Value entry always carries its retail and trade values; an
  AI market research entry carries its retail value only. The refusals read
  "An Engineer's Value carries its retail and trade values." and "A market
  research valuation carries its retail value."
- An Engineer's Value calculated from a card records the Case's accepted
  mileage in miles when the Case has one; none is needed.
- **Retail value** and **Trade value**, which the report prints, are the
  chosen card's figures as the Save leaves that card. Nobody types them: the
  assessment field save refuses them, and only a Save (or the Automation
  Actor's valuation save) that records a calculation against a card writes
  them. A figure the card leaves blank is blank on the report; with no card
  chosen both are blank.
- When the basis is the AI market research card, no Trade value is written
  and readiness does not ask for one.
- Retail value, Trade value (except on a market research basis) and the
  Engineer's Value are each a report blocker until entered
  ([reports-and-sending](reports-and-sending.md)).
- No circular readiness gate is acceptable.

### Choosing a card

- A click anywhere on a guide card or the AI market research card while
  editing (or Enter or Space on it), except its own buttons and links,
  chooses it as the basis, marks it **Selected**, and tells the Save the
  Engineer decided to use it. The Save then records the calculation against
  that card, even when it is the one the page opened on. A card typed in the
  same edit can be chosen the same way.
- Only a card with a retail value can be the basis. A card with no retail
  answers the click with "Enter the retail value on this card to use it.",
  and a Save asked to use it is refused with that reason. A cleared retail
  box is no retail.
- A Get valuation answer with a retail figure is the same decision on its
  card ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)).
  The last decision wins.
- The Save also records the calculation when it changed since the page
  opened (a different card, the card's retail or trade, or any calculator
  control). A save that does neither records no calculation, so an
  unrelated save never adopts a value.
- If the box no longer holds the figure the Engineer chose to use, the Save
  is refused and writes nothing: "The Engineer's Value no longer matches the
  figure you chose to use." A preview that fails or is refused puts the box
  back to its recorded value and withdraws the decision; typing in the box
  withdraws it too.
- Before any card is chosen the calculator's controls stay as the Engineer
  set them and are applied once a card is chosen. Nothing is recorded until
  then.

### The calculation

The calculation starts from the basis card's retail and applies, in order:

1. commercial VAT at 20 %, only when the claimant is not VAT registered;
2. a prior total loss reduction of 10 % or 20 % of the value including VAT
   (no other percentage);
3. the value increases;
4. the condition deduction, typed in pounds.

Every step rounds to whole pounds away from zero. A calculation whose
deductions exceed the value has no figure and says so.

- Ticking Previous total loss starts at −20 %; −10 % stays on offer.
  Unticking clears the percentage. When Experian's latest vehicle history check
  recorded at least one previous total loss (write-off of any category) and no
  valuation has been saved on the work yet, editing Valuation opens with
  Previous total loss pre-selected at −20 % (never recalculating or changing a
  saved valuation behind staff's back; cleared if the accepted registration
  changes; applied when staff or Automation save the valuation, and surfaced to
  Automation on valuation list/get).
- Adopting a Brego valuation or a prior total loss deduction automatically ticks
  and fills PAV commentary (and updates or clears it while untouched if later
  adoptions or changes to the Engineer's Value change or override the calculation)
  unless staff or Automation have written, emptied or unticked it (ticking the
  switch with no text typed still allows the fill)
  ([reports-and-sending](reports-and-sending.md)).
- **Value increases** are the presets an Administrator maintains
  ([administration](administration.md)) and two Other rows. A preset copies
  its label and suggested amount onto the Case, where the amount may be
  changed; a later change or removal of the preset never changes a recorded
  valuation.
- An Other row counts once it is ticked and has both a name and an amount
  above zero. Until then nothing is saved for it, it stays on screen as
  typed, and no save is refused because of it.
- Typing a name or an amount into an Other row, or changing a preset's
  amount, ticks that row. Unticking is a deliberate click.
- The Other rows are named aloud "Other increase 1", "Other increase 1
  name", "Other increase 1 amount" and the same for row 2; the visible
  placeholder is "Other…".
- A valuation carries at most 20 increases.

**The preview is what the Save will use.** The figure that fills the
Engineer's Value box, and the commercial VAT and prior total loss amounts
shown beside their controls, come from the chosen card's retail as typed
(even unsaved) and the claimant's VAT position as the form holds it, through
the same Core calculation the Save runs. The box is the one place the result
stands. A pending preview is shown as pending, a failed one says so, and a
calculation that cannot be worked out shows its own reason. "None yet" means
only that no card is chosen, and shows only while editing. Without script
the Engineer's Value is typed and the prior total loss percentage chosen
directly.

### The Engineer's own value

- The Engineer's Value box takes a figure typed with no card and no
  calculation. It is recorded as that person's own value with their name and
  time, and the report reads it like any Engineer's Value. It needs no
  calculation and no mileage; Retail value and Trade value still come only
  from a chosen card.
- A figure typed over the box after the calculation filled it is the
  Engineer's own: the Save records it as theirs and records no calculation
  against the card.
- While the box holds a recorded calculation's figure, the Case shows that
  calculation's source and opens the calculator on it. Once another figure
  is saved, it is the Engineer's own, and the earlier calculation stays in
  Case history. Each recorded calculation is kept; a correction records a
  further one rather than rewriting it.

## Market research

AI market research is retail only, everywhere: in Core, for the Automation
Actor and on its card. Guide valuations keep both retail and trade. Research
never sets the Engineer's Value; only the Engineer's Save can adopt a figure
from its card.

**Requests.** Choosing AI market research on the Valuation section puts a
request for the Case and guide month on the AI job list, one at a time per
Case; the job, its states and the agents that take it are in
[automation](automation.md). A result files the findings document as
Valuation Evidence and writes the AI market research card for that month.
It needs no Case edit lease and no Case version: the Case, its version and
anything the Engineer is typing are left as they are, and Case history
records the result.

**Submissions from Pegasus Desktop.** A member of staff signed in to
Pegasus Desktop submits research to a Case in one act; how the application
prepares and approves it is in [automation](automation.md). One submission,
recorded under that person's name, writes together or not at all:

- the research record as sent (adverts with comments, proposed value and its
  basis, search summary);
- the Market Valuation Evidence report, when there is one, as Valuation
  Evidence in the Case's folder and Documents list, marked as written by the
  AI;
- the Advert Evidence Pack and the advert screenshots in the
  `market-research` subfolder of the Case's Box folder, listed only in the
  market research space ([documents](documents.md));
- one AI market research card for the guide month, its retail the proposed
  value and no trade, replacing an earlier research card for that month (the
  earlier figures stay in history);
- the Case history line "Market research submitted from Pegasus Desktop".

Rules for a submission:

- It may carry no report (after a confirmation in the application) and at
  most one.
- It is accepted in every Case state except Closed, Report sent included,
  needs no edit lease or Case version, and moves no Case.
- It completes any Queued or Taken market research request on the Case,
  with the reason "Answered by market research from Pegasus Desktop".
- The same submission sent again changes nothing and answers as the first
  did.
- A Case with no Box folder yet cannot take one.

**The market research space.** The Valuation section lists the Case's
submissions, newest first, under the calculation, and shows nothing while
there are none. It is read-only, the same while reading and editing.

- Heading "Market research"; each submission reads "Submitted by [name],
  [date]" and shows its "Proposed value".
- Its adverts are one table headed "No.", "Site", "Vehicle", "Year",
  "Mileage", "Price", "Seller", "Comment", the comment being the person's
  own.
- Links read "Market Valuation Evidence" (while the report is one of the
  Case's documents), "Advert Evidence Pack", and "Screenshot" on each advert
  that has one. Each opens in the Case viewer under the usual document
  authorization; the pack and screenshots are listed nowhere else.
- The space says who submitted and when, and nothing about acceptance or
  review; how a submission came is kept but not shown. The search summary,
  the basis of the proposed value and the free valuation figure are kept and
  not shown. A submission whose record cannot be read keeps its line and
  links and has no table.

## Settlement

The settlement fields are the outcome, salvage category, salvage value,
roadworthiness and unroadworthy reason, the agreed contract sum, whether the
claimant is VAT registered, storage per day and the recovery charge. They
save with the Case's single workspace Save. Labour hours shown beside them
are read from the Current repair spec ([estimates](estimates.md)).

- **Salvage** applies only to a Total loss. Salvage category is A, B, S, N
  or N/A. Salvage value may be set as an amount or as a share of the
  Engineer's Value (with 5, 10, 15, 20 and 25 % steps); the two are one fact
  and the last touch wins. Nothing pre-fills it: no Principal setting
  supplies a salvage value.
- On a Total loss, readiness names a missing salvage category and a missing
  salvage value. On a Contract repair it names a missing agreed contract
  sum. An unroadworthy vehicle with no reason names the reason.
- The report prints the outcome, roadworthiness and unroadworthy reason; on
  a Total loss the category and salvage value; on a Contract repair the
  agreed contract sum. Claimant VAT registered, storage per day and the
  recovery charge are recorded and not printed
  ([reports-and-sending](reports-and-sending.md)).
- The claimant's VAT position also decides whether commercial VAT applies in
  the calculation.

### Unroadworthy reason

- The report prints one sentence, "Please note the vehicle is unroadworthy
  {reason}.", with one full stop whether or not the Engineer typed one. The
  reason supplies its own joining word. The Case page shows the same opening
  before the reason box while editing, and the whole sentence while reading.
- **The bank.** One list of wordings serves every Case, oldest first,
  whatever its Principal. An Engineer inserts a wording into the reason
  (joined to what is there with "and"; a wording inserted into an empty box
  keeps its small first letter) and may save a typed reason to the bank with
  "Save this wording to the bank". A wording the bank already holds is not
  saved twice.
- The bank's first rows are seven standard wordings, each opening with
  "as"; they are ordinary rows and none is fixed in code. An Administrator
  adds, rewords and removes wordings on the Unroadworthy reasons page
  ([administration](administration.md)).
- A reason recorded on a Case is that Case's own text: rewording or removing
  a bank wording never changes it.
- The wordings print on the report, so they are report wording.
