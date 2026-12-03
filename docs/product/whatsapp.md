# WhatsApp

Collision Engineers' WhatsApp chats and messages, read from WhatsApp Desktop
on the office PC by a small background reader that sends them to Pegasus.
Pegasus keeps them for staff to link to contacts and Cases. It never sends
anything to WhatsApp or changes anything in it, and WhatsApp never creates a
Case.

## In short

- The reader runs on the office PC beside WhatsApp Desktop. It reads that
  application's local data without changing it and sends messages, receipts
  and images to Pegasus over HTTPS. WhatsApp Desktop's session and settings
  are left as they are.
- Text from every chat is kept. Images and documents are kept only from
  chats whose files are wanted (a chat with a confirmed contact link while
  the setting for linked chats is on, or a chat staff switched on by itself)
  and of messages that stand linked to a Case.
- A phone number may suggest that a chat belongs to a contact; staff confirm
  or dismiss the suggestion.
- WhatsApp shows nowhere in Pegasus, and its endpoints answer 404, unless
  `WhatsApp:BridgeToken` is configured ([configuration](../engineering/configuration.md)).

## What Pegasus keeps

- **The directory**, kept permanently: each chat (a group or a one-to-one
  conversation) with its name, its last activity and its unread counts; each
  group's members with their phone numbers and whether they administer the
  group; and the identities WhatsApp uses for a person with the phone number
  and names they stand for.
- **Messages**, with their text or caption, sender, time, type, delivery
  state, quoted reply, reactions, edits and revocations, the registrations
  the reader found in them, a shared location's words (to 500 characters) and
  coordinates, a poll's or an event's name (to 300 characters), the small JPEG
  of up to 16 KiB WhatsApp keeps in
  an image or video message, and per-recipient receipts for group messages,
  with the recipient's name.
  Each message has one provider id, so a batch sent twice stores once.
- **Images and documents** from chats whose files are wanted (below) and those
  of messages that stand linked to a Case, held in the intake staging
  container by their SHA-256 until they are filed on a Case or expire.
- **Chat–contact links**, one per chat and contact, each *Suggested*,
  *Confirmed* or *Dismissed*, with its evidence, who decided it and when.
- **Case links**, one per message and Case while the link stands, with who
  made it, why and when, and who unlinked it.
- **The reader's own report**: the machine, whether WhatsApp is open, how
  many keys it loaded and how many records it could not decrypt or decode,
  its last report and its last accepted batch.

## What the reader sends

The reader presents `WhatsApp:BridgeToken` as a bearer token to four
endpoints under `/api/whatsapp`; a refused token is a security event, the
answer is never a redirect to sign-in, and the surface allows 120 calls a
minute from one address.

- `GET /api/whatsapp/state` and `POST /api/whatsapp/heartbeat` answer with the
  retention days, the chats whose files Pegasus wants and up to 100 single
  files asked for, those of messages that stand linked to a Case. A heartbeat
  also records the reader's report, once a minute when nothing else is due.
- `POST /api/whatsapp/ingest` takes up to 250 messages and 500 directory
  items, up to 4 MiB: the directory (identities, chats, group members), the
  messages, receipts, and which files the office PC has cached. A message
  that already exists is updated, never stored twice; an edit, a reaction, a
  delivery state or a revocation changes the stored message, and a revocation
  or an edit time is never cleared by a later batch; reactions and
  registrations a batch leaves out stay as stored, and a list sent empty
  clears them; a small JPEG, a place, a poll's or an event's name or a
  recipient's name a batch leaves out stays as stored. A small JPEG over 16 KiB,
  or not a JPEG, and coordinates that are not both on the globe are left out and
  the message taken. A member Pegasus does not know is ignored, so the reader can
  be updated first. A batch with a missing
  key, a key too long for its column or too many items is refused whole.
- `PUT /api/whatsapp/media/{providerMessageId}` takes one JPEG, PNG, WebP or
  PDF of up to 25 MiB for a message Pegasus holds, only from a chat whose
  files are wanted or for a message that stands linked to a Case, and only
  when its content matches the SHA-256 the reader names. It is kept once under
  its hash in the intake staging container; sending it again changes nothing.

A chat's files are wanted when a contact link to it is confirmed and the
setting that receives photos from linked chats is on, or when staff switched
that chat on by itself; a chat switched off is never wanted.

A message that stands linked to a Case, by the system or by staff, asks for
its own file whatever its chat: a file of a kind and size Pegasus takes that
the office PC has cached, Pegasus does not hold and the sender has not
revoked. Unlinking the message ends the ask.

Collision Engineers' own numbers (`WhatsApp:OwnNumbers`,
[configuration](../engineering/configuration.md)) make a message theirs
wherever it was sent from.

## Chat links

A chat is linked to a contact (a Principal, Claim Source or Repairer) in one
of three states: *Suggested*, *Confirmed* or *Dismissed*.

- **Suggestions** are made about hourly, by the Worker, for every chat and
  every active contact, from the strongest evidence a chat has:
  1. a phone number of the one-to-one chat, or of a group member, that is
     the contact's telephone number (numbers are compared as digits, with
     `00` removed and a leading `0` read as `44`; a chat or member the
     reader knows only by an `@lid` id uses the number the reader mapped it
     to);
  2. at least two group members a contact's confirmed chat also has;
  3. a chat named as the contact, compared by the name key
     ([contacts and access](contacts-and-access.md)) with "Collision
     Engineers" also left out; for `<Person> (<contact name>)` the
     part in brackets is tried first, then the whole name. A name two
     contacts share suggests neither, and a name key shorter than three
     characters is never compared.

  A chat–contact pair loaded from the audit of the old system is a
  suggestion like any other, with the evidence `audit` and a summary of what
  the audit found (`contact_details`, `mail`, `messages` or `name_only`); it
  is offered in the order phone, `contact_details` and `mail` first, `messages`
  next, then `name_only` with a name, and a pair that has a link in any state
  is never suggested again. A chat may also carry an audit category, exactly
  one of `Business`, `CE internal` or `Private`, or none.

  Collision Engineers' own numbers are no evidence. A contact is not
  suggested for a chat already confirmed to another contact of its type. A
  suggestion never makes or changes a contact, and a suggestion alone makes
  no chat's files wanted. At most 500 suggestions are recorded an hour.
- **Confirm, Dismiss and Unlink** are for Administrators only. Confirm makes
  a suggested, dismissed or new link confirmed; a chat may be confirmed to
  one contact of each type at most, and a link to an inactive contact is
  refused. Dismiss turns a suggestion down.
  Unlink ends a confirmed link; it becomes dismissed. A dismissed pair is
  never suggested again; an Administrator can confirm it later. Each
  decision names who made it and when, goes to history, and is safe to send
  twice with the same operation key. A decision made from an out-of-date
  view is refused.
- Each decision is made from the chat on the WhatsApp page or from the
  contact's own page (below); both are the same decision.
- A **note** on a link says how the chat relates to the contact, for example
  that it is the person at the firm. Up to 300 characters; sent blank, it
  clears.

## Case links

A message is linked to a Case, one link per message and Case while it
stands, by the system or by staff. A link records who made it, why and when,
and who ended it and why; ending one keeps the row, so the message is kept
past retention with it and the system never links it again.

- **The system** links a message that has no Case link in any state, is
  not revoked and is undecided (not marked, below), every minute: first up to
  50 newest messages retained since three minutes before the last run (or the newest
  50 retained overall on the first run after a restart), so up to 50 new
  messages a minute are tried within a minute of arriving, and then up to 50
  oldest-first messages resuming where the last pass stopped, so larger batches
  and Cases made after a message are still found. It
  asks each of four signals for the Cases it points at, counting only Cases
  that are not archived (a Triage Case counts): the message quotes a message
  already linked to a Case; another message of the same album, or from the
  same sender within 75 seconds, is linked to a Case; the message's own text
  names a Case's reference or a claim reference; the message's own text
  names exactly one vehicle registration and a Case carries it (a reference
  that is shaped like a plate is not a registration, and a registration
  staff cleared on a Case matches nothing). The signals that offer anything
  are intersected, as mail is, and the message is linked only when exactly
  one Case is left. A registration two Cases share waits for staff; the
  chat's contact does not narrow it.
- **Staff** link up to 100 messages to one Case in one request, or end one
  message's link to a Case. A Case that is archived takes no link. A message
  already on the Case is left as it is, and so is one a request linked
  before and staff have since unlinked. Each request leaves one entry in the
  Case's history.
- **Marking** a message that is undecided and stands linked to no Case as
  `NoCaseNeeded` (chatter that belongs to no Case) or `PrePegasusCase` (a job
  dealt with before Pegasus held Cases) records who decided and when, with
  one history entry for each message marked, and takes it out of the count of
  messages that need a Case. Up to 100 are marked at once. A message that
  already carries a decision, or stands linked to a Case, is never changed,
  and marking changes how long a message is kept not at all.
- The reasons a link records are the signals that agreed, such as
  `quoted_reply` or `vehicle_registration`, or the staff member's reason, or
  `staff`.

## Files into Image Intake

Where the office PC has sent the files of a chat whose files are wanted, its
received JPEG and PNG images go to Image Intake as bursts, described in
[image-intake](image-intake.md#whatsapp-bursts), with channel *WhatsApp*.
A burst's file waits at most an hour from the message's time when the office PC
has it cached, and never less than five minutes from when Pegasus retained it
(a file that arrives after its burst settled goes as a burst of its own); a
message sent by Collision Engineers is never filed. Documents from a chat are
kept, and filed only by a member of staff. A video's or voice note's file is
never taken: its message is kept without it.

## Reading

What a page shows of the retained messages is read, never changed, by Staff
and the Automation actor.

- A **Case's** WhatsApp messages are the ones that stand linked to it, newest
  first, each with the Cases it stands linked to; the count is the number of
  messages that stand linked. For one of the Case's contacts, everything said
  in the chats confirmed to that contact can be read too, linked to the Case
  or not.
- The **chat list** is the chats by latest activity, with each chat's message
  count, how many of its messages need a Case (not revoked, no Case link in
  any state), its latest message and its suggested and confirmed contacts. It
  can be limited to groups, to direct chats, to chats with unread messages or
  marked unread, to chats with a suggested contact or to chats with messages
  that need a Case; to chats with a confirmed Principal, Claim Source or Repairer
  contact, with a suggested contact and no confirmed one, or with none; and to
  an audit category; and searched by chat name, by the words of a message, a
  caption or a file name, by a registration recorded on a message (read without
  spaces or hyphens), by the name of a suggested or confirmed contact, or, with
  a text of digits, by any part of a phone number of the chat or of a group member (a
  leading `00`, `0` or `44` is ignored). It also says how many chats match in all. Unless an
  audit category is asked for, chats the audit called Private or CE internal
  are left out and chats with no category are kept; asking for a category
  lists the chats of that category, those two included; asking for *All*
  lists every chat.
- A **thread** is a chat's header (its members and contacts) and its messages
  newest first, with the receivers of what Collision Engineers sent.
- A Case's **contacts** are those of its Principal's organisation and the Claim
  Source and Repairer the Case names that have a confirmed chat, each with its
  name and role. They are the contacts whose feeds the Case can read; a Case
  with none says so.
- A contact's feed can be narrowed to messages since a date, to messages whose
  words or registrations hold a text, to messages that name a registration
  (read without spaces or hyphens and without regard to case, in the words of
  the message or in what it quoted; it applies with the text, not instead of
  it), and to messages not linked to a given Case. A message also says
  whether its link to a Case asks for its file, whether it carries a small JPEG
  that can be opened, the Cases it stands linked to (with what was filed or
  recorded from it), the links to Cases staff ended, and whether its chat has a
  confirmed contact and a file setting of its own.
- A page is at most 100 messages, 50 unless asked; the next page is asked for
  by the last message's time and id. A search reads at most 100 characters.
- A message's **file**, or the small JPEG it carries, can be opened when Pegasus
  keeps it and the message is not revoked; any other message has nothing to
  open.

The Automation reads and works these messages through ten tools under its
own `automation.whatsapp` scope ([automation](automation.md#whatsapp)); none
sends a message.

An Administrator can set, for one chat, whether its files are received into
Image Intake (on, off, or following the standing setting), from the version
they read; the setting leaves a history entry and is safe to send twice with
the same operation key.

## Work from a message

Staff work from a message that stands linked to a Case, and its link keeps
what they made.

- **File to Case**: the file Pegasus holds for the message (not revoked) is
  added to the Case as an image or as a document, through the Case's own way
  of adding a document, under the Case's edit lease. An image is filed with the
  Case's images; a document with its other documents. The file keeps the name
  WhatsApp gave it, or one made from when the message was sent. The Case file
  is kept on the link, so a message is filed once and asking again adds
  nothing. Only a JPEG or PNG can be filed as an image; any other file (a PDF,
  a WebP picture) is filed as a document. A file name the Case's document store
  would refuse (over 255 characters, a path, a control character) is replaced
  by the generated one.
- **Chase** and **Query**: a chase recorded, or a query opened, from the
  message goes through the Case's own chase and query with the channel
  WhatsApp, and is kept on the link. A message's link keeps one of each.

## Retention

- A message with no Case link, and the file staged for it, are kept for the
  number of days set under Administration › Configuration, 1 to 14, 14
  unless changed, and then deleted. A message whose link staff ended still
  has a link row and is kept. The check runs about hourly and deletes
  at most 500 messages at a time, with the staged files no remaining message
  names.
- A message that has a Case link in any state, a message an Image Intake
  item was made from, the files filed from them, and everything in the
  directory are kept permanently.
- Whether photos from chats linked to a contact are received into Image
  Intake is a stored setting, on by default. It is not edited on a page; a
  chat's own setting, when it has one, wins.

## Parties from a chat

About every minute the system fills a Case's empty Claim Source or Repairer
from the contact of the chats its messages stand linked from.

- A chat's contact fills a Case when a message of that chat stands linked to
  it (whoever linked it), the chat's link to a Claim Source or Repairer is
  confirmed and that contact is active. A Principal's chat fills nothing.
- Only an empty party is filled. Where the Case already holds a Claim Source
  or Repairer, or only its name, or staff emptied the box, nothing is written.
  Two different contacts of one type leave that party empty for staff.
- The fill writes the contact's record, version and name (and, for a Claim
  Source, its telephone and e-mail) as facts whose source is *WhatsApp chat
  contact*, advances the Case once for each party filled and leaves a history
  entry, `whatsapp_party_filled`, for each. Whoever is editing keeps their session, and a Save
  prepared before the fill keeps it. A Case that is archived, ended without a
  report (cancelled, rejected, created in error or its source e-mail
  unlinked), or a Triage Case, takes none.

## Where it appears

- **Administration › Integrations and the WhatsApp page.** WhatsApp is not in
  the left rail or command palette. Where `WhatsApp:BridgeToken` is
  configured, **Administration › Integrations** (Administrators only) shows a
  **WhatsApp** panel with the reader's state and a link opening `/WhatsApp`;
  other staff reach `/WhatsApp` from a Case's **Open in WhatsApp** link.
  `/WhatsApp` shows under Administration (for Administrators the rail marks
  **Administration** current and the header carries a **Back to Integrations**
  link; the eyebrow reads **Administration** and the page keeps the full
  content width without the Administration side navigation so the two-pane
  workbench fits at 1366 px). The left pane offers scope tabs (**All chats**,
  **Needs Case**, **Unread**, **Groups**, **Direct**), search, and two filters
  (**Contact** and **Category** with one *Business* entry, which lists the
  chats the audit called Business together with those it gave no category)
  over a compact chat
  list; an empty deployment shows *No chats yet.* The thread pane shows the
  chat's confirmed contact (linked to its contact page for Administrators,
  without the relationship note), its group description when present, a
  **Select** toggle for linking messages to a Case, and an Administrator-only
  **Manage** menu holding linked-contact actions (**Edit note**, **Unlink**,
  **Add contact link** / **Link to contact**), suggested-contact decisions
  (**Confirm** omitted where that role is already linked, **Dismiss**), and
  per-chat **File collection** override (*Follow setting*, *On*, or *Off*).
  Messages group by day and sender run (one sender's messages no more than
  ten minutes apart) with Collision Engineers' office
  account labelled **Collision Engineers** (and colleagues' own numbers
  keeping their name on the outbound side), consecutive images from one sender
  with the same Case links grouped and selected as an album (a part with only
  an inline thumbnail takes its cell in the grid; when every part of an album
  shares one not-held state it is shown once on the album's foot line, and
  otherwise each unheld tile carries its state beneath the preview), quoted replies linking to
  in-thread parents, shared locations showing their text and coordinates as
  plain text (no map or outbound link), polls and events showing their name,
  unknown message types carrying a fallback label, kept files in the shared
  viewer (`/WhatsApp/Media/{messageId}`, `NoStore`), unheld image or video
  thumbnails drawn as non-expanding previews
  (`/WhatsApp/Media/{messageId}?thumbnail=true`, `NoStore`) with their
  not-held state word, revoked messages showing none of those, members and
  receipts in dialogs, and Case chips with unlink.
- **A Case's Files.** On a Case, a Triage Case included, **Files** has a
  **WhatsApp · N** tab. N, the count of linked messages, is one read on the
  Case page where WhatsApp is configured; the linked messages and the **All
  from contact** feed, with linking and unlinking, load when
  the tab opens. **Open in WhatsApp** opens the chat of the newest message
  shown. On a standard open, non-archived Case, linked messages also
  offer **File to Case** (under the Case's edit lease; JPEG/PNG filed to Images,
  other files to Documents), **Record chase** on outbound messages of a *Not
  ready* Case with scheduled due work (under the edit lease), and **Open query**
  on inbound messages once the report is sent.
- **Administration › Contacts › a contact.** The Contact tab has a
  **WhatsApp** panel: the chats confirmed to the contact, each with **Unlink**,
  then those suggested for it with their evidence, best first, each with
  **Confirm** and **Dismiss**; a chat's name opens it on the WhatsApp page.
  **Link a chat** offers, as a name is typed, up to 15 chats not confirmed to
  the contact whose name holds it, newest activity first and without those the
  audit called private or CE internal, and choosing one confirms it. An
  inactive contact has no Confirm and no Link a chat. The link's note is not
  shown. The Contacts list has a **WhatsApp** column with the number of chats
  confirmed to each contact. Each is one read, and neither is drawn nor read
  where `WhatsApp:BridgeToken` is not configured.
- **Administration › Configuration** has a WhatsApp panel with the number of
  days messages not linked to a Case are kept, on its own Save like the other panels. The
  panel shows only where `WhatsApp:BridgeToken` is configured.
- **Administration › Health** has a WhatsApp row ([administration](administration.md#service-health)).
  The row is a report of the reader's last report and raises no alert.
