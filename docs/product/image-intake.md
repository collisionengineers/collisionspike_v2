# Image intake

Vehicle photographs often arrive before the instruction they belong to, or
with nothing that says which job they are for. This doc covers how Pegasus
decides which images are photographs, how image-only material is routed by
the registration its photographs read, the Image intake record (shown to
staff as **Vehicle images**) that holds it until an instruction arrives, how
that record pairs and merges with a Case, and Unidentified items. The intake
pipeline and the Worker do the routing; staff, and the Automation Actor
through the same Core commands, take the decisions it leaves to people.

## In short

- Only images become Unidentified. A source that carries a PDF, a Word
  document or a recognised report is a document carrier and never does.
- Mailed photographs whose registration matches exactly one eligible Case
  are filed on that Case. With no match they register one Image intake
  record; with no readable or with conflicting registrations they become one
  Unidentified item.
- A group of images (a multi-file upload, a photo link's batch) is judged as
  one: one outcome and one reference for the whole group.
- A manual upload whose photographs match a Case waits for staff, even for a
  single match.
- An Image intake record is never a Case/PO. It merges into one Case, or staff
  close it with a reason. Nothing is deleted or reused.

## What counts as a photograph

One Core policy decides which images are photographs, before any image is
kept as its own asset. Its purpose is to keep vehicle photographs and filter
out everything else a source carries: signatures, logos, letterhead,
charts and other recurring graphics. It applies to every image a source carries: attached,
inline in an e-mail body, or embedded in a PDF or Word document.

- A directly uploaded image is always kept.
- Any other image is a photograph only when it is a JPEG or PNG whose
  shortest side is at least 200 pixels and whose longest-to-shortest side
  ratio is below 3.
- An image inline in an e-mail body must reach a shortest side of at least
  400 pixels and a ratio below 2.5, because signature art is sent inline.
- File size plays no part. An image whose size cannot be read is kept.
- Letterhead art is never a photograph: an image placed on every page of a
  PDF of two or more pages, and a picture placed in a Word document's header
  or footer. A picture in the body of a Word document is judged by its size.
- Graphics that recur across many senders' documents but pass the size rule
  (logos, a seal, report charts, signatures, a rates guide pasted into an
  e-mail's body) are named in a fixed list of known graphics and matched by
  an appearance fingerprint, so a re-encoded or resized copy is still caught.
  A new entry needs operator approval and the same corpus measurement as the
  others.
- Inside a vehicle-capture document a photograph must also be one of the
  document's designated photographs; no other image in it is one.
- A full-page raster on a page with almost no text is judged by the scanned
  page rule ([documents](documents.md)): a scanned document page yields no
  image, a photograph that fills the page is an ordinary embedded image.
- One photograph carried twice (attached and embedded, or repeated across
  pages) is shown and recognised once, preferring the attached copy. Each
  visible placement in a PDF keeps its own asset row with its placement
  recorded, but the bytes are stored once.
- Letterhead art and known graphics are never Image intake candidates and
  never appear in a gallery. They stay only inside their retained original.
- A rule change never reprocesses old receipts. Signature graphics already
  filed as Case images stay until staff remove them.

## Image material and document carriers

**Image-only material** is a receipt with at least one selected photograph,
no instruction draft or extracted instruction fields, and no recognised
non-image document. It may be an image, a PDF of photographs or an e-mail
carrying photographs.

- A source carrying a PDF, a Word document (.doc or .docx) or a report the
  third-party report profiles recognise is a **document carrier**. It is
  filed as a document and never registers an Image intake or an Unidentified
  item, whatever its issuer. A PDF counts when it is carried by an e-mail or
  has a text layer; a PDF uploaded on its own with no text layer (a PDF of
  photographs) and a vehicle-capture document are not carriers, and a Word
  document uploaded on its own is the source, not a carried file.
- A carrier's photographs are still selected. They are filed as Case images
  with it once its Case is matched, the known graphics left out.
- On mail, the photographs inside a carrier and those attached beside it are
  read for a registration, which is a mail-linking signal
  ([intake](intake.md)). An e-mail carrier with no Case waits in No Case Found.
- On a lone manual upload filed as a document, the photographs are read and
  the one registration they agree on offers the matched Cases for staff to
  confirm. The file itself never registers and never becomes Unidentified.
- A Word document uploaded on its own is a document like any other.
- An e-mail whose only images are its signature is not image material. With
  no Case it waits in No Case Found. An e-mail whose only content is
  photographs in its body is image material.

Automatic image routing takes only image-only material that:

- holds no Case and is not a Triage request;
- has no ambiguous, conflicting or incomplete instruction read (an
  incomplete read, such as a PDF over a reader budget, never enters image
  automation);
- comes from an image, PDF or e-mail source; and
- has no mail category, or was decided Unclassified. Any classified message
  stays out.

A Triage request that opened no Triage has its photographs read and the
reads recorded, for the classifier agent's Open the Triage
([automation](automation.md)). The read links nothing and opens nothing.

**Register images by hand.** Staff may register unlinked image-only material
that has no mail category as an Image intake, from the message or from its
Unidentified item, under a registration they enter and a reason. Automation
never widens to material outside this rule.

### Vehicle-capture documents

A vehicle-capture document is recognised by its layout and prints the
vehicle's registration ([intake](intake.md)). Its photographs pair on the
printed registration, never on plate reads, and the printed registration
matches a Case's registration exactly or not at all.

- Its photographs are images for an existing Case. On mail, or a staff
  forward of it, with no Case holding the printed registration nothing
  registers, not even an Unidentified item: the e-mail waits in No Case Found
  with its photographs.
- On such an e-mail **Register images** and **Link to case** stay available
  to staff, and the classifier agent may set Pre-Pegasus case.
- A capture document staff upload by hand registers an Image intake, alone
  or in a group, so staff have a record to link.

## Routing one receipt

A receipt that is not part of a multi-member group (a mailed message, or a
single uploaded image) is routed on its photographs' reads. Each selected
photograph is read once; a read below the automatic recognition bar
([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)) or made
of digits alone does not count.

| What the reads give | Mail | Manual upload |
| --- | --- | --- |
| Any photograph's read failed technically or recognition was unavailable | One Unidentified item, Technical processing failure | Same |
| Two or more distinct registrations | One Unidentified item, Conflicting identification | Same |
| No usable registration | One Unidentified item, No usable identification | Same |
| One registration that matches exactly one eligible formal Case | Filed on that Case as evidence, with no Image intake or Box folder | Waits for staff ([below](#manual-uploads-that-match-a-case)) |
| One registration that matches no eligible Case | Registers one Image intake | Registers one Image intake |
| One registration that matches several eligible Cases | Registers one Image intake | Waits for staff; registers once the match is declined or the wait ends |

- A Case matches when its confirmed registration equals the read exactly. A
  read one character longer than a standard registration whose fifth
  character is a `1` is retried without that character. A
  read one character short matches only when it is the sole candidate, and
  the Case's registration is then the one recorded.
- Eligible formal Cases are pre-report instructed Cases
  ([intake](intake.md)). A Triage Case never takes photographs before they
  register; it can take a registered record through the merge.
- One image's plate candidates that disagree resolve to the accepted read
  from the largest plate area, with confidence breaking a tie.
- A confident read contained in a longer confident read of the same receipt
  or group is not a distinct registration: `AK24` beside `AK24UYD` is
  `AK24UYD`.
- Mail already linked to a Case files its original message, documents and
  photographs on that Case with no registration needed
  ([documents](documents.md)).

## Image submission groups

A multi-file manual upload, and a photo link's batch that settles without one
eligible Case, are each one **submission group**. An e-mail is one receipt,
never a group. A damage close-up with no visible plate stays with the
overview photographed beside it: the group, never one image, reaches an
association, a registration or an Unidentified outcome.

- The member count is fixed at submission and never inferred from what is
  stored. Routing runs only once every declared member is present and every
  member's photographs have a terminal recognition outcome (a read, no
  readable result, unavailable, or a technical failure). Until then the
  group waits and is evaluated again as members complete.
- Only image-only members are read and routed. A non-image member (an
  instruction document, say) counts towards membership but is never scanned
  and never blocks the image members.
- A member whose file could not be read travels with the group and does not
  vote. A group of nothing but such members is one Unidentified item, Could
  not be read.
- An image whose outcome is recorded is never scanned again, however often
  its group is evaluated.
- The decision reads the distinct accepted registrations across every
  selected photograph of every image member, never one preferred read per
  member or per PDF.

| Group outcome | Result |
| --- | --- |
| Any member's recognition failed technically or was unavailable | One Unidentified item, Technical processing failure; nothing associates or registers |
| Exactly one distinct registration | One Image intake for the whole group, one Image reference, every member recorded against it |
| No registration, or more than one | One Unidentified item holding every member, No usable identification or Conflicting identification |

- No member of a group associates with a Case while the group routes, even
  where one member's read would pick one Case. A registered group pairs
  afterwards under [pairing](#pairing-and-merge).
- While any member is pending, nothing goes to the Box holding folder.
  Members stay in retained storage and are held only if the group resolves
  to Unidentified ([documents](documents.md)).
- A group still pending when its two-hour intake escape window closes
  ([intake](intake.md)) is registered Unidentified, every member held first;
  a photo capture group never becomes Unidentified
  ([photo capture](photo-capture.md)).
  The window is judged on the database server's clock, from the group's
  stored receipt time.

## Manual uploads that match a Case

Staff confirm every image destination on a manual upload; matching only
supplies suggestions ([intake](intake.md) owns the upload pages).

- A single image or a group whose one registration matches one or more
  eligible Cases registers nothing while it waits: no Image intake and no Box
  folder. The upload offers the matched Cases, even when exactly one matches.
- **Add to an existing case** files the images on the chosen Case.
- Declining the match (Leave or Cancel), or leaving it undecided until the
  escape window closes, registers the group as one Image intake with its Box
  folder at that point. The wait never escapes to Unidentified.
- After a decline or an expired wait, the record carries the registration as
  read, even when it is one character short of a matched Case's. Staff
  correct the as-read registration on the record.
- Once staff have linked or unlinked any member of the group, the group
  keeps their per-member decisions and gains no automatic link. It merges
  only once every member is linked.
- A discarded upload registers and associates nothing, and a replay of its
  work cannot change that.

## Photo link batches

A photo link's photos arrive one receipt per item
([photo-capture](photo-capture.md)). A capture for a known Case, or one whose
typed registration already matched one eligible Case, files each photo on
that Case as it arrives and forms no group.

- A capture with no Case is not a group until it settles. Its receipts wait,
  processed, and are never Unidentified.
- When it settles it is matched again with the link's Principal and the
  accident date the sender typed. One eligible Case takes the batch with no
  group and no record. None, or several, make the batch one submission group
  carrying the typed registration and date.
- Every member reads as the typed registration and no plate is read. The
  group registers one Image intake without associating in the same pass.
- Photos added after a settle are the next batch, matched again when it
  settles.

## WhatsApp bursts

Images from a chat whose files Pegasus wants ([whatsapp](whatsapp.md)) are
filed by the Worker's minute step as one submission per burst, channel
*WhatsApp*, never as single receipts.

- A **burst** is one sender's images in a chat with no gap over 75 seconds
  (or one WhatsApp album), at most 20. A group's image with no author is its
  own burst. It settles once its last image is 90 seconds old and every
  image's file has arrived; an unstaged file waits up to an hour from the
  message's time when the office PC has it cached, and never less than five
  minutes from when Pegasus retained it, before being left out of that burst
  (if that file arrives later, it is filed as a burst of its own). Only images
  received (not sent from the office PC) of JPEG or PNG type count.
- A burst whose messages all stand linked to a Case, with exactly one Case
  common to every message's links, files its images on that Case, as a
  member of staff's choice would, and reads no plate. A message linked to no
  Case, or no single Case in common, and the burst is read like any other.
  The Intake log's reason is "Destination: the Case the WhatsApp message is
  linked to."
- Any other burst is identified from its photographs as a staff upload's
  batch is: one registration registers Vehicle images (which pair with the one
  eligible Case that carries it); none, or conflicting readings, make one
  Unidentified item. Nothing creates a Case, and a one-image burst routes as a
  group. Its reason is "WhatsApp image: identified from its photographs; no
  instruction was read."
- An image whose file cannot be read, or is larger than a file may be, or
  whose burst names a submission that no longer matches, is set aside: it is
  not tried again, and the Worker logs a warning with how many.
- The WhatsApp message keeps the token its image was submitted under
  (`MediaBurstKey`) and, once the receipt exists, the receipt
  (`IntakeReceiptId`), so a settled message is not filed twice and is not
  purged while the item exists.

## Image intake records

An Image intake is a lifecycle record over its origin receipt. It never
allocates a Principal, a Case/PO or a Case row. Its **Image reference** is
`{normalised registration}-{sequence}`, two digits at least (`-01`) and
growing past `-99`, never reused. Screens say "Vehicle images" and "Image
reference"; the record's page is `/VehicleImages/{id}`.

| State | Meaning | Leaves by |
| --- | --- | --- |
| Awaiting instruction | Registered; searchable; waiting for its Case | Merge, or staff closure |
| Merged into a Case | Its photographs are on the Case; the reference stays as linked history | Terminal |
| Staff-closed | Closed by staff with a reason | Terminal |

Lists and chips show these labels, with Staff-closed as "Closed"; the
record page reads "Awaiting definitive instruction" and "Merged into
Instruction-initiated Case".

- Registration is the pipeline's automatic act (system worker) or a reasoned
  staff act. Merge and closure are named, reasoned history events.
- Staff closure needs a reason and is never automatic. There is no generic
  Close control. Merged and Staff-closed records are read-only.
- Staff with the casework right, and the Automation Actor, may record,
  replace or clear the record's known Principal; "Not known" is a real
  choice. This needs no reason. Both may close the record with a reason.
- Staff with the casework right may correct the registration of a record
  Awaiting instruction while editing it. The correction is a named history
  event that states the old and the new registration, the Image reference
  and the record's Box folder keep their names, and pairing runs again on the
  corrected registration. A replay of the original registration still returns
  the record. Merged and Staff-closed records cannot be corrected.
- Editing the record takes a record-scoped edit lease
  ([case-workspace](case-workspace.md)). A second editor asks the holder to
  hand it over, exactly as for a Case, and the page offers Ask to edit, the
  holder's Accept and Deny, and Take over anyway after an unanswered request;
  the Automation Actor's lease is taken at once.
- Chase-due is derived, never stored: a record Awaiting instruction is due
  once its registration time has stood for the configured chase interval,
  the same whole-day value a Not ready Case's first chase uses
  ([cases](cases.md)). It has no hold, no stop and no chaser draft.
- No relative age is shown for either half of a pairing; each keeps its own
  received or registered time.
- Records are searchable by Image reference or registration and show their
  state by name. Cases lists those Awaiting instruction under Unassigned
  Images ([work-centre](work-centre.md)).
- The record shows its photographs, custody, registration reading and
  history. A record a photo link made names Photo link as its source, with
  what the sender typed. It offers Open Triage when a Triage Case shares its
  origin receipt. It exposes no Box link.

## Pairing and merge

A record Awaiting instruction pairs with a Case automatically when the rules
below find exactly one target. Otherwise staff decide.

- **Candidates.** Eligible pre-report instructed Cases carrying the
  registration, and open Triage Cases not yet linked to their instruction
  Case. A formal Case takes precedence: Triage Cases count only when no formal
  Case remains.
- **Principal scope.** A known Principal is a hard scope applied before any
  uniqueness count: only its Cases are candidates, so two Principals' Cases
  with the same registration are no tie. An unknown Principal leaves every
  candidate.
- **Accident date.** A record a photo link made carries the typed accident
  date: a Case whose incident date differs is not a candidate. A date
  missing on either side excludes nothing.
- **Match.** Exactly one candidate's confirmed registration equals the
  record's. A registered registration is never completed from a near miss. A
  multi-member group also needs the scoped candidate set to be exactly one
  Case.
- **Manual uploads.** A Case that existed when the images registered stays
  the staff decision the upload offered. Only a Case created afterwards pairs
  by itself, and a Case that existed plus a later one is not a unique match.
- **When it runs.** On registration, when a Case is accepted, on replay of
  either, and on the reconciliation timer, which retries the oldest records
  Awaiting instruction (linked-but-unmerged ones included). Both arrival
  orders resume the same operation. A record with no current match is
  neither dropped nor permanently excluded, and one failure does not stop
  other pairings.
- **Withheld.** When automation is withheld the page says why: the recorded
  Principal has no eligible Case with this registration, or more than one
  Case could match. The page lists every eligible Case for the registration,
  unfiltered, with its Principal. Nothing is stored for this.
- **Staff link.** **Add to an existing case** reaches any Case in any state
  and any Triage Case, refusing only an archived Case. A staff decision is a
  reasoned override and stays authoritative; recovery never undoes a staff
  unlink or reassignment.
- **Merge.** Every current image member must be associated before a group
  merges, and it merges once. Automatic writes recheck identity and
  uniqueness in their transaction. Merge rechecks every association, an
  automatic destination's eligibility and the Case's edit lease, and yields
  to a live lease and retries.
- **Origin decisions.** A reasoned staff decision on the origin of a
  non-manual registered group also completes its untouched members, recording
  the staff identity, reason and version under system-worker attribution. It
  never overwrites or revives a member with association history, and the
  final merge refuses an origin decision that changed.
- **The fold.** When the merge completes, the record's Box folder is folded
  into the Case folder ([documents](documents.md)). Each photograph becomes a
  Case image and each other file the record came from (such as the source
  PDF) a Case document, each with the next document number. Crop, rotation
  and tags travel with the photograph. The fold is system work, holds no
  staff lease and files nothing twice on replay.
- **Images complete.** The fold completes the Case's images, so a Not ready
  Case with nothing else missing moves on ([cases](cases.md)). A record made
  by a photo link whose capture already completed the Case's images does not
  complete them again. A Triage Case records no image completeness.
- **Seen.** Pairing shows as the derived Associated with Case label on the
  origin receipt, the merge event on the Case's history, and a Vehicle
  images paired Needs attention item ([work-centre](work-centre.md)). Nobody
  is notified personally, except for a photo link's capture
  ([photo-capture](photo-capture.md)).

Association, reversal and correction each record attributable relationship
evidence and never close or create a Case. The Case/PO, the Image
reference, the source relationships and the chronology all stay.

## Unidentified items

Unidentified is the one place for images Pegasus has kept but cannot place.
There is no separate "blocked" outcome.

- **What becomes Unidentified.** Image-only material from any channel whose
  identity, meaning, owner or destination cannot be established, and an
  uploaded image file that could not be read. A photo link's receipts never
  do.
- **What does not.** Any other e-mail with no Case waits in No Case Found
  ([mailbox](mailbox.md)) and is refused by Dismiss. A manual-upload document
  that cannot become a Case is refused by its upload ([intake](intake.md)).
  Unplaceable non-image material from the Principal API or Automation gets
  no item. A Triage request waiting for its Principal or registration is in
  No Case Found, never Unidentified.
- One item covers one source occurrence or one submission group. Group
  membership is permanent; each member keeps its own file name, receipt,
  custody and chronology.
- Mailbox photographs that become Unidentified keep their message's
  classification; the message links to the same item. A photo-only e-mail
  with no Case is listed both in No Case Found and as Unidentified until it
  is linked.
- **Reference.** `U` and a positive unpadded number from its own sequence,
  never reused. It is never accepted where a Case/PO, Audit reference, Image
  reference or Principal identifier is required. Work that can still be
  retried gets no reference.

| Reason | Meaning |
| --- | --- |
| Unreadable or corrupt content | The bytes cannot be opened |
| Unsupported content | The file kind is not accepted |
| No usable identification | Nothing identifies a Case, vehicle or owner |
| Conflicting identification | Two different identities, such as two valid registrations in one group |
| Technical processing failure | Processing failed after custody and cannot be retried |
| Could not be read | Unsupported, failed OCR, or a technical failure on the file itself; shown with the file kind, as "Could not be read · PDF" |

| State | Reached by |
| --- | --- |
| Open | Registration, or Reopen |
| Resolved to a destination | Link to Case, Create case, Register images, Open the Triage, an external reference (Automation only), or automatic resolution |
| Resolved, closed | Close with reason |

- **Actions.** Staff with the casework right may link the material to a
  Case, create a Case from it, register its images, open a Triage, send it
  to AI ([automation](automation.md)), dismiss a registration reading, close
  it with a free-text reason, and reopen it with a reason. An upload group's
  item is linked from its upload's own page. The Automation Actor lists and
  looks items up by exact U-reference, and resolves, closes, reopens,
  registers images and dismisses readings through the same Core commands.
- **Register images** on an upload group's item registers the whole group as
  one Image intake under the registration staff enter, while no member has
  reached a Case or an Image intake. The item resolves to that record.
- **Resolving** needs an operation key, the expected version, a reason and a
  destination that exists. Each resolution appends permanent history with
  actor, time, target and before and after state. A replay returns the
  original result; reusing an operation key for a different change fails
  closed.
- **Close with reason** is the item's one refusal: for readable material
  that must not become a Case. The item keeps its U-reference and is listed
  under Closed. A closed item reads "Closed · {reason}"; plain "Closed" is
  only for a Case disposition.
- **Reopen** withdraws a resolution, a closure or a destination, and writes a
  "Resolved to Open" history row. The withdrawn destination stays in the
  history.
- **Automatic resolution.** When an open item's origin receipt reaches a real
  destination (a formal Case, a registered Image intake or an opened Triage),
  Pegasus resolves the item to it: in the receipt's own processing pass, in
  the staff link that gave it the destination, or by a sweep for receipts
  promoted elsewhere. An item this reconciliation resolved is reopened, and
  re-resolved where a destination remains, when a later manual association
  changes the receipt's destination. A resolution by staff or any other
  actor is never revisited. A receipt that is still unidentified is never
  force-closed.
- An upload whose Case was declared before the upload never becomes
  Unidentified.

**The record.** The Unidentified record uses the Case record frame: a ribbon
with the U-reference as its heading and "Needs attention" in it, the retained
material in the main column, and the actions in one aside card.

- The record shows the U-reference, reason, bounded safe detail, source or
  group, custody and the next permitted actions. It never shows the positive
  rationale for some other category.
- Resolve lists Link to Case first, with Close with reason set apart at the
  end.
- "Original file unavailable" shows only when the original is not stored.
  The Source row shows only when it differs from Kind.
- A post from a stale page (an act on an item closed meanwhile, for
  example) changes nothing and shows "The action was not applied because the item
  changed or the action is not permitted. Reload and try again." Leave on an
  upload that does not offer it writes nothing and returns to Upload.

## Pre-Case images

Photographs on an Image intake record or an Unidentified item carry the
same stored crop, rotation and tags as Case images, editable there with the
casework right against the image's own version. A pre-Case tile shows the
image as cropped and rotated; the viewer and Open file still read the
original. When the image becomes a Case document (a Case created from its
message, a merge, or a linked message's photographs filed on its Case) its
crop, rotation and tags travel with it. A Triage Case's page offers no crop
and no tag. Tag meanings are [documents](documents.md)'.
