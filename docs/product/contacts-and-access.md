# Contacts and access

This area covers the parties Pegasus knows about and who may use it: the
Contacts directory of external organisations (Principals, Claim Sources and
Repairers), the inspection locations, the parties each Case keeps, and the
staff accounts, roles, sign-in and permanent history that govern access.
Administrators maintain contacts and accounts; every member of staff relies
on the parties copied onto their Cases.

## In short

- A contact is an external organisation of exactly one type, Principal,
  Claim Source or Repairer, chosen when it is added and never changed. Staff
  accounts are not contacts.
- A Case keeps its own copy of its parties. A later directory edit never
  changes a Case.
- Every staff account has one role: Administrator, Engineer or User. All
  three do casework; only an Administrator manages the application.
- Sign-in is a Pegasus username and password, rate-limited, with no account
  lockout.
- Every change is permanent history, written in the same transaction as the
  change.

## Contacts

### Types

- There are three contact types: Principal, Claim Source and Repairer
  ([`ContactRole`](../../src/Pegasus.Core/Cases/ContactDirectory.cs)). There
  is no Insurer, Storage or Third Party Engineer type. An audit Case holds the
  other engineer as typed text, and a Case's storage location is typed text.
- A Principal is a contact that carries Principal policy
  ([principals](principals.md)). An intermediary is a Claim Source linked to
  the Principals it acts for.
- An organisation that plays two parts has a contact for each: Sixways, ACSP
  and CS are each a Principal contact and a Claim Source contact; an
  organisation may be a Claim Source, a Repairer or both.
- Names are unique within a type, ignoring capitals. A second contact of the
  same type and name, or a duplicate Principal code, is refused and leaves no
  orphan record. Pegasus never merges contacts by itself.

### What a contact holds

- Organisation name (required, up to 300 characters), e-mail (320), phone
  (50), address (1,000), postcode (20) and an Active state.
- Phone accepts digits, spaces and one optional leading `+`; spaces are
  collapsed. Anything else is refused in the field and on the server. UK
  numbers are written with a leading `0`.
- A Principal or Claim Source also holds Notes on every Case (up to 2,000
  characters), shown on its Cases ([principals](principals.md),
  [case-workspace](case-workspace.md)). A Repairer has no notes.
- A Claim Source also holds **Audit reports**, which an Administrator sets on
  its Contact: Allow audit reports (every Claim Source until changed), Do not
  produce an audit on Total loss, or Do not produce an audit report. It
  limits Create audit on the Inspection + Audit Cases that name the Claim
  Source ([cases](cases.md#create-audit)). No other type holds it.
- A contact holds no contact person: it is not on contacts, the Contacts list
  or page, the reference-data loader's files or `pegasus_directory_search`.
  The contact name on a Case's Claim source card is the Case's own
  ([case-workspace](case-workspace.md)).
- A Principal, Claim Source or Repairer may have a standing photo link
  ([photo-capture](photo-capture.md)).

### Links to Principals

- A Claim Source or Repairer may link to any number of Principals; a
  Principal never links to a Principal.
- A link may name an inactive Principal. The contact's Principal choices are
  every active Principal plus any inactive one it already links, so saving
  the contact keeps that link.
- What the links do:
  - a linked, active Claim Source with an e-mail is an intermediary for its
    active Principals ([principals](principals.md));
  - a Case's Claim Source and Repairer lists put the Principal's linked
    contacts first (below);
  - a new Case's Claim Source and Repairer may be filled from the linked
    contact its instruction names (below).

### Saving a contact

- One writer saves every contact, from the Contacts page, the New dialog and
  the reference-data loader alike. Only an Administrator may save, read the
  Contacts list or check names.
- A save carries the version the form was drawn at; a stale one is refused
  and asks for a reload. Each save carries an operation key, so a repeated
  submit replays the first result and a key reused for a different change is
  refused.
- Values are trimmed and normalised before they are checked. A save writes a
  `contact_created` or `contact_saved` history event with the before and
  after values.
- A contact's type cannot change.
- Refusals use these sentences, with the form's own field word and the stored
  limit:
  - an empty organisation name: "An organisation name is required.";
  - an over-long field: "The {field} must be {N} characters or fewer.";
  - a Principal code that breaks the code rule: "The {field} must use letters
    and digits only." (for example "The principal code must use letters and
    digits only.").

### Finding contacts

- A Contacts search matches the start of a contact's name and, for a
  Principal only, the start of any code it holds, an earlier code included,
  ignoring capitals. Claim Sources and Repairers are found by name only.
- Check existing contacts matches any name of one character or more against
  the start of every contact's name, of any type and state, and offers at
  most 10 in name order. Matches are suggestions only.
- The Contacts list, its search and the Add contact dialog are
  [administration](administration.md)'s.

### Where contacts come from

- Administrators add and edit contacts. The bulk load is the reviewed
  register, run by the operator through the reference-data loader, which
  saves through the same writer. Raw provider or contact workbooks are
  evidence, never import authority; on a load, the first valid value of a
  field is kept and the rest are reported.
- Contacts loaded from the register are linked to Principals on cited
  evidence.

## Inspection locations

- Inspection locations are a reference list of their own, not contacts: a
  name, address, postcode, Active state and the Principals each is linked to.
- The reviewed-register loader is their only writer; there is no
  Administration list of them.
- A Case offers the active locations linked to its Principal under Inspect
  at, each by its own name, in name order, between Storage location and the
  previous addresses. The Case keeps the chosen address and records no
  directory provenance for it. The rest of Inspect at is
  [vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)'s.
- A successor Principal code offers its predecessor's locations, and the
  predecessor keeps them for its own open Cases.

## Parties on a Case

- A Principal instructs and pays. An intermediary routes work without
  becoming the Principal. A Repairer may hold the vehicle and supply
  evidence. The Image Source is whoever actually supplied the images. One
  organisation may play several of these parts on one Case, and different
  parts on different Cases.
- The sender's identity alone never settles who the Principal is
  ([principals](principals.md)).
- The reusable directory record is separate from the party copy, roles and
  inspection address each Case keeps. Directory edits and corrections never
  rewrite them.
- Only active contacts are offered on a Case, except the Repairer a Case is
  already linked to.

### Claim Source and Repairer lists

The Claim Source list and the Repairer list on a Case (the Case page and
Create case) show the contacts linked to the Case's Principal first, then
all the others, each part in name order. Nothing is hidden: a Principal with
no linked contact, and a Case with no Principal, keep one list. The headings
over the two parts are [case-workspace](case-workspace.md)'s.

### Filled when a Case is made

When a Case is made from a received item, by any route, its Claim Source is:

1. the active Claim Source whose name key equals that of the claim source
   the instruction names (DFD's "Claim source", SBL's and OAK's
   "Introducer"); otherwise
2. for mail accepted through an intermediary, the one active Claim Source
   linked to the route's Principal that the sender matches, by the rule that
   made it an intermediary; otherwise
3. the one active Claim Source linked to the Case's Principal that the
   instruction's text (subject, body and attachment text) names, by name key
   ("Car Claims" names "CarClaims").

A name key is a name's letters and digits in capitals, with "&" read as
"and" and the words Ltd and Limited left out, so "M.a Bodyshop Ltd", "M A
Bodyshop" and "MA BODYSHOP LIMITED" share one key, as do "Smith & Sons" and
"Smith and Sons".

Its Repairer is, in order:

1. the active Repairer whose name equals the instruction's repairer name,
   ignoring capitals;
2. the one active Repairer whose name key equals that of the instruction's
   Introducer (SBL's and OAK's), when the introducer is a garage held as a
   Repairer; it need not be linked to the Principal;
3. the one active Repairer linked to the Case's Principal that the
   instruction's text names, ignoring capitals and spaces.

- Two or more matches, or none, fill nothing. A name that is not a contact
  never creates one.
- The fill is recorded as a choice on the Case, so staff change or clear it.
  It applies to new Cases only.
- A filled Claim Source carries its contact details and notes. A filled
  Repairer link copies the contact's identity, version and name; the address
  stays the instruction's.

### Claim Source on a Case

- Staff choose the Claim Source from the active Claim Sources, or none. A
  changed choice must still be an active Claim Source when the Case is saved.
- The Case keeps a copy of the chosen name, telephone and e-mail, and its
  notes follow the chosen record. Saving the Case with the same choice keeps
  its copy.
- The Case may override the chosen source's telephone and e-mail for that
  Case alone; the override wins per field, and changing or clearing the
  chosen source clears it.

### Repairer on a Case

- A Case records its own repairer name and address as ordinary Case facts
  with their provenance.
- Staff may link the Case to an active Repairer. Linking copies the
  Repairer's identity, version, name and address onto the Case.
- While a Repairer is linked, its name and address boxes stay editable, and
  what staff type is saved as the Case's own. A save keeps the link the Case
  holds without copying from the directory again, even when that Repairer is
  now inactive; it keeps its option in the list.
- The linked repairer's address is one of the Inspect at options, named by
  the repairer it came from.

## Staff accounts and roles

### Roles

Each account has exactly one role. Authorisation is checked in Core and at
every caller boundary
([`StaffAuthorization`](../../src/Pegasus.Core/Identity/StaffAuthorization.cs));
an unknown combination is refused, and a refusal reveals no Case or source
data.

| Role | May do |
| --- | --- |
| Administrator | Everything an Engineer may, plus application management: staff accounts and their sign-off settings; contacts and Principals, successor codes and Principal API credentials; workflow configuration; templates; approved mailboxes; Automation clients and the integrations' logins; management reports and logs; release notes |
| Engineer | All casework: Intake, Triage, Case, document, evidence, task and transition actions, including assignment, valuation, findings, estimates and reports |
| User | The same casework as an Engineer |

- An Administrator satisfies every check that admits an Engineer; there is no
  Engineer-only gate.
- Signing a report depends on the account's Sign-off Engineer setting and
  signature, not its role. Every action still needs an enabled account and
  its own workflow, lease and state conditions.
- No role may administer Pegasus's own cloud or releases, or see a credential
  secret, through the staff application. Rules on immutable Principals,
  references, sources, associations, history and Case edit authority bind
  Administrators too.
- Who holds a role is application data. No person, name, e-mail address or
  bypass is built into authorisation, and development sign-in never reaches
  production.
- Automated processing uses its own machine identity; the Automation Actor is
  [automation](automation.md)'s and the Principal API client
  [principal-api](principal-api.md)'s. Neither is a staff account.

### Sign-in

- Staff sign in with a Pegasus-managed username and password. Passwords are
  stored only as hashes and need at least 8 characters.
- A failed sign-in, including a disabled or unknown account, gives one
  generic message that does not say which part was wrong, and is recorded in
  the security log. Accounts are never locked out: sign-in is limited to 10
  attempts a minute per client address and 100 a minute overall, and an
  attempt over the limit is answered 429 and recorded.
- A session ends after 2 hours idle and 8 hours after sign-in, whatever its
  use. An account that must change its password is sent to do so first.
- Staff may also sign in from Pegasus Desktop where a deployment configures
  it ([automation](automation.md)).

### Account actions

The account actions are Create, Enable, Disable, Settings (role and sign-off),
Reset password, Force logout and Delete. Each is Administrator-only, acts at
once, and writes permanent history; a reason is optional on every one. The
page and its confirmation are [administration](administration.md)'s.

- **Create** takes a username, unique ignoring capitals, and a temporary
  password. The account starts as a User and must choose a new password at
  its first sign-in.
- **Reset password** generates a temporary password and shows it once to the
  Administrator, who passes it on; accounts have no e-mail address, so nothing
  is e-mailed. It is never logged, kept in raw form or shown again, even on a
  replay. A disabled account cannot be reset. The account must choose a new
  password at its next sign-in.
- **Changing a password.** The forced change asks only for the new password
  and its confirmation, and the issued password cannot be chosen again. A
  voluntary change asks for the current password first.
- An Administrator cannot Disable, Delete, Reset, Force logout or change the
  role of their own account. No action may leave no enabled Administrator,
  even when two run at once.
- **Delete** removes the account and its credentials, Glass's sessions and
  notifications; tasks assigned to it become unassigned. It is refused while
  the account is the Engineer or Sign-off Engineer of an open, unarchived
  Case. History keeps the account as it was. Delete never deletes a Case.
- Disable, Enable, a role change, Reset password, Force logout and Delete each
  move the account's security stamp, end its sessions and tokens, and clear
  its Triage and Image Intake edit scopes, so an old token cannot change
  either record ([case-workspace](case-workspace.md)).
- Every request checks the account and its stamp. A change made in Pegasus
  is seen on the next request; one made outside it (direct SQL, the intake
  wipe) within 300 seconds. Document and thumbnail reads rely on that request
  check. A queued report render reads its images with the authority the
  account had when it was queued. A session is never refreshed into new
  authority; it is refused and the person signs in again.
- Administration saves carry the version they were drawn at.

### Sign-off Engineer

- Any account, of any role, may be flagged a Sign-off Engineer. A flagged
  account needs a printed name, and may hold qualifications and a PNG
  signature image of at most 1 MiB.
- An account is eligible to sign off when it is enabled, flagged and has a
  signature. One eligible account may be marked the default Sign-off
  Engineer; an ineligible one cannot be.
- Only eligible accounts are offered on a Case. Which one a Case gets is
  [cases](cases.md)'s; what a report prints is
  [reports-and-sending](reports-and-sending.md)'s. An account with no
  qualifications prints its name without a qualification line.
- Every change to the flag, printed name, qualifications or signature is
  permanent history. Flags and the default are application data.

### Other logins

- An account may hold its own Glass's estimating login, and the
  integrations' logins belong to Collision Engineers; both are managed in
  [administration](administration.md) and never shown back.

## History and the security log

- Permanent history records every business change, download or export,
  material refusal or failure, automated result and external fact accepted,
  linked or used. Each event records the Case where there is one, the source
  or evidence, the staff or automated actor, the caller, the time, the policy
  and version, structured before and after values, the outcome and any
  reason.
- The history write is in the same transaction as the change, so nothing
  succeeds unrecorded. History is append-only: a correction adds an event and
  never rewrites one.
- Sign-ins (succeeded and refused), refused sessions, rate-limited calls,
  password and security-stamp changes go to the separate security log.
- Routine views, searches, refreshes, polling, retries, lease renewal and
  expiry, heartbeats and adapter mechanics are content-safe telemetry, not
  history.
- Action logs, the one view over history and the security log, is
  [administration](administration.md)'s.
- No identity design, app registration, scope, role table or file proves on
  its own that a live caller exists or is accepted.

## WhatsApp naming

- A WhatsApp group is named as its Pegasus contact, and people are saved as
  `<Person> (<Pegasus contact name>)`.
- The WhatsApp number goes on the contact. A chat's phone number that is the
  contact's telephone number may suggest that the chat belongs to the
  contact, for an Administrator to confirm or dismiss; it never creates or
  changes a contact ([WhatsApp](whatsapp.md#chat-links)).
- A contact's own page lists its confirmed and suggested chats, where an
  Administrator confirms, dismisses, unlinks or links one
  ([WhatsApp](whatsapp.md#where-it-appears)).
- A group for a person at a firm says so in its description.
- There is no standing photo link trial with image senders.
