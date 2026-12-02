# Photo capture

Photo capture asks one person for photos of one vehicle through a link they
open on a phone. A guided web app takes the photos and sends them; nothing
is installed and nobody signs in. Staff send **Direct links** from a Case;
Principal, Claim Source and Repairer contacts, and private customers
through the website, use **Standing links**. This doc covers the links, the
public capture surface, how captured items reach a Case, and what staff see.

## In short

- A link opens one capture and nothing else. Pegasus never sends a link or
  a reminder by itself: staff send by e-mail, by text or by copying it.
- A capture's photos never become Unidentified: they file on a Case, or
  become a Vehicle images record under the registration the sender typed.
- A batch settles when the sender presses Send, or the link expires or is
  cancelled with photos on it; only then do the Case's images complete, the
  note land and the Engineer's bell ring.
- Everything here hangs on the `Features:PhotoCapture` switch.

## Links

### Direct links and tokens

- A Direct link is `/c/{token}` on Pegasus's own web address (the
  `PhotoCapture:PublicOrigin` setting). The token is 256 random bits written
  as 43 base64url characters; Pegasus keeps only its SHA-256.
- A capture may hold several tokens: one per e-mail, text, copy, hand-on or
  phone session. **Resend** mints another; **Cancel** revokes them all.
- A link lasts 3, 7 or 14 days. It is live from issue until it expires, is
  cancelled, or its Case is archived.
- **Extend** adds 3, 7 or 14 days from the later of now and the expiry. It
  is offered on any link not cancelled whose Case is not archived.
- **Cancel** is offered while the link is live and stops further uploads
  only: photos already received still settle as normal.
- A capture is add-only until it ends: the sender may reopen the link and
  add more, and nothing sent is taken back.

### Standing links

- A Principal, Claim Source or Repairer contact may have one standing link,
  on the **Photo links** tab of its edit page; the one website link, for
  private customers, is on Administration › Photo links
  ([administration](administration.md)). Only Administrators manage them;
  any member of staff may copy one or show its QR code.
- A standing link is `/s/{slug}`. A contact's slug is 12 Crockford base32
  characters made by Pegasus. The website's is the address the
  Administrator types: 6 to 60 lower-case letters, digits and hyphens, not
  starting or ending with a hyphen, held by no other link (retired ones
  included); Pegasus never makes one up.
- A slug is not a secret (it lives on WhatsApp and in QR codes): it only
  starts captures, each a photo link with its own token. Starting asks for
  the registration and details, and nothing starts without a registration.
  A contact's staff take the photos themselves (quick mode) or **Send
  customer a link**, starting a capture in the contact's forwarded mode,
  carried by their own phone. The website link starts a guided capture.
- States: active, paused, retired. **Resume** reactivates a paused link.
  **Replace link** gives a new slug (the website, the newly typed address);
  the old one answers as unknown. **Retire link** asks "Retire this link?
  Its address stops working for good and cannot be resumed." and ends it
  for good; a new link may then be made.
- A link whose contact is inactive answers as unknown until the contact is
  active again; its chip reads "Contact inactive", shown instead of Paused.
- Defaults: the mode a link sent on to a customer takes (not on the
  website link, whose captures are guided), Live camera only, the lifetime
  and originals; a new link starts guided, live camera only, originals on.
- **Saved addresses** are the firm's form's inspection locations: those
  taken from the contact (its address, or a Principal's inspection
  locations), read-only, then those added on the tab, which alone can be
  edited or removed. The website link has none.
- Wording: the website panel's "Pause the link" / "Resume the link", a
  contact's "Pause their link" / "Resume their link"; "Website address";
  "Retiring…" while Retire works. Panels have no explanatory line.
- Every change writes an action-history event, under Contact or, for the
  website link, "Website photo link": "Photo link created", "Photo link
  paused", "Photo link resumed", "Photo link replaced", "Photo link
  retired", "Photo link defaults saved", "Photo link address added",
  "Photo link address changed", "Photo link address removed".

### Settings for Send

Administration › Photo links, under **Send a photo link**, sets Send's
starting mode, Live camera only and originals, which of 3, 7 and 14 days
it offers (**Lifetimes offered**) and the one it starts on (**Link
lasts**); until changed, guided, both on, all three, 7 days. Extend and
standing link defaults always offer all three. Reminder timings, daily caps
and every other limit are constants. One settings form serves this, the
website link and a contact's link defaults.

### Refusals on the staff forms

Each is shown beside its form:

| Case | Sentence |
| --- | --- |
| Website address of the wrong shape | "A website address is 6 to 60 lower-case letters, numbers and hyphens, and cannot start or end with a hyphen." |
| Website address already held | "That website address is already in use." |
| No lifetime ticked | "Offer at least one lifetime." |
| Starting lifetime not ticked | "The lifetime links start on must be one of those offered." |
| Saved address without name or address | "A saved address needs a name and an address." |
| Quick sent without a Type | "Choose a Type for a Quick link." |

## The public surface

- The app's pages are `/c/{token}` and `/s/{slug}`; its API is under
  `/capture/api/v1` and takes the credential in the `X-Capture-Link` header,
  as `c.` and a token or `s.` and a slug. Pages and API are anonymous and
  set no cookie; the token appears in a URL only on the page the link opens.
- Responses carry a self-only Content Security Policy, a camera-only
  Permissions-Policy, no referrer, noindex and no-store; no credential is
  written to telemetry.
- **One answer for every dead link.** Unknown, malformed, expired,
  cancelled, paused or retired, its Case archived, or its contact inactive:
  the page says "This link is no longer active." and "Ask whoever sent it
  to you for a new one.", and the API answers 404. They are never told
  apart; a value not shaped like a token reads no store.
- **Opened** is recorded on the link's first API call, never on a page
  fetch, because message previews fetch pages. A capture a firm starts on a
  standing link to take the photos now is Opened as it is made. A hand-on's
  staff phone carries on under a session token that never records Opened.
- The app shows the registration only, never a Case/PO or other reference.
- With `Features:PhotoCapture` off, `/c`, `/s`, `/capture`, `/PhotoCapture`
  and `/Administration/PhotoLinks` answer 404 before routing, and the rail
  item, Send photo link and the Photo links tab are absent.

## The capture

### Modes and steps

**Guided** is a page per step, for a customer; **Quick** puts the guidance
inside the camera, for a firm's staff. The app takes, in order:

1. the overview: eight angles clockwise from the front (Front, Front driver
   corner, Driver side, Rear driver corner, Rear, Rear passenger corner,
   Passenger side, Front passenger corner);
2. for each damaged area the sender marks, four stages: overview, closer,
   close-up, extra. The zones are Front, Front driver corner, Driver side
   front, middle and rear, Rear driver corner, Rear, Rear passenger corner,
   Passenger side rear, middle and front, and Front passenger corner;
   touching zones marked together make one area;
3. the number plate (step label "Number plate"), the VIN, and the dashboard
   with the mileage;
4. additional information: "Accident scene photos" ("Where it happened"),
   "Other vehicle photos" ("The other vehicle involved"), paperwork, a
   walk-around video and a note. The review page uses the same headings.

- Live camera only, when set, covers the vehicle photos; the scene, other
  vehicle, paperwork and video may always come from the camera roll.
- The walk-around video row offers "Record" (opens the camera) and "Choose"
  (opens the phone's picker).
- A damage photo taken outside the marked areas ("Add more", or the phone's
  own camera) is accepted, files in a Damage group after the areas, counts
  towards no area's stages, and sits under the app's "Other photos"
  heading.
- Photos are JPEG or PNG; paperwork is PDF, JPEG or PNG; video is MP4 or
  MOV.

### Required items

Before a capture is complete it needs the eight overviews; for each marked
area an overview, a closer and a close-up; the number plate; and the
dashboard. Extras, additional information and the note are never required.

- A sender with no keys may skip the dashboard: the skip is recorded on the
  capture, the dashboard is not listed as missing, and staff see "Skipped –
  no keys available".
- The VIN is required only when a bodyshop's own staff take the photos (on
  their standing link, or a Quick Case link of Type Bodyshop) and the link
  has not been handed on. They are asked for "A clear shot of the VIN plate
  or chassis number."; a customer sees the VIN as optional, and a customer
  a link was handed on to is not asked for it.
- Missing items read "No overview photos", "Overview {n} of 8", "{area}:
  overview" / "closer" / "close-up", "No number plate photo", "No dashboard
  photo" and "No VIN photo".
- After Send with items missing, a sheet headed "Could you add a few
  more?" lists them, with "Add more" and "That’s everything". On the damage
  step the same question appears only when a damaged area has fewer than 3
  photos, naming that area; its nudge buttons read "Add more photos" and
  "Continue with {n}".

### Coming back

- After Send a Case link or a handed-on link says "Forgot something? Open
  the same link again to send more photos for this vehicle." A capture
  started from a standing link, its QR code or the website says "Forgot
  something? Open the link again and enter the same registration to send
  more photos for this vehicle."
- A reopened link says "You've already sent us {N} photos – add more?";
  its review strips show only this visit's photos, and a strip with earlier
  ones adds "Plus {n} sent earlier".
- Photos not yet sent are held only in the open page: a reload or closed
  tab loses them and the sender retakes them. Photos already sent are safe.
- Once a photo has filed against a capture's registration the registration
  is locked ("The registration cannot change once photos have been sent.").
  Until its first photo, a standing capture is routed again each time its
  details are saved. A Case link keeps its Case's registration, shown
  read-only, and ignores a typed one.

### Originals

Full-size originals follow in the background or are not sent; there is no
"required before sending" choice, so nobody is held at Send.

- The original is the camera's full-resolution frame, sent after the
  photo. One over 25 MB, or one the phone cannot read, is not sent and the
  compressed picture stands.
- It files as the next version of the same Box file: the image keeps its
  tile, tags, report place and crop, Box keeps the compressed picture in
  the file's history, and the report prints the original once filed.
- While a capture has no Case the app is told originals are off; if its
  record later reaches a Case, the compressed pictures stand.

## Sending a Direct link

- **Send photo link** (Case ribbon and Files head) opens the shared send
  dialogue over the Case ([reports-and-sending](reports-and-sending.md)
  owns it); its page without script is `/PhotoCapture/Send/{caseId}`.
- A closed or archived Case cannot send one: the button is hidden and Send
  refuses with "The Case cannot take a photo link." Links sent before it
  closed keep working.
- One channel shows at a time: **Email**, **Text message** or **Link to
  copy**. Nothing is sent until **Send by e-mail** or **Send by text**;
  **Create link to copy** sends nothing. WhatsApp is Copy link and the
  staff member's own phone.
- Name, accident date and mobile start from the Case and may be changed;
  the e-mail address is typed, as a Case holds none. Staff choose the mode,
  **Type** when Quick (**Accident management** or **Bodyshop**, required),
  the lifetime ("Link lasts"), Live camera only and full-size originals.
- A sent link returns with "Link sent to {name} by e-mail" (or "by text").
- A form posted again under the same operation key (a refresh, Back and
  send) issues, sends and texts nothing more; as only the token's digest is
  kept, a repeat opens the link's page or returns to where it was asked.

### Quick links from a Case and the hand-on

- A Quick Case link opens the firm's staff start and form: Accident
  management names the Case's Principal as the instructing firm and offers
  the saved addresses of the Principal's standing link; Bodyshop names no
  firm (so the firm lines are left out), offers no saved address and asks
  for the VIN. Either form opens with the customer's name and accident date
  from Send, which the firm may change.
- **Send customer a link** hands the same capture on, keeping what the
  firm typed: a guided link to the same Case, carried by the staff
  member's own phone. The hand-on screen reads "We've created a link for
  {registration}. Forward it to the customer and they'll be guided through
  the same photo steps."; the firm's phone is then headed "Sent to the
  customer" (a standing link's hand-on keeps "Instruction received").
- The link then reads "Sent on to their customer" (Recipient "Forwarded to
  customer"). The customer's opening is not recorded, so the firm's Opened
  shows until photos arrive.

### The e-mail

- A staff send from an Outgoing approved mailbox, template **Photo link**
  ([reports-and-sending](reports-and-sending.md) owns sending;
  [administration](administration.md) the template editor).
- Placeholders: `{registration}`, `{claimant}`, `{photo link}`, `{link
  expiry}`, `{principal name}`. `{claimant}` is the first word of the
  customer's name, passing over a first word of Mr, Mrs, Miss, Ms, Mx or
  Dr ("Mr Leroy Ejiofor" is greeted "Hi Leroy,"); a name that is only a
  title and surname is greeted whole ("Hi Mr Ejiofor,"). The hand-on
  message greets the same way.
- Subject: "Photos of {registration} for Collision Engineers", or "Photos
  for Collision Engineers" with no registration. Staff may edit it.
- The message is shown with the name, registration, Principal and expiry
  filled; `{photo link}` stays until the link exists. Once edited it says
  "Edited for this one only." with "Put the standard wording back". An
  edited message is sent as written; an unedited one follows the form's
  name and lifetime when sent.

### The text

- Texts go through Azure Communication Services from an SMS-enabled UK
  mobile number on Pegasus's own resource, over the Web's managed identity;
  with no number configured nothing offers Send by text. Replies and
  delivery reports are not read, so accepted is not delivered.
- Only a UK mobile is texted (07 and eleven digits, or +44 7, 0044 7 or 44
  7; spaces, dashes, dots and brackets ignored): the form's Mobile on Send,
  the link's (changeable) on Resend. Anything else: "Enter a UK mobile
  number to send by text."
- The message is the **Photo link (text)** template, with the e-mail's
  placeholders and the same edit and restore controls. Its built-in body:

  ```text
  Hi {claimant},
  Collision Engineers need a few photos of {registration} to assess the damage. Please open this link on your phone:
  {photo link}
  The link works until {link expiry}.
  ```

- A text without `{photo link}` gets the link on its own line. An empty
  text, or one over 1,530 characters (ten SMS segments), is refused with "A
  text message is required."
- One operation key sends one text: the act is written to history before
  the provider is asked, and a repeat is refused with "This text was
  already sent." The answer is written after: "Sent by text · {name}" with
  the message id, or "Text not sent · {name}" with the failure code, which
  the page shows beside "Text not sent".

### Resend, reminders and Log call

- Only a Direct link is sent again, by **Resend** (from Direct links, the
  link's page or the Case): the same send dialogue, the standard wording, a
  fresh token. It counts as a reminder only when one was due, by text or
  e-mail alike; there is no separate reminder template.
- Resend on an expired link is refused with "The link has expired; extend
  it first."; on a cancelled one with "The link was cancelled; send a new
  one from the Case."
- A reminder is due when a link is not opened 24 hours after it was sent,
  and again 48 hours after that reminder; when it was opened or has photos
  coming in but has had 4 quiet hours since the last photo, opening or
  reminder; when something is missing once it was sent; and when it
  expires within a day. A Complete, Expired, Cancelled or Needs a phone
  call link is due nothing. Pegasus only shows what is due.
- **Log call** records a phone call on a Direct link that is not cancelled.
- History names who acted: "Reminded · {name}", "Cancelled · {name}",
  "Link extended · {name}", "Call logged · {name}" and the text lines. The
  Automation Actor reads "Automation" there and in Sent by; a link records a
  staff sender only when staff sent it.

## Statuses

A capture's status is derived each time it is read, never stored. Its
photo count counts photographs only, not paperwork or video.

| Status | When |
| --- | --- |
| Sent, not opened | The link has not been opened |
| Opened | Opened, no photo yet |
| Photos coming in | Photos received, not yet sent; paperwork or video alone is not photos |
| Something missing | Sent, or expired with photos, and a required item is missing |
| Needs a phone call | Two reminders, nothing back (no item, no opening) since the last, and no call logged |
| Complete | Sent, or expired with photos, and nothing required is missing |
| Expired | Expired with no photos, or its Case is archived (no reminder, Resend or Extend then) |
| Cancelled | Cancelled by staff |

A capture a standing or website link started is never sent again and is not
graded against the checklist: it reads **Uploading**, with its photos so
far, until its photos settle, then **Received** with its photo count.

## Routing and filing

Each item is its own receipt on the Photo capture channel, never
Unidentified and never held in Box holding. Receiving, custody and image
pairing are owned by [intake](intake.md), [documents](documents.md) and
[image-intake](image-intake.md).

### Where items go

- **A Direct link** files each item on its Case as it arrives. The member
  of staff who sent it decided, so its photos file on any Case that is not
  archived, report-sent, closed and Triage Cases included.
- **A standing capture** whose typed registration matches exactly one
  eligible formal Case (within the link's Principal's Cases when the link
  belongs to a Principal; never a Triage Case), whose incident date does not
  contradict the typed one, files each item there as it arrives, as the
  routing's system work.
- The Intake log gives each item's reason: "Destination declared by the
  photo link sent from this Case.", "Destination chosen from the
  registration typed on the photo link." or "Photo link item: waiting for
  its capture to be sent; no identification ran."
- **Any other standing capture** waits, its receipts processed with no
  identification. At settle Pegasus matches again with the link's
  Principal and the typed accident date: one eligible Case takes the batch
  straight on; none or several make its photographs one submission group,
  carrying the typed registration and date, that registers as a Vehicle
  images record (Awaiting instruction, own Box folder). The record pairs by
  the usual rules, without the link's Principal and never with a Case whose
  incident date contradicts the typed one; with several Cases staff choose
  on its page. There is no check-the-match state.
- Paperwork and video on a capture with no Case are kept with it (not in
  the group) and file as type Other on whatever Case its record reaches,
  Triage or report-sent included. Kept files whose record is closed or
  never pairs stay unfiled, each opening from the link's page; nothing is
  filed, chased or deleted.

### Settling

A batch **settles** once it holds a photo and the sender has pressed
**Send**, or the link has expired or been cancelled. A Send with no photos
settles nothing but still counts for photos that arrive later. The Worker
checks every minute, so a Case moves within about a minute of Send once
every photo has filed.

- A batch on a Case settles when every photo in it has filed in Box or has
  ended for good without filing (its work failed before filing, its link
  was withdrawn or moved, its replay gave up, or Pegasus's replay window
  closed before filing started). A photo that can never file does not hold
  its batch; a staff-linked photo whose filing never starts does.
- An item in flight (received in the last five minutes, no receipt yet)
  holds its batch; an older one joins the next batch on its retry.

When at least one photo of the batch filed on the Case:

- the Case's images complete, never on the first photo, and once per
  capture, only for a batch with photos; staff cannot mark images
  incomplete ([cases](cases.md) owns completeness). The Case history reason reads "The photo link's photos are
  in: the sender pressed Send, or the link ran out or was cancelled with
  photos on it.";
- the sender's note is written once into the Case's Notes as "Customer's
  note (photo link): …"; a changed note is appended. On a Triage Case it is
  added to the Triage notes in the same words, a longer note as up to four
  notes of 500 characters in order, and nothing on a completed or cancelled
  Triage Case. The whole note always stays on the link's page;
- empty Case fields fill from the typed details ([Case fields](#case-fields));
- the Case Engineer's bell rings, "Photos received", once for each batch
  that brought photos. A Case with no Engineer rings nobody, and an Engineer
  assigned later is not told; the Case history shows the photos.

A batch with no photo filed, or whose Case is archived, settles with none
of these; photos already filed stay. Photos added after a settle form the
next batch, matched again when it settles, and with no Case make a further
Vehicle images record for the same registration.

When a capture's Vehicle images record merges into a Case (only the merge
counts, not the pairing's links before it), each batch finishes there on
its own: note, fields, its kept files as Other, and one bell. The merge
completes the images only if the capture has not completed a Case's images
before. Image pairing from any other channel rings no bell.

These narrow cases stand as built: a note can land on a Case archived as
the settle runs; the bell can ring twice if the Worker stops between
ringing and recording it; a photo still uploading at cancel can form a new
batch that rings a second bell. A fault while filling fields leaves the
batch for the next run, typed values kept; a retried settle files nothing
twice.

### Names and baskets

- Items go straight into the Case's Box folder, with no subfolder of their
  own ([documents](documents.md)). An item is named by the Case's document
  number, its story position and a plain label in the app's own words: the
  angle; the zone and stage; Damage; Number plate; VIN; Dashboard; Accident
  scene; Other vehicle; Paperwork; Walk-around video.
- A damage photo taken at a stage carries the stage digit (1 overview, 2
  closer, 3 close-up, 4 extra) before its two-digit position, as in
  `014 02-101 Front driver corner overview.jpg` then `015 02-201 Front
  driver corner closer.jpg`. Every other photo, a loose damage photo
  included (`04-03 Damage.jpg`), keeps two digits. A name already given is
  never changed.
- The inspection images (overview, damage, number plate, VIN, dashboard)
  arrive In report. The scene, the other vehicle, paperwork and video
  arrive not In report, and the other vehicle arrives tagged Third party.
  Moving an item between the two is the In report toggle.
- Paperwork and video file as documents of type Other, decided by the
  item's kind, so paperwork sent as a JPEG or PNG is Other too.
- A link's photos nobody has ordered follow the story order in the report;
  an order an engineer sets is never changed. Other channels keep arrival
  order ([documents](documents.md)).

### Case fields

When a capture settles on a Case, the claimant name, contact number,
accident date and mileage the sender typed fill the Case's empty fields as
Facts with source **Photo link** ([intake](intake.md) owns provenance).

- A value already on the Case is never overwritten, except that a typed
  mileage replaces a DVSA estimate. A typed mileage ranks below anything
  from the instruction and above the estimate; a mileage from the
  instruction, one staff entered and an exact MOT reading are never
  replaced. The report still says the mileage was "advised by our
  instructing principal".
- The registration is never written: it routed the capture.
- The typed inspection location is not written; it stays on the capture
  and staff type the address if they want it. So do the views with no Case
  field: roadworthy, preferred outcome, in hire, airbags and steering.
  Staff see these answers in short labels (Location, Roadworthy, Outcome,
  In hire, Mileage, Airbags, Steering); a location the sender chose reads
  as the app offered it, such as "With the customer".

## What staff see

### The Photo capture page

`/PhotoCapture` is a rail item after Cases, with no count. Two tabs:

- **Direct links** (the default) lists Vehicle, Case (with its Principal),
  Recipient (the mobile, or "Forwarded to customer"), Status, Photos (with
  what is missing) and Sent. Status adds "Reminder due · {reason}" ("Not
  opened", "Started but not finished", "Something missing" or "About to
  expire"), else how many reminders were sent. Scopes, each counted:
  **Awaiting** (default; a live link not complete), **Needs chase** (a live
  link with a reminder due, or needing a call), **Complete**, **Closed** (a
  dead link not complete), **All**. The tab counts its Awaiting links.
- A row carries one act: Resend while the link is live and a reminder is
  due or it is unopened, opened or missing something; else Log call when it
  needs a call (returning with "Call logged"). Cancel and Extend are on the
  link's page.
- **Standing links** is the directory of links not retired (contacts by
  name, the website's last, reading "Private customers"), with Paused or
  Contact inactive and how many captures each started; beside it the
  submissions: Vehicle, Standing link and how the photos came ("Their staff
  took them", "Sent on to their customer", "Customer, from our website"),
  Customer, Destination (the Case, or the Vehicle images record "Awaiting
  instruction"), Photos and Received. Anyone may copy a link or show and
  download its QR code; Administrators also get **Defaults** and
  **Manage**. The tab counts the standing links.
- Lists search on the server, page at 25 and keep finished links. Rows are
  one line; narrow windows drop columns rather than scroll, but the
  Principal under a Direct link's Case always stays.

### A link's page

`/PhotoCapture/{id}` shows the status beside the registration.

- One primary act, on a Direct link only: Resend when a reminder is due,
  Log call when it needs a call, else Resend while live. Then **Open case**
  (the Case's Files) or **Open Vehicle images**, and More with the rest,
  Extend by 3, 7 or 14 days and Cancel link last.
- Photos: a one-line Missing summary, filters All, Overview, Damage and
  Vehicle ID, and tiles opening in the shared viewer (titled by file name,
  with an "n / m" counter); a damage photo taken
  at a stage shows "Overview", "Closer", "Close-up" or "Extra". Paperwork
  and video are listed as files, each opening as any received file does.
- A Summary (Direct link: Case, Recipient, Principal, Sent by, Accident,
  Expires, Chase; standing capture: Destination, Standing link, Customer,
  Accident, Received), the sender's note and answers, and folded History.
- Cancel is one act wherever offered, and a repeated click cancels once.
  Log call, Extend and Cancel are refused where the page would not offer
  them: "The action was not applied because the item changed or the action
  is not permitted. Reload and try again."; a repeat of an act already
  recorded is answered as done.

### The Case's images

On the Case's Files → Images ([case-workspace](case-workspace.md) owns the
gallery):

- one photo link bar for the Case's primary capture (the latest with a
  photograph that is not cancelled, else the latest): "Direct link" or
  "Standing link" with its source, the status and photo count ("No photos
  yet" when none), up to four of the sender's answers, the missing line,
  and the customer's note. A live Direct link offers Resend; any live link
  has More with Link details and Cancel link; a dead one has Link details.
  Other captures fold under "Other photo links on this case ({n})";
- the photos in story groups, with photos still filing shown as such. The
  Case shows a capture's photos once any of its Vehicle images records has
  reached it.

A Vehicle images record a capture made shows its Images first beside a
Summary with the source Photo link, the details and the note, on the record
of every batch ([image-intake](image-intake.md) owns the record).

### Not shown, by decision

The staff pages carry no explanatory subtitles or hints; there are no
"Arrived today" or "Awaiting instruction" totals and no "In progress" scope;
no "Engineer told at" on a row; and Case images have no stage hints, no
joined "Number plate, VIN and dashboard" group and no "Additional
information" heading.

### Automation

The Automation Actor does on Direct links what staff with casework do,
through the same Core commands: it reads the lists and a link's page,
issues and resends, extends, cancels and logs a call where the link's page
offers it, and sends by e-mail or text only with its send scope. Standing
links stay with Administrators ([automation](automation.md)).

## Limits

| Limit | Value |
| --- | --- |
| Page requests, per IP | 30 a minute |
| The app's context reads, per IP | 60 a minute |
| Uploads, per IP | 300 a minute |
| Captures started, per IP | 10 an hour |
| Items, per link | 120 a minute |
| Per capture | 250 photos, 250 originals, 20 documents, 5 videos, 1.5 GB |
| Captures started, per standing link | 100 a day (website), 50 a day (contact) |
| One request body | 4 MiB; a larger file goes in 4 MiB parts |
| One photo | 10 MB |
| One original | 25 MB |
| One document | 25 MB |
| One video | 100 MB |

A request past a rate limit, a size, a per-capture count or a daily cap is
refused, and nothing past the cap is kept.

## Failures on the phone

- When the phone cannot reach Pegasus, or a refusal has no words of its
  own, the app says "We couldn’t reach Collision Engineers. Check your
  signal and try again.", also as a retry while photos wait offline or one
  has failed three times running; a hung request is retried.
- Send waits while any photo is still to go, and the browser asks before
  the page is left. A photo Pegasus refuses is outlined, does not hold Send
  back, and the review counts "{n} of {m} uploaded".
- A file the app refuses for its size is not sent: "The file is larger than
  this link accepts."
- When the phone cannot read a picked file the app says "We couldn’t read
  that file from your phone. Please add it again.", the file is not added
  or retried, its row is outlined like a refused one, and Send is not held
  back. Files are read 4 MiB at a time; a video is never read whole.
- An item carries the id the phone gave it, so a retried upload is the same
  item, declaring its first attempt's Case and joining the open batch.
- The server's refusal sentences the phone shows are kept as they stand in
  the capture code.
