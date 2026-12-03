# Architecture

How Pegasus is built and hosted, where each concern lives in the source,
and the technical choices in force, for anyone changing source,
infrastructure, CI or the release route. Feature behaviour is in
`docs/product/` (for example [cases](product/cases.md)); budgets, migration
classes and verification policy in [engineering](engineering.md);
procedures in the [runbook](runbook.md) and skills; estate facts in
[operations](operations.md).

## In short

- One .NET 10 modular monolith: Core holds policy and ports, Infrastructure
  implements the ports, Web and Worker compose both.
- Production is Azure only, in UK South: a B2 App Service for Web, two Flex
  Consumption apps (Worker, classifier agent), one Azure SQL S0 database,
  Storage, Key Vault, Document Intelligence and Communication Services.
- SQL holds state and history, Box holds files, and Blob holds only
  transient bytes and rebuildable caches.
- Releases go out from an authorised workstation with azd and Bicep; CI
  tests and never deploys.

## What runs

### Deployables

| Deployable | Source | Host | What it does |
| --- | --- | --- | --- |
| Web | `src/Pegasus.Web` | App Service Web App, Linux, .NET 10, one instance on a Basic B2 plan | Staff UI, Automation MCP and its OAuth server, Principal API, photo capture surface, Graph webhook, mail send, report rendering, guide valuations, Experian and Glass's work |
| Worker | `src/Pegasus.Worker` | Functions Flex Consumption, .NET 10 isolated, 2 GB, one always-ready instance, at most five on demand | One queue function for intake and external work, its poison handler, and three one-minute timers: pending-work recovery (with the due-work sweep, mailbox recovery and mail tidies), staged-artifact reconciliation, Sent-evidence polling |
| Classifier agent | `src/pegasus-classifier-agent` | Functions Flex Consumption on its own plan, Node 22, one instance | Every 15 minutes classifies and links mail that is Unclassified or has no Case, by calling `/mcp` as the Automation client; a dry-run setting makes it change no mail (its run is still recorded) |

### Azure resources

All in `rg-pegasus-prod`; names and identities are in
[operations](operations.md).

| Resource | Configuration |
| --- | --- |
| Web plan and Web App | Linux B2, Always On, HTTPS only, TLS 1.2, health check `/health/ready`, warm-up path `/health/warm`, run from package, SCM and FTP basic auth off |
| Azure SQL database `pegasus` | Standard S0 (10 DTU), Entra-only authentication, not zone redundant, firewall admits Azure services |
| Transport storage | Queues `intake-work` and `intake-work-poison`; Worker host storage and package |
| Custody storage | `transient-intake` (intake staging, staged MCP uploads under `uploads/`, read cache under `cache/`); `authentication-ring` (the Web's Data Protection key ring) |
| Classifier storage | Host storage and package; tables `reviewed` and `runs` (the test instance reads `runs` live) |
| Key Vault | Standard, RBAC, purge protection; read by Key Vault references |
| Managed identities | One user-assigned identity each for Web, Worker and classifier |
| Document Intelligence | S0, local auth off; only the Worker may call it |
| Communication Services | SMS for photo-link texts, UK data location; number bought by hand |
| Log Analytics, Application Insights | Workspace-based component with local auth off, 31-day retention, one 0.5 GB daily cap on both |

Every storage account is Standard LRS with shared keys and public blob access
off and seven-day blob soft delete; none has a lifecycle rule.

### Outside Azure

- **Hosted test instance.** The one non-production runtime, where staff UAT
  and release rehearsal run: a `DevelopmentOffline` run on one
  operator-owned Linux/WSL machine, reached over Tailscale, with opt-in live
  integrations ([skill](../.agents/skills/pegasus-test-instance/SKILL.md)).
- **Local development.** The same profile on Azurite and SQL Server
  (LocalDB on Windows, a container on Linux) ([runbook](runbook.md)).
- **External services.** Microsoft Graph, Box, DVLA and DVSA, Glass's,
  Cazana, Brego, Experian, GitHub (problem reports) and, for the classifier
  alone, the Anthropic API.

## Source structure

- `src/Pegasus.Core`: business policy, use cases and ports in feature
  folders (Intake, Cases, Workflow, Lifecycle, Assessment, Documents,
  Reports, Tasks, Triage, ImageIntake, PhotoCapture, AiWork, PrincipalApi,
  WhatsApp,
  Identity, Operations and others); per-Principal extraction policies are
  under `Intake/DirectPrincipals/`. References no package or project.
- `src/Pegasus.Infrastructure`: adapters for Core ports, one folder per
  external system (Box custody, Graph mail, Glass's, Cazana, Brego,
  Experian, DVLA/DVSA, text messages, vision models, document readers,
  report renderers, queue transport), composed by `DependencyInjection.cs`.
- `src/Pegasus.Infrastructure/Persistence`: the EF Core context, entity
  configurations, every SQL store, `Migrations/` and
  `RuntimePermissions.csv`.
- `src/Pegasus.Web`: the Web composition root (`Program.cs`) and callers:
  `Pages/` (Razor Pages), `Presentation/` (shared presentation and labels),
  `wwwroot/` (static assets and the capture app), `Mcp/`, `PrincipalApi/`,
  `PhotoCapture/`, `Health/`, `Authentication/` and `Background/` (the
  Web's hosted provider and automatic-request work).
- `src/Pegasus.Worker`: the Functions composition root and the five
  functions; a trigger calls a Core use case and holds no rule.
- `src/pegasus-classifier-agent`: the timer entry, the agent run over
  Pegasus's MCP tools, its `reviewed` and `runs` stores, and a replay
  harness over a fixture.
- `tests/`: `Pegasus.Core.Tests` (policy, no database),
  `Pegasus.ArchitectureTests` (dependency and repository contracts),
  `Pegasus.IntegrationTests` (SQL Server, Web host and adapters), `Shared`.
- `infra/`: `main.bicep` (fail-closed parameters, budget),
  `modules/platform.bicep`, `modules/classifier.bicep`; `azure.yaml` maps
  the three services to their hosts.
- `scripts/`: PowerShell 7 tooling for the local lifecycle
  (`PegasusPlatform.ps1`), release, database bootstrap, smoke, test shards,
  intake wipe and browser checks; `reference-data-loader/` composes Core and
  Infrastructure for a one-off load and hosts nothing.
- `.github/workflows`: CI, daily dependency advisories, GitLab mirror.
  `.agents/skills`: the Pegasus procedures.
- `reference/`, `docs/external-component-documents/`: supplied evidence and
  vendor specifications, never read at runtime. `corpus/` is local.

## Technical decisions

### Hosting

- **Decision.** One .NET 10 modular monolith of four projects with one-way
  references; an architecture test refuses any ASP.NET Core, EF, Azure,
  Graph, Box, file-format, SqlClient, HTTP, OpenIddict or MCP reference in
  Core. **Why.** Each business rule has one implementation every caller
  shares, without a microservice estate.
- **Decision.** The staff UI is server-rendered Razor Pages with small plain
  JavaScript files and no client build. **Why.** A form- and queue-heavy
  internal application needs no second client or duplicated validation.
- **Decision.** Web is a code-deployed App Service Web App on one B2
  instance, with no slots and no container image or registry; in-process
  state (cache eviction on write, the provider work queue, the render gate)
  relies on that one instance. **Why.** A zip needs nothing built beside the
  package, and two cores keep report rendering from starving pages.
- **Decision.** Background work runs in a separate Flex Consumption app with
  one always-ready instance for the queue function. **Why.** Web restarts
  never own mailbox cursors or retries, and a cold queue function would
  dominate intake delay against the five-second p95 target.
- **Decision.** The classifier agent is a third deployable with its own plan
  and storage, not a composition root. **Why.** Flex Consumption allows one
  app per plan, and the agent reaches Pegasus only through `/mcp`, so Core
  checks every write it makes there.
- **Decision.** Azure holds production only, on the lowest practical tiers in
  UK South, with public endpoints secured by Entra identity: no private
  networking, zone redundancy, second region or staging. **Why.** Low fixed
  cost; the only accepted downtime is a release restart or an approved
  destructive window.
- **Decision.** A host runs as `Production` or `DevelopmentOffline` (the
  latter only in the Development environment), and every live-integration
  opt-in stops a `Production` host at start. **Why.** Production composes
  vendors from its own required settings, so a test switch never becomes a
  second truth there.
- **Decision.** Secrets are Key Vault references resolved by each app's own
  identity, granted Key Vault Secrets User per secret outside the template;
  Azure services are reached by managed identity with shared keys and local
  auth off. **Why.** No secret in settings or source, and each identity reads
  only what it uses.
- **Decision.** Telemetry is the classic Application Insights SDK (no
  OpenTelemetry) in Web and Worker with adaptive sampling and the daily cap;
  the Web sends no App Service HTTP logs, and a credential in a path
  (photo-link token, Glass's callback) is rewritten to its route template; an
  outbound call whose address carries a Glass's editor key or return address is
  recorded without its query, the Glass's client logs no request lines of its
  own, and the Glass's helper's two-second poll is dropped as quiet traffic.
  **Why.** Bounded cost, and a photo link's path and a Glass's editor key are
  credentials.
- **Decision.** Alerts mail one action group: Web 5xx above one in five
  minutes, three failed readiness probes in 15 minutes and three failed
  `PendingWorkRecoveryFunction` runs in 15 minutes, a stale Inbox (Sev1);
  correlated exceptions, or one exception repeated three times, over 30
  minutes, three matching failures
  in 15 minutes and one chasing failure in an hour (Sev2, read every 15
  minutes); telemetry at 80% of the cap (Sev3). A monthly budget of 75 warns
  at 50, 80 and 100% and at a 100% forecast. **Why.** Availability,
  unexpected faults and the two sweeps staff depend on; a budget is not a cap.
- **Decision.** Database recovery is Azure SQL point-in-time restore, then
  mail and Box state are reconciled by their stored ids. The 7-day window is
  declared, and the database and both storage accounts hold a delete lock,
  which a release lifts by name before deleting a locked resource. **Why.**
  Managed backups and no restore estate of our own.

### Data and SQL

- **Decision.** One Azure SQL database behind one EF Core context and one
  migration stream from a single baseline; SQL Server is the only provider.
  No host migrates at start-up: an EF bundle runs at release, an explicit
  command locally. **Why.** Transactions, constraints and history at this
  workload, and migration as a reviewable release step.
- **Decision.** Store transactions open through one owner at Read Committed,
  rely on concurrency tokens, take `UPDLOCK, HOLDLOCK` as the first statement
  where a pessimistic lock is needed, and use Serializable only as a listed
  override; the execution strategy retries transient faults only outside a
  transaction. **Why.** Serializable gap locks deadlock concurrent acts,
  and a retry inside a store's transaction would replay half its work.
- **Decision.** Test databases turn read-committed snapshot on; production's
  setting is read back, never written. **Why.** Azure SQL has it on by
  default; LocalDB and the container do not.
- **Decision.** Case references come from one allocator that locks the
  lineage's sequence row, never `MAX + 1`. **Why.** A reference is never
  duplicated or reused; [cases](product/cases.md) owns the numbering.
- **Decision.** Web and Worker connect as their identities, mapped to two
  roles whose whole-table grants and denials are stated in
  `RuntimePermissions.csv`; a migration that creates a table adds its rows,
  the release bootstrap applies and checks the file, and a test proves a
  fresh database holds exactly it. **Why.** Least privilege stated once and
  checked by CI and the release.
- **Decision.** WhatsApp chats and messages are stored in Pegasus, sent by the
  office PC's reader, never read from WhatsApp at view time. The chat
  directory is permanent; a message nobody linked to a Case is deleted after
  the retention setting's days, and a linked one never is. Provider message
  ids and JIDs are compared byte for byte, so a replayed batch stores once.
  **Why.** Staff see WhatsApp without Pegasus holding a session in it, and
  unlinked chatter does not accumulate.
- **Decision.** A state change and its outbound work row commit together;
  queue messages carry only ids, never file bytes; the caller publishes after
  commit (Web after its response) and the one-minute recovery publishes
  anything missed; delivery is at least once to idempotent handlers with a
  poison queue. **Why.** Durable delivery without Service Bus, and a failed
  publish shows in the sweep and Service health, not the staff request.
- **Decision.** Action history is append-only, and the application never
  hard-deletes a Case or file record. **Why.** Every act stays attributable.
- **Decision.** A Case holds identity, state, custody and history once; its
  working values belong to a work (the primary work's id is the Case id),
  and Triage is a Case subtype keyed by the Case id; an image-initiated Case
  is a projection over its Image Intake record, not a Cases row. **Why.** An
  Audit is the same work as its Inspection, and Case gates stay intact while
  image work stays searchable.
- **Decision.** Queries are rows with a has-open-query mirror on the workflow
  and one ledger writing both; Work Centre views are computed on read with
  one office-wide dismissals table; notifications are rows written in the
  act's transaction; release notes are tables stamped with version and SHA.
  **Why.** No join or second event table to keep in step.
- **Decision.** Intake has one use case for every caller, with
  provider-neutral receipts and versioned JSON envelopes; each direct
  Principal's route and extraction is a versioned code policy recorded on
  the receipt and reused on replay, and a Principal policy only adds field
  candidates; intermediaries and inspection mode are data. **Why.** A fault stays local to one Principal, a replay never
  reinterprets, and data changes need no release.
- **Decision.** Shapes kept for hot reads: a persisted normalised
  registration and `IX_VehicleLookupRequests_CaseId_Registration`; an
  unfiltered `IX_CaseTasks_State`; a task's creator and creation instant on
  its row; `ExpiresAtUtc` in the unique cache-entry index. Every index fits
  SQL Server's key limit except four library indexes (Identity's login and
  token keys, OpenIddict's two). **Why.** Each avoids a measured scan or
  join; library columns stay as shipped.

### Mail and Graph

- **Decision.** Mail is read and sent through Graph REST (no SDK) with the
  hosts' identities under Exchange application RBAC scoped to approved
  mailboxes, asking for immutable ids. **Why.** No personal mailbox access,
  and a moved message keeps its identity.
- **Decision.** An approved mailbox is a SQL row whose stable id keys poll,
  receipt and activation state; Graph ids are coordinates, fixed once saved,
  and the Worker only reads the row. **Why.** A Graph id or cursor is not a
  durable identity, and Administrators own which mailboxes are read.
- **Decision.** The Worker owns delta cursors, polling and subscriptions; the
  Web webhook only records a wake, and a five-minute fallback poll recovers
  missed notifications. **Why.** The callback stays short and safe, and
  shorter polling costs more without cutting latency.
  [Mailbox](product/mailbox.md) owns an expired cursor's restart.
- **Decision.** Duplicates are recognised by RFC Message-ID within the
  mailbox; Graph ids are provenance. **Why.** Provider coordinates are not
  business identity.
- **Decision.** Pegasus writes to a mailbox only to send (Web) and to move
  answered mail to Deleted Items (Worker); categories, dismissals and links
  are Pegasus data. **Why.** Outlook stays staff's own and nothing is lost.
- **Decision.** Mail leaves only as an approved mailbox; a SQL send journal
  tracks drafts, uploads, attempts and recovery, and a send stays Submitted
  until its Sent item, the only evidence, is retained. One Core rule decides
  whether a mailbox can send, and every Outgoing mailbox shares one size
  limit. **Why.** Recovery needs state while the Sent item stays the trusted
  evidence.
- **Decision.** The Worker makes at most two concurrent MIME reads per
  mailbox; the Web's reads stay outside that limiter. **Why.** Graph
  throttles per mailbox, and the Web's reads are bounded and tolerate 429.

### Documents and custody

- **Decision.** Box holds durable custody; SQL holds logical identity,
  versions and provenance; staging keeps original bytes until a verified Box
  handoff; image and cache copies are derived; reads authorise before
  fetching bytes through the logical document boundary. **Why.** One
  custody owner and no parallel archive or path bypass.
- **Decision.** Box is reached through its SDK as a JWT app; reads stream;
  a write goes only into a folder proved for the work and checks the parent
  in Box's answer; chunked uploads send two parts at a time and abort on a
  failed part without resuming; a custody item uploads up to three files at
  once, in order. **Why.** Bounded memory, and no file in an unproved folder.
- **Decision.** The reconciliation sweep deletes staged blobs; there is no
  lifecycle rule. **Why.** Deletion follows Pegasus's own record of what is
  safely in Box ([documents](product/documents.md) owns the windows).
- **Decision.** The read cache is a SQL row plus a blob; a filing writes it
  after Box confirms, never throws, gives up after five seconds and skips the
  rest of its scope after one failure; cleanup runs in batches; a video seek
  reads only its range, pinned to the ETag verified at publication. **Why.**
  The cache never fails or stalls a filing, and a slice cannot be checked
  against the whole file's hash.
- **Decision.** MimeKit, PdfPig, the Open XML SDK and an in-house
  `.doc`/`.msg` reader sit behind one Core reader contract with fixed bounds
  (8 nested e-mails, 128 MIME parts, 25 MB decoded, DOCX and PDF budgets, a
  30-second PDF deadline) and record their versions; PDFium renders a page
  only when PdfPig cannot decode a possible photograph's raster. **Why.**
  Proven parsers, hostile inputs cannot exhaust the host, and JPEG 2000,
  JBIG2 and CCITT photos are not lost.
- **Decision.** Reports, fee notes and Estimate documents render in process
  with QuestPDF behind Core's renderer ports: embedded fonts and logo, one
  render at a time, page counts from the layout, signature images cached by
  content; a generation supersedes earlier rows in one update. Reused source
  is folded in, never packaged. **Why.** No browser or native container, and
  one owner versioned with the code.

### AI and OCR

- **Decision.** Scanned PDF pages go to Document Intelligence
  `prebuilt-layout` over REST at API version `2024-11-30`, called only by
  the Worker's identity, one durable operation per PDF that resumes rather
  than resubmits; text pages are read by PdfPig. **Why.** Readable pages stay
  free and deterministic, and no key is stored.
- **Decision.** Plate reading runs in process on ONNX Runtime with vendored,
  SHA-256-pinned models. **Why.** Plate-specialised, no image leaves
  Pegasus, and no external credential.
- **Decision.** AI work leaves Pegasus only as AI jobs that external clients
  list, lease and complete through the Automation MCP; Web and Worker never
  call a language model. **Why.** One durable, attributed route with expiry
  and a kill switch.
- **Decision.** The classifier agent calls an Anthropic model through the
  Claude Agent SDK (model in an app setting, key in Key Vault), acts as the
  Automation client under `automation.mail`, `automation.intake` and
  `automation.cases` (one read of the Case an e-mail is linked to), and
  records each run in Pegasus and its `runs` table. **Why.** Its writes pass
  Core's checks, and a prompt change is replayed over exported mail first.

### MCP and authentication

- **Decision.** Staff sign in with ASP.NET Core Identity accounts (no Entra)
  on secure cookies under a deny-by-default policy with named rights per
  role; each request re-checks the security stamp, lifetime and enabled
  state from a cached read that account writers evict. Sign-in is rate
  limited per client and globally, with no lockout. **Why.** The business
  needs its own accounts, a changed account loses access at once, and no
  attacker can lock staff out.
- **Decision.** The Automation MCP is one server at `/mcp` (the MCP C# SDK)
  with an OpenIddict server and nine scopes; `tools/list` shows only what
  the token allows, every call re-checks its scope, and any enabled member of
  staff consents per scope. Tokens come by client credentials or code with PKCE
  to exact redirect URIs; access tokens last 10 minutes, refresh tokens 14
  days without sliding; certificates are versioned Key Vault secrets, and
  development keys are refused in Production. **Why.** One connector and
  consent per client, scope as the authority, tokens that survive restarts.
- **Decision.** Tools call the same Core commands, with the same lease,
  version, operation-key and history guards, as staff pages; logic both
  share (Case creation acceptance, the details save, report with fee note,
  the AI job confirm guard, the upload Leave rule) lives once in Core, and
  tool output has no duplicate fields or second routes. A one-command write
  always releases its edit authority, logging a failed release as a Warning
  without an exception. **Why.** One rule set for every actor
  ([automation](product/automation.md) owns the actor's rights).
- **Decision.** Pegasus Desktop is a public native client (PKCE, loopback)
  whose 8-hour, non-sliding tokens name the member of staff and are checked
  against the account on every renewal and call; it exists only where its
  redirect setting is configured. **Why.** Staff act under their own name,
  and a changed account loses access at once.
- **Decision.** MCP downloads return native content blocks with id, size,
  SHA-256 and an authenticated URL, never base64 or a public link; uploads
  stage in 49,152-byte parts, each SHA-256-checked, kept 24 hours, with
  custody written only by the consuming call. **Why.** Clients mangle base64,
  and a large document does not fit one argument.
- **Decision.** The Principal API takes a per-Principal key id and secret,
  stored as an Identity password hash, and no staff cookie. **Why.** Machine
  access stays separate and isolated per Principal.
- **Decision.** The photo capture surface (`/c`, `/s`, `/capture`) is served
  by Web, authorised only by a route-bound 256-bit token stored as SHA-256
  and sent in a header, with strict headers, rate limits, no cookies, and no
  registration when the feature is off. **Why.** Customers need no account,
  and a link grants one capture.
- **Decision.** The Web's Data Protection key ring, in the custody account,
  protects per-Engineer vendor credentials and integration logins under
  purposes bound to the user or login, provider and generation; the Worker
  has none. **Why.** Attributed secrets without plaintext or per-user Key
  Vault secrets.

### Integrations

- **Decision.** The five vendor logins (Glass's valuation, Cazana, Brego,
  Experian history, Experian CAP) are protected rows in the integration
  logins table, read on every call without a cache and replaced by an
  Administrator; the Worker has no grant on it. **Why.** No release to change
  a login, and about 2 ms per read against hundreds from Key Vault.
- **Decision.** Each guide valuation source (Glass's, Cazana, Brego,
  Experian CAP) is an adapter behind Core's port, run in Web; a provider's
  report files afterwards on the Web provider work queue, keyed by the
  provider's id, with no Case version or lease. Cazana uses its Companion
  web API, and Brego its platform session, renewed from a stored token or
  password, with sign-in e-mails read from its own mailbox over Graph.
  **Why.** The press answers fast, edits are never touched, and each vendor
  offers its figures and report only that way.
- **Decision.** Glass's provider work runs on a bounded in-memory queue in
  Web, one record's work at a time, never in the Worker; a full queue runs
  the work in the request. **Why.** It needs the Web's key ring, and staff
  should not wait ten seconds per press.
- **Decision.** Pegasus's server sends Glass's editor its own requests, with
  a client (`GlassEditorClient`) beside the portal client. It opens an editor
  session from the launch address, reads the estimate and the editor's lists,
  adds, changes and removes positions, and saves and exits; it asks only the
  editor's host, one request at a time with a pause between them, and follows
  no redirect. **Why.** Glass's offers no interface for building an estimate
  with no person at the editor; the editor's own pages do it with ordinary
  requests carrying a session key, and Pegasus already holds the launch
  address. Its users are the rebuild of a spec made outside Pegasus, the
  Automation's own Glass's sessions, and the Automation's help in an
  Engineer's open session.
- **Decision.** The client posts what the page serves: a position is added by
  asking for its dialog page and posting that page's own form, changed only in
  the ways the dialog's script changes it. Pegasus makes up no price, time,
  part number or code; a price, time or reason the Automation types is the
  Automation's input. Where a page is not one the client knows, it refuses with
  a `glass.editor.*` code and posts nothing. Every address and post is compared
  in tests with what a browser sent for the same page. **Why.** The client
  copies the provider's page behaviour and must not guess when the provider
  changes a dialog.
- **Decision.** Saving is two requests, save then close, then the launch page
  on the way out, which names the address to return to; the return then runs
  through the existing callback, relay, export and import. **Why.** Close alone
  reports a save and records nothing.
- **Decision.** Pegasus changes no Glass's file or request. In a staff
  member's browser the Pegasus helper extension (`src/pegasus-glass-helper`)
  defines the framing page's `dialog` before Glass's editor frame asks for it,
  reads the editor frame's own address and the two cookies of Glass's load
  balancer (`AWSALB`, `AWSALBCORS`) and hands them to Pegasus when that member
  of staff's session is theirs and `Active`, and reloads the selected list when
  asked. **Why.** One of Glass's servers holds an editor session and those
  cookies name it; a request on the key alone reaches whichever server the
  balancer picks and mostly gets a page with none of the editor's lists.
  Neither cookie is a login.
- **Decision.** The Glass's editor session key, the load balancer cookies, the
  launch address and the return address are never logged and never put in an
  error; a session's state is carried by its caller in protected state, and
  the key a helper hands over is held only in the Web host's memory. **Why.**
  The key is a secret.
- **Decision.** The Automation's own Glass's sessions are owned by the
  Automation (`OwnerKind`), not by a member of staff: the session row has no
  staff account, any Automation grant acts in it, and it has no lifetime. Each
  of its acts is its own piece of background work keyed on the session, so the
  session's acts run one at a time; the editor stays open between calls, with
  its session and the time of its last request kept in the session's protected
  state. **Why.** A grant is renewed every fortnight and the session outlives
  it.
- **Decision.** Automation help in an Engineer's open session runs in the call
  itself, never as background work, on the key the helper handed over, with no
  Case lease, no session version move, and no save, exit or close; it takes no
  Glass's login. **Why.** The Engineer holds the Case and watches the window.
- **Decision.** The Automation's Glass's login is a deployment setting, not an
  integration login. **Why.** It is signed in by the server for sessions no
  member of staff owns, and the Worker needs none.
- **Decision.** Experian uses one client per account, each holding its
  password-grant token until shortly before expiry and renewing once on a
  401, every call bounded at 30 seconds; its endpoints are required
  Production settings. **Why.** Experian grants permissions per account.
- **Decision.** Web records a vehicle lookup and the Worker runs DVLA and
  DVSA from the work item. **Why.** The keys live only on the Worker, and
  the lookup survives the request.
- **Decision.** A problem report is stored, then raised as a GitHub issue
  with an issues-only token; the repository is verified once per process,
  and a failed check is not remembered. **Why.** Nothing written is lost,
  and fixers work from the issue.

### Performance

[Engineering](engineering.md) owns page budgets and when efficiency work is
built.

- **Decision.** Web compresses HTML, JSON and problem JSON, over HTTPS too,
  with Brotli or Gzip at the fastest level, and leaves event streams, files,
  images, downloads and plain text alone; static assets and the one icon
  sprite are fingerprinted. **Why.** Pages shrink; BREACH is accepted for an
  internal application with per-response form tokens and bearer-only JSON.
- **Decision.** Start-up warm-up overlaps port binding, holds readiness until
  it ends or 45 seconds pass, and warms the renderer and Graph token; a
  keep-warm pass runs every three minutes unless a signed-in page ran. The
  EF model is built at each start (about 10 seconds), with no compiled
  model. **Why.** The first request is not cold, and starts happen only at
  deploys and restarts.
- **Decision.** One `IMemoryCache` per process through
  `EvictableCacheEntry`; a Web writer evicts after commit, other copies
  expire. Cached: account reads, names and signatures (300 s; a save
  re-reads the version it compares), workflow configuration
  and the Send to AI switch (30 s), the mailbox list and unacknowledged
  release note (30 s sliding, 300 s ceiling), the unread count (30 s).
  **Why.** One mechanism, exact eviction on the one Web instance.
- **Decision.** A request's independent reads run at most four at a time,
  each on its own context. **Why.** A page cannot flood the database.
- **Decision.** Pages read only what they show: shell dialogs and the bell's
  list load on open; the Contacts edit page reads only the shown tab and
  counts a Principal's allocated Cases with each read of it; Accounts and Problem reports page at 50, never reading snapshots;
  the Inbox picker is one statement per page; Unlink and Change read only a
  version; quick detail and Search read tasks and circumstances only where
  shown; render loops build lookups once; VAT status names are one static
  Core list. **Why.** Each avoids a measured cost on every load.
- **Decision.** Upload status pages poll a JSON handler that reads only the
  moving states; the Work Centre refreshes on focus after a two-minute gap.
  **Why.** No full-page reloads or repeated reads.
- **Decision.** Worker runs are bounded: 12 thumbnails and 60 estimate
  recognitions per run in 20-second budgets; three due chasers claimed at
  once; cursor-paged Triage pairing; batched lookup enqueues; timers without
  the Functions monitor lease; allocation reusing the loaded receipt.
  **Why.** A one-minute timer must finish inside its minute.
- **Decision.** InvariantGlobalization stays off, and TieredPGO and GC stay
  at .NET defaults. **Why.** Reports format UK dates and pounds.

### Testing and CI

- **Decision.** Core tests run without a database; architecture tests check
  dependency direction and repository contracts (the Worker's functions
  against Bicep and the release census, alert rules, the transaction owner);
  integration tests use SQL Server, each restoring a once-migrated template,
  four classes in parallel. **Why.** A restore is far cheaper than
  migrating per test.
- **Decision.** Builds are deterministic, warnings are errors, restores are
  locked. **Why.** An advisory fails the same restore everywhere.
- **Decision.** CI is one GitHub Actions workflow on `ubuntu-latest`: a
  changes job picks lanes from the paths (invariants, infrastructure,
  classifier, unit, six-shard SQL integration with a partition check); a lane
  already green on its identical input tree is skipped; a pull request keeps
  one live run; a `dev` push is never cancelled; a `main` push runs only the
  history guard.
  **Why.** CI on the exact head is release evidence, on the platform Azure
  runs.
- **Decision.** The invariants lane checks documentation links
  case-sensitively and runs the script, generator and `.agents` tests.
  **Why.** Tooling is tested where it runs.
- **Decision.** A daily run from `main`'s workflow checks out `dev` for the
  locked restore and raises or updates one advisories issue, with no
  force-failure switch. **Why.** Advisories surface between releases.
- **Decision.** Scale timings run in CI's own database and assert no time;
  browser checks run on demand; corpus tests skip without the private pack.
  **Why.** The test instance's data is not disposable, and CI lacks those
  inputs.
- **Decision.** Every branch and tag is mirrored to GitLab, additively.
  **Why.** A second copy, never forced.

### Release

The procedure is the
[release skill](../.agents/skills/pegasus-release/SKILL.md); branches,
versions and migration classes are [engineering](engineering.md)'s.

- **Decision.** Production changes only from an authorised workstation in
  PowerShell 7 on Windows x64 or Linux x64, one platform per release,
  through `scripts/Invoke-Release.ps1` run read-only then approved; CI never
  deploys. **Why.** An explicit, reviewable route at low cost.
- **Decision.** Artifacts are built once from the exact SHA and hashed:
  `web.zip` (framework-dependent ReadyToRun linux-x64), `worker.zip`,
  `classifier.zip` and a self-contained EF bundle native to the workstation.
  **Why.** What was tested deploys, and only the bundle runs locally.
- **Decision.** Infrastructure is Bicep through azd, previewed first, with
  fail-closed parameters: only `prod` in `approved-live-deployment` mode
  provisions, and the Web App, Worker functions and classifier exist or run
  only when approved; the plan check reads no App Service quota. **Why.** A
  mis-set environment provisions nothing.
- **Decision.** The bundle runs before the packages, with runtime grants
  applied and checked; rollback redeploys previous packages and never
  down-migrates. **Why.** Additive migrations keep the old code working.
- **Decision.** A non-additive migration runs only with the classifier,
  Worker and Web stopped and read back and a restore point recorded; after
  SQL begins, recovery is forward only. **Why.** Old bytes never meet a
  changed schema, and the restore point bounds data loss.
