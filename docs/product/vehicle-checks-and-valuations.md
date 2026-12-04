# Vehicle checks and valuations

This area is the evidence Pegasus gathers about the vehicle itself: what
DVLA and DVSA hold for its registration, a mileage from its MOT history, the
Experian history check, the registration read from its photographs, and the
guide valuations from Glass's, Brego, Cazana and CAP. Staff see it on the
Case's Vehicle and Valuation sections; the Automation Actor uses the same
acts. What the Engineer then decides from it (the Engineer's Value, the
outcome, the settlement) is in
[findings-and-settlement](findings-and-settlement.md).

## In short

- Every Case carries vehicle identity and specification; where the
  instruction omits them, the DVLA/DVSA lookup supplies them. A lookup fills
  only empty fields and never overwrites what the instruction or a person
  recorded.
- A usable MOT reading gives the Case a mileage figure unless the readings
  disagree with each other or the latest is more than 18 months old.
- Run Experian check writes approved wording into the Vehicle history text,
  which the report prints verbatim.
- Get valuation asks a paid guide source once per Case, guide month,
  registration and mileage; Glass's, Brego and Cazana also file their own
  PDF report and fill an empty VIN, CAP files neither.
- A plate read from a photograph is a suggestion until a person confirms
  it, except a confident unambiguous read at the 0.80 bar.

## Vehicle lookup (DVLA and DVSA)

One lookup asks DVLA's vehicle enquiry service and DVSA's MOT history for the
Case's accepted registration (confirmed, else the instruction's fact; never a
suggestion).

**When it runs.**

- At Case creation, by hand or by intake acceptance, inside the creation
  transaction, wherever lookups are available on the host.
- By a Worker sweep, for every Case that is not closed whose current
  registration has never been looked up. This is the recovery path for a
  lost creation-time request and the trigger for a corrected registration:
  each Case and registration pair is looked up once automatically.
- When staff (or the Automation Actor) press **Look up DVLA & MOT** while
  editing the Case. This needs casework rights and the Case's edit lease.
- A retryable failure or throttling is retried up to five attempts in all,
  at growing intervals (30 seconds up to 2 hours, or longer when the
  provider asks), then recorded as failed.

**What an answer fills.**

- Make, Model, Year and Mileage fill only where the Case holds neither an
  extracted fact nor a confirmed value, including an earlier lookup's. They
  land as working values with Lookup provenance.
- Model comes from DVSA's MOT history record (DVLA supplies none). Every
  other described member is DVLA's, else DVSA's.
- Vehicle type follows [Vehicle type](#vehicle-type) and fills only where
  neither staff nor the Automation Actor recorded a type. A value a system
  fill recorded may be replaced when the classification changes; an
  unchanged value is not re-stamped.
- Engine, Fuel, Colour, Tax expiry and MOT expiry are the lookup's alone.
  The Case shows them read-only and no staff or Automation save may write
  them. Engine and fuel are DVLA's, else DVSA's; colour is DVLA's, else
  DVSA's primary colour; tax expiry is DVLA's tax due date; MOT expiry is the
  latest expiry date in the DVSA history (DVSA writes one only on a pass).
  Each answer replaces a changed value and leaves an unchanged one alone.
- An answer in which each provider either described the vehicle or said it
  has no such vehicle also clears a lookup-only fact it no longer carries, so
  a DVSA not-found clears MOT expiry and a DVLA not-found clears tax expiry.
  An answer with a failed provider leaves what it did not carry.
- A changed Engine or Fuel marks a generated report stale, because the
  report prints them. Colour, Tax expiry, MOT expiry and Vehicle type print
  nowhere, so a change to them leaves the report current.
- A fill that supplies the last missing instruction item, or the mileage a
  Not ready Case waits for, moves the Case on as any completion does
  ([cases](cases.md)).

**Registration changes.** An answer changes the Case only when it is for the
registration the Case's current work names. An answer for a registration
staff have since changed is kept as an observation and fills nothing. A save
that changes the registration removes Engine, Fuel, Colour, Tax expiry and
MOT expiry and clears any Experian-recorded previous total loss pre-selection in
the same transaction and marks a generated report stale; they return from the
new registration's automatic lookup or from Look up DVLA & MOT, and
pre-selection returns from a fresh Experian check.

**Every answer is kept.** Each lookup records an observation with its
providers and versions, retrieval time, effective time, response identity,
the raw MOT tests and a typed outcome: current, stale, partial, not found,
throttled, unavailable or failed. A refresh is a new observation; it never
overwrites an earlier observation, a person's value or a higher-ranked
mileage.

**404s are classified.** Only a 404 whose body is that provider's own
vehicle-not-found error counts as not found. Any other 404 (a gateway, route
or withdrawn subscription) is a failed lookup. A provider that does not answer
in time is unavailable, and the lookup is tried again.

**What the Case shows.** One line under the vehicle facts says what the
latest lookup did: "Not yet looked up", "Looked up {time} · {freshness}",
"Not found for {registration} ({time})", or "Lookup failed · {reason}
({time})".

## Vehicle type

The lookup classifies the vehicle from its type approval, then its
wheelplan:

| Signal | Vehicle type |
| --- | --- |
| M1 | car |
| N1 | van |
| L1, L2 (with or without E) | scooter |
| L3 to L7 (with or without E) | motorcycle |
| O1 to O4 | trailer |
| M2, M3, N2, N3, or any T, C, R or S approval | other |
| No type approval, two- or three-wheel wheelplan | motorcycle |
| No type approval, articulated or multi-axle wheelplan | other |
| Anything else (a rigid body included) | not classified: staff pick |

A revenue weight is never used: DVLA records one for cars as well as vans.
A later complete answer that no longer classifies the vehicle withdraws a
type the lookup itself recorded; a type anyone else recorded stays.

## Mileage

### What fills the Case mileage

- A mileage from the instruction, or from a document supplied with it,
  ranks first ([intake](intake.md)).
- When a recognised original report on an Audit states a mileage and the
  Case has none, that figure becomes the Case mileage, sourced to the
  report, and moves a Not ready Case on as a lookup would. A mileage the Case
  holds is never replaced.
- Otherwise an empty Case mileage takes the lookup's MOT answer for the day
  the lookup was retrieved: the exact reading when an MOT on that day read
  the odometer, else the estimate below. A qualified range or an abstention
  fills nothing. Nor does an estimate projected from a reading more than 18
  months before the lookup. The figure is always in miles; a kilometre
  reading is converted and rounded to the whole mile. The estimate stands for
  the lookup's retrieval date, so it can be derived again from the kept
  observation.
- A mileage already on the Case is never re-derived by a later lookup.

When the latest lookup for the current registration finds no MOT test at
all (a vehicle before its first MOT), the Mileage box reads "No MOT history"
with the Lookup tag until a mileage is entered.

When that lookup's estimate rests on a reading more than 18 months old, the
Mileage box reads "Last MOT reading" with that reading's month and year, for
example "Last MOT reading Mar 2021", and the Lookup tag until a mileage is
entered. Readiness and the automatic valuation wait for a figure, as they do
for any empty mileage.

Whatever the Mileage box holds, it carries a hover title with the last MOT
reading that lookup could use and the day of its test, for example "Last MOT:
40,393 mi on 29 Mar 2021". There is none where the lookup has no usable
reading.

### The MOT estimate

The estimator keeps every raw test and:

- accepts only readings with a recognised mile or kilometre unit and a
  non-negative value, setting the rest aside without deleting them; a test
  DVSA marks as anything but read keeps its result and has no reading;
- reads a failed test and its retests within 30 days as one episode;
- sets aside an interval shorter than 90 days or faster than 300 miles a
  day;
- starts a new segment only at a corroborated odometer drop;
- takes the rate from a recency- and quality-weighted median of the
  segment's clean intervals (one clean interval is enough), and uses no
  cohort prior;
- interpolates between two readings of one segment, and after the latest
  reading projects it forward at that rate, with no horizon.

With no clean interval (one MOT on record, tests under 90 days apart, or an
earlier day whose readings disagree), the latest reading of the first
odometer is projected at the vehicle's lifetime rate: that reading over the
days from first registration to that test. First registration is DVSA's
`firstUsedDate`, else its `registrationDate`. The lifetime interval answers
to the same 90-day and 300-miles-a-day limits. The latest reading stands
unchanged where no date comes back, the date is not before the reading, the
interval is set aside, or the reading follows a corroborated odometer drop.

The estimator answers a qualified range or abstains, and so fills nothing,
only where the history disagrees with itself: two different readings on one
day, a later reading below the odometer that no test confirms, a date
between two odometers or before the first reading. It abstains when DVSA
holds no test or no usable reading. Pegasus shows no mileage range and no
mileage discrepancy.

**The 18-month limit.** The estimator still answers when the reading it
projects from is more than 18 calendar months before the lookup, and the
observation keeps that answer, but it fills nothing. A reading exactly 18
months old still fills. An exact reading, and an estimate between two
readings, are never past the limit.

**Setting an estimate aside.** A save that replaces or clears a mileage the
estimate filled records the set-aside estimate, the figure entered (none
when cleared), who and when as its own disposition on the observation, with
one Case history event. The entered figure reads Custom like any typed
figure.

### Mileage source and the report sentence

The report's mileage sentence follows from where the Case mileage came from;
staff never pick a source.

| Case mileage came from | Case page Mileage source | Report sentence code |
| --- | --- | --- |
| The instruction, a document supplied with it, or a recognised original report | its source tag | `principal` |
| An exact MOT reading from the lookup | Lookup | `online_data` |
| The MOT estimate | "Estimated" | `online_data` |
| Typed by a person | "Custom" | `online_data` |
| Nothing | — | `tbc` |

`online_data` prints "The mileage has been calculated from online data."
The other sentences are in [reports-and-sending](reports-and-sending.md).

## Experian vehicle history check

The Vehicle history text is Case data the report prints verbatim; staff may
type it. **Run Experian check** fills it from Experian.

**Where it is offered.** On the Vehicle history sub-panel, only while the
text is editable and the Case has a registration; otherwise it is absent.
On a host where Experian is not connected the panel says "Experian is not
connected". Staff with casework rights and the Automation Actor may run it.

**What it asks.** The current work's accepted registration only, and only
Experian's condition (write-off) records: no AutoCheck template, no salvage
block and no plate-change block. A registration other than the accepted one
is refused.

**What it writes.** The answer replaces whatever the text held, through the
same save, lease, history and report staleness as a staff edit; staff may
edit it afterwards. When Experian records at least one current write-off of
any category, Pegasus also records that the latest check found a previous total
loss so Valuation opens with Previous total loss pre-selected at −20 % while
no valuation has been saved yet (applied only when staff or Automation save a
valuation; a saved valuation is never changed behind staff's back, and changing
the accepted registration clears that pre-selection).

- Nothing to report: "We confirm having checked this vehicle on the Experian
  database and there is no record of any adverse history."
- Otherwise "According to the Experian database:" and then, each on its own
  line:
  - one MIAFTR entry: "An entry exists on the MIAFTR register: {entry}";
  - several: "There are {n} entries on the MIAFTR register, the most recent
    with a loss dated {dd/MM/yyyy}:" then one line per entry, newest first;
  - each entry: "{Category} - {Theft status} - loss dated {dd/MM/yyyy}.",
    in title case ("Cat S Structural Damage - Not Stolen - …"), an absent
    value left out;
  - a plate change on record (Experian's message 13): "There is a plate
    change on record.";
  - an import from outside the EU (message 20, or import status "NonEU"):
    "The vehicle was imported from outside the EU. It was first registered in
    the UK in {year}; its year of manufacture is {year}.", a year Experian
    does not give left out with its clause;
  - no DVLA registration (message 29): "There is no DVLA registration for
    this vehicle."
- A record's category is its loss type, else its status. Cause, insurer and
  claim number are not used. Experian's guidance text pointing at other
  parts of its answer is never written.
- Only current write-off records count. A record an insurer removed is left
  out, so a vehicle whose only records were removed, with none of the other
  facts, reads as clean.
- Mileage out of sequence, scrapped and exported markers are not reported.

**When it cannot answer.**

- Experian holds no vehicle for the registration (its own 404): the text
  stays and the page shows, as information, "Experian cannot check this
  vehicle: it holds no data for its registration."
- Anything else, including an error, a non-200 answer, an answer with no
  vehicle, or message 100 refusing ConditionRecords: the text stays and the
  page says "The Experian check is unavailable. Contact an administrator or
  report a problem." A refusal of condition records is never read as clean.
- Experian leaves the condition block out for a vehicle with none, so an
  answer without it and without that refusal has no write-off records. Any
  other Experian message, including a refusal of another block, does not
  change the answer.

**Automatic Experian check.** While its Automatic switch on Integrations is
on ([administration](administration.md)), each new Case gets one request at
creation, beside the automatic lookup. It is Run Experian check run by the
system:

- it waits while the registration is not accepted, while anyone holds the
  Case's edit lease, and while the Vehicle history text is not editable
  (a Held Case, for example);
- it is not asked when the text already holds words, so it never replaces
  any, nor for a closed Case;
- it records under an edit lease claimed for that one command and given back
  after it, and the text carries the source tag Automatic;
- a vehicle Experian cannot check, or a check that cannot answer, writes
  nothing and shows no notice;
- Experian is asked once; whatever it answers settles the request. A Case
  created while the switch is off never gets one, and turning the switch off
  settles the requests still waiting. Any later check is Run Experian check.

The history check and CAP each sign in with their own Experian account, and
neither reads the other's. The logins are kept on Integrations
([administration](administration.md)).

## VIN from a valuation or estimate

DVLA and DVSA supply no VIN. Glass's (from the vehicle a valuation saves to
its stock list, and from every Glass's estimate export or calculation sheet
imported, see [estimates](estimates.md)), Cazana and Brego name one; CAP
does not.

- A named VIN fills the work's VIN only where it holds none, whoever would
  have recorded one, and never replaces a VIN on the Case.
- A value that is not a valid 17-character VIN fills nothing.
- The fill is system work: it keeps a person's edit session, and a Save
  prepared before the fill keeps the filled VIN.
- A filled VIN marks a generated report stale, because the report prints
  it.
- A VIN that cannot be read never holds back the valuation's figures.

## Guide valuations

### Sources and Get valuation

The Valuation section has one card per guide source: Glass's, Brego, Super
CAP, CAP and Cazana. Each card holds a guide month, a retail figure and a
trade figure, any of which may be typed by hand or left blank; the Case's
single workspace Save records each changed card. A guide card carries no
mileage: a valuation uses the Case's own accepted mileage. AI market
research is not a guide source and is never typed
([findings-and-settlement](findings-and-settlement.md)).

Glass's, Brego, Cazana and CAP are connected. Super CAP is not. **Get
valuation** in a connected card's head asks that source's provider for the
Case's accepted registration and accepted mileage (in whole miles) for the
card's month (the current London month when the card holds none), and fills
the card's boxes for the Save to record. It is pressed while editing the
Case and needs casework rights, an accepted registration and an accepted
mileage. The Automation Actor has the same act, which records the card
directly.

- A source with no connected provider on the host says so on its card before
  anything is pressed, "{Source} valuation is unavailable. Contact an
  administrator or report a problem.", and offers no Get valuation. Its
  figures may still be typed.
- A Get valuation that answers with a retail figure also chooses its card as
  the basis of the Engineer's Value, as a click on the card would, with no
  prompt. With several presses in flight, the card last pressed or last
  clicked is the one an answer chooses; any other answer only fills its card,
  and an answer with no retail chooses nothing.
- Glass's valuation and Glass's repair estimating are separate systems; the
  valuation source and the estimate import source are never merged.

### Asking once

Each connected source is asked once per Case, guide month, accepted
registration and accepted mileage, whoever presses, so a repeated press
costs nothing.

- A month after the current one counts as the current month's ask, and every
  CAP ask is the current month's.
- Only an answer with figures uses the ask. A source that cannot answer, or
  cannot value the vehicle, may be asked again.
- A corrected accepted registration or mileage allows each source and month
  one more ask.
- Two presses at once ask once: the ask is claimed before the provider is
  called.
- Get valuation stays on the card; a press for an ask already answered asks
  nothing and the card says "{Source} has already been asked for this Case."

### Notices on the card

| When | The card says (information unless marked) |
| --- | --- |
| Any failure not listed below (sign-in, refusal, network, unreadable answer, configuration) | "{Source} valuation is unavailable. Contact an administrator or report a problem." (with Report a problem) |
| The source holds no data for the registration (Glass's unknown plate, a Cazana, Brego or Experian not-found) | "{Source} cannot value this vehicle: it holds no data for its registration." |
| Glass's will not value a vehicle of that age | "Glass's cannot value this vehicle because of its age: Glass's values cars and motorcycles up to 20 years old and light commercial vehicles up to 15." |
| CAP message 108 | "CAP cannot value this vehicle because its mileage is too high." |
| CAP message 109 | "CAP cannot value this vehicle because its mileage is too low." |
| CAP message 107, a void plate, or any answer naming the vehicle without CAP's figures | "CAP cannot value this vehicle." |
| The ask was already answered | "{Source} has already been asked for this Case." |

The information notices carry no Report a problem: nothing is broken. The
host log names each failure by its code and stage.

### Glass's

- Signs in with the Glass's valuation account (one account for the business,
  separate from each Engineer's estimating login).
- Values the registration and mileage for the card's month and answers
  Retail Transacted as retail and Glass's Trade as trade.
- Then saves the vehicle to the account's stock list for that month, as the
  portal does. The figures stand even if the stock save fails; that
  valuation then has no report.
- A plate Glass's cannot find (no vehicle type number) is the "holds no
  data" notice, after one search and no retry.

### Cazana

- Signs in to Cazana Companion with the business's Companion account and
  makes one metered lookup per ask, from which the figures, the VIN and the
  report all come.
- Retail is Cazana's retail; trade is its remarket value.
- Cazana values on a day: a card in the current month is valued today, an
  earlier month on its last day, and a later month today, filling the card
  with the current month.
- A 404 at lookup or read is the "holds no data" notice.

### Brego

- Answers Brego's `retail.high` as retail and `trade.high` as trade, from a
  point-in-time valuation at the accepted mileage.
- Values on a day by the same month rule as Cazana.
- A 404 at lookup or valuation is the "holds no data" notice.
- **Sign-in.** A host reuses its Brego session while it is valid and renews
  it from the stored refresh token. With a password saved for the account,
  Pegasus signs in with it whenever it holds no usable sign-in. An
  Administrator signs the account in on Integrations
  ([administration](administration.md)).
- **Self-repair.** Where the host can read the Brego account's own mailbox,
  a Get valuation that finds the sign-in gone, or meets Brego asking to
  approve the device, signs in again from Brego's e-mail at most once per
  press (concurrent presses wait for one repair), then values. A failed
  repair keeps nothing and is the unavailable notice. Where the mailbox
  cannot be read, nothing is asked of Brego.

### CAP through Experian

- Asked through Experian's vehicle API with the Experian account that holds
  CAP valuations, sending the registration and the accepted mileage in whole
  miles.
- CAP's retail is the card's retail; CAP's clean value is its trade.
- Experian takes no valuation date, so CAP is valued as it stands today. The
  CAP card's Guide month is read-only, with the tooltip "CAP can only do
  valuations for the current day." It holds the current month, or a recorded
  card's own month until a figure is typed or fetched. A changed CAP card is
  recorded for the current month; a CAP card with no figures records
  nothing.
- CAP records figures only: no document is filed and the VIN is not touched.
- A permission refusal (message 100 without 107), an answer naming no
  vehicle, and every other failure are the unavailable notice, logged with
  Experian's message ids.

### Valuation reports

Glass's, Cazana and Brego each file the provider's own PDF report after the
figures have answered, in the Web host's background work, so the press never
waits for it and the Engineer's unsaved edit and version are untouched.

| Source | Report | File name |
| --- | --- | --- |
| Glass's | the stocked vehicle's "Vehicle Valuation Report – Glass's Values Only" | `Glass's valuation {registration} {yyyy-MM}.pdf` |
| Cazana | the Companion Report: Cazana's own report template, filled with the lookup's data and posted as shipped to Cazana's PDF service (no script runs in Pegasus), without private value | `Cazana valuation {registration} {yyyy-MM}.pdf` |
| Brego | the Brego Valuation Report, with broken listing images on its first two pages replaced by Brego's studio images (the unrepaired PDF if those cannot be fetched) | `Brego valuation {registration} {yyyy-MM}.pdf` |

- Each is filed on the Case's Documents as Valuation Evidence, and only when
  it is a PDF whose own text names the Case registration; a report naming
  another registration, or none, is not filed.
- A later report from the same source for the same registration is the next
  version of the same file.
- Filing it marks the Case's current report stale, as any filed document
  does ([documents](documents.md)).
- A report that cannot be fetched or filed leaves the figures standing; the
  Case simply has no report for that valuation.

### Automatic valuations

Each of Glass's, Brego, Cazana and CAP has its own Automatic switch on
Integrations ([administration](administration.md)). While a source's switch
is on, each new Case gets one automatic request of that source at creation,
beside the automatic lookup: one per source per Case, ever.

- The request is Get valuation run by the system for the current work and
  the current month, recorded by that source's own system recorder.
- It waits until the Case's registration and mileage are both accepted, so a
  mileage the lookup fills is the one valued, and while anyone holds the
  Case's edit lease. Waiting requests are read again each minute.
- Its card is recorded as system work: the Case version advances and the
  edit lease is left standing. The report and an empty VIN follow as they do
  for staff.
- It is settled unasked for a closed Case, a work that already holds a card
  of that source, a source that has already answered that month's ask, or a
  source not connected on the host.
- The provider is asked once; whatever it answers settles the request. A
  vehicle it cannot value, or a provider that cannot answer, records nothing
  and shows no notice.
- It never chooses its card as the basis. Any later valuation is Get
  valuation.
- A Case created while a switch is off never gets that source's request, and
  turning a switch off settles that source's requests still waiting.

### Where sources are connected

Production connects all four sources and Experian. The hosted test instance
connects Glass's, Brego and Cazana under its live guide valuation switch and
Experian (history and CAP) under its live Experian switch. Any other host
connects none, so every card shows the unavailable notice and the Vehicle
history panel says Experian is not connected. Each login is read from the
database on every call ([administration](administration.md)).

## Number plate reading (VRM recognition)

Pegasus reads registrations from ordinary vehicle photographs inside its own
process, with vendored, hash-pinned plate detection and reading models. No
image leaves Pegasus and no external service is called. Reading a plate is
not associating a record: what a confident read does to images and Cases is
in [image-intake](image-intake.md).

**Outcomes.** Each read is one of: a suggestion with its candidates and
confidence; no readable result (no plate found, or a plate found but
unreadable, told apart only by a code-level diagnostic); a technical failure;
or the engine unavailable. An empty value is never shown as success.

**Recorded once.** Each outcome is stored against its one retained source
image (engine, version, model hashes, outcome, registration offered and
confidence), separately from confirmed Case data, with any later staff
decision. Re-evaluating the same image (a sibling arriving, a replay) reuses
the stored outcome, so an image is read at most once. Diagnostics never log
image content or raw candidate text.

**Rules for a read.**

- A read that is digits alone (a taxi licence plate, for example) is never a
  registration.
- The automatic bar is a confidence of **0.80**. Below it a read is only a
  suggestion for staff.
- Where one image's accepted reads disagree, the read from the largest plate
  area wins and confidence breaks a tie; otherwise the most confident read.
- A confident read contained in a longer confident read of the same receipt
  or group (`AK24` beside `AK24UYD`) is not a distinct registration.
- Automatic action needs exactly one distinct registration across every
  confident read of the receipt or group.

**Matching a read to a confirmed registration.**

- An exact read matches.
- A read missing exactly one character matches; the confirmed registration
  completes it and is the identity recorded.
- A read one character longer than a standard seven-character registration,
  whose fifth character is a `1`, is retried without it (plate furniture is
  often read as an inserted `1`); a match this way assumes the confirmed
  registration is right.
- A substituted character never matches.
- Among several candidate Cases, exactly one exact match wins; otherwise only
  a lone candidate may complete a near-miss read, and any other ambiguity
  matches nothing. A registration printed on a capture document matches only
  exactly.

**A suggestion decides nothing.** Until confirmed, a suggestion never
creates or identifies a Case, allocates a Case/PO, overwrites a confirmed
registration, selects an export or report image, satisfies a readiness gate
or changes Case workflow. An automated read may suggest a photograph shows
another vehicle, but only staff exclude it, by the Third party tag
([documents](documents.md)).
