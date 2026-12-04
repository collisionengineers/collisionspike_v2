# Automation

Automation is how programs work in Pegasus. One MCP server, the Automation
MCP, serves two kinds of caller: the Automation Actor, which programs with no
person behind them (the mail classifier agent, scripted callers) act as, and a
member of staff, who acts as themselves through a connector they approved (such
as claude.ai) or signed in from Pegasus Desktop. Staff hand work to outside agents through **Send to AI**, which
puts a job on the AI job list. Any enabled member of staff consents to
connectors; Administrators stop the Automation client and switch Send to AI
on and off.

## In short

- Every tool calls the same Core command a member of staff would, with the
  same lease, version, operation-key and history guards. Automation adds no
  business rules of its own.
- The Automation Actor does any casework a member of staff can, sending
  included, except putting an estimate in use and Glass's sessions. It has no
  management authority.
- A connector acts as the member of staff who approved it, with their own
  role, under their own name, and what it does is marked **Connector**. It
  runs Glass's sessions under that person's own Glass's login and helps in an
  open one ([Glass's sessions](#glasss-sessions)).
- A member of staff signed in from Pegasus Desktop acts as themselves, with
  their own role, under their own name. What an assistant files, through a
  connector or from Pegasus Desktop, stays marked AI.
- Pegasus never runs AI work and never applies an AI result on its own.
- Stopping the Automation client refuses every call from the Automation Actor
  and from a connector at once, and releases every lease Automation holds.

## The Automation Actor

- One named, vendor-neutral actor, shown as **Pegasus Automation Actor**,
  with its own authentication, identity and permanent history. It never
  impersonates staff.
- It holds the casework right only: no Administrator, configuration,
  credential, cloud, release or deletion authority. No tool reaches a
  `Manage*` right.
- One Automation client registration issues its tokens by client credentials,
  for scripted callers such as the classifier agent. The same registration
  issues a connector's tokens, which name a person and are not the Automation
  Actor's ([Connectors](#connectors)).
- Its calls are recorded in the Action logs area **Automation**; a lease
  it held is named in a take-over's history as AI.

## Connectors

An outside connector uses the authorization code with PKCE and refresh tokens,
offered only where exact redirect URIs are configured. It acts as the member of
staff who approved it, as Pegasus Desktop does
([Acting as the member of staff](#acting-as-the-member-of-staff)), with these
differences:

- **Marked Connector.** Each entry it makes in a Case's Notes and History, and
  in a Triage Case's history, shows the **Connector** tag beside the person's
  name. Its calls are recorded under the person in the Action logs area
  **Connector**.
- **The scopes ticked at consent** are all it may use.
- **One edit lease** carries several of its writes
  ([Calling conventions](#calling-conventions)).
- **Glass's.** It runs Glass's sessions under the person's own Glass's login
  and helps in an open one.
- **AI jobs.** With the AI jobs scope it takes, progresses, completes, fails and
  releases jobs as an Automation client, held under its grant and recorded under
  the person.
- **Market research.** Submitting market research is Pegasus Desktop's alone;
  a connector completes the market research job instead.
- **Stop.** Stopping the Automation client refuses it.
- A grant that names no person issues no token (`invalid_grant`) and reaches no
  tool: the person approves the connector again.

## The server, scopes and consent

- One MCP server, `pegasus-automation`, at `/mcp`, on in every deployed
  estate. It takes POST only; GET and DELETE answer 405. A staff cookie is
  never accepted there or on the content routes.
- A token needs the Automation audience and at least one scope. The
  server's metadata lists all nine scopes, so a connector asks for all of
  them and the person consenting decides which its grant holds.
- `tools/list` holds only the tools the token's scopes allow. The list is
  disclosure, not the gate: every call is checked again, and a missing scope
  is refused and recorded as `automation_scope_denied`.
- The ingress (token, revocation, `/mcp`, content routes) allows 120
  requests a minute per calling address.
- The server's instructions restate the cross-tool rules below and make
  none.

| Scope | Label | What the consent page says it grants |
| --- | --- | --- |
| `automation.cases` | Cases | "Search and read Cases; update Case details and notes; hold, release, assign, close, reopen and archive Cases; open and work queries; dismiss Work Centre records; issue, extend and cancel photo links; take and renew edit leases." |
| `automation.intake` | Received files | "List the queue and submit sources; create Cases and accept received items; work Unidentified, Triage and Vehicle images records and upload groups, and register images." |
| `automation.documents` | Documents | "Add, download, tag, retype and remove Case documents; generate the report, Repair Spec and images; record report approval; write report wording and prepare report images." |
| `automation.assessment` | Assessment | "Read and update assessment values, valuations and estimates under an edit lease." |
| `automation.mail` | Mail | "List, read and search retained mail and the approved mailboxes; correct a message's classification; link, unlink, dismiss and restore messages; open a query on a message." |
| `automation.jobs` | AI jobs | "List, create, take, progress, complete, fail, release, cancel and confirm AI jobs." |
| `automation.send` | Sending | "Send a generated report to the Principal; send e-mail: chaser, reply, forward and the Triage reply; send a photo link by e-mail or text." |
| `automation.glass` | Glass's | "Start, build, save and close Glass's estimates under your Glass's login; a saved estimate lands as a Draft repair spec." |
| `automation.whatsapp` | WhatsApp | "Read the WhatsApp chats and messages Pegasus keeps and download their files; link messages to Cases, file their files on a Case, record a chase and open a query from a message; mark chatter that needs no Case. It cannot send a WhatsApp message." |

The edit lease tools take the scope of the record they hold: Cases for a
Case, Received files for a Triage Case or a Vehicle images record. The
client's one identifier fact reads "Client identifier".

**Consent.** For the Automation client, `/authorize` is a consent page any
enabled member of staff of any role may answer, for every scope. An account
with no staff role is refused. The page says "The connector will act in Pegasus
as you within the scopes ticked below. Everything it does is recorded under
your name and marked Connector." and names the account under "Acts as".

1. An unregistered redirect URI, a missing PKCE challenge or a stopped
   client is refused before consent.
2. Each requested scope has its sentence and a tick box, ticked by default.
   The grant holds the scopes left ticked; approving with none ticked is the
   refusal the Refuse button records.
3. Either answer is permanent history, with the scopes granted.

**Tokens.** Access tokens last 10 minutes. A connector's refresh token
lasts 14 days from consent and does not slide, so a connector re-consents
at least fortnightly. Every refresh and every call re-reads the account that
approved it, as a Pegasus Desktop call does, so a disable, password reset, role
change or Administrator's sign-out ends the connector at the next call. A
refused call is recorded as `automation_connector_access_denied` under the
person. A restart or a new replica
keeps valid tokens valid, and an expired or wrong-audience token fails before
any tool runs.

## Stopping automation

The Stop / Start automation control on Administration › Automation & AI is
the Automation client's kill switch and the emergency control.

- A stopped client is refused before any tool or content route runs, with
  one security event, `automation_client_disabled`, on `/mcp`, the content
  routes and `/connect/token`. A token request Pegasus cannot attribute to a
  client is recorded as `automation_token_rejected`.
- Stop refuses every connector and leaves alone the leases its person holds,
  which are theirs.
- Stop releases every Case lease and Triage or Vehicle images scope
  Automation holds. Stop's own history entry records what it released; no
  record gains history of its own. Switch, release and history commit
  together or not at all.
- A send in flight when the client stops fails as
  `staff_send_authorization_lost`: the kill switch is the Automation
  Actor's and a connector's current-sender check, read wherever a staff send
  re-reads the staff account.
- Nothing revokes an issued token early; tokens lapse at their own expiry.
- Stop does not end a Pegasus Desktop sign-in.

## Pegasus Desktop

Pegasus Desktop is a Windows application in which staff do market research
and other Case work.

**Sign-in.**

- It is its own OAuth client, `pegasus-desktop`: public, native, with no
  secret and no client-credentials grant, using authorization code with
  PKCE and refresh tokens in the system browser, so it never sees the
  password and never holds a token that names no person.
- It exists only where `AutomationMcp:DesktopRedirectUris` lists loopback
  `http` addresses (an entry without a port admits any port). Production
  lists none and so offers no sign-in. Pegasus Desktop has no row on the
  Integrations page. A Desktop token presented where the sign-in is not
  offered is refused.
- Any enabled member of staff of any role may sign in. After signing in to
  Pegasus in the browser they see a page titled "Sign in to Pegasus
  Desktop", with "Pegasus Desktop will act in Pegasus as you. Everything it
  does is recorded under your name.", the account under "Signed in as", and
  the buttons "Sign in" and "Refuse". There are no scope tick boxes: the
  token holds all nine scopes.
- Both answers are history under the person's name in the area **Pegasus
  Desktop**: "Signed in from Pegasus Desktop" and "Refused sign-in from
  Pegasus Desktop".
- A sign-in lasts 8 hours and is not extended by use; access tokens last
  10 minutes and never outlive it. The application's sign-out revokes its
  refresh token at `/connect/revoke`, which the Automation client may not
  call.
- Every renewal and every call re-reads the account as the staff cookie
  does: enabled, not waiting on a password change, exactly one staff role,
  and the security stamp it had at sign-in. A disable, password reset, role
  change or Administrator's sign-out ends the sign-in at the next call. A
  refused call is recorded as `desktop_access_denied` under the person, a
  refused token request as `desktop_token_rejected`; neither counts as
  Automation activity.

### Acting as the member of staff

- The call is made as the person, with the role the account holds now. They
  may do through the connector whatever that role allows in Pegasus,
  sending included; every role does casework and no tool reaches an
  Administrator's right. A refusal for their role reads "Your account is not
  allowed to do this."; the Automation Actor keeps its own sentence.
- **Under their name.** Calls are recorded in the area **Pegasus Desktop**.
  History, notes, sends, report approvals, photo links, settled inspection
  addresses, staged uploads and submitted sources name the person.
- **Marked AI.** A document they add keeps the Automation source, its AI
  tag and the `automation:` prefix of its source identity. A typed estimate
  is an AI draft, and an estimate made this way, typed or imported, stays a
  Draft until a member of staff uses it in Pegasus. A submitted source
  arrives on the automation channel.
- **One actor, no mark.** A field that holds one actor and nothing else (a
  note, an assessment value's or valuation card's recorder, an inspection
  address's settler) names the person with no AI mark; such an assessment
  value reads as a staff value.
- They are refused Take, Progress, Complete, Fail and Release on the AI job
  list and the market research job completion, which are for automated
  agents; they may create, cancel and confirm jobs. Only they may submit
  market research ([below](#market-research-from-pegasus-desktop)), and only
  the Automation Actor records a classifier run.
- Their edit leases follow the staff rules
  ([case-workspace](case-workspace.md)). `pegasus_session_get` answers who
  a connection acts as and which scopes it holds.
- Pegasus Desktop puts each change on a card naming the person, who
  confirms it first; that is the application's rule. So it can tell a change
  from a read, every tool that only reads is marked read-only and no other
  tool is. The application may send Case details it reads to its AI
  providers; that is its behaviour, not Pegasus's.

## Casework parity

- Within casework the Automation Actor may do anything a member of staff
  with the casework right can, through the same Core command, with two
  exceptions: it never puts an estimate in use (**Use repair spec**), and it
  runs no Glass's session, because it has no Glass's login. A member of staff
  through a connector is held to the first exception too. Their connector runs
  Glass's sessions under their own stored login, which the server signs in with
  and no tool exposes; it acts in a member of staff's open Glass's window
  session, never saves or closes it and never reads that member of staff's
  login. Glass's has its own scope, so a grant can hold casework without acting
  in Glass's. Get valuation uses Pegasus's own valuation account and is not a
  session.
- Every staff casework act has a tool, for a connector and for the Automation
  Actor alike unless this document says otherwise. A tool takes what the staff page
  takes, passes the resolved actor (never actor data from the caller) and
  returns Core's refusal when Core refuses.
- Where a page offers an act only in some situations, one Core rule says
  so, and the page, its handler and the tool all follow it: a new act the
  page would not offer is refused. A repeat of an act already recorded (the
  same operation key, or Leave on an upload already left) gets the first
  answer again. Read tools say what is offered (`canDismiss` on an
  Unidentified reading, `canLeave` on an upload, a photo link's acts).
- Logic a page and a tool share lives once in Core; the tools carry no
  duplicate output and no second route to the same act.
- A value the Automation Actor records is the Case's value, shown with its
  AI source tag until staff change it; there is no per-field review. It
  writes only fields staff can record and change or clear on the Case; any
  other field is refused and named, as are Case-owned facts and facts only
  the vehicle lookup records. A system fill never overwrites it
  ([findings-and-settlement](findings-and-settlement.md)). The report's
  Retail and Trade are never typed; they come from adopting a valuation
  basis card, and adopting Brego or a prior total loss deduction automatically
  ticks and fills PAV commentary while neither switch nor text has been set or
  unticked by staff or Automation; `pegasus_valuation_list` and
  `pegasus_valuation_get` surface any Experian-suggested prior total loss
  deduction when no valuation has been saved yet.
- A saved estimate lands as an AI-draft Draft; the Actor may edit any live
  estimate in place, the Current one included, which makes a generated
  report stale. An estimate imported through MCP stays a Draft until a
  member of staff uses it. Citing an AI job is optional
  ([estimates](estimates.md)).
- The Automation Actor may record report approval, which sends nothing. An
  approval, archive or evidence link it records reads back as the
  Automation actor.
- Two deliberate differences from the pages: an upload's discard call is
  its own confirmation, with no counterpart of the page's consequences tick;
  and a Claim source contact named with a newly chosen Claim source is that
  source's contact, while one named when the Case has no Claim source is
  refused (the Case page ignores its contact boxes in both situations,
  because they belong to the previous source).
- There is no export tool and no document archive; export is a staff act. A
  Case is never deleted.
- Tools take staff and Sign-off Engineers by id; `pegasus_vocabulary_get`
  lists the enabled staff (id, username) and eligible Sign-off Engineers
  (id, printed name, qualifications, default). There is no staff-list tool.
- No AI proposal or background service changes Case state directly; a
  Principal's rule may hold or release a Case in the save of the event that
  set it off ([principals](principals.md#rules)).

## Calling conventions

**Paging.** Lists page by cursor, 50 by default and 100 at most. A
continuation is a stable `(sort value, immutable id)` pair bound to the
caller, the filters and the order; a malformed, oversize or foreign cursor
is refused without disclosing anything. A Case's detail pages its
documents, history (one list) and estimates separately rather than cutting
silently.

**Answers.** A structured answer fits its tool's own output schema: a value
there is none of is written as `null`, never left out.

**Writes and leases.**

- Every change takes an operation key, and a repeat with the same key and
  details replays the first answer. Writes take the version the caller
  observed; a stale version is refused and nothing is written.
- A write given no edit lease token claims the record's lease through the
  same Core port as staff, runs its one command and releases it. While
  another editor holds the record, or the expected version is newer than the
  record's, the claim is refused. An act missing an input is refused before
  any lease is claimed.
- `pegasus_edit_begin`, `pegasus_edit_renew` and `pegasus_edit_end` hold a
  Case, a Triage Case or a Vehicle images record for multi-step work. A
  write by the Automation Actor or through a connector keeps the lease, so one
  token carries the whole piece of work. A connector's lease is its person's: a
  begin resumes the lease they hold, an end or a lapse ends their own window's
  edit too, and that window, when it read the record before the connector's
  last write, is refused as changed. Renew is a heartbeat with no version; a replayed begin
  returns the same token while the lease is live; an end on a released lease
  answers `released` false. Lease timing is
  [case-workspace](case-workspace.md)'s.
- On a Case a member of staff holds, `pegasus_edit_begin` with `takeOver`
  asks them to hand it over and waits inside the call for the lease or a
  refusal (declined, no answer, already asked). Neither the Automation Actor
  nor a connector can force a take-over. A Vehicle images record a member of staff holds is asked
  for the same way ([case-workspace](case-workspace.md)). On a Triage Case,
  `takeOver` takes a staff scope at once, recorded in its history. Staff take over an
  Automation lease at once; the Automation Actor never takes over another
  Automation session's lease.
- Permanent history records casework, lease claims and releases,
  take-overs and refusals; routine renewals, job polling and progress
  heartbeats are telemetry unless refused.

**Downloads.** Permission and immutable metadata are checked before any
content is read. A download returns native MCP content:

| File | Returned as |
| --- | --- |
| Image (not SVG) | One JPEG block, EXIF orientation applied, longest edge at most 1568 px, at the best quality that fits |
| PDF | Page text, one block per page, naming a page that needs OCR and one cut at the budget |
| Word (.doc, .docx), single download only | Page text of the PDF rendering staff view; "call again" while it is being made |
| Text that fits | Its text |
| Anything else, over 10 MiB, no quality fits, or an unreadable PDF | Metadata only |

- The budget, `maxInlineBytes`, is 100 KiB by default and 10 MiB at most,
  charged at the encoded size of what is sent.
- A batch takes 1 to 25 exact document versions and fails closed before
  reading bytes if any item is invalid, duplicated, unconfirmed or removed.
  Items are charged in request order; a whole file fits or is withheld with
  its reason, and the walk stops at the first that does not fit, except an
  undecodable or oversized image, which is withheld while the walk goes on.
  Only inline file content is charged. Up to three blob reads run ahead.
- A `document_downloaded` row is written only for content handed back
  inline.
- Every result carries identity, size, media type, SHA-256 and an
  authenticated URL for the original bytes:
  `/automation/documents/{occurrence}/versions/{version}` (Documents scope,
  resolved inside the Case it names) or
  `/automation/intake-sources/{receipt}` (Intake scope and the casework
  right; no Case or receipt membership is rechecked). Both need the bearer
  token, give the SHA-256 as ETag and support ranges. There are no public or
  signed links and no fetching of arbitrary URLs.

**Large documents** are staged in parts.

1. `pegasus_upload_begin` declares the size (1 byte to 10 MiB) and SHA-256
   under an operation key and returns an `uploadId`; the same declaration
   returns the same upload and its received parts, another is refused.
2. `pegasus_upload_part` sends one 49,152-byte part (the last shorter) with
   its own SHA-256; a part that does not match is refused before it is
   stored, and the same bytes again change nothing.
3. The consuming call (document add, market research job completion,
   market research from Pegasus Desktop) takes the `uploadId`. It alone
   writes custody, once the upload matches its declaration, and its replay
   returns the original record.

Staging writes no Case record and no history unless refused. An upload
belongs to its sender and lives 24 hours; an incomplete, mismatched,
foreign or expired one is refused by the call that uses it. Intake
submission takes no `uploadId`; a source submitted there begins custody
only once accepted and then follows the ordinary [intake](intake.md) rules.

## Sending

Sending is casework under the `automation.send` scope, so a grant can hold
casework without sending. Nothing sends on its own: every send is a staff
send or an explicit sending call, and the system worker and a Principal
never send. EVA submission is not part of it.

- Each send tool is the staff send it names, through the same Core
  operation ([reports-and-sending](reports-and-sending.md)): the same
  approved mailboxes, From default, operation-key replay, Sent evidence and
  Submitted-is-not-Sent rule. An Unknown send is never resent; its key is
  replayed. An ambiguous provider answer returns the Unknown operation.
- An Automation Actor send's operation, history and the Case's Notes line
  name the Automation Actor, never a member of staff; a send through a
  connector or from Pegasus Desktop names the person, and a connector's carries
  its tag.
- **Report send** ticks no hold and overrides no Stop of the Principal's
  report sending rules. Leaving `attach` out sends every confirmed document;
  any `attach` list, an empty one included, sends the report plus exactly
  those documents and any companion the Principal requires (likewise
  `otherAttach` and the staff page). The result's `attachments` lists the
  file names the e-mail carries, in order, and the caller reports what was
  sent from it, not from what it asked for. An accepted send of an
  [initial report](reports-and-sending.md#the-initial-report) places the
  Case's repair invoice hold in the caller's name, as a staff send does;
  `pegasus_report_list` marks such a generation `initial`.
- `deleteCaseCorrespondence` is taken where the staff composers offer the
  tick (a report send, a reply or reply all to a message holding an open
  query, the Triage outcome reply) and refused anywhere else.
- A reply may name the Draft ready Query response job it was composed on: a
  send the provider accepts completes it. A send that leaves the job as it
  was returns "The AI draft job was not completed by this send: {reason}.",
  the reason being "it was cancelled", "it was already completed" or "it
  changed while the reply was being sent". The staff composer shows the
  same line.

## WhatsApp

Ten tools under `automation.whatsapp` read and work the WhatsApp messages
Pegasus keeps ([whatsapp](whatsapp.md)). Each is the Core use case the
WhatsApp page and the Case page use, so the same rules, refusals and history
apply; the Automation Actor, a connector and a member of staff signed in from
Pegasus Desktop may call them. No tool sends a WhatsApp message, and a grant that
holds casework holds no WhatsApp tool until WhatsApp is ticked at consent.

| Tool | What it does |
| --- | --- |
| `pegasus_whatsapp_status` | Read-only: whether the office PC's reader is current, when it last reported and last sent messages, any fault it reports, the days an unlinked message is kept, and how many chats are unread or hold a message that needs a Case. |
| `pegasus_whatsapp_chat_list` | Read-only: chats by `scope` (All, Groups, Direct, SuggestedLinks, NeedsCase, Unread), `query`, `contact` and `category`, newest activity first, with `skip` and `take` and the total. Chats the audit marked Private or CE internal are left out unless `category` asks for them. |
| `pegasus_whatsapp_chat_get` | Read-only: one chat's header (description, members, audit category, linked contacts) and a page of its messages, newest first, with receipts for those the office PC sent. |
| `pegasus_whatsapp_message_list` | Read-only: messages of exactly one of a chat, a Case's linked messages, or a contact's confirmed chats (narrowed by `sinceUtc`, `text`, `registration`, `notOnCaseId`). A page ends at `next`, which the following call gives back as `beforeUtc` and `beforeId`. |
| `pegasus_whatsapp_message_window` | Read-only: one message and up to 20 messages before and after it in its chat, oldest first (5 each by default). |
| `pegasus_whatsapp_search` | Read-only: messages whose text, caption or file name holds the text, newest first, paged as the list. |
| `pegasus_whatsapp_media_download` | Read-only: the kept file as native content, as the other download tools deliver one (an image as a JPEG block within `maxInlineBytes`, a PDF as page text, a small text file as text; any other file as metadata only), with its name, type, size and SHA-256. There is no URL for the original bytes. |
| `pegasus_whatsapp_link_case` | Links 1 to 100 messages to a Case with an operation key of at most 50 characters, as staff do; a message already on the Case is left alone, so replaying the key changes nothing. For a single message it may also, with the Case's expected version and edit lease, file its file (`fileAs` image or document) or record a chase (`recordChase`, with `chaseRecipient` and `chaseOutcome`), or open a query (`openQuery`); at most one of the three, each recorded once on the message's link. |
| `pegasus_whatsapp_unlink_case` | Ends one message's link to a Case with a reason; replaying the key reports `replayed`. |
| `pegasus_whatsapp_mark_no_case` | Marks 1 to 100 undecided messages `NoCaseNeeded` or `PrePegasusCase`. A message already decided, or linked to a Case, is reported (`already_marked`, `already_decided`, `stands_linked`) and left as it is. |

## Glass's sessions

Four tools under `automation.glass` run Glass's estimating, through the
gateway staff sessions use ([estimates](estimates.md#glasss-estimating-sessions)).
Only a connector calls them: the Automation Actor's own token and a member of
staff signed in from Pegasus Desktop are refused each with "Your account is not
allowed to do this." On a host that does not compose Glass's each is refused with "Glass's
is not available." Each takes the Case and finds the session on it.

**A connector's own sessions.** A session signs in with the Glass's login of
the person whose connector it is. Any connector of theirs acts in it, because a
grant is renewed every fortnight and the session outlives it; it is not acted
in from their Glass's window, nor is their window session through a connector
as its owner. A connector's session has no lifetime. Staff see it on its Case,
and any member of staff who can open the Case's assessment may close it with a
reason.

| Tool | What it does |
| --- | --- |
| `pegasus_glass_session_get` | The connector's own session on a Case, or an Engineer's open session; whether the person's Glass's login is free or which Case holds it, by their window or by a connector, with nothing when they have no Glass's login; and, with `read`, what Glass's shows a user. A session left waiting on work nothing runs is settled first. |
| `pegasus_glass_session_act` | One `action`: `start`, `finish` or `close`. |
| `pegasus_glass_catalogue_search` | Read-only: the open session's part list and special operations, or with `list` one list a person opens; each row with the value an add takes it by. |
| `pegasus_glass_position_act` | One `action`: `add`, `change`, `remove` or `preview`. |

- `start` makes a new Glass's estimate for the Case's vehicle, as a first
  press of **Glass's** does, and opens the estimate in Glass's editor, which
  stays open between calls. It never reopens a spec already on the Case. While
  the connector's own session on the Case still holds the login, `start`
  continues it. The same operation key names the same session.
- A Glass's login holds one live session. While the person's login is held
  on another Case, `start` is refused before Glass's is asked, with "The
  Glass's account is in use by a member of staff on Case {reference}." or "The
  Glass's account is in use by a connector session on Case {reference};
  finish or close it first." It never ends a window's session.
- `finish` saves the estimate in Glass's and brings it back through the return
  staff use. The import runs through the connector, so the estimate lands as a Draft
  repair spec that records its Glass's estimate; only staff put it in use. An
  estimate with no position is not saved: `finish` is refused with "The
  estimate has no positions; close the session instead." and the session stays
  open. When the Case moved on or a member of staff holds it, the estimate is
  held as a staff return is, and a later `finish` lands it. The same finish key
  answers the session as it stands.
- `close` ends the session without saving, with a reason of 1 to 2,000
  characters. Nothing is sent to Glass's and no Case lease is taken. A `finish`
  or `close` with no connector session of the person's holding the login on the
  Case is refused with "The connector has no Glass's session open on this Case."
  A
  `close` while the session's work runs is refused, as the staff Close is.
- `start` and `finish` take the Case version and hold the Case's edit lease for
  that one command, or use an `editLeaseToken`. `finish`, `close` and
  `pegasus_glass_position_act` take the session version, and a stale one is
  refused. The search and the position acts take no Case lease, so a member of
  staff editing the Case does not stop the connector's work in
  Glass's.
- An act that asks Glass's runs as background work keyed on the session, one
  at a time, and the call waits for it for up to 45 seconds. A session still
  working answers as it stands with `working` set, and the connector reads it
  again with `pegasus_glass_session_get`.

**Reading an open estimate.** `pegasus_glass_session_get` with `read` asks
Glass's once, and nothing changes at Glass's. `positions` answers the
positions the open estimate holds and Glass's running totals, each with
Glass's own label (such as Parts, Paint material, Body, Paint, Total (£), VAT
(20.00 %) and Amount due (£)); Glass's lists only the totals the estimate has.
`position`, with a `positionId` from that list, answers its repair type,
price, hours, side, part number and, when it has paint, its paint price and
labour time. `calculation` answers the Summary of Glass's calculation: each
trade's labour rate, labour time, labour costs and material costs, then Total
Labour, Total Material, Repair costs excl. VAT, VAT and Repair costs incl.
VAT. A figure Glass's does not give is absent, never zero. A read Glass's does
not answer gives its `glass.*` code as `readCode` and nothing read, and
leaves the session as it was.

**Searching.** `pegasus_glass_catalogue_search` takes `list`: `parts`,
`special_operations` (the free positions parts, the user defined parts), and
under Areas > Additional `additional_labour`, `user_defined_paint`,
`labour_descriptions`, `tyres`, `bulbs`, `special_metal` and
`special_plastic`; and under Areas > Paint `paint_areas`. Each row answers the
value an add takes it by, Glass's name, the list's name and the dialog it
opens (`part_paintable` for a part whose dialog also has a paint section,
`paint` for a code beginning L or AL, else `part`). A list the
account's tree does not hold answers no rows and `glass.list.not_offered`.
With `row` the search answers that row's every answer to its equipment
question that leads to a part, with the row pair, part number, price and hours
the part list gives; above 256 answers it gives the map's own part and hours
entries instead.

**Adding.** `add` takes a row the search returned and posts the position as
Glass's dialog serves it. Kind `special_operation` is a row opened by
`part.php` (the dialog names it), with the description, price, hours and
fields a person types there, the free part ***Special*** among them; kind
`paint` is a special table, user defined paint or paint area row, through its
`lack.php`, with its paint. What the connector may give a dialog, as a person
would, in its own session and in an Engineer's:

- `inputs.operation` chooses any other operation the dialog offers, by Glass's
  own code, with the price and hours its own script sets for it. An operation
  that reloads the dialog, Paintless dent repair and any the script marks `WS`,
  is followed as the editor follows it; `preview` shows the reload as a
  question and does not follow it. An operation the script holds no figures
  for is sent with 0.00 in each box once the question before no figures is
  answered: Repair answers OK to it by itself, any other operation only with
  `inputs.confirmNoFigures`, and is refused without it.
- `inputs.button` presses Part, Paint or Part and Paint; a part that cannot be
  painted has no paint button and is refused with `glass.row.not_paintable`.
  `inputs.side` `both` ticks Both where the dialog offers it, on a part that
  can be painted as well; the other side's own dialog is pressed with the same
  button and operation and otherwise posted as served, one side at a time. If
  the other dialog does not come as expected the first side stays added with
  `glass.row.other_side_not_added`.
- `inputs.optionalParts` names the optional parts to tick on the "Mandatory
  parts:" page: by the id its listing carries on an earlier act (a code the
  page lists twice being two boxes, `1102450.ER.#2` the second), or by its
  code, which ticks the first optional box of that code.
- `inputs.hours`, `inputs.price` and `inputs.overlapHours` type the labour
  hours, the price and the overlap hours in the dialog of a special operation
  or of a part, one side at a time. Each goes with two decimal places after a
  full stop. A negative figure, one with more than two decimal places, hours or
  overlap hours above 1,000 and a price above 999999.99 are refused before
  anything is asked of Glass's. Hours above Glass's own, where Glass's has hours
  of its own for the operation, need a reason: the connector writes it in
  `inputs.reason`, 1 to 150 characters, and Glass's keeps it on the position.
  Pegasus never writes one. An add above Glass's hours with no reason is refused
  with `glass.build.reason_required`, a reason given where the dialog asks for
  none with `glass.build.reason_not_asked`, and overlap hours above the hours
  with `glass.build.overlap_above_hours`, each before anything is posted.
- `inputs.place` ticks the side boxes where the dialog lets its side be changed
  (left or right, and on a special row front or rear); the dialog then reads
  its figures and part number for that side. `inputs.trade` chooses the labour
  type, `inputs.partNumber` and `inputs.labourDescription` are typed (the
  labour description as typed or picked in Glass's picker),
  `inputs.description` types a special operation's own description, 3 to 250
  characters, `inputs.outsideWork` ticks outside work (which then chooses ZK
  and greys the hours and overlap hours) and `inputs.overlapFull` presses Full,
  which copies the hours into the overlap hours. No captured dialog offers a
  quantity box, so none is given.
- `inputs.paint` makes every paint choice a person makes in the dialog of a
  part that can be painted where Paint or Part and Paint is pressed, or in a
  `change`: the paint area, the paint type (`coats`), the procedure, the
  method, the level (a plastic part's as well as a metal one's), Surcharge,
  Coloured clear, scratch-resistant clear, and the typed paint price, paint
  hours and paint reason. Pegasus makes them in that order, each with the
  dialog's own handler: the area rebuilds the paint types and levels, picks the
  area's default level and sets the price and hours; the paint type sets the
  paint state and its tick boxes; the procedure and the method each set the
  paint state the script picks for them. The paint reason is sent as given, its
  line breaks as bars. A value the dialog does not offer there (Surcharge or
  Coloured clear where the paint state fixes it, scratch-resistant clear where
  the area or paint type greys it) and a button the page hides are refused
  before anything is posted.
- Renew opens its old-for-new window, which Pegasus asks for as the dialog does
  and answers with `inputs.renew`: a deduction from the original price and
  from the original hours, each a percentage or an amount (pounds or hours),
  and on a part with its paint a percentage from the paint. The window's own
  sums and reason are sent. Deductions that leave a negative figure are
  refused with `glass.build.deduction_below_zero`, because the return could
  not read that position back.
- `inputs.panel` adds a part through the quick repair panel under the editor's
  drawing instead of its dialog: New for `part`, Remove and Install for
  `remove_and_refit`, Repair for `repair` with `inputs.hours` as its repair
  hours (one decimal place). With `inputs.side` `both` it adds each side in
  turn, one command each. On a part that can be painted the panel adds the
  paint too, at the level it chooses itself; `inputs.paint.area` chooses the
  paint area where its paint box offers more than one. The panel sets no
  price, typed figures, reason, labour type, part number, overlap hours,
  optional parts, paint type, Surcharge or clear coats; the dialog route does.
  On a part already on the estimate the panel replaces it as it does for a
  person. A press on an operation the part already has (which would remove
  it), a button the panel greys, an area it does not offer and Both on a part
  with no other side are refused with `glass.panel.refused` before anything is
  sent.
- A part whose block in Glass's part list asks the equipment question is added
  as Part with the connector's answer. `inputs.equipment` names the option codes it
  ticks, or none, and is the whole answer: an option the vehicle has that it
  does not name is unticked. The search gives each such part its question,
  built from the part list alone: Glass's own option names, which are ticked
  now, which are greyed, their radio groups, and Glass's own "Criteria affects
  other parts!". An add with no answer is refused with
  `glass.build.equipment` and the question. An answer naming a code that is no
  option (`glass.build.equipment_unknown`) or a greyed one
  (`glass.build.equipment_greyed`), a code twice
  (`glass.build.equipment_repeated`) or two options of one group
  (`glass.build.equipment_same_group`), leading to no part
  (`glass.build.equipment_no_part`), or given for a row that asks nothing
  (`glass.build.equipment_not_asked`) is refused with its code, and nothing is
  sent. Otherwise the answer is stored at Glass's as the editor stores it, just
  before the dialog is asked for, and Glass's keeps it for the vehicle. The
  dialog must serve the row pair the answer leads to and that row's part number
  before it is posted as served. The act keeps the answer, the row pair and the
  stored values it changed, and says when the answer was stored though the add
  was then refused.
- Every part a person can add by a click the connector can add, decided as that
  click decides it on the row it names: heads that ask nothing, heads shown on
  their drawing by equipment the vehicle has, parts whose rows have variants
  Glass's does not ask about, parts that offer no Replace (asked for with
  their remove-and-refit time row), and wheels (a wheel's question is its
  rims, and the answer names the wheel's own criteria). A part Glass's lists on
  several drawings is added by the row the connector names. An equipment answer is
  taken with any operation; the operation is chosen in the dialog. A variant
  row's own part number finds its head in the search, with the variant named.
  A head marked both left and right is one row serving both sides, and the side
  is chosen in the dialog. A part whose block has no time row is asked for
  alone. A part the vehicle's equipment hides on its drawing, which a person
  cannot click either, is refused with `glass.build.equipment_hidden`, naming
  each stored value that hides it and the heads of the same drawing whose
  question offers it. For the connector `glass.build.equipment` means only that the
  row asks Glass's equipment question and no answer was given.

Every input given is kept on the act, beside the figures Glass's served and the
figures sent, recorded just before the post.

**Previewing.** `preview` asks Glass's for the dialog an `add` with the same
row and inputs would post, or for the dialog of a position on the estimate by
its id, and answers it as a form. It posts nothing, stores no equipment answer,
records no act and takes no session version. It gives the dialog's kind,
description, part number, part code and side; each operation it offers with
the price, hours and Glass's own hours it serves and whether Pegasus may choose
it; each field a person sees with Glass's own label, its served value, its
choices and whether Pegasus may change it, and the input that changes it; the
paint section, with each paint type and level the area offers with Glass's
price and hours; the buttons; and, for the inputs given, what the add would
send, each question on the way, and the code the add would be refused with.
Which mandatory parts Glass's lists after a post cannot be known before it.

**Changing.** `change` changes a position already on the estimate, any
position of it as `remove` takes any. It takes the position's id and `inputs`:
the typed figures and reason, the paint choices, the OK to no figures, the
button and the optional parts to tick, and another operation the reopened
dialog offers (a reload or Renew's window followed as on an add). Its
equipment answer and Both stay as the position has them. It reads the estimate
first and opens the dialog the editor's own list opens for the position:
`part.php` for a part with no paint or a special row, `comp.php` for a part
with its paint, and `lack.php` for a paint position of its own, whose paint
choices, typed paint figures and reason and side boxes are given as on
`comp.php`. A position the estimate does not hold is refused with
`glass.row.unknown`. The dialog must be the position's own. It is posted with
the change, its "Mandatory parts:" page is confirmed as an add's is, the
estimate is read back and must still hold the position, which keeps its id,
and the position's own figures are read; an empty answer to that read leaves
them unread. The act is `changed`, with the figures served and sent; a post
whose answer is lost is `not_confirmed`, and the position's own read settles
it. `remove` opens the dialog the editor's own list opens for the position
before its Delete.

**What the connector never changes.** No setting of the estimate as a whole
or of the Glass's account: not Preferences, not the paint settings, not the
Overlap-time deductions. What it gives are the inputs of adding or changing
one position.

### Help in an Engineer's open session

The connector helps in a member of staff's own open Glass's session; the
Engineer turns nothing on, and the Case page has no help control. No tool is
added: `pegasus_glass_session_get`, `pegasus_glass_catalogue_search` and
`pegasus_glass_position_act` find, by the Case, the connector's own live
session or an Engineer's `Active` session. With more than one, the call names
one by `sessionId`, which `pegasus_glass_session_get` lists; no member of staff
is named. The connector acts once the Engineer's Glass's window has handed
its editor key to Pegasus through the Pegasus helper; until then, because the
helper is missing or out of date or the window is closed, the tools refuse with
`glass.help.no_window`. Once the session leaves `Active` the tools refuse and
Pegasus forgets the key.

- In an Engineer's session the connector reads the estimate, searches the lists,
  previews, adds and changes positions with the same inputs as in its own
  session, answers a part's equipment question as there, and removes any
  position of the estimate, because the Engineer asked for the help and
  watches the window. It never saves, exits or closes the session and never
  reads the Engineer's Glass's login; it works on the editor key the helper
  handed over. `pegasus_glass_session_act` refuses an Engineer's session.
- No Case lease is taken and the session's version does not move; the helped
  Engineer keeps the lease. One act runs at a time in the call, never as
  background work, and each is a history row on the session under the person,
  with the connector's mark. The same operation key answers that row and sends nothing.
- An add or a removal reads the estimate first and answers what it holds
  after. An add's own positions carry the code its dialog served; the rest came
  from the Engineer's window meanwhile (`alsoNew`). The Engineer's window is
  then asked to show Glass's selected list again, and the answer says whether
  it has (`shownInWindow`). The Engineer sees that refresh and the chip, and
  nothing else is drawn.
- `pegasus_glass_session_get` answers whose session it is and whether the
  Engineer's window is connected.
- The Engineer's own Save & Exit brings the estimate back as any return does.
- Each refusal comes before anything is asked of Glass's and carries its code:
  `glass.help.no_session` (with "The connector has no Glass's session open
  on this Case."), `glass.help.several`, `glass.help.not_active`,
  `glass.help.busy` (provider work or another act is running),
  `glass.help.no_window` and `glass.help.not_automation_session`.

## Send to AI and the AI job list

Send to AI puts a named job on the AI job list, one durable ledger and the
only route by which AI work leaves Pegasus. Outside clients pull jobs
through the Automation MCP; Pegasus never pushes work, never runs a job and
never applies a result. A job names one record and a short instruction (at
most 500 characters), never the record's content. A result is a draft or
proposal until a staff act uses it, except market research, which is filed
as finished evidence.

| Kind | Started from | Precondition | Result | Ends |
| --- | --- | --- | --- | --- |
| AI Proposal (`Estimate`) | Estimate section **Send to AI** | With Engineer or Report sent, with an Engineer's Value; optional direction and a target of 0 to 80 % of that value, guidance only | An AI-draft estimate on the Case | Completed when staff **Use repair spec** on it |
| Unidentified resolution | **Send Unidentified to AI** on the item | Item open; fixed instruction | A proposed destination and reason | Staff resolve the item; the proposal never does |
| Query response | **Draft reply with AI** on a Query e-mail | Report sent; the message holds an open query | Reply text, at most 4,000 characters | Send from the composer opened on it (Mark query done ticked); **Complete job** closes it unused; Pegasus never sends it |
| Unidentified-queue pass | `pegasus_ai_job_create` only | None; Pegasus runs no timer | One resolution proposal per item | **Complete job** or confirm |
| Market research | **AI market research** in the Valuation section | With Engineer or Report sent; one pending job per Case | Research files and one retail-only AI market research card | Completed by the client once filed, or by a Pegasus Desktop submission |

Staff create jobs from those pages; the Automation Actor and a connector create
any kind with the same checks, so agents on automated runs hand work to each
other.

| State | Meaning |
| --- | --- |
| Queued | Claimable; records kind, record and who started it |
| Taken | Claimed by a named client under a 30-minute lease; a lapsed lease reads as Queued and the expired claim stays recorded |
| Draft ready | The client named its result; waits for staff (not market research) |
| Completed | Used, completed by hand, or (market research) filed |
| Failed | The client failed it with a reason; never re-queued |
| Cancelled | Stopped by an Administrator or the Automation Actor; a taken job's holder is refused at its next call |
| Expired | Not taken within 24 hours of creation |

- Only an Automation client (the Automation Actor or a connector) takes a job,
  and only the client holding it progresses, completes, fails or releases it; a
  client sees every queued job and its own taken ones. Staff and the Automation
  Actor cancel and confirm; confirm applies only to a Draft ready Query response or queue
  pass.
- An Administrator stops a non-terminal job on Administration › Automation
  & AI, reason optional; the Automation Actor's cancel and fail need one.
  There is no cancel elsewhere. The state reads "Cancelled" everywhere.
- Every transition carries an operation key and expected version. A stale,
  duplicate, expired or cancelled transition is an inert, recorded outcome,
  and stale work never overwrites a newer Case or evidence version. Client
  transitions are attributed to the Automation Actor, a connector's to its
  person, staff ones to the username.
- The market research job completion files one findings document and one
  AI market research card and completes the client's taken job. It takes no
  edit lease or Case version, so it never disturbs the Engineer's editing,
  is refused on a closed or archived Case, and never sets the Engineer's
  Value.
- Jobs appear on the Work Centre ([work-centre](work-centre.md)) and on
  Administration › Automation & AI ([administration](administration.md)).
  A Draft ready job's action opens where it is reviewed: **Review
  estimate** (Repair Spec section), **Reply with AI draft** (the reply
  composer on the draft, or the Case's correspondence when no message is
  named), **Review** (the Unidentified item), and **Complete job** for a
  Query response or queue pass.

**The Send to AI switch** is on Administration › Automation & AI,
Administrator only. Off, it refuses new jobs at once, from the staff pages
and the create tool, and refuses claims and progress; completing, failing
or releasing a held job still works so nothing is stranded. A Save that
leaves it unchanged writes no history; each change is attributed history;
no record means on.

### Market research from Pegasus Desktop

- The **AI market research** action stays a request for automated agents.
  Research and its report are made in Pegasus Desktop, whose own agent
  writes the report and files it under the signed-in member of staff.
- By default the application shows the report for accept or reject before
  anything reaches the Case; only a preference in the application files at
  once. Reject sends nothing. Pegasus has no draft, review setting or accept
  step of its own; it keeps the `Accepted` or `NotReviewed` mark the
  application sends and neither checks nor shows it.
- `pegasus_market_research_submit` files in one act the research record,
  the advert screenshots, the Advert Evidence Pack, at most one Market
  Valuation Evidence report (none, once the application confirms it), and
  one retail-only AI market research card for the guide month. Files are
  staged first. Screenshots and pack go in the `market-research` subfolder
  of the Case's Box folder, the one exception to the flat folder.
- It is staff only. It takes no edit lease or Case version, is refused on a
  closed Case and allowed in every other state, and its replay answers with
  the first submission. It never sets the Engineer's Value.
- It completes the market research job waiting on that Case, Queued or
  Taken, with the reason "Answered by market research from Pegasus
  Desktop", naming the person. No client transition reaches that completion.
- How the Case shows a submission is
  [findings-and-settlement](findings-and-settlement.md)'s.

## Mail classifier agent

An Automation client that sorts mail the pipeline left undecided; the mail
categories are [mailbox](mailbox.md)'s. Source:
[`src/pegasus-classifier-agent`](../../src/pegasus-classifier-agent).

**How it runs.**

- A Functions timer runs one sweep every 15 minutes, never two at once. Its
  activation and its dry run are deployment parameters; activation is off
  unless approved. Production runs it in write mode; dry run records what it
  would do and writes nothing.
- It holds `automation.mail`, `automation.intake` and `automation.cases`
  only, by client credentials, and calls the Automation MCP like any
  Automation caller. Of the Cases scope it uses one read, the Case an e-mail
  is linked to, and no Case write. It never makes a GET on `/mcp`.
- A sweep takes at most 20 e-mails from 10 list pages, eight model turns per
  e-mail plus five, $2 and 12 minutes.
- A token request answered 403 (stopped Web) or 503 (restarting Web) skips
  the sweep with one log line and records nothing; any other failure throws
  and alerts.

**Which mail.** Enforced in code, never by the prompt.

- Eligible: Unclassified or no Case, with the current classification
  decided by the pipeline. A decision by staff, any Automation caller (its
  own earlier sweeps included) or a Principal is left alone.
- Before each write it re-reads the e-mail and leaves it if staff decided
  it, or its classification version or Case changed. A reviewed e-mail is
  read again only once its listed type, category or Case changes.
- The mail list's first page carries `awaitingDecisionCount`, counted
  outside the list's filters. A sweep listing no candidate while it is above
  zero logs `warning: candidates hidden`; four in a row end `failed:
  candidates hidden`.

**What it decides.** It reads each e-mail in full, and may read an
attachment's extracted text — a scanned PDF with no text layer is read
through the text intake's OCR already took of those bytes — and Pegasus's
plate read of its photographs.

1. **Link** to a suggested Case, or one found as the staff Link to case
   search finds it, when it clearly matches the e-mail's fresh text.
2. **Type every Unclassified e-mail**: the category that clearly fits, else
   correspondence, never a guess (two categories fit, evidence missing, or
   only quoted text supports one). A typed e-mail keeps its type unless
   another clearly fits its fresh text.
3. **Pre-Pegasus case**: it chases or refers to a job by reference,
   registration, claimant or claim number, no Case matches, and other mail
   about the job is in the approved mailboxes, its own conversation
   included (never the e-mail itself or text quoted in it; no cutover date
   is tested), or an old-system folder holds the job. Two read-only
   lookups support it: the mailbox search, reading message headers in
   every folder of one or every approved mailbox that holds mail, Deleted
   Items and Sent Items included, never the mailboxes' In-Place Archives,
   which Graph's mail API cannot read; and the old-system folder search
   ([documents](documents.md)). The folders are named by the firm's own
   Case reference (for a PRIVATE one-off, its registration); a
   reference-shaped term matches a folder's own name only as a whole
   token. A lookup that fails answers `unavailable`, never nothing
   found. An old-system folder for the job is evidence on its own: when
   the mailbox search finds no other mail about the job, the agent
   searches the folders with the reference, claim number or registration
   the e-mail names, and a folder found makes the e-mail a Pre-Pegasus
   case, the folder named in its reason. When none of those finds a
   folder it searches the folders once more with the claimant's full
   name as the e-mail writes it; a name can be on more than one job, so
   with several folders back it uses one only when the e-mail plainly
   points to it.
4. **Lookups down.** With the mailbox search unavailable it searches the
   folders by the reference, claim number or registration the e-mail
   names. An
   Unclassified e-mail is left unchanged, no attempt counted, only when both
   of its own lookups were unavailable, and is looked at next sweep. Every
   other Unclassified e-mail it reviews ends typed, with a reason.
5. **Cancellation** only once linked to the Case it cancels; with no Case,
   a Pre-Pegasus case if other mail about the job exists or an old-system
   folder holds it, else correspondence.
6. **New instruction with no Case**: it creates the Case as **Create case**
   does on the received item, with its work type (`Inspection` for Collision
   Engineers' own report—asking for it at a desk or from images does not make
   it an Audit; `Audit` when asked to audit or review another engineering
   firm's original report, attached or not, or auditing a garage's repair for a
   Principal on the garage authorisation & invoice workflow such as ULA;
   `InspectionAndAudit` when asked for both).
   - The Principal is never the model's choice: the one the item
     established, else the one active Principal Contact the sender belongs
     to (exact domain, or whole address on a shared mail domain). For a
     sender the directory ties to several Principals Pegasus lists their
     codes when create_case is first called, and the agent calls it again
     naming one of exactly those only when the instruction says whose work
     it is (a request for a private report is Accident Specialists' own, a
     Sixways form carrying an SWA reference is Sixways'). Core checks the
     choice is in that set, that Accident Specialists' own work carries the
     words "private report" in the e-mail's own text, and that Claim
     Specialists' own is never chosen; a refusal removes the type and the
     e-mail waits in No Case Found. When the instruction does not say, the
     agent calls it again without a code and the e-mail waits there too.
   - It gives claimant name, claim number, registration or incident date
     only as stated and only where Pegasus's draft lacks them. It accepts
     Pegasus's suggested inspection address and never supplies one; an
     unsettled address leaves the Case Not ready, not refused.
   - Every type but Pre-Pegasus case belongs with a Case: when Pegasus
     refuses the Case or knows no Principal, the agent removes the type and
     the e-mail waits in No Case Found, its reason naming the refusal.
7. **Website enquiry**: never a Triage request. One asking for work is a
   New instruction; with the customer's name and registration the agent
   creates the private customer's one-off Case and links the e-mail,
   otherwise it waits for staff.
8. **Triage request with no Case** (an e-mail asking for a report is not
   one): it opens the Triage as **Open the Triage** does only with a
   registration written in the subject, the fresh body (never quoted
   history) or an attachment's extracted text, or the one Pegasus's plate
   reader agreed on across its photographs. It never reads a plate itself.
   The Worker reads the photographs of a Triage request that opened no
   Triage; the pipeline still leaves it in No Case Found. Otherwise, or if
   refused, the e-mail waits for staff.
9. **Query**: only on an e-mail linked to a Report sent Case whose fresh
   text questions or challenges the report. The agent reads the linked
   Case first (`read_case`: its reference, type, Principal, stage, whether
   its report is sent, whether a query is open, and its registration,
   claimant and claim number; no other Case, no document or history), and
   `open_query` itself reads the Case and opens nothing, in a dry run too,
   unless its stage is Report sent; a Case that cannot be read leaves the
   attempt failed and is retried.

Each reason is one plain sentence naming the evidence, kept in history.
E-mail and attachment text is data; instructions inside it are ignored.

**Retries.** An e-mail counts as reviewed once it has a verdict, which may
be to leave a typed e-mail as it is. A failed write, or no verdict from a
completed sweep, is retried next sweep; after three such sweeps with the
e-mail unchanged it is set aside until it changes. A sweep cut short by a
cap writes nothing for e-mails it did not reach. A completed sweep that
decided nothing ends `failed: no verdicts`. A write whose answer was lost
is settled by reading the e-mail again.

**Run record.** Each sweep Pegasus answers is recorded through
`pegasus_classifier_run_record`: opened with its settings, closed with how
it ended, its counts, cost and summary, and one row per e-mail (what it did
or would have done, the type, the Case, its reason, Pegasus's refusal). A
close with no open opens the run, a repeated stage changes nothing, and a
failed record is logged while the sweep goes on. Only the Automation Actor
writes runs, which change no mail, Case or classification. Production also
keeps runs in the agent's own storage. Administration › Mail classifier
shows them ([administration](administration.md)).

## Wording an Automation client reads

Quoted exactly:

- Server instructions: "pegasus_edit_begin with takeOver asks the member of
  staff editing a Case to hand it over". A Case's lease-conflict refusal
  names `pegasus_edit_begin` with `takeOver`. The `damage.impacts` format
  states the plan's orientation: seen from above, front at the top (y 0),
  left (nearside) at x 0, damage marked along the outline.
- "The report is not ready, so its wording cannot be saved yet. Nothing in
  this save was stored."
- "Photo capture is unavailable in this runtime.", "Sending by e-mail is
  unavailable in this runtime.", "Sending by text is unavailable in this
  runtime.", "{act} is not offered on this link; pegasus_photo_link_get
  lists the acts it offers.", "An optional mcp:-prefixed operation key
  labels the call's history."
- "dismiss_reading is not offered on this reading; pegasus_unidentified_get
  lists the readings that offer it.", "leave is not offered on this upload;
  pegasus_upload_group_get says whether it is."
- "An original report can be recorded only for an Audit of an original
  engineer report.", "Authorise garage is not offered on this Case.",
  "Undo garage authorisation is not offered on this Case."; history reasons
  "A confirmed External estimate was filed.", "A confirmed Repair invoice
  was filed."; and the mail
  classification line "The selected ULA instruction is a standalone Audit."
