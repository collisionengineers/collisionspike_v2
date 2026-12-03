# Pegasus product overview

Pegasus is Collision Engineers' case-management and reporting application.
It receives instructions and vehicle evidence, keeps each Case with its
source material, correspondence and history, and is where staff do the
engineering, valuation, estimating and reporting work and send the result to
the Principal. This page says who Pegasus serves, what it must achieve and
what it never does, and lists the area docs that say how each part works.
Terms are defined in the [glossary](../../CONTEXT.md).

## Users and roles

- **Staff.** Collision Engineers staff sign in with Pegasus-managed
  usernames and passwords. Each account has one role:
  - **Administrator**: all ordinary casework, plus managing the application
    (staff accounts, Contacts and Principals, configuration, mailboxes,
    integrations and management reports).
  - **Engineer** and **User**: all ordinary casework.

  Signing a report depends on the account being a Sign-off Engineer with a
  signature, not on its role. See [contacts and access](contacts-and-access.md).
- **Staff through Pegasus Desktop.** A member of staff may sign in from
  Pegasus Desktop, the Windows application, where a deployment offers it. It
  then works through the Automation MCP as that person, with their role, and
  everything it does is recorded under their name. See
  [automation](automation.md).
- **Staff through a connector.** A connector a member of staff approves, such
  as claude.ai, works through the Automation MCP as that person, with their
  role and within the scopes they ticked. Everything it does is recorded under
  their name and marked Connector. See [automation](automation.md).
- **The Automation Actor.** AI clients with no person behind them, such as the
  classifier agent, work through the Automation MCP as one named Automation
  Actor with its own history, within the scopes their token holds. See
  [automation](automation.md).
- **Principals.** A Principal's own system may submit instructions and read
  their progress through the Principal API, with a credential an
  Administrator issues. See [Principal API](principal-api.md).
- **People sending photos.** Customers and firms' staff send vehicle photos
  from a photo link on their phone. They have no account and see no Case.
  See [photo capture](photo-capture.md).

## Outcomes

- One auditable system replaces fragmented intake, case tracking, document
  custody, correspondence, engineering work and reporting.
- Receiving work, incomplete instructions, Triage, active Cases, due work,
  queries and sent work are visible in Pegasus without piecing state
  together from other systems.
- Source identity, chronology, custody, decisions, corrections and action
  history are kept permanently.
- Intake fails closed. Nothing is received or given a reference until it is
  stored safely and its identity-critical facts, limits and processing are
  complete. Once the Principal and Case type are known, the Case/PO is
  allocated and missing detail leaves the Case Not ready.
- Business decisions live in Core. Staff or the Automation Actor approve
  every report and make every report and chaser send.
- Engineering and final reports are produced in Pegasus, and Glass's repair
  estimates and guide valuations are made from it.
- Verification is deterministic and repeatable on a developer machine; live
  verification against external systems is separately authorised.

## What Pegasus connects to

- Exchange Online mailboxes through Microsoft Graph. Pegasus reads
  instructions only from the Inbox of a mailbox an Administrator has ticked
  for Receiving, and sends staff mail as, and reads the Sent Items of, a
  mailbox ticked for Sending; see [mailbox](mailbox.md). Which mailboxes are
  registered in production is recorded in [operations](../operations.md).
- Box, which holds every Case's files.
- DVLA and DVSA for vehicle and MOT data.
- Experian for the vehicle history check and CAP valuations.
- Glass's for repair estimating sessions and guide valuations.
- Brego and Cazana for guide valuations and their reports.
- Azure Communication Services for photo link texts.
- The office PC's WhatsApp reader, which sends WhatsApp chats and messages;
  see [WhatsApp](whatsapp.md).
- An Anthropic model, used by the classifier agent.

## Quality targets

- Designed for the observed 1,000 to 1,200 matters a month, with capacity
  for 2,000 a month and about eight staff working at once.
- Ordinary e-mail and Upload instructions reach Case creation within 5
  seconds at p95 of durable receipt. A provider's delay is measured
  separately, and larger or retrying work shows as Processing rather than
  as a stale or guessed identity.
- Intake wakes up and recovers durably without aggressive polling, and idle
  Function cost stays at or below GBP 0.50 a day over a seven-day window.
- Processing is deterministic, bounded and cancellable. Transport is
  encrypted and storage protected.
- Least privilege and fail-closed authorisation. No secret appears in
  source, logs, URLs or client configuration. Provenance is immutable, and
  diagnostics never carry source content.
- A database recovery point of 15 minutes and a restore time of four hours
  are the targets. They are not yet proved and do not gate a release.
  Recovery and replay never allocate a reference twice.
- Mail processing runs all the time. Staff work mostly in business hours,
  and the only planned downtime is a release restart or an approved
  destructive release window. There is no further uptime commitment.
- Azure runs on the lowest practical tiers in UK South, which is a default,
  not a residency rule. The monthly cost budget raises alerts; it is not a
  spending cap.
- Accessibility evidence covers keyboard and focus, reflow, forced colours,
  reduced motion and semantics. Pegasus claims no full WCAG conformance.

[Engineering](../engineering.md) holds the page budgets and the
verification policy.

## Permanent exclusions

- No Case is deleted and no reference is reused. A Principal or reference
  never changes silently.
- No model, skill, prompt or external source issues an accepted Case,
  engineering, economic, legal or report outcome on its own. Outcomes are
  made through Core by staff or the Automation Actor, under their own name.
- No import from raw reference workbooks: the reviewed register, loaded
  with the operator's authority, is the data contract.
- No import of the predecessor system's Cases or application data, no
  synthetic historical Cases, no running the predecessor beside Pegasus and
  no reuse of its code.
- No dormant provider, OCR, AI or automation scaffolding, and no workspace
  acting as a runtime or a policy owner.
- No customer or external accounts, no public registration, no accounts for
  independent Engineers, solicitors, insurers, repairers or vehicle owners,
  and no persistent customer portal. A photo link shows one vehicle's
  registration only, expires, and is not a portal.
- No multi-factor authentication for staff and no mobile-specific staff
  product. The staff pages reflow at narrower widths, but they are a
  desktop application.
- No automatic chasers or other automatic outbound messages: staff, or the
  Automation Actor, send every chaser and reminder.
- No SMS other than the photo link text, and no reply to it is read. No
  Microsoft Teams integration and no Tractable integration. Tractable PDFs
  arrive as ordinary supplied files, and WhatsApp reaches Pegasus only through
  the office PC's reader ([WhatsApp](whatsapp.md)).
- No malware scanning, redaction, digital signatures, automated retention or
  deletion, legal hold, or subject-access workflows.
- No deployment from GitHub Actions; releases deploy from an authorised
  terminal. No Azure staging, QA, user-acceptance, training or demo
  environment (the one hosted test instance is not in Azure), no deployment
  slots or Standard tier, no private networking, no zone redundancy, no
  multi-region failover and no quarterly restore exercise.

Wanted but not built: Diminution and Commercial Cases, AI image-readiness
assessment, ranked inspection-address suggestions, report addenda,
garage-procedure automation and a proved database restore.

## Areas

- [Cases](cases.md): Case identity and references, Case types, the
  Principal on a Case and its correction, lifecycle states, holds, queries,
  close and reopen, Case tasks and Case history.
- [Case workspace](case-workspace.md): the Case page, its sections, ribbon
  and aside, Notes, and edit leases with asking to edit and taking over.
- [Intake](intake.md): how work arrives by e-mail and Upload, source
  identity, Triage, the checks before a Case exists, matching to Cases, the
  Case draft and its field provenance, and No Case Found.
- [Image Intake](image-intake.md): image-led intake, pairing images with
  Cases, Image Intake records and Unidentified items.
- [Mailbox](mailbox.md): approved mailboxes and their direction, reading
  mail and background processing, mail categories and classification, the
  Inbox, and the answered-instruction move.
- [Principals](principals.md): Principal routes and profiles,
  intermediaries, Principal-specific policy and each Principal's report
  sending procedure.
- [Contacts and access](contacts-and-access.md): the Contacts directory,
  repairers, claim sources and inspection locations, staff accounts and
  roles, sign-in, access and action history.
- [Administration](administration.md): the Administration pages:
  configuration, mailboxes, integrations and vendor logins, e-mail
  templates, management reports, logs, service health, release notes and
  problem reports.
- [Documents](documents.md): Case documents and Box custody, text
  extraction and OCR, viewing, versions, removal and Case export.
- [Vehicle checks and valuations](vehicle-checks-and-valuations.md): DVLA
  and DVSA vehicle and MOT data, the Experian history check, guide
  valuations from Glass's, Brego, Cazana and CAP, and reading registrations
  from images.
- [Findings and settlement](findings-and-settlement.md): engineer findings,
  damage, assessment, valuation figures, settlement and VAT.
- [Estimates](estimates.md): repair specs and estimate lines, Audatex and
  Glass's imports, and estimating in Glass's from a Case.
- [Reports and sending](reports-and-sending.md): report generation and
  naming, fee notes, correspondence and the composer, sending rules, the
  From mailbox, Sent evidence and chasers.
- [Work Centre](work-centre.md): the Work Centre, Cases queues and counts,
  search, the shell, the command palette, notifications and keyboard use.
- [Automation](automation.md): the Automation MCP and its scopes, the
  Automation Actor, Pegasus Desktop sign-in, Send to AI and AI jobs, and the
  classifier agent.
- [Photo capture](photo-capture.md): photo links and standing links, the
  public capture app, link texts and e-mails, and the Photo capture page.
- [WhatsApp](whatsapp.md): the chats and messages the office PC's reader
  sends, what Pegasus keeps and for how long, and the WhatsApp setting and
  health row.
- [Principal API](principal-api.md): submissions, receipt and processing
  status, Case/PO lookup, and credential issue, reset, revoke, pause and
  resume.

Management reports (per Engineer, per Principal, turnaround, queues,
outcomes and the case list with presets, exported to CSV or a workbook) are
in [administration](administration.md). How Pegasus is built, run and
released is routed from the [documentation index](../index.md); the visual
design is in [design](../design/README.md).
