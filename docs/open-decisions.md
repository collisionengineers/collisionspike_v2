# Open decisions

Product or technical choices still waiting for the operator. Each names its
owner, what it affects and the decision needed. An item leaves this page
once its answer is written into the doc that owns it.

## Photo capture: a custom capture domain

- **Owner**: the operator.
- **Affects**: `PhotoCapture:PublicOrigin`
  ([configuration](engineering/configuration.md)) and the links
  [photo capture](product/photo-capture.md) prints.
- **Decision needed**: whether photo links move to a Collision Engineers
  domain. Links carry the Pegasus hostname until then. Links already sent
  keep the hostname they were sent with until they expire.

## Mail classifier: how long its runs are kept

- **Owner**: the operator.
- **Affects**: the classifier's run record and the Mail classifier page
  ([administration](product/administration.md)), the `ClassifierRuns` and
  `ClassifierRunItems` tables, and the live classifier's `runs` table that
  the hosted test instance reads.
- **Decision needed**: whether runs are deleted after a period, and which.
  The proposal was 90 days. Nothing deletes a log-like row today: the only
  age purge is the staff notifications' 30 days, an hourly step on the
  Worker's one-minute sweep, which a run purge would join, with a Worker
  delete grant on the two tables. Until this is decided, runs are kept; at
  one run every 15 minutes the database gains about 96 runs a day.

## Returning completed Cases to a Principal by API: what PCH needs

- **Owner**: the operator, with PCH.
- **Affects**: the return of completed Cases and rejections to a Principal
  by API, an extension of the [Principal API](product/principal-api.md) that
  is not built. What is already decided is stated there.
- **Decision needed**, each "to clarify with PCH" in the operator's words:
  - whether the return also covers PCH Cases instructed by e-mail,
    correlated on the claim number;
  - how Pegasus holds PCH's own reference to quote back: an optional
    `returnReference` member in the submission, or the `Idempotency-Key`
    kept;
  - whether a supplementary or revised report is sent again as a new
    completed result with a higher sequence carrying the whole result (the
    recommended option, which the operator likely agrees with), or only the
    first report is returned.

  Push or pull, and PCH's schemas for a completed result and a rejection,
  are also still to come from PCH.

## Contacts: four details of the directory as the audit left it

- **Owner**: the operator.
- **Affects**: the directory rows and Principal settings
  ([principals](product/principals.md),
  [contacts and access](product/contacts-and-access.md)).
- **Decision needed**: each is built and can be changed on the record's own
  page.
  - The sentence QCL's rule shows when it holds a Hackney Solutions job:
    "Hackney hasn't said whether the vehicle is in hire, so the TL threshold
    (74% in hire / 79% not in hire) can't be confirmed. Get it from Hackney,
    with the inspection location, before sending." Keep it or give another.
  - Eighteen Principals have a default fee of £180: sixteen because their
    own fee notes read £180 (ABRAHAMS, AMS, AVI, BC, BLACK, DFD, KBS, MP,
    OAK, QCL, QDOS, RJS, SWAN, TEN, WLS, YML), PW, which was added at £180,
    and RC, which the fee list did not name. Six have their own figure (CW
    £80; ALS and AX £100; ROZZII £125; NORTHONE and TA £200) and the rest
    are at £150. Confirm, or name the ones that are wrong.
  - STALLION's task after a report is sent carries its note's own words
    ("Via Whatsapp - fee is paid prior to report writing"). Keep them or
    reword.
  - The Principal SWADE is inactive, and so is the contact record that
    belongs to it; the Claim Source "Swade Solutions Ltd" linked to FRZ is
    active. Confirm, or keep the Principal's contact record active.

## Mail: which registrations a subject is read for

- **Owner**: the operator.
- **Affects**: which Case a follow-up joins
  ([intake](product/intake.md)).
- **Decision needed**: a subject is read for dated plates only (current,
  prefix and suffix styles), a subject naming two or more registrations
  names none, and a space is read only inside a current-style plate. The
  instruction's own registration comes first, then the subject's, then a
  plate read from the photographs. Whether dateless plates such as
  `AB 1234` should be read in a subject too.

## Intake: a Principal named for a sender who belongs to several

- **Owner**: the operator.
- **Affects**: the Automation's `accept` and the reason staff read on the
  e-mail it leaves in No Case Found ([intake](product/intake.md)).
- **Decision needed**: the three refusal sentences and the reason were
  drafted without a ruling on their words. Accident Specialists' own work is
  recognised only by the words "private report" or "private reports" in the
  e-mail's own text; whether their claim form is also a sign of it, and
  whether the subject line should be read for the words. Sixways' own work
  is left to the classifier's judgement and is not checked.

## Image Intake: a corrected registration keeps the Image reference

- **Owner**: the operator.
- **Affects**: Image Intake records and their Box folders
  ([image intake](product/image-intake.md)).
- **Decision needed**: a correction keeps the Image reference and the folder
  name the record was registered under and shows the corrected registration
  beside it; it asks for no reason and is offered only while the record is
  Awaiting instruction. Whether a correction should give the record a new
  reference instead.

## Held Cases: Files stay usable

- **Owner**: the operator.
- **Affects**: the Case page on a Held Case
  ([case workspace](product/case-workspace.md)).
- **Decision needed**: on a Held Case the fields are read-only, and Files
  (documents, tags and the In report tick) and scheduled chases still work;
  cropping, rotating and reordering images and the DVLA/MOT lookup do not.
  Whether Held should freeze Files as well.

## Storage: a new Case's folder that Box refuses

- **Owner**: the operator.
- **Affects**: the first filing of a new Case
  ([documents](product/documents.md)).
- **Decision needed**: a first filing that fails is retried only by the
  Automation's `retry_custody`; no page offers a retry. Whether Pegasus
  should retry it by itself with a growing delay and show the failure, or
  stay as it is with an alert.

## WhatsApp: rules built without a ruling

- **Owner**: the operator.
- **Affects**: everything in [WhatsApp](product/whatsapp.md). None of it is
  reachable until the reader's token is set.
- **Decision needed**: confirm or change each.
  - Which numbers are Collision Engineers' own (`WhatsApp:OwnNumbers`).
  - Only Administrators confirm, dismiss or end a chat's link to a contact,
    and a chat is confirmed to at most one contact of each type.
  - How a link is suggested: a phone number, shared group members, then the
    chat's name; a phone that matches two contacts suggests both and a name
    two contacts share suggests neither.
  - A message is linked to a Case by itself only when its signals (a quoted
    message, a message of the same album or from the same sender within 75
    seconds, a Case or claim reference, one registration) leave exactly one
    Case; a registration two Cases share waits for staff, and the chat's
    contact does not narrow it. Whether a neighbour should count only within
    an album.
  - Every message with no Case link in any state, and that no Image Intake
    item was made from, is deleted after the retention days, whether or not
    its chat is linked to a contact; a message deleted on the office PC for
    that PC alone is kept in Pegasus until then.
  - The words Administration shows for the reader's health and settings.
  - Whether the audit's well-evidenced chat attributions start as confirmed
    links in production or all start as suggestions.
  - Image bursts: a gap of 75 seconds, 90 seconds of quiet before a burst
    settles, at most 20 images, received JPEG and PNG only; a file not yet
    sent is waited for up to an hour from the message's time when the
    office PC holds it, and never less than five minutes from when Pegasus
    kept the message, and a file that comes after its burst settled goes
    as a submission of its own; a burst whose messages share exactly one
    linked Case is filed on it without reading a plate; the two Intake log
    reasons.
  - Work from a message: a file is filed to the Case once, as an image only
    when JPEG or PNG and otherwise as an Other document, shown as uploaded
    by the member of staff; one chase and one query are kept on a message's
    link.
  - A chat's contact filling a Case's empty Claim Source or Repairer: any
    linked message counts, whoever linked it; two contacts of one type leave
    the party empty; empty means no record, no name and not cleared by
    staff; the source reads "WhatsApp chat contact".
  - The reads: that a message standing linked to a Case asks for its own
    file from any chat, whoever made the link; that only an Administrator
    sets a chat's file collection; what Needs Case, Unread (a chat marked
    unread on WhatsApp counts) and the contact filter count; that the chat
    search also matches a registration recorded on a message, the name of
    a suggested or confirmed contact and, with a text of digits, any part
    of a phone number; and that a revoked message's file, or the small
    JPEG it carries, can no longer be opened.
  - Case linking tries up to 50 newly kept messages a minute before the
    older ones, looking three minutes back from its last run.
  - Where WhatsApp is reached: Administrators from Administration ›
    Integrations; other staff only from a Case's Open in WhatsApp link.
    Whether other staff need their own way in, or should not reach the
    page at all.
  - The Category filter offers one Business entry, which lists the chats
    the audit called Business together with those it gave no category.
  - A contact's own page: Link a chat offers at most 15 chats and leaves
    out those the audit called Private or CE internal; an inactive contact
    is offered neither Confirm nor Link a chat.
  - The thread: one sender's messages no more than ten minutes apart on a
    day share one heading; the office's own WhatsApp account reads
    "Collision Engineers" and a colleague writing from their own number
    keeps their name; a message of a type Pegasus does not show carries a
    fallback label.
  - What is kept from the office PC beyond the text: a message's small
    JPEG of at most 16 KiB, a place's words to 500 characters and its
    coordinates only as a pair on the globe, a poll's and an event's name
    to 300 characters.
  - Marking a message as needing no Case or as a job from before Pegasus,
    and that marking does not change how long it is kept.
  - The Automation's WhatsApp scope: its consent sentence, and that linking,
    filing, chasing and opening a query need that scope alone.
  - The words of the WhatsApp page, the Case's WhatsApp tab, the WhatsApp
    panel on Administration › Integrations and the WhatsApp panel on a
    contact's page.

## Cases: the In hire fact and QCL's Hackney rule

- **Owner**: the operator.
- **Affects**: the In hire fact ([case workspace](product/case-workspace.md))
  and the sending-rule condition that reads it
  ([reports and sending](product/reports-and-sending.md)).
- **Decision needed**: whether a Case nobody has set reads Not told with
  nothing stored, as built; where the field sits and its words; and whether
  QCL's hold on every Hackney job gives way to the three rules that read the
  fact (in hire, not in hire, not told).

## Claim Sources: the Audit reports setting

- **Owner**: the operator.
- **Affects**: Create audit ([cases](product/cases.md#create-audit)) and the
  setting on a Claim Source's Contact
  ([contacts and access](product/contacts-and-access.md)).
- **Decision needed**: the setting's three choices and the line "Audit not
  produced — {Claim Source} rule (…)"; whether a standalone Audit is limited
  too (it is not); and that Total loss means the recorded outcome Total loss
  only.

## Intake: the Principals given a route from their own instructions

- **Owner**: the operator.
- **Affects**: the routes and readers in
  [principals](product/principals.md).
- **Decision needed**:
  - Countrywide: whether "arrange a physical inspection", "arrange a
    desktop inspection" and "prepare a desktop report" are each an
    Inspection.
  - Savas & Savage: whether an Inspection Request Sheet is always an
    Inspection, and whose name its "Client or Third Party" cell is.
  - Parkers: what work a "Desktop Report" is.
  - Rees Clayton: whether the client's address is the inspection address.
  - Parkers and Rees Clayton, each created where a database holds neither
    its code nor its name: the record the migration creates (name, Physical
    address, the standard fee, the default sending rules, the original
    engineer's report workflow, no invoice and no contact details).
  - Turnamms, Midas and Motor X have no route: Turnamms sends no one form,
    and Midas and Motor X send the same third-party claim form, which names
    neither firm and no work.

## Estimates: two prints the reader refuses

- **Owner**: the operator.
- **Affects**: the import of [estimates](product/estimates.md).
- **Decision needed**: how a Glass's calculation sheet that prints a
  "Sundry items" row in its Summary lands (as the XML's small material is
  noted, as a line, or refused as now); and, for the Audatex print in invoice
  form, which is filed as an External estimate
  ([documents](product/documents.md)) and carries no assessment number,
  whether its Claim Reference stands for that number, so that prints are
  versions of one estimate, or each print is its own estimate.

## Image Intake: asking the holder to hand over a record

- **Owner**: the operator.
- **Affects**: editing a Vehicle images record
  ([image intake](product/image-intake.md)).
- **Decision needed**: the one sentence the request shows that the Case's
  own does not already supply.

## Not ready Cases moved on after a requirement is relaxed

- **Owner**: the operator.
- **Affects**: the Cases an Administrator's change to the requirements
  releases ([cases](product/cases.md)).
- **Decision needed**: that each moved Case's History line reads "Workflow
  configuration updated", the existing label of that event; and that a Case
  staff sent back to Not ready after it had met its requirements stays where
  staff put it.
