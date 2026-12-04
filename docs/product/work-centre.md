# Work Centre, queues and search

This area is how staff find the work that needs a person: the shell every
signed-in page shares (the rail, the utility bar, the bell and the command
palette), the Work Centre at `/`, the Cases queues at `/Cases` and Search at
`/Search`. Every staff role (Administrator, Engineer, User) uses it; only the
Administration rail item is limited to Administrators.

## In short

- Every count is a real query. A count that has not loaded shows nothing,
  and a failed read says it is unavailable; neither ever shows `0`.
- The rail carries no counts. The Cases queue buttons, Inbox scope buttons
  and Work Centre figures keep theirs.
- The Work Centre is computed on read from existing records. Dismiss hides a
  record's rows for the whole office and changes no figure.
- `/Cases` is one page with one continuous list of queues; Report sent has no
  queue and is found through Search.
- Due dates are calendar days ending at midnight Europe/London. Targets are
  settings; the day rules are fixed.

## The shell

Every signed-in staff page renders one shell: a rail, a utility bar and the
page. There is no working set of open records and no strip of record tabs;
Search and the command palette are how staff get back to a record.

### The rail

| Item | Route | Shown |
| --- | --- | --- |
| Work Centre | `/` | always |
| Inbox | `/Inbox` | where mail intake is composed (production, or a local run with local intake on) |
| Upload | `/Upload` | as Inbox |
| Cases | `/Cases` | always |
| Photo capture | `/PhotoCapture` | while the `Features:PhotoCapture` switch is on |
| Search | `/Search` | always |
| Administration | `/Administration` | Administrators only, under its own Manage heading |

- The first six sit under a Work heading, in the order above.
- No rail item carries a count, Photo capture included.
- The current route is marked by more than colour. The Unidentified and
  Vehicle images record pages mark Cases; the Send a photo link page marks
  Photo capture; `/WhatsApp` marks Administration.
- A capability a deployment does not compose is absent, never drawn
  disabled.
- The rail foot holds **Collapse** (folds the rail to icons; remembered per
  browser and painted by the server on the next page), the freshness line
  ("Current · HH:MM", the shell's one clock) and the signed-in person's
  name and role, which open the account dialog.

### Utility bar, account dialog and pages outside the rail

- The utility bar holds the global search box (Enter opens the command
  palette with the typed text), **New case** and the bell. New case
  opens direct Case creation at `/Cases/Create`; the form is owned by
  [cases](cases.md).
- The account dialog shows the person's name, role and idle lock, and holds
  **Release notes**, **Report a problem** and **Change password**, with
  Close and Sign out. Sign-in, passwords and the idle lock are owned by
  [contacts-and-access](contacts-and-access.md).
- **What's new** is the newest published release note. It opens once for
  each person, as a dialog on the next page they load after it is
  published, with its title, publication time, version and body. **Got it**
  records the acknowledgement and it does not open again for that note;
  closing it without Got it leaves it to open on the next page.
  `/ReleaseNotes` lists every published note, newest first. A failed
  release-note read opens nothing, is logged and never blocks the page.
  Publishing notes is owned by [administration](administration.md).
- **Report a problem** (account dialog and the error page) is one box, What
  happened, and **Send**. The report keeps the person's text and what
  Pegasus captures: build, page and method, UTC time, trace, person, the
  Case reference on screen, recent acts and browser errors, plus the server
  exception, inner causes and stack when sent from the error page. It never
  collects document content, images, mail or request bodies. It is raised
  as an issue in the configured repository; the person returns to their
  page with "Reported as #{n}." or, when the raise failed, "The report was
  kept but could not be sent." An Administrator retries a kept report from
  Problem reports ([administration](administration.md)).
- Access denied and Not found render outside the shell: the area as the
  eyebrow, the refusal in one sentence and one primary action back to the
  Work Centre.

### The bell

The bell is the signed-in person's own notifications, never office-wide
work or queue counts. It shows the unread count, absent at zero; the list
is read when the bell opens, and `?notifications=1` opens a page with it.
A notification is raised for exactly these causes:

- an AI draft is ready on a Case: to the Case's Engineer, otherwise to
  whoever started the job; Market research never raises one;
- a Case is assigned to an Engineer: to that Engineer;
- a Case an Engineer is assigned to is edited by someone else, receives an
  e-mail, receives a query, receives a cancellation (or has a linked message
  corrected to one) while it is open, or receives a photo link's photos
  ("Photos received"; see [photo-capture](photo-capture.md)): to that
  Engineer;
- a query is assigned to a staff member other than the actor: to that
  assignee, opening the Case's Queries section;
- a Principal's rule notifies the Engineer ("From a Principal's rule"; see
  [principals](principals.md)): to the Case's Engineer, opening the Case.

Nobody is notified of their own act, and nothing is sent outside the
application. The list is newest first with the Case reference,
registration, the cause in operator words, when, and Unread until opened.
Opening one marks it read and goes to its place; **Mark all read** marks
every one read. Notifications are kept 30 days. A failed read never blocks
the page (unless it is a cancellation or failed authorisation): the dialog
shows "Notifications unavailable." with no rows, and the failure is logged.
A request to take over a Case the person is editing is not a bell item; it
shows on that Case page ([case-workspace](case-workspace.md)).

### Command palette and keys

The command palette (Ctrl K, Enter in the utility bar's search box) lists
the pages the person may reach, Work Centre, Inbox and Upload where
composed, Cases, Photo capture where composed, Search and, for
Administrators, Administration, filtered as they type, and always offers
"Search Cases for {text}", which opens Search with the typed text. Arrow
keys move the selection and Enter follows it.

| Key | Action |
| --- | --- |
| Ctrl K | Command palette, even inside a text field |
| Ctrl U | Upload, where the rail has Upload |
| Ctrl N | New case |
| Ctrl S | Save now while editing a Case (every change already saves as it is made) |
| F5 | Refresh: the page's own re-query, not a reload, where the page has one |
| Arrow Up / Down | Move through a row list |
| Enter | Open the selected row |
| Escape | Close the open dialog |

Inside a text field only Ctrl K acts. A shortcut never bypasses a reason,
confirmation or gate.

## Rules every page follows

- Every surface shows exactly one of: loading, empty, current, stale (with
  the last good time), partial, unavailable, failed, validation, conflict
  or access denied. Colour is never the only signal.
- A refresh reruns the same filtered query. It never replaces a last good
  value with a false zero, never merges partial data into an apparently
  complete result, and never implies an external action succeeded. It
  changes no policy and makes no business transition.
- Draft, queued, attempted, allocated or configured work is never shown as
  completed, delivered or accepted.
- A page offers a transition only where its Core use case permits it for
  the current state and account. Every drawn control does one named thing;
  a state with no permitted action shows the state and no control.
- The word "intake" never appears in operator-facing text except the
  Administrator's **Intake log** tab, and a store or Core exception message
  is never shown to a user.
- Busy, done and failure feedback on buttons is owned by
  [design](../design/README.md).

## The Work Centre

The Work Centre (`/`) shows office-wide work. From the top: a head reading
"Updated HH:MM" with **Refresh**; two cards, **Office queues** and
**Activity**; then one panel of tabs.

### Refresh and scope

- The page refreshes itself only while its browser tab is visible: every
  five minutes, counted from the last successful refresh, and when the tab
  regains focus after more than 2 minutes away. A failed or deferred refresh
  does not reset the clock. It never refreshes while a dialog is open or a
  field has focus.
- A refresh replaces the body only and keeps the tab, filters and the
  "Since you last looked" divider the page opened with.
- The Office / Mine choice is remembered per browser. When it is Mine, the
  brand and Work Centre links on every page carry `?scope=mine`, so a Mine
  user lands on Mine directly; a typed address or bookmark to `/` loads
  Office first and then moves to Mine. Every staff role starts on Office.

### Office queues and Activity

**Office queues** holds five counts, in order: Not ready, Review, Held,
Unidentified and Triages. Each links to its Cases tab (Unidentified opens
Unassigned Images showing Unidentified) and counts everything regardless of
paging. Triages counts Triage Cases that are Open, Awaiting information or
Finding recorded. The card links to All Cases.

**Activity** holds four figures, each as Today and "This week: N".
Today runs from midnight Europe/London and This week from Monday 00:00
Europe/London, both to the instant of the read. All are office-wide.

| Figure | Counts |
| --- | --- |
| New cases | Cases created in the window, Triage Cases excluded, as the New cases tab counts them; links to that tab when it is shown |
| Sent to Engineer | Cases whose first entry into With Engineer falls in the window; a later return is not counted |
| Reports sent | Reports whose first Pegasus send falls in the window, each once: an Inspection + Audit Case's two reports count two even when one e-mail carried both. A re-send is not counted and there is no Re-send figure, and an initial report's send is not counted. Management Reports counts the same sends ([administration](administration.md)) |
| E-mails received | Mailbox receipts; uploads and other channels are not counted |

Each card reads on its own. A failed read shows the card's unavailable
notice ("Activity is unavailable." for Activity) and no figure. A dismissal
changes no figure.

### The tabs

Four tabs, in order: **New cases** (the default; `?tab=` omitted), **System
Actions**, **AI Actions** and **Needs attention**, each with its count.

- A tab is omitted when its section is empty: Needs attention when Office
  has no work and no filter is on (on Mine it stays, so Office is one click
  away); the other three when their window is empty and no sub-filter or
  search is on.
- A section that could not be read keeps its tab, shows a dash as its count
  and its notice inside.
- When every section is empty the page reads "No work to show." under the
  counts.
- The chosen tab travels in the address, so Refresh, F5 and the background
  refresh keep it. One search box in the panel head applies `q` to the
  active tab, on the server.

### Needs attention

One list. Every item is exactly one of these kinds, each from a Core query:

| Kind | Item | Due instant |
| --- | --- | --- |
| Case | A missing-material chase | The next chase time, else the end of its Due by date |
| Held | A held Case awaiting its decision | The end of the hold's Review on date, else Held decision target after the hold |
| Review | A Case in Review | Review target after it entered Review |
| Unassigned | A Case in Review or With Engineer with no Engineer | Review target after it entered that state |
| With Engineer | A With Engineer Case, in its Engineer's Mine only | The Case's due (next chase, else end of Due by); undated when it has none |
| Query | One open query | None |
| Vehicle images paired | A pre-report Case its early vehicle images paired into, unchanged by staff since | The pairing |
| Unidentified | An open Unidentified item | Unidentified target after it was received |
| Triage | A Triage Case without a finding | Triage target after it opened |
| Open tasks | A Case with at least one open task, one row per Case: its oldest open task and how many more | None |
| AI draft | An AI job in Draft ready, except Market research | AI draft target after the draft was written |

The targets are workflow settings ([administration](administration.md)).
These day rules are fixed:

- days are calendar days, never working days, and the day ends at midnight
  Europe/London;
- a target of 0 means due by the next midnight after the event;
- **Overdue** is due at or before now; **Due today** is due by the end of
  today (London); everything else, and anything undated, is **Later**;
- a settings change applies from the next read and rewrites no recorded
  date.

Failed external work (Box storage, vehicle lookup, OCR) is never an item:
the record says so where it is used, and its retry is owned by
[documents](documents.md) and [administration](administration.md).

**Office and Mine.** Office lists every kind except With Engineer, and of
queries only the Unassigned ones. Mine lists the items the signed-in person
owns, the unowned Unassigned and Triage items (which they can take), and
the queries assigned to them. An Unassigned Case is in both.

**Kind chips** (Case, Held, Review, Unassigned, With Engineer on Mine only,
Query, Vehicle images paired, Unidentified, Triage, Tasks, AI draft) filter
the list, several at once; each shows its count over the whole scope before
any filter. **Find** narrows the scoped list by a case-insensitive match on
the row's reference, title, detail (Principal, sender or instruction) and
owner, before paging, and travels with every address on the page. **Clear
filters** appears when a chip or term is on. A filter that matches nothing
keeps the toolbar and says "No work matches these filters."

**The ledger** has the columns Next action (with the kind beneath),
Record / detail (the reference links to the Case or the Unidentified item;
an AI draft on the Unidentified queue has none), Owner, Due, Received, the
next action as a button, and an icon-only **Dismiss** named "Dismiss
{reference}".

- Owner is the person's name. An Open tasks row's person is its oldest open
  task's assignee, else the task's creator; a With Engineer row's is the
  Engineer. A Held, Review, Unassigned, Vehicle images paired, Triage, Open
  tasks or Query row with nobody reads **Unassigned**; a Case chase,
  Unidentified item or AI draft with nobody reads **No owner**. Find
  matches those words.
- Rows group under **Overdue (n)**, **Due today (n)** and **Later (n)**; an
  empty group is not drawn. Order is due instant (earliest first, undated
  last), then received, then reference.
- Due reads in words ("2 days overdue", "Due today", "Due tomorrow", "Due
  Fri", "Due 24 Sep"); Received is the age ("3 d ago"). There is no
  priority chip.
- The list is paged at 50: "Page {n} of {N} · earliest due first", with
  Previous and Next. An item leaves only when it no longer qualifies or is
  dismissed.

**The open row.** Choosing a task opens the row in place beneath it, with
its kind, an Overdue or Due today chip, the title, its facts and its next
action; choosing it again closes it. The actions:

- **Assign Engineer** opens the assignment dialog on the Work Centre, the
  signed-in person listed as "Name (you)". **Take**, beside it on an
  Unassigned row, assigns the Case to the signed-in person in one step. Both
  claim the Case's edit lease for the one save and release it whatever the
  answer.
- **Review Case** and **Open Case** open the Case; Open tasks opens it with
  its Tasks dialog open; **Open Triage** opens the Triage Case page;
  **Review source** opens the Unidentified item.
- A Query row offers **Open query**, and **Take** while it is Unassigned,
  which needs no lease.
- An AI draft offers its per-kind action ([automation](automation.md)).

### New cases

Every Case except a Triage Case created since midnight seven days ago,
newest first, whatever created it.

- Columns: Case, Detail (registration, claimant and Principal), Arrival
  (Manual, E-mail, Principal API or Automation), Received, Dismiss. Paged at
  50.
- The channel sub-filter (All, Principal API, E-mail, Manual, Automation) is
  `arrival=`. Find matches the reference, the claimant or the registration
  with spaces and dashes ignored. The chip counts are the window before
  either narrowing.
- A "Since you last looked" divider marks what is new for this person.
  Loading the first page of New cases, other than by a refresh, records the
  look.
- It lists new Cases only: what Automation does to an existing Case is that
  Case's history.

### System Actions

What Pegasus itself did on a Case in the same window, newest first, paged
at 50. Each row is keyed by its underlying record, so Dismiss hides that
occurrence and not the Case's New cases row.

| Kind | Record |
| --- | --- |
| Auto-matched e-mail | An automatic link of a receipt to the Case |
| Vehicle images paired | A vehicle images record merged into the Case |
| Query opened automatically | A query raised by the Worker or Automation; offers Open query, and Take while unassigned |
| Cancellation matched | The newest linked receipt whose category is cancellation, by the Case's cancellation-notice rule |

- A receipt whose current category is cancellation is the cancellation row
  only, not also an auto-matched row.
- Sub-filters: All, Auto-matched, Images paired, Query opened automatically,
  Cancellation matched.
- Columns: System action, Case, When, and the row's action with Dismiss.
  Find matches the reference, the registration and the vehicle.
- A new automatic link's stored reason names no match policy key or
  version; stored reasons are not rewritten.

### AI Actions

The office's unfinished AI jobs (Queued, Taken with its lease expiry, Draft
ready) plus those completed or failed in the window, Market research
excluded.

- A completed estimate reads Estimate done; a query-response job reads
  Draft to a query. "Taken by {engineer}" names the Engineer who adopted the
  job's draft (used the AI-draft repair spec it produced); a job nobody has
  adopted reads "Taken until HH:MM". A failed job shows its reason with Open
  Case.
- Columns: AI action, Case, State, Summary / output, When, the Draft ready
  action and Dismiss. Sub-filters: All, Estimate done, Draft to a query,
  Failed. Find matches the reference, the instruction and the reason.
- There is no Cancel here; an Administrator stops a job in Administration.
  The jobs themselves are owned by [automation](automation.md).

### Dismiss

Dismiss takes a row off the Work Centre without changing its record. A
dismissal belongs to the record behind the row and applies to everyone:
every row of that record that began at or before the dismissal leaves every
tab, so a Case dismissed from New cases also leaves Needs attention. A row
that begins after the dismissal shows again:

| Row | Begins when |
| --- | --- |
| Case | Its chase fell due (each chase is a new row) |
| Held | The hold was placed |
| Review, Unassigned | The Case entered Review |
| With Engineer, Unassigned With Engineer | The Case entered With Engineer |
| Vehicle images paired | The images were paired |
| Unidentified | The item was opened or reopened |
| Triage | The Triage changed state, or opened |
| Open tasks | The Case's newest open task was created |
| AI draft, AI action | The job entered the state it shows; a job released back to the queue keeps its creation time |
| New case | The Case was created |
| System action | The underlying automatic link, image merge, query or cancellation match |

- Due dates play no part, so a target change never brings a row back.
- Tab counts, chips, groups and pages leave dismissed rows out; the Office
  queues and Activity figures do not change.
- There is no undo, no list of dismissed rows and no notice. The page
  returns to the next row of the list, or its heading when none is left.
- The Automation Actor dismisses a record the same way
  ([automation](automation.md)).

## Cases queues

`/Cases` is one page. Its rail is one continuous list with no heading,
groups or dividers, each queue with its own count, in this order: Not
ready, Unassigned Images, Review, With Engineer, Queries, Triage, Held.
`?tab=` selects the queue; an unknown tab or Show value answers Not found.
The list takes the page's width beside the rail. No count stands beside the
list or its filters; the rail's counts ignore the filters. Queues are paged at
25, except Not ready and Closed items, which show one read of 100 and no
pager. A paged queue shows "Page n" and Previous or Next only when another
page exists. A filtered queue with nothing to show says "No work matches these
filters." States and their meaning are owned by [cases](cases.md).

**Filters.** The five Case queues (Not ready, Review, With Engineer, Queries,
Held) filter by **Find** (`find=`), which takes the
[Case or reference](#search) match and applies after typing stops;
**Principal** (`principal=`); and in With Engineer **Engineer** (`engineer=`),
whose choices are Search's and Unassigned. A filter in use is highlighted, and
**Clear** removes all of them.

**Order.** Every list starts newest received first. In the Case queues each
heading sorts its column (`sort=`, `dir=`), both ways; only the sorted heading
shows a direction. A first press sorts text A to Z and Due soonest first;
Received starts newest first. Engineer sorts by the words the row shows, so an
account that no longer resolves sorts as "Former staff". A Case without a value
for the sorted column comes last either way. Held sorts State by review date; Queries puts the Held
Cases with a review date before those reading Query, and the other way round.
Missing orders the 100 Not ready Cases the queue read, which under that sort
are the newest. Under any other sort Not ready reads the first 100 in that
order. Triage and Unassigned Images keep their order and have plain headings.
An unknown `sort`, `dir` or `engineer` value answers Not found.

The rail keeps Principal and, where the next queue has that column, the sort.
Find and Engineer stay with their queue. Sorting, filtering and paging close
the open row.

- **Not ready** holds formal instructed Cases only. Its **Missing** column
  names what holds each Case in the Case page's words, first match wins:
  "Document storage failed"; else "Original report missing" on an Audit
  without its report; else the requirements the configuration names as
  missing (Instructions, Vehicle registration, Vehicle mileage, Images, and
  on a Garage authorisation & invoice Audit External estimate), two joined
  as in "Instructions and images".
  "Review pending" is left for a Case lacking none of them, one staff
  reopened to Not ready.
- **Unassigned Images** has a Show choice. **Identified** (the default)
  lists the vehicle-images records still awaiting an instruction;
  **Unidentified** (`&show=unidentified`) the open Unidentified items;
  **Closed items** (`&show=closed`) the closed ones, each reading "Closed ·
  reason". Its count is the identified records plus the open Unidentified
  items. Identified and Unidentified list newest first, and a link to an
  Identified record beyond page 1 opens the page that holds it. The records
  themselves are owned by [image-intake](image-intake.md).
- **Queries** lists every open Case holding an open query, whatever its
  state. The tab reads Queries; a Case's stage chip and Search's stage
  filter read Query.
- **Triage** lists Triage Cases still being worked (Open, Awaiting
  information, Finding recorded), and its count is theirs. A Completed or
  Cancelled Triage Case leaves the queue and is found through Search.
  Triage Cases never appear in the Case queues.
- **Report sent** has no queue. Cancellation, rejection and Created in
  error are recorded dispositions, not a Closed queue.

**Rows.** Each queue keeps its own row shape:

- a Case row: Case/PO, registration, claimant, Principal, received, due,
  then Missing (Not ready), the Engineer (With Engineer, "Unassigned" when
  none) or the state (Queries and Held; Review has no State column).
  "Editing · name" stands under the Case/PO while a staff edit lease is
  live. An Inspection + Audit Case is one row showing its Inspection's
  claimant, Principal and registration. Registration, claimant, claim
  reference and vehicle show the Case's accepted value: staff's, then the
  extracted or looked-up one, then the instruction's (the same on Search and
  the Work Centre);
- an Identified row: Image reference, registration, received, image count
  and source; neither the row nor its quick detail names Box or custody,
  as a Box folder is implied;
- a Triage row: `t.` Case/PO, registration, Principal, received, assignee
  and state;
- an Unidentified row: U-reference, received, material kind, the canonical
  reason (or outcome when closed) and source.

**Quick detail.** No row is open until one is chosen. Choosing a row, or the
button at its end, opens its quick detail beneath it (`selected=`), headed by
the record's reference; choosing it again closes it. The reference is a link
to the record and never opens the row. For a Case: origin, workflow position,
outstanding requirements, **Current work**, the Engineer, the due and **Open
full Case**.

- Current work is the Case's Next action, the step the Case page's aside
  names, never the chase schedule's state; the row is omitted when no step
  remains. In Held it is the reason the hold was placed with, whatever
  requirement is outstanding, and "Held" where no reason is stored. In Not
  ready it is the first outstanding requirement in the aside's order: a
  failed document storage first, then a missing original report (the quick
  detail reads an Audit's documents so it matches the aside), then the
  configured requirements. An open task that takes over Next action is the
  step instead, and Current work is its description; never in Held.
- A garage Audit's "External estimate incomplete" is named from any queue;
  Vehicle registration and Vehicle mileage are named only from the Not ready
  queue. A garage Audit on its repair invoice hold reads as any Held Case,
  with the hold's reason "Awaiting repair invoice".
- A Case's due is one instant wherever it shows (list, quick detail,
  Search): its chase due instant, dated by the day it falls due.
- An Identified record's quick detail offers Add to an existing case; a
  Triage row's action, **Open Triage**, opens the Triage Case page.

## Search

`/Search` is the advanced search. Its filters are Case or reference,
Registration, Claimant, Claim reference, Principal (a select), Case stage,
Engineer (a select), Received from and to, and Origin, with Search and
Clear.

- **Case or reference**, which also takes the command palette's text, matches
  part of a Case/PO, Audit reference, registration (ignoring spaces and
  hyphens), claimant or claim reference, a whole Principal code or an
  Engineer's account id. It does not match a Case's state or where the Case
  came from. The Case pickers elsewhere and the Automation tools' free-text
  Case search match the same way.
- Case stage offers Not ready, Review, With Engineer, Report sent (no open
  query), Query (any open Case with an open query), Held and Closed.
- Results are one table, 25 Cases a page: Case/PO with the claim reference
  beneath, vehicle, claimant, Principal, type, state and due. The Case/PO
  keeps one line and a long claim reference wraps onto further lines inside
  its column, so nothing is hidden; State fits "With Engineer" on one line.
  The column widths are the
  [stylesheet's](../../src/Pegasus.Web/wwwroot/css/site.css).
- Pointer or keyboard intent on a row shows a preview beside the table:
  type, state, accident circumstances, claim reference, Engineer, due, next
  action, outstanding requirements, Open Case and copy Case/PO. The
  circumstances are read for the selected Case only; while they load the
  preview shows the shared busy word, and a failed read shows
  "Circumstances unavailable." (never "Not recorded").
- An Inspection + Audit Case with an Audit that matches is listed as two
  entries: `{Case/PO}`, opening its Inspection view, and `a.{Case/PO}`,
  opening its Audit view. Paging counts Cases, so a page may hold more
  entries than its size.
- A Triage Case is found by its `t.` Case/PO or registration; its row shows
  the Triage state and opens the Triage Case page.
- An exact Image reference or a registration also lists the matching
  vehicle-images records in their own table with their own states
  ("Awaiting definitive instruction", "Merged into Instruction-initiated
  Case", "Staff-closed").
- Search finds Cases and vehicle-images records only; Unidentified items
  are reached through Unassigned Images.
- A failed search says "Cases are unavailable" and shows no result count.
