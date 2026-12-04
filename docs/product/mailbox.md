# Mailbox

Most instructions, cancellations, queries and photographs arrive by e-mail.
This doc covers which mailboxes Pegasus reads, how the Worker is woken and
keeps each mailbox current, how a received message is identified, what mail
categories mean and how they are corrected, the Inbox and its message dialog,
Dismiss, and the two automatic moves to Deleted Items. Administrators decide
which mailboxes are approved; staff and the Automation Actor work the Inbox;
the Worker alone polls mailboxes and moves mail.

## In short

- An Administrator-managed allowlist of approved mailboxes, not deployment
  configuration, decides which mailboxes Pegasus reads. Each mailbox is
  ticked for Receiving, Sending, both or neither.
- Graph notifications only wake the Worker. A five-minute fallback poll
  recovers anything a notification missed.
- A received message has one of four categories (New instruction, Triage
  request, Cancellation, Pre-Pegasus case) or none. With none it is Case
  correspondence when linked and No Case Found when not.
- Reading a message changes nothing. Dismiss is Pegasus data only.
- Pegasus writes to a mailbox only to send, and to move answered or ticked
  Case mail to Deleted Items, recoverably.

## Approved mailboxes

Each approved mailbox is a database row whose Pegasus id keys all poll,
receipt and activation state. Its address and its Graph mailbox and folder
ids are fixed once they are saved, and the Pegasus id never changes. A
mailbox is not removed from the list. Administrators manage the list on Mail
settings ([administration](administration.md)).

- A mailbox is used for **Receiving**, **Sending**, both or neither, and
  nothing else. With neither it stays registered and subscribed, and Pegasus
  does nothing with it: no message wakes work, neither timer reads it, it
  sends nothing and no mail in it is moved. The mailbox search still reads
  it.
- The mailbox search reads every activated mailbox, whatever it is used for.
  It adds nothing to the Inbox.
- **Receiving** (an Incoming mailbox): Pegasus reads its Inbox into intake.
- **Sending** (an Outgoing mailbox): staff mail is sent as the mailbox and its
  Sent Items are read as the evidence of what left
  ([reports-and-sending](reports-and-sending.md)). A mailbox can send only
  while it is Outgoing, activated and identified, with a known Sent Items
  folder.
- A mailbox has no purpose. There is no per-mailbox instruction, Triage or
  query routing, and which mailbox received a message is never evidence for
  its classification. Every mailbox feeds the one classification below.
- Approving a mailbox in Pegasus grants no Exchange access. The Microsoft 365
  tenant must admit the application to the mailbox separately; until it
  does, polling that mailbox fails and says so, and no other mailbox is
  affected.
- Adding a mailbox runs the address and read-access checks, whichever boxes
  are ticked, and stores its identities and activation time. A row that has
  not been activated runs them when it is next saved; until then an Incoming
  one shows "Not activated", not awaiting a first poll.
- The Inbox copy of a mailbox's own e-mail (staff put desk@ in To or Cc of
  desk@'s own reply, say) is dropped only when the mailbox is also Outgoing,
  because its Sent copy is the record, and each drop writes one log line. On an
  Incoming-only mailbox that copy goes to intake like any other e-mail. A
  staff forward from one approved mailbox into another is unaffected.
- desk@, info@ and engineers@ are the ordinary intake mailboxes.
  instructions@ receives only staff forwards of Principal mail from them, a
  temporary route until those three are fully switched on. Its forwards are
  recognised per message, by a Collision Engineers transport sender with an
  external original ([intake](intake.md)), and are answered from the
  mailbox that forwarded them
  ([reports-and-sending](reports-and-sending.md)).
- The Brego valuation account's mailbox is read only for Brego's sign-in
  mail and is not an approved mailbox
  ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)).
- Which production mailboxes are approved, and for what, is a deployed fact
  ([operations](../operations.md)).

## Activation and the start boundary

Each mailbox reads mail only from its own start boundary. Mail received
before it moves the cursor forward but is never retained, quarantined,
passed to intake or allocated.

| Event | Effect |
| --- | --- |
| Added | Activation time recorded; new generation; the boundary of each ticked use is the activation time |
| A box newly ticked | That use alone starts fresh at the time of the edit, so mail from before it never becomes a backlog |
| A box unticked | That use stops at the next tick and its notification work stops at claim time. Its last poll and any failure are cleared, so it does not read as stale or failed; nothing else is deleted |
| A box left as it was | Keeps its cursor, boundary and activation; no mail is dropped |
| Intake-data wipe | Boundary becomes the later of the current boundary and the wipe's cutoff |

- Unticking keeps every retained message, receipt, asset, quarantined item
  and Case association visible.
- The global Worker switch, each function's switch and each mailbox's two
  boxes are separate. Stopping the Worker or a function leaves every
  mailbox's activation unchanged and creates no backlog.
- An authorised intake-data wipe records one receive-time cutoff in the
  mailbox poll states, in the same transaction that clears the data. It
  changes no mailbox identity, use, activation or subscription. Nothing
  lowers it: clearing occurrence identities, a cursor reset, an expired delta
  or an old queued notification never brings cleared mail back. Mail at or
  after the cutoff stays eligible, and an old e-mail forwarded again is a
  new message. A deployment or restart never moves it. The wipe procedure is
  the `pegasus-wipe-intake-data` skill's.

## Wake-up, polling and recovery

Each activated mailbox, whatever it is used for, has one Microsoft Graph
change-notification subscription over all its messages, received and sent.
Its row, keyed by the approved mailbox, stores the subscription id, resource
scope, expiry, lifecycle state and last maintenance result. The shared
client-state secret is protected configuration: never stored on the row,
logged, sent to a browser or queued. Mail settings never shows a row past its
expiry as Active; it reads "Expired" with the time.

**The webhook** (`POST /hooks/microsoft-graph/mail` on the Web host) is a
wake-up endpoint, not a mail reader.

- A validation request gets its token back as plain text.
- A notification is matched to its mailbox by the subscription id Graph
  issued, the client state and the tenant, against the active subscription
  at the mailbox's current generation. The resource is read only for the
  message id.
- An unknown, expired, malformed or older-generation notification fails
  closed: nothing is queued and the secret is never revealed. Each
  notification not queued writes one log line naming the subscription and the
  reason.
- A new-message notification for a mailbox with neither box ticked is not
  queued. Its lifecycle events are.
- A matched notification queues only the subscription and mailbox ids and is
  acknowledged promptly. The endpoint never downloads, classifies, extracts,
  associates, allocates or changes a message.
- Once it has read a batch it finishes queuing it within 30 seconds even if
  Graph has hung up; Graph's later resend is a safe duplicate. A failed
  subscription write is logged and recorded on the subscription row.

**The Worker** alone owns each mailbox's lease, cursor, retention, the shared
intake call and the retry outcome.

- A creation notification fetches and processes that exact message only,
  still under the start boundary. It does not scan the Inbox or move the
  cursor. A message is downloaded once however many notifications name it.
  A message outside the Inbox, a sent one or a draft included, is not read
  into intake.
- A notification does not say which folder its message is in, so each one
  also reads an Outgoing mailbox's Sent Items when that poll is due. A failed
  read is logged and left to the Sent timer.
- A notification for a message Graph cannot show yet is not a failure: the
  cursor stays and the message is still ahead of the next sweep. Nor is one
  for a message moved out of the Inbox since: the wake ends without reading
  it, and the sweep decides.
- A notified message that is malformed, or whose source identity the store
  already holds with different content, is quarantined as the sweep
  quarantines it, and the wake completes; the wake never moves the cursor.
- When the delta lists a message the wake already retained, it is found by
  its immutable id and Internet Message-ID and not downloaded again. A
  different item reusing a retained Internet Message-ID is downloaded, so
  different bytes become a visible identity conflict.
- Graph's `missed`, `subscriptionRemoved` and reauthorization events schedule
  the same delta resynchronisation.
- A wake that arrives while another poll holds the mailbox's lease is still
  answered within the minute, before the next fallback poll.

**The timers.** The Worker's recovery timer runs every minute.

- On every fifth minute it maintains subscriptions, then runs the fallback
  poll of every Incoming mailbox. Maintenance renews a subscription within
  48 hours of expiry, replaces one that covers less than the whole mailbox,
  records when each row was last maintained, writes nothing when nothing is
  due, and retries a failed row on the next run with no back-off. A
  maintenance failure shows per mailbox and leaves the fallback poll running.
- The fallback poll moves the same cursor. It creates no second receipt and
  never bypasses the start boundary.
- The tidies of [Moves to Deleted Items](#moves-to-deleted-items) run every
  minute, after the minute's other jobs.

**Limits and failures.**

- Up to three mailboxes are polled at once, Inbox and Sent polls alike, each
  under its own lease and cursor. Each mailbox has at most two concurrent
  message downloads, leaving Outlook's other two per-mailbox requests free.
  A mailbox found no longer Incoming or Outgoing at claim time ends only its
  own claim loop.
- A poll cut off before it finishes (the Worker's 60-second budget, a Graph
  time-out or the Worker stopping) records a failure code and frees its
  lease at once. Mail settings and Service health show the general
  `mailbox_poll_failure` (Inbox) or `sent_evidence_poll_failure` (Sent
  evidence). The next completed poll clears it.
- When Graph answers `410 Gone` for an expired delta cursor, the Inbox or
  Sent source restarts from the initial delta automatically and writes a
  warning log line each time. The start boundary and duplicate checks stop
  old or repeated mail being taken in again.
- A failed Graph call's exception, and the warning line that names it, carry
  Graph's error code and the `request-id` and `client-request-id` it
  answered with, so an outage can be told from a fault in one mailbox and the
  request quoted to Microsoft. No message body, address or token is added.
- Every Graph read asks for immutable ids, and so does the creation of a
  subscription, so a wake names a message by the same identity as the sweep.
  A subscription keeps the id form it was created with; renewing it does not
  change that.
- A message over 150 MiB (157,286,400 bytes, Exchange Online's largest) is
  quarantined as `message_too_large`.
- The intake queue's batch size rises only in steps the operator chooses at
  a measured gate against the five-second p95 intake target, judged from
  telemetry and the queue's message-count metric; `newBatchThreshold` stays
  2.

## Message identity

Every retained received message keeps these separately, and none stands in
for another: the Pegasus mailbox id and address, the folder id, the
provider's immutable item id, the RFC Internet Message-ID, the provider
conversation id when given, and the SHA-256 of the retained source. Sender,
recipients, attachments and times are evidence, not identity.

- **Mailbox plus Message-ID** is the duplicate boundary. The raw value is
  kept as received; the comparison key trims it, applies Unicode
  compatibility normalisation and upper-cases it. Both must fit 500
  characters, or the message fails closed before anything is stored.
- The same Message-ID may occur in two approved mailboxes. Within one
  mailbox, each arrival is kept as an occurrence with its own folder, item,
  received and discovery times, but is the same message. A change of item id
  never makes a second occurrence of the same message.
- Equal content alone never merges receipts, erases an occurrence or
  allocates a Case.
- A message with no Message-ID, or whose item, Message-ID and content
  contradict a retained message, fails closed. Pegasus never guesses or
  overwrites.
- Two mailbox items are the same item only when their Graph ids match exactly,
  letter case included. Unlike a source identity conflict, which is
  quarantined, an Inbox message that contradicts its retained copy is not:
  the poll fails and the Inbox poll alert fires.
- A thread is evidence only: the conversation id, `In-Reply-To` and
  `References` help classify and correlate, but a thread never reaches into
  another mailbox or fetches an unretained item.
- Until a message has yielded its original effective sender, the Inbox shows
  it as Processing. It never shows the forwarding desk as the sender and then
  swaps it.

## Mail categories

A received message has one of four categories, or none. Sent items carry no
category. Unidentified is not a category, and a query is not one either.

| Category | Means | Set by | What follows |
| --- | --- | --- | --- |
| New instruction | Accepted Principal Audit, diminution or Inspection instruction evidence; initial work from a client with no accepted route; a website enquiry asking for work. A body keyword or a quoted old instruction is not enough | Route predicate, staff, Automation Actor or classifier agent | Carries a work type (Inspection, Audit, or Inspection and Audit). Offers Create case, and automatic allocation goes by the work type ([intake](intake.md)) |
| Triage request | An accepted Triage request. Never a request for a report (reports come only from standard Cases) and never a website enquiry | Same | Opens the Triage workflow on its accepted Triage match ([intake](intake.md)); never an Unidentified item |
| Cancellation | An explicit cancellation; it wins over quoted old instructions | Same | The Case's Cancellation received row and staff notice ([cases](cases.md)) |
| Pre-Pegasus case | Mail about a job still run in the old system, which has no Case in Pegasus; other mail about it in the approved mailboxes, or an old-system folder for the job, is evidence enough | Staff, the Automation Actor or the classifier agent; no predicate assigns it | Leaves No Case Found and lists in All; Link to case, Create case and Register images are unchanged |
| None | Everything else: garage allocation, repairs authorised, report chases, automatic replies | Default | Case correspondence when linked; No Case Found when not |

- **Unclassified** is the abstention, not a category: no accepted predicate
  matched, evidence was missing or conflicting, or several categories
  matched (the candidates are named and no winner is invented). An overlap
  between accepted predicates is a defect.
- Every retained received message carries a decision. A sender matching no
  accepted route, or a route with no policy, is recorded Unclassified under
  `no_mail_classification_policy` with the route's reason.
- One classification policy per Principal route decides mail from every
  approved mailbox ([principals](principals.md) owns the route predicates).
  A deterministic decision names its policy, version and predicates.
- `In-Reply-To` and `References` establish reply context; a `RE:` subject is
  only a fallback. A `RE:` subject on a message with neither header does not
  stop a selected instruction that proves its work; with either header, or
  with no proved work, it stays reply context. `FW:` or `FWD:` alone does not
  make a reply, a reply is not a category, and quoted or attached old
  content is not evidence of fresh work.
- Nothing is promoted by guesswork: a body that merely says "audit", a
  forwarded old instruction, two accepted matches or incomplete route
  evidence stays Unclassified. A chase that mentions several Cases stays one
  unlinked message; Pegasus neither copies it nor links it to many Cases. An
  informational summary creates no intake, Triage or Case work.
- Any classified message is kept out of automatic image registration
  ([image-intake](image-intake.md)).
- A decision may also set **Opens query**: when such a message joins a Case
  whose report is sent and holds no query yet, the link opens one
  ([cases](cases.md)). Linking does not classify, and a correction neither
  opens nor withdraws a query.
- Automatic Case association of retained mail is [intake](intake.md)'s.

**The classifier agent** ([automation](automation.md)) types mail the
pipeline left Unclassified or linked to no Case, under these rules:

- Every type but Pre-Pegasus case belongs with a Case. Where the Case cannot
  be made (no Principal for the sender, or a refusal that remains) the e-mail
  ends with no type and waits in No Case Found, its reason naming the
  refusal.
- Cancellation is given only when the agent links the Case it cancels.
- A cancellation, chase or reference to a job Pegasus holds no Case for,
  with other mail about the job in the approved mailboxes, or an
  old-system folder for the job, is a Pre-Pegasus case. Other mail counts
  wherever it sits, the e-mail's own conversation included; the e-mail
  itself and text quoted in it do not. No cutover date is tested. The
  agent's mailbox search reads every folder of an approved mailbox that
  holds mail; the mailboxes' In-Place Archives are out of its reach, as
  Graph's mail API cannot read them.
- A website enquiry asking for work is New instruction. With a name and a
  registration the agent creates the private customer's one-off Case and
  links the e-mail; with either missing it waits for staff.

**Correction.** Staff and the Automation Actor may correct a received message
to any category, or to none, with a reason. A New instruction names its work
type in the same choice, which Create case preselects and allocation reads. A
removed code is refused. A correction to or from Triage request writes or
removes the receipt's accepted Triage match. A later re-evaluation reads the
corrected classification in place of the policy and never overwrites it.

**History.** Every decision keeps the source identity, policy key and
version, outcome, evidence references, ambiguity facts, actor and time. A
correction, override, link, unlink or relink keeps the original and adds the
reason, before and after values, actor, time and evidence to permanent
history; queues and counts are recalculated from it. A rule change never
silently reinterprets old decisions: re-evaluating a cohort needs an approved
operation, and a technical replay is not a new decision. Message and file
bodies, credentials and secrets never go into action history; polling,
retry and lease mechanics stay in telemetry.

## The Inbox

`/Inbox` lists retained received mail from every approved mailbox, from
each mailbox's start boundary, newest first by default. Nothing older is
backfilled. Sent Items and Deleted Items are not Inbox scopes.

| Scope | Lists |
| --- | --- |
| All | Every received message not dismissed, No Case Found mail included |
| No Case Found (`queue=no_case_found`) | Received, not dismissed mail whose receipt is linked to no Case (no active association, accepted link, Case created by its allocation or Triage it opened) and that is not a Pre-Pegasus case |
| Dismissed | Dismissed messages, and nowhere else |

- The Automation Actor's inbox list follows the same scopes.
- The list filters by search, Principal and mailbox, and orders by received
  time. There is no category filter and no Unread tab.
- Each row shows its Case (or none), Type, subject, sender with the
  Principal, and received time. A New instruction shows its work type
  beneath its Type. A message with no category reads "No Case Found" while
  unlinked and "Correspondence" once linked, in the list, the dialog and the
  Type select alike; the stored value and the Automation code stay
  `correspondence`.
- Rows show the retained read or unread state; the workspace never changes
  it.
- Lists are paged, never infinite. Filters, page and open message survive
  opening a message or a Case and coming back; a fresh visit resets to the
  default view.
- The list shows its last successful update with a manual refresh, and
  separate stale and unavailable states. It is stale a fixed 15 minutes after
  the newest successful poll, and unavailable when nothing has polled or
  every mailbox sits on a failure. It never refreshes by itself.
- A count or list whose query has not run shows nothing, never `0`.
- Search reads message bodies, attachment file names and searchable
  attachment text within the current filters, and says for each result
  whether it matched the body, an attachment name or attachment content. An
  attachment that cannot be searched is shown as such. Results are single
  messages, never collapsed conversations. Deleted Items is never searched.
- A received row offers Reply when an Outgoing mailbox can send
  ([reports-and-sending](reports-and-sending.md)).
- Ticked rows can be dismissed together in All and No Case Found and restored
  together in Dismissed, each message on its own. A bulk post that could not
  change some messages says "N not changed" once above the list, and those
  rows stay ticked for a retry. There is no bulk classification and no bulk
  Case linking.
- There is no View in Outlook.

## The message dialog

The message is read in one dialog over the list. In-app links to a message
open `/Inbox?open={id}`; `/Inbox/{id}` stays for a new tab and for no
script. Opening, reading and moving between messages never changes
classification, association, read state, Case state or custody.

- **Head.** The subject, a context bar with Case, Type and Query, and the
  message's outcome said once beside its Case. Previous and Next move
  through the list and are disabled at its ends.
- **Conversation.** One column, oldest first: every retained message of the
  conversation in the same mailbox, from any folder, so what Pegasus sent
  from that mailbox sits with what it received. Each is marked Received or
  Sent. The opened message is unfolded with its files under it; every other
  message is one line that unfolds in place without a request. A reply sent
  from another mailbox is not joined.
- A staff forward names its original sender; the member of staff who
  forwarded it sits with the recipients.
- **Quoted messages.** A message quoted inside an e-mail is taken out of its
  text. One Pegasus also retains is not repeated; one it does not retain is a
  folded row of its own, marked Quoted, which opens as text and keeps its
  place in the e-mail. It counts as retained when its sender and the opening
  of its text match a retained message of the conversation. Outlook's header
  block, "Original Message", "On ... wrote:" and Gmail's forwarded marker are
  recognised; any other shape stays in the text.
- **As sent.** A message opens as it was sent, from its retained original,
  wherever it has formatting. A small icon button switches it to plain text
  (exactly what intake read) and back. The formatted view is made on each
  view and not stored. It shows the sender's own words, cut at the first
  quoted message (for a staff forward, the forwarded message), or the whole
  e-mail where no cut is found. It runs in a frame that runs no script,
  submits no form and loads nothing but pictures; scripts, forms, frames,
  embedded objects and refreshes are removed first. Links open a new tab,
  and pictures on the sender's servers load.
- A message shows as plain text, with no switch, where it has no formatting,
  where its original cannot be read yet, where it is a Sent item kept before
  originals were kept, and where it is a quoted message. Pegasus keeps the
  original of every Sent item it retains.
- **Attachments.** Each row gives name, type (PDF, Image or Word) and size,
  with View and Download. View works before the message has a Case as after
  ([documents](documents.md) owns the viewers). No attachment carries an
  outcome or a note of its own, including a file that could not be read.
- A message that opened a Triage and is linked to no Case shows that Triage
  as its Case, with Open Triage and Link to Case.
- A message that left the list's scope after it was opened stays readable,
  with a note saying so and a way back.

**Settings menu.** The cog holds, in order: Case (the Case or None, with
Link to Case, **Change** or Unlink), Type (one select), **Query** (Open query
or Mark query done, the Case's own handlers), **Change case** (Place on Hold
and Close case, only where the linked Case allows the act) and a Decided
line. The menu holds no Case / PO field.

- **Type** applies at once and records the fixed reason "Corrected from the
  Inbox"; no reason is typed. The New instruction options carry their work
  type (`new-instruction:Inspection` and the same for Audit and for
  Inspection and Audit); the select also offers Triage request, Cancellation,
  Pre-Pegasus case and the no-category option.
- Once a type is saved the dialog offers **Create case** for a New
  instruction or **Open the Triage** for a Triage request, each only while
  the receipt still qualifies and no Case holds it ([intake](intake.md)).
- **Register images** is offered on an unlinked, uncategorised, image-only
  message ([image-intake](image-intake.md)).
- **Link to Case** and **Change** (its dialog titled "Change linked Case")
  each open one dialog holding the Case / PO picker above the reason. The
  choice and reason post together in one step, which claims the Case's edit
  authority and releases it. Without script, a Case is linked by typing its
  reference in the picker. Linking may happen while classification is
  unresolved.
- **Unlink** asks for a reason in one step. Where the Case is the one the
  message's own acceptance created, the dialog says unlinking cancels it.
  Once no Case is current, Link to Case relinks.
- The Automation Actor links, changes, unlinks, dismisses and restores
  through the same commands.
- Selecting the linked Case opens it in the same tab; Back returns to the
  message and its list context.

**On the Case page.** A Case's own messages open this same dialog over the
Case, with everything it offers ([case-workspace](case-workspace.md) owns the
Case page). An act taken there leaves the operator on the Case; Previous and
Next walk that section's messages; Reply, Reply all and Forward open the
composer in place with that Case chosen. While the Case is being edited on
that page, the dialog offers no Link, Change or Unlink for it.

## Dismiss and Restore

Dismiss hides a received message in Pegasus: it leaves every other scope and
appears only under Dismissed, with its evidence, associations and history
kept. Restore brings it back.

- A row or the dialog offers Dismiss. In the dialog, Dismiss moves on to the
  next message, else the one before, else the list.
- Both are always allowed to staff and the Automation Actor, even with an
  open Unidentified item, which stays open.
- Dismiss is how an e-mail with no Case is refused: a non-image e-mail never
  becomes an Unidentified item.
- Nothing changes in Outlook and no Graph call is made. There are no Outlook
  folders, folder moves or flags, and no delete control on any surface.
- Each act writes only the message's dismissal and one history entry keyed
  by its operation; a retried post returns the committed state and writes
  nothing more. The Web never deletes a retained message.

## Moves to Deleted Items

Besides sending, Pegasus changes a mailbox only by moving mail to that
mailbox's Deleted Items, recoverably. Nothing is ever deleted permanently,
and no staff action moves a chosen message.

- Only the Worker moves mail. Web cannot, and a host without the Worker's
  mailbox access leaves mail where it is (`mailbox_not_permitted`).
- A move runs only in an activated mailbox with at least one box ticked.
- Both tidies run on the Worker's every-minute timer, so mail moves one to
  two minutes after Send, once the Sent item is confirmed.
- A move never changes anything in Pegasus: the retained copies, their links,
  the Case, its state and its correspondence stay as they are.

**The answered instruction.** A report send that replied to a retained
instruction moves that instruction once its Sent item is confirmed. It is
recorded on the send as moved, already in Deleted Items, missing from the
mailbox, or failed, and written to the Case's history. When the stored
identity no longer resolves it is looked up by its retained Message-ID as the
correspondence tidy's messages are; the Sent Items copy is left. Nothing else moves:
not for a send that is not a report, not for one never confirmed Sent, and
not for a report sent without a retained instruction.

**Delete case correspondence.** Send report, a reply that answers a query and
a Triage Case's Reply with finding offer an optional **Delete case
correspondence** tick, ticked on Send report and unticked on the other two,
on every open and after a refused send's redisplay
([reports-and-sending](reports-and-sending.md)). Once a ticked send's Sent
item is confirmed, the Worker moves the Case's received e-mails, after the
instruction tidy.

- They are the Inbox-scope retained messages linked to the Case (with the
  request e-mail a Triage Case was opened from) that Pegasus held when the
  send was prepared and that sit in a mailbox a move may run in. A
  dismissed message is among them. Mail arriving after the send stays.
- A staff forward held in instructions@, or in the hosted test instance's
  own mailbox, takes its original with it, linked to the Case or not: the one
  message it was made from (its `In-Reply-To`, else the last of its
  `References`). Earlier messages of that thread go only when themselves
  linked to the Case.
- Where Pegasus holds no copy of the original, the Worker finds it in the
  forwarding mailbox by that Message-ID, in whatever folder, and moves it,
  provided a move may run in that mailbox. Its Sent Items copy is left.
- An original that stands linked to another Case is left as that Case's open
  work; it goes with a ticked send on that Case.
- A forward sent as an attachment names no original, so it is moved alone.
- A retained message whose stored identity no longer resolves is looked up in
  its mailbox by the Message-ID Pegasus retained, in whatever folder. Found
  in Deleted Items it counts as already moved; found elsewhere it is moved; it
  counts as missing only when it is in no folder. Its Sent Items copy, which
  carries the same Message-ID, is left.
- Pegasus's own Sent items and uploaded `.eml` files are never moved.
- Two ticked sends on one Case are tidied one after the other. A send with
  nothing to move ends the tidy and writes no history.
- If the Inbox reply composer's query was resolved between opening the form
  and Send, the reply still goes and the Mark query done and Delete case
  correspondence ticks are ignored. The Automation send tool refuses the same
  request.

**Failures.** A failed move counts one attempt; after three failed attempts
(for the correspondence tidy, three runs with a failure) Pegasus stops and
leaves the rest where they are. Throttling, time-outs and Graph server errors
(5xx) record nothing and the move is tried again the next minute. Throttling
also ends the run for every mailbox; a server error leaves only the mailbox
that answered it alone for the rest of the run, and the other mailboxes'
moves go on. Permission refusals and other errors count. Each outcome is
written to the Case's (or Triage Case's) history and shown in its Notes
([case-workspace](case-workspace.md)); it takes no Case version.
