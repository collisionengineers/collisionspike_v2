# Automation

Automation is how programs work in Pegasus. One MCP server, the Automation
MCP, serves two kinds of caller: the Automation Actor, which outside AI
clients (a claude.ai connector, the mail classifier agent, scripted callers)
act as, and a member of staff signed in from Pegasus Desktop, who acts as
themselves. Staff hand work to outside agents through **Send to AI**, which
puts a job on the AI job list. Administrators consent to connectors, stop
the Automation client and switch Send to AI on and off.

## In short

- Every tool calls the same Core command a member of staff would, with the
  same lease, version, operation-key and history guards. Automation adds no
  business rules of its own.
- The Automation Actor does any casework a member of staff can, sending
  included, except putting an estimate in use and running a Glass's
  session. It has no management authority.
- A member of staff signed in from Pegasus Desktop acts as themselves, with
  their own role, under their own name; what the assistant files stays
  marked AI.
- Pegasus never runs AI work and never applies an AI result on its own.
- Stopping the Automation client refuses every Automation call at once and
  releases every lease Automation holds.

## The Automation Actor

- One named, vendor-neutral actor, shown as **Pegasus Automation Actor**,
  with its own authentication, identity and permanent history. It never
  impersonates staff.
- It holds the casework right only: no Administrator, configuration,
  credential, cloud, release or deletion authority. No tool reaches a
  `Manage*` right.
- One Automation client registration issues its tokens: by client
  credentials for scripted callers such as the classifier agent, and by
  authorization code with PKCE and refresh tokens for an outside connector,
  offered only where exact redirect URIs are configured.
- Each connector grant has its own durable identity; history keeps the
  grant, the shared client id and the approving Administrator apart. Every
  token names the Automation Actor, never the Administrator who consented.
- Its calls are recorded in the Action logs area **Automation**; a lease
  it held is named in a take-over's history as AI.

## The server, scopes and consent

- One MCP server, `pegasus-automation`, at `/mcp`, on in every deployed
  estate. It takes POST only; GET and DELETE answer 405. A staff cookie is
  never accepted there or on the content routes.
- A token needs the Automation audience and at least one scope. The
  server's metadata lists all seven scopes, so a connector asks for all of
  them and the Administrator decides which its grant holds.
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

The edit lease tools take the scope of the record they hold: Cases for a
Case, Received files for a Triage Case or a Vehicle images record. The
client's one identifier fact reads "Client identifier".

**Consent.** For the Automation client, `/authorize` is a consent page only
an Administrator with the manage-automation-clients right may answer.

1. An unregistered redirect URI, a missing PKCE challenge or a stopped
   client is refused before consent.
2. Each requested scope has its sentence and a tick box, ticked by default.
   The grant holds the scopes left ticked; approving with none ticked is the
   refusal the Refuse button records.
3. Either answer is permanent history, with the scopes granted.

**Tokens.** Access tokens last 10 minutes. A connector's refresh token
lasts 14 days from consent and does not slide, so a connector re-consents
at least fortnightly. A restart or a new replica keeps valid tokens valid,
and an expired or wrong-audience token fails before any tool runs.

## Stopping automation

The Stop / Start automation control on Administration › Automation & AI is
the Automation client's kill switch and the emergency control.

- A stopped client is refused before any tool or content route runs, with
  one security event, `automation_client_disabled`, on `/mcp`, the content
  routes and `/connect/token`. A token request Pegasus cannot attribute to a
  client is recorded as `automation_token_rejected`.
- Stop releases every Case lease and Triage or Vehicle images scope
  Automation holds. Stop's own history entry records what it released; no
  record gains history of its own. Switch, release and history commit
  together or not at all.
- A send in flight when the client stops fails as
  `staff_send_authorization_lost`: the kill switch is the Automation
  Actor's current-sender check, read wherever a staff send re-reads the
  staff account.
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
  token holds all seven scopes.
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

**Acting as the member of staff.**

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
  market research ([below](#market-research-from-pegasus-desktop)); only the
  Automation Actor records a classifier run.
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
  never runs a Glass's session, which uses a member of staff's own Glass's
  account. No tool exposes Glass's credentials; Get valuation uses Pegasus's
  own valuation account and is not a session.
- Every staff casework act has a tool. A tool takes what the staff page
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
  basis card.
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
- No AI proposal or background service changes Case state directly.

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
  write under an Automation lease keeps the lease, so one token carries the
  whole piece of work. Renew is a heartbeat with no version; a replayed begin
  returns the same token while the lease is live; an end on a released lease
  answers `released` false. Lease timing is
  [case-workspace](case-workspace.md)'s.
- On a Case a member of staff holds, `pegasus_edit_begin` with `takeOver`
  asks them to hand it over and waits inside the call for the lease or a
  refusal (declined, no answer, already asked). The Automation Actor cannot
  force a take-over. On a Triage Case or Vehicle images record, `takeOver`
  takes a staff scope at once, recorded in its history. Staff take over an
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
  name the Automation Actor, never a member of staff; a send from Pegasus
  Desktop names the person.
- **Report send** ticks no hold and overrides no Stop of the Principal's
  report sending rules. Leaving `attach` out sends every confirmed document;
  any `attach` list, an empty one included, sends the report plus exactly
  those documents and any companion the Principal requires (likewise
  `otherAttach` and the staff page). The result's `attachments` lists the
  file names the e-mail carries, in order, and the caller reports what was
  sent from it, not from what it asked for.
- `deleteCaseCorrespondence` is taken where the staff composers offer the
  tick (a report send, a reply or reply all to a message holding an open
  query, the Triage outcome reply) and refused anywhere else.
- A reply may name the Draft ready Query response job it was composed on: a
  send the provider accepts completes it. A send that leaves the job as it
  was returns "The AI draft job was not completed by this send: {reason}.",
  the reason being "it was cancelled", "it was already completed" or "it
  changed while the reply was being sent". The staff composer shows the
  same line.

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

Staff create jobs from those pages; the Automation Actor creates any kind
with the same checks, so agents on automated runs hand work to each other.

| State | Meaning |
| --- | --- |
| Queued | Claimable; records kind, record and who started it |
| Taken | Claimed by a named client under a 30-minute lease; a lapsed lease reads as Queued and the expired claim stays recorded |
| Draft ready | The client named its result; waits for staff (not market research) |
| Completed | Used, completed by hand, or (market research) filed |
| Failed | The client failed it with a reason; never re-queued |
| Cancelled | Stopped by an Administrator or the Automation Actor; a taken job's holder is refused at its next call |
| Expired | Not taken within 24 hours of creation |

- Only the Automation Actor takes a job, and only the client holding it
  progresses, completes, fails or releases it; a client sees every queued
  job and its own taken ones. Staff and the Automation Actor cancel and
  confirm; confirm applies only to a Draft ready Query response or queue
  pass.
- An Administrator stops a non-terminal job on Administration › Automation
  & AI, reason optional; the Automation Actor's cancel and fail need one.
  There is no cancel elsewhere. The state reads "Cancelled" everywhere.
- Every transition carries an operation key and expected version. A stale,
  duplicate, expired or cancelled transition is an inert, recorded outcome,
  and stale work never overwrites a newer Case or evidence version. Client
  transitions are attributed to the Automation Actor and the client name,
  staff ones to the username.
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
   does on the received item, with its work type.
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
  was filed.", "The recorded Outcome needs no repair invoice."; and the mail
  classification line "The selected ULA instruction is a standalone Audit."
