# Administration

Administration is where an Administrator runs Pegasus: staff accounts, the
Contacts directory and each Principal's settings, workflow settings,
mailboxes, message templates, the valuation and wording lists, the
integrations' logins and the oversight pages. Only Administrators open it.
What a setting means for casework is owned by the area it feeds; this doc
says what the pages let an Administrator do and see.

## In short

- Every Administration page and post is for the Administrator role only.
- Buttons act on the click; only Delete access, Retire link and Remove rule
  ask first.
- Edits carry the version the page showed, and one made after someone
  else's is refused with a reload; the on/off switches on Integrations and
  Automation & AI are simply written when they change.
- Settings changes are attributed permanent history, read in Action logs;
  unroadworthy wordings are the one exception.
- Management Reports count reports by sending, never by Generate.

## Areas

`/Administration` lists the areas in three groups (addresses under
`/Administration`). There are no separate Principal or Claim Source areas:
both are Contacts.

- **People and access**: Staff accounts & roles (`/Accounts`), Contacts
  (`/Contacts`).
- **Configuration**: Workflow configuration (`/Configuration`), Photo links
  (`/PhotoLinks`), Mail settings (`/Mailboxes`), Templates (`/Templates`),
  Valuation presets (`/ValuationPresets`), Unroadworthy reasons
  (`/UnroadworthyReasons`), Integrations (`/Integrations`).
- **Operations and oversight**: Service health (`/Health`), Mail classifier
  (`/Classifier`), Logs (`/Logs`), Management Reports (`/Reports`), Release
  notes (`/ReleaseNotes`), Problem reports (`/ProblemReports`), Automation &
  AI (`/Automation`).

Photo links is listed, and answers, only while photo capture is on; every
other area is listed in every deployment. `/Administration/AiJobs`
redirects to Automation & AI, keeping the page number asked for.

## How changes behave

- Buttons act on the click with no confirmation, except Delete access
  (staff accounts), Retire link (photo links) and Remove rule (sending
  rules), which ask first. No Administration action asks for a reason.
- Dialogs and inline rows open with their current values and version,
  editable at once. Each change posts the version it showed; one made after
  another Administrator's change is refused without overwriting it and asks
  for a reload. The switches on Integrations and Automation & AI carry no
  version: a Save writes each one only when it differs from the stored
  state.
- A refused form keeps what the Administrator typed (never a password or
  secret) and shows why beside the setting or at the top of its panel.
- Every change is a permanent, attributed history event read in
  [Action logs](#action-logs).
- Lists page at 50 rows with Previous and Next. The pagers are labelled
  "Staff account pages", "Problem report pages" and "Release note pages".

## Staff accounts & roles

Roles, sessions, password reset and deleting access are ruled in
[contacts-and-access](contacts-and-access.md). The page:

- lists every account, 50 a page, under a heading counting all accounts;
- **Create** takes a username and a temporary password the account must
  change at first sign-in;
- each row's **Settings** holds the one role, the sign-off settings
  (Sign-off Engineer, printed name, qualifications, signature image,
  default Sign-off Engineer; any role may carry them, and they grant no
  Administration), Reset password, Force logout, Disable or Enable, and
  Delete access;
- **Reset password** shows the generated temporary password once, on the
  redisplayed page, for the Administrator to pass on;
- an account's Glass's estimating credential has its own dialog: whether
  one is set, its username and last update, with replace and clear. The
  password is never shown back, replacing or clearing it ends the
  account's Glass's sessions, and a disabled or deleted account cannot use
  it ([estimates](estimates.md)).

## Contacts

What a Contact is and its field rules are in
[contacts-and-access](contacts-and-access.md); a Principal's settings and
their effects are in [principals](principals.md).

### The list and Add contact

- One panel per type (Principals, Claim Sources, Repairers), each by name,
  50 at a time with Previous, Page n and Next and no total; paging opens
  that type's own list. A type with nothing to show is absent, and a list
  with nothing at all says "No contacts found." Rows show the contact's
  details (a Principal's current code), the codes of its linked active
  Principals, last Case (the latest Case naming it), state and, where
  WhatsApp is configured, its number of confirmed chats
  ([whatsapp](whatsapp.md#where-it-appears)).
- **Name** searches the list (what it matches is in
  [contacts-and-access](contacts-and-access.md)) and **Type** narrows it to
  one panel. A search applies 300 ms after the last keystroke and a Type
  choice at once; Apply does the same without script.
- **Add contact** asks for the type first (Principal, Claim Source or
  Repairer), then the details: a Principal also takes its code and
  Inspection mode, the other types their linked Principals. **Check
  existing contacts** lists the matches with their types, each with Open to
  the existing Contact; with none the dialog says "No contacts found."

### A Contact's page

The page shows the type read-only and only that type's sections. An active
Principal has the tabs **Contact**, **Report generation**, **Rules**
and **Principal API**, each its own address (`?tab=`) so each works without
script; while photo capture is on, any Contact also has **Photo links**. A
tab's save returns to that tab with its notice; **Save contact** returns to
the Contacts list.

- **Contact** is one form saved by Save contact. Organisation: name, Type
  and Principal code (both read-only; **Replace code** is the only route to
  a new code), Phone, Email, Address, Postcode. Cases, for a Principal:
  Default fee (£), required; Inspection mode (Physical address or Image
  Based Assessment); for Physical address, an optional Default inspection
  location (label, address, postcode); Notes on every Case. Cases, for a
  Claim Source or Repairer: its linked Principals and, for a Claim Source,
  Audit reports (Allow audit reports, Do not produce an audit on Total loss
  or Do not produce an audit report) and Notes on every Case. E-mail, for a Principal: its accepted e-mail
  identities, read-only (with none, "No accepted e-mail route. Instructions
  arrive by upload, Triage or the Principal API."), and **Send from**, one
  of the Outgoing mailboxes that can send, or Not set. Where WhatsApp is
  configured, a separate **WhatsApp** panel beneath it lists the contact's
  chats ([whatsapp](whatsapp.md#where-it-appears)).
- **Report generation**, saved by "Save report settings": "Fee note VAT
  number", hinted "Empty: the standard number." and showing 262 0937 10
  greyed when empty; Audit workflow (Original engineer report or Garage
  authorisation & invoice); "Principal's own invoice" (None or ULA Invoice)
  with Invoice VAT number and Invoice payment terms; Inspection report name
  and Audit report name, each a First send and a Re-send box, and the Audit
  an Initial box after Re-send, each showing its standard name greyed when
  empty, with `{REG}`, `{CASE REF}` and `{OUTCOME}` buttons inserting at the
  cursor of the box last used; and
  Report carries vehicle images. Effects:
  [principals](principals.md), [reports-and-sending](reports-and-sending.md).
- **Principal API** shows the submission endpoint and the credential's
  state, with Generate API key (first issue) or Reset API key, and Pause,
  Resume and Revoke as the state allows, each on the click; the secret is
  shown once ([principal-api](principal-api.md)).
- **Photo links** holds the contact's standing link (address, QR code, Copy,
  Pause or Resume, Replace link, Retire link), its saved addresses and its
  link defaults ([photo-capture](photo-capture.md)).

### Rules

The tab holds, in order, what the Principal needs before Review, its rules
for a Case, and its sending rules. What the first two mean is in
[principals](principals.md#workflow).

- **Required before Review** lists each requirement with the office's
  standard beside the Principal's choice, Follow setting by default.
  Instructions and Images offer Required and Not required; each
  instruction item offers Not required; the Inspection date and In hire
  offer Required. Not requiring Images shows that Generate report still
  needs its Overview image. Save saves the section.
- **Rules for a Case** lists the numbered rules as When or If sentences,
  with Move up, Move down, On or Off and Edit; each saves at once. **Add
  rule** opens the rule dialog: **When or If**, then **Only if** groups
  joined by or, each condition a fact, "is" or "is not" and its values,
  then **Then**, one or more actions in order. A refused save keeps the
  dialog open with its refusal and the typed values; the dialog works
  without script, as the sending rules' does. An action this release
  does not carry out is not offered.

### Sending rules

The sending rules edit a Principal's report sending rules; what each fact
and action means at send is in [reports-and-sending](reports-and-sending.md).

- **Add rule** starts a rule. **On every Case** lists the actions every send
  takes, with Edit. **Rules** lists the numbered rules as If and Then
  sentences, with Move up, Move down and Edit; moving saves at once.
- There is no tab-wide Save: each dialog saves its own rule, and a refused
  save keeps the dialog open with its refusal and the typed values. Each
  dialog is an address of the tab and each Add in it a form post, so the
  builder works without script.
- The rule dialog has **If** and **Then**. If is groups joined by or (Or
  starts a group), each group conditions joined by and (And adds one). A
  condition is a fact (Claim Source, Repairer, Outcome, Case type, Sender,
  Reference prefix, Previous job or In hire), "is" or "is not", and its
  values; In hire's are Yes, No and Not told.
  Claim Source and Repairer list contacts under "Linked to {Principal}"
  then "Other contacts"; Sender and Reference prefix take text, "Separate
  several with commas."; a non-letter prefix is refused with "A reference
  prefix is letters only."
- Then is one or more actions (Add action): Send to, Send to only, Reply
  all, Cc, Never cc, Attach, Do not attach, Hold, Stop and Add a Case task.
  Hold is hinted "Send stays off until staff tick this as done." and Stop
  "Send is refused; staff may override with a reason." Add a Case task
  suggests "Send the figures to the garage." and "Check the report's
  estimate against the Connexus Repair Rate Card." and takes any text. No
  text has a length limit.
- **Remove rule** asks first, showing the rule. The On every Case dialog is
  the Then part alone.

## Workflow configuration

One panel per concern, each with its own Save. A Save posts only its
panel's settings, under the version the page showed, and keeps the others
as stored; a save made after another Administrator's is refused ("Workflow
settings changed. Reload the page before trying again.").

| Panel | Settings | Owner of the rule |
| --- | --- | --- |
| Required before Review | Whether instructions and images are required before Review | [cases](cases.md) |
| Case/PO | **Add -p to new Case/PO**, on by default | [cases](cases.md) |
| Chasing and due targets | Chase interval, 1 to 365 days (default 7); due targets, 0 to 365 days: Unidentified (0, due by the midnight after receipt), Triage (1), Held decision (7), Review (1), AI draft (1) | [cases](cases.md), [work-centre](work-centre.md) |
| WhatsApp (only where WhatsApp is configured) | WhatsApp retention, 1 to 14 days (default 14): how long messages not linked to a Case are kept | [whatsapp](whatsapp.md) |
| Labour-rate cards | The hourly rate of the two fixed cards, Standard and Prestige/Aluminium | [estimates](estimates.md) |

- Days are whole calendar days. A missing or out-of-range value is refused
  with the setting's range ("Chase interval must be between 1 and 365
  days.") and nothing is saved.
- The Case/PO switch is written only when it changes, so an unchanged save
  writes no history.
- The cards' one Save saves whichever card changed, each under its own
  version. A rate runs from 0 to 999999 with at most two decimal places. A
  change never alters a rate a repair spec recorded.

## Photo links

What the links do is in [photo-capture](photo-capture.md).

- **Website link**, the one website link for private customers: created at
  the address the Administrator types; Save for its defaults (Links last,
  Live camera only, Full-size originals); Pause or Resume; Replace link (a
  new Website address); Retire link, which asks first and ends it for good.
- **Send a photo link**: the mode Send starts on (Guided or Quick), whether
  Live camera only and Full-size originals start on, which of the 3, 7 and
  14 day lifetimes it offers (**Lifetimes offered**) and the one it starts
  on (**Link lasts**). Offering none is refused with "Offer at least one
  lifetime.", and starting on one not offered with "The lifetime links
  start on must be one of those offered." Extend and a contact's link
  defaults keep all three.

## Mail settings

Mail settings manages the approved mailbox allowlist; what it means is in
[mailbox](mailbox.md).

- Each approved mailbox shows what it is **Used for** (Receiving, Sending,
  both, or None) and its last check. **Add mailbox** and **Settings** take
  the address and the two boxes, **Receiving** and **Sending**; either, both
  or neither may be ticked. Settings also shows activation, last success,
  freshness, last error and subscription. A saved address cannot be changed,
  and there is no remove.
- Adding a mailbox, and saving one that has not been activated, first checks
  the address exists in the mail system and Pegasus can read its Inbox,
  refusing with "The address could not be found in the mail system." or
  "Pegasus could not verify read access to this mailbox. The change was not
  saved."
- Last error shows the failure in words where words exist for it, otherwise
  the failure code made readable.

## Templates

**Templates** holds the bodies of the staff messages an Administrator may
change: each row shows the name, who last changed it and when (**Built-in
wording** until first saved) and **Edit**. The saved notice reads
"Template saved." and Action logs name the area "Template".

| Template | Placeholders |
| --- | --- |
| Triage outcome reply ([cases](cases.md)) | `{registration}`, `{roadworthiness}`, `{repair outcome}`, `{reason}` |
| Case report delivery ([reports-and-sending](reports-and-sending.md)) | `{case reference}`, `{registration}`, `{outcome}`, `{principal name}`, `{superseded report date}`, `{greeting}` |
| Case chaser ([reports-and-sending](reports-and-sending.md)) | `{registration}`, `{outstanding material}`, `{principal name}`, `{claimant}` |
| Photo link, the e-mail, and Photo link (text), the text message ([photo-capture](photo-capture.md)) | `{registration}`, `{claimant}`, `{photo link}`, `{link expiry}`, `{principal name}` |
| Case rejection, offered by Close case ([cases](cases.md)) | `{greeting}`, `{registration}`, `{claimant}`, `{case reference}`, `{principal name}`, `{reason}` |

- Edit opens the body (up to 5000 characters) with placeholder buttons that
  insert at the cursor. Save acts on the click with the version shown; a
  stale save is refused. A blank body is refused, and so is one naming
  another placeholder ("{name} is not a placeholder for this template.").
- `{greeting}` is "morning" before noon in London, else "afternoon".
  `{reason}` in the Case rejection is the reason typed in the Close case
  dialog. The Case chaser has no Case/PO placeholder: the reference means
  nothing to the party chased.
- A placeholder with no value renders nothing, and a line whose placeholders
  are all empty is left out. The subject is never templated. Staff can edit
  the rendered text before sending.
- An unsaved template uses its built-in body
  ([EmailTemplates.cs](../../src/Pegasus.Core/Operations/EmailTemplates.cs)),
  and a new built-in body never changes a saved template. The Case
  rejection's built-in body reads, line by line: "Good {greeting}," /
  "Unfortunately we are unable to accept this instruction for
  {registration}." / "Reason: {reason}" / "Kind Regards".

## Valuation presets

The valuation additions an Engineer may select on a Case
([findings-and-settlement](findings-and-settlement.md)).

- A compact add row and every row editable in place: label (up to 200
  characters), amount and Enabled; no dialog. Refusals: "Enter a label.",
  "Enter an amount from £0.00 to £999,999.00." and "That label is already
  assigned to a valuation preset."
- Save and Remove carry the row's version; a stale change is refused.
- **Remove** is soft: the preset leaves the list and new selection and frees
  its label. A valuation recorded against it keeps its own label and amount.

## Unroadworthy reasons

The one bank of wordings every Case offers for an unroadworthy reason
([findings-and-settlement](findings-and-settlement.md)). The seven standard
wordings are ordinary rows.

- A compact add row and every wording editable in place, with no dialog.
- A saved wording is single-spaced, with no closing full stop and a
  lower-case first letter, at most 300 characters ("Enter a wording of up
  to 300 characters."). One the bank already offers, ignoring capitals, is
  refused ("The bank already offers that wording.").
- Save and Remove carry the wording the row showed; a wording changed by
  someone else meanwhile is refused with "The wording changed after this
  page was loaded. Reload it and try again."
- **Remove** deletes the wording. Rewording or removing never reaches a
  reason already recorded on a Case. Add, Save and Remove write no Action
  log entry.
- The page's words are "Wordings", "Wording", "No unroadworthy reason
  wordings are recorded.", "The wording was added.", "The wording was
  saved." and "The wording was removed."

## Integrations

One table of five integrations, in this order: Glass's valuation, Brego,
Cazana, Experian vehicle history and Experian CAP. No other outside service
has a row, and all five show in every deployment because the logins are
stored whatever the host composes. What each does is in
[vehicle-checks-and-valuations](vehicle-checks-and-valuations.md).

- Columns: "Integration", Account (the account's name, Not set, or "The
  stored login cannot be read. Save it again." when its key ring is gone),
  Updated, "Automatic" and Settings.
- The switches are Automatic Glass's valuation, Automatic Brego valuation,
  Automatic Cazana valuation, Automatic Experian check and Automatic CAP
  valuation. While one is on, its request is made when a Case is created.
  Glass's starts on; the other four start off. One Save ("Save automatic
  requests") writes only the switches that changed, each as attributed
  history.
- Where `WhatsApp:BridgeToken` is configured, a **WhatsApp** panel stands
  below the table with the reader's state chip and an **Open WhatsApp** link
  opening `/WhatsApp` ([whatsapp](whatsapp.md)). Where WhatsApp is not
  configured, the panel is absent and nothing is read for it.

### Logins

Each row's **Settings** dialog replaces that integration's login, which
belongs to Collision Engineers, not to a member of staff.

| Login | Fields |
| --- | --- |
| Glass's valuation | Username, Password |
| Brego | E-mail, Password (optional) |
| Cazana | E-mail, Password |
| Experian vehicle history, Experian CAP | Client identifier, Client secret, Username, Password |

- Every field is required except Brego's password. Fields are only
  replaced: no stored value is shown back, nor a password or secret typed
  into a refused form; only the account's username or e-mail and the last
  replacement time are shown.
- A save made after another Administrator's is refused ("The change was
  not accepted."). A dialog opens by itself only for its own refused save
  or a Brego sign-in waiting for its code; any other outcome is a notice.
- Logins are kept encrypted in the database, Brego's stored sign-in with
  them; each replacement is a history event naming the login, never a
  value. Replacing Brego's login clears its stored sign-in and any sign-in
  waiting for a code.

### Brego sign-in

Brego's dialog has a **Sign-in** section once the account's e-mail is saved
and where the host carries the Brego sign-in. The stored sign-in is what
Get valuation uses
([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)).

- Saving with a password signs in with it at once (a refusal is stated; the
  login stays saved).
- Where the host can read the account's own mailbox, saving without a
  password, or **Refresh login**, signs in from Brego's e-mail in one press:
  the saved password signs in, or else Brego is asked for a sign-in link
  that is read from the mailbox, and a six-digit code Brego e-mails to
  approve the device is read the same way. It fails with "Brego's e-mail
  did not arrive. Try again." or "Brego's e-mail could not be read. Try
  again." Where the host cannot read the mailbox, Refresh login is not
  offered and nothing is asked of Brego.
- The fallback: **Send sign-in link** has Brego e-mail a link; the pasted
  **Sign-in link** with **Link account** signs in. When Brego asks for a
  code that was not read from the mailbox, a **Code** box and **Confirm
  code** show while the sign-in waits. Each step is its own form; the link,
  code and password are never shown back.
- Pegasus reads only Brego's sign-in messages that pass DMARC, from the
  account's own mailbox, and nothing there is marked, moved or taken into
  intake. It is not an approved mailbox ([mailbox](mailbox.md)).

## Service health

One table (Service, State, Last recorded, Dependency) of what the system
has already recorded. It probes nothing; a service with no recorded source
has no row.

- Rows, in order: each approved mailbox's Inbox poll and Sent evidence poll
  (Microsoft Graph); Receiving dispatch (Worker); External work, one row per
  retryable failed item named by its kind, or one row for the queue when
  nothing has failed (Box or Worker); AI jobs; Automation clients; and,
  only where WhatsApp is configured, WhatsApp (the office PC's reader).
- State reads **Working**, **Needs attention** or **No recorded activity**.
  A failed poll shows its reason; a completed poll older than the Inbox's
  stale threshold ([mailbox](mailbox.md)) needs attention; Send to AI
  switched off reads No recorded activity; a failed AI job needs attention.
- WhatsApp reads **Working** while the reader's last report is under five
  minutes old and it reports no fault, **Needs attention** when it is older
  or WhatsApp is closed on the office PC, or when the reader reports records
  it could not decrypt or decode (its reason shows), and **No recorded
  activity** until it has reported. The row never raises an alert.
- If any read fails, the page shows its unavailable notice instead of the
  table, never an empty or partial table, answers 200 and logs a Warning.

## Mail classifier

The runs the mail classifier records of itself ([automation](automation.md)).
The page is "Mail classifier", with the sections "Health" and "Runs"; its
other words are the classifier-runs labels in the code.

- Production shows its own runs. The hosted test instance shows its own
  and, where given the read, production's (read when the page opens, never
  kept), each marked Live or Test, with an Environment filter. Without the
  read, one sentence says why: not switched on, no access, or not readable
  just now.
- **Health**, per environment: the last run's time and outcome, runs in the
  last 24 hours, failed in a row, and cost today and this month in London.
  When the newest finished run found the mail list hiding e-mails Pegasus
  counts as awaiting a decision, a warning says how many, over how many
  runs.
- **Runs**: runs started in a period of London dates (the last 7 days
  unless chosen, up to 31), newest first with the Started header turning
  the order, 50 a page, filtered by From, To, Outcome and Runs (All runs,
  Runs that acted); a dry run is marked. A run with no close reads Running
  for 15 minutes, then Did not finish.
- **Open** shows a run's facts, the classifier's summary and per e-mail
  what the run did (or would have done, in a dry run), the type, the Case,
  its reason and Pegasus's refusal. A run of this deployment also opens
  Action logs at the Automation Actor's calls during the run.
- With no run recorded the page shows only "No classifier runs are recorded
  yet."

## Logs

Two tabs: Action logs (who did what) and Intake log (what happened to each
received file).

### Action logs

The one view over permanent history and the security log.

- Filters: search text, Area, Actor, Actor type (Staff, AI, Pegasus),
  Result, From and To. The period defaults to the last 31 days and runs to
  366; an invalid one shows "Choose a valid date range." Newest first, with
  a toggle. From, To and Time use London office time in whole minutes.
- Actors are named: staff by username, with a connector's calls in the area
  **Connector** and Pegasus Desktop's in **Pegasus Desktop**, a deleted account
  as **Former staff**, the Automation client as AI with its registered name,
  Worker work as **Pegasus**. A security row recorded without an actor
  shows its event type, never a guessed user. An AI job row links to the
  Case or Unidentified item it acted on.
- When a report send, with any fee note it carries, is observed in Sent
  Items, its Case gets one
  management event (the documents it carried, how many reports, distinct
  recipients, credited to the sender), read only here. A send that fails,
  is cancelled or stays unknown records none.

### Intake log

One row per received file: received, source, item (opening the original),
outcome and reason, what it became, attempts; the head counts Failed files
and Oldest file waiting. Filters: search, outcome, source, Principal, From
and To (To before From shows "Choose a valid date range."); 50 a page. A
row opens the retained original, Open message where it came by e-mail, the
processing evidence and the actions that apply ([intake](intake.md)).

- The actions are **Re-evaluate with current policy**, **Retry OCR** and
  **Retry allocation**, each needing a reason ("Give a reason for this
  action.") of up to 500 characters ("The reason must be 500 characters or
  fewer.").
- Each refusal has its own sentence, and the store's message reads the
  same: "This file is already being re-evaluated.", "OCR can be retried
  only after a failed attempt.", "This file was never evaluated, so there is
  nothing to re-evaluate.", "This file has already become a Case and can no
  longer be changed here.", "This file's Unidentified item is closed and can
  no longer be changed here.", and for a retained file that does not match
  what Pegasus received, the existing "The retained file did not match what
  was received" sentence.

## Management Reports

One period bar governs every report: **Period** (This month, Last month,
This quarter, Last 12 months or Custom, in whole London months), From, To
and Apply; typing a date makes it Custom. A period that ends before it
starts, or runs over a year, shows "Choose a valid date range." and draws no
report, only the Case list tab. The tabs **Engineers**, **Principals**,
**Queues** and **Case list** are each an address (`?tab=`) that keeps the
period and every choice; each reads only its own reports, each report has
**Download CSV**, and **Download workbook** gives every report at once.

### Counting

Reports are counted by sending, never by Generate; Reports sent and Re-send
are defined in the [glossary](../../CONTEXT.md), and the Work Centre counts
the same way ([work-centre](work-centre.md)).

- A report is one work's report: an Inspection report, or the Audit report
  of a standalone Audit or of an Inspection + Audit Case, which has two.
- A report counts once in Reports sent, at the first Pegasus report e-mail
  that carried it, seen in Sent Items; one e-mail carrying both is a send of
  each. Each later send is a Re-send. Generating again changes nothing.
- An [initial report](reports-and-sending.md#the-initial-report)'s send is
  counted nowhere: not in Reports sent, Re-sends, fees, outcomes, sender
  credit or turnaround. The real report after it counts as a first send.
- A report's agreed fee and outcome are those frozen in the report its first
  send carried, in that send's period. A frozen fee that cannot be read
  fails the read, never giving a guessed figure.

### The reports

- **Engineer activity** (Engineers): queries per person (a dispute or
  amendment request is a query), credited to the Case's assigned Engineer;
  reports sent, split Inspection and Audit; re-sends; each send credited to
  its sender. Turnaround runs from the instruction's receipt to each first send; for
  Audit work it runs from when that work began (Create audit, on an
  Inspection + Audit Case).
  Automation's sends are their own row. **Person** narrows this report, its
  CSV and its workbook sheet only.
- **Reports by Principal** and **By month** (Principals): reports sent,
  re-sends and agreed fees per Principal, and per Principal and London
  month for invoicing; a Principal with no send is left out. **Work** (All,
  Inspection, Audit) picks the figures shown; the CSVs and workbook keep
  every total with its Inspection and Audit columns.
- **Outcomes** (Principals): reports sent by the outcome each carried
  (Repairable, Total loss, Cash in lieu, Contract repair), adding up to
  Reports sent, and the Audit reports that Agrees or Differs with the report
  they review. **Turnaround**: each Principal's average time to first send.
- **Queues**: now, whatever the period: Cases held and open Triages per
  Principal with the oldest of each, and open Unidentified items with the
  oldest; with none, "Nothing is currently held."
- Engineer activity and Reports by Principal sort by column (names A to Z,
  counts largest first, a second click reverses) and show each total's
  "Previous period" figure; only those two read the period before. Choices
  survive every link, and a CSV follows the page's order and headings.
- A report whose read fails or returns invalid data shows unavailable,
  never a false zero, and refuses its CSV; the workbook needs every one.

### Case list

One row per report, open or closed, as a CSV or a one-sheet workbook.

- Filtered by the Case's received date (from and to) or **All time**; half
  a period is refused. Triage Cases are left out unless **Include Triage
  Cases** is ticked. Columns are ticked in groups (Case, Outcomes,
  Engineers, Claim and vehicle, Money, Parties and activity), Case ticked by
  default, and come out in the list's own order. No column or an unknown
  one is refused; a failed read refuses the download.
- An Inspection + Audit Case has two rows, Inspection then Audit, named by
  **Report**; the Audit's row is listed before Create audit, its report
  cells blank. The Case's own facts (Case/PO, Principal, Case type,
  Received date, Stage, Assigned engineer) are on each row; **Audit
  reference** is on the Audit row only; each report's measures and claim,
  vehicle and party details are its own. Case-wide counts read N/A on an
  Inspection + Audit Case's Audit row, so a total counts each Case once.
- **N/A** means the column does not apply; blank means nothing is recorded
  yet. **Original firm** and **Original outcome** are the reviewed
  report's (on an Inspection + Audit Case, Collision Engineers Ltd and the
  Inspection's); **Audit agrees with original** reads Agrees or Differs.
- **Outcome** is the work's outcome now; a salvage category of N/A reads
  **Not categorised**; **Agreed fee** is the first send's, blank until sent;
  **Repair cost** and **Sign-off engineer** are the latest confirmed
  report's (or the signatory the Case would use now); **Report sent by**
  made the first send. Queries count as Engineer activity counts them.

**Presets** are named column sets all Administrators share: Use preset
(ticks still changeable for one download), Save as new preset, Save preset
(replaces name and columns) and Remove preset, each on the click with the
version shown. A preset needs a unique name of up to 100 characters and at
least one column; a removed preset frees its name. A column a preset holds
that the list lacks is not ticked.

## Release notes

- Every note, 50 a page, newest change first, with its status (Draft or
  Published), version and publisher.
- **New release note** takes a title (1 to 120 characters, one line) and a
  body (1 to 8000). **Save draft** keeps it editable; **Publish** freezes
  it, stamping the running build's version and source SHA, and it opens
  read-only after. A stale save is refused.
- Only a signed-in Administrator saves or publishes; the Automation Actor
  cannot.
- The body shows as typed: blank lines separate paragraphs, lines starting
  `- ` form a list. The newest published note opens once for each person as
  What's new until they press Got it.

## Problem reports

Any member of staff can Report a problem from the shell or the error page.
The report is stored first, then raised as an issue in the Pegasus GitHub
repository.

- It keeps the person's words (1 to 4000 characters) and a bounded
  snapshot: build version and SHA, time, route, trace id, name and role,
  the Case on screen, their last 20 actions from the past 7 days, browser
  details, the last 10 script errors, and the server exception when sent
  from the error page. Never documents, images or mail bodies.
- The page lists every report, 50 a page, newest first: when, who, the page
  (the route's first segment), the Case, the words, the status and an Issue
  column linking the issue. Statuses are **Sent**, **Not sent** with its
  reason, and **Delivery unknown**. No report is raised twice.
- **Retry** raises a Not sent report again. A failed Retry says "The report
  was kept but could not be sent.", "Delivery unknown. An Administrator must
  check GitHub for the report ID before retrying." or "The report status
  changed. Reload and check it again." A Retry on a removed report, with a
  bad form key or while another Retry is sending says nothing and the page
  re-renders.
- A Delivery unknown row shows the report id. After searching GitHub, the
  Administrator enters the **Matching issue number** and presses Confirm
  issue (it becomes Sent), or presses Confirm no issue (it becomes Not sent
  with "No issue was created; confirmed by an administrator." and can be
  retried).

## Automation & AI

One page in every deployment; the behaviour is in
[automation](automation.md).

- The **AI jobs** list is always on it, with active and failed counts and a
  Stop per job.
- Where the Automation client is composed, the **Automation** panel shows
  its state (Enabled or Stopped), the registered client, its client
  identifier and its granted scopes in words (Cases, Received files,
  Documents, Assessment, Mail, AI jobs, "Sending", "Glass's"), each key as a hover
  title. Elsewhere the page says "This deployment does not have Automation
  or AI configuration available."
- **Stop automation** and **Start automation** act on the click; Stop refuses
  the Automation Actor and every connector, and releases every lease Automation
  holds. Switch, release and history commit
  together, so a failure changes nothing ("The change was not accepted.").
- Where the Automation client is composed, **AI settings** holds the Send
  to AI switch, saved by "Save AI settings" and written only when it
  changes ([automation](automation.md)).
