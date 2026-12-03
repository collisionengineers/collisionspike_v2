# Documents

Every file held on a Case is a Case document: the received e-mail, its
attachments, photographs, uploads, generated reports and fee notes, valuation
reports and estimate files. This doc covers how Pegasus reads those files,
what type each one has, how they are kept in Box, how they are viewed and
downloaded, image tags, and the Case export. Staff, Engineers, the Worker and
the Automation Actor all file and read documents through the same rules.

## In short

- Box holds every Case file for good. Staging areas and caches are
  temporary, rebuildable and never prove custody.
- Original bytes are kept before anything is read from them, and active
  content is never run.
- Scanned document pages go to OCR. Photographs, readable pages and
  estimates never do.
- Every document has one type. Staff and the Automation Actor may change it,
  with a reason, to anything but Original source.
- A regenerated document is the next Box version of the same file.

## Readable files and extraction

Pegasus reads PDF, DOC, DOCX, EML and MSG files, keeps attached and inline
images, and keeps MP4 and MOV video without reading it.

- One engine owns each format: PdfPig for PDF, the Open XML SDK for DOCX,
  MimeKit for e-mail, and an in-house compound-file reader for DOC and MSG.
  The extraction engine, package versions and policy version are recorded
  with each reading.
- The source bytes are kept before anything is derived from them. Reading
  runs under fixed bounds (nesting depth, part count, decoded size, package
  relationships, image pixels, a deadline). What happens to a source that
  breaks a bound is [intake](intake.md)'s.
- Macros, active content, external relationships and embedded instructions
  are never run or fetched.
- A reading returns text, images and provenance, with explicit partial,
  unsupported or failed outcomes. Corrupt, encrypted, blank and unsupported
  material are told apart from scans.
- Each attachment, inline image, DOCX image and PDF image object is its own
  asset occurrence with its hash and provenance. A collage is never split.
- The Word compound-file reader reports an unexpected header minor version
  instead of refusing the file, and does not read mini-stream allocation
  entries that point past the end of the mini stream.
- Video is kept and labelled for review. It never goes to OCR or cropping.

**PDFs.** A PDF is always stored as a Case document. The viable photographs
inside it are extracted and filed as Case images as well. Known graphics,
such as the Bodyshop report's Repair Costs Analysis bar chart, are never
extracted as photographs. Which images count as photographs is
[image-intake](image-intake.md)'s.

**Photo pages that PdfPig cannot decode.** When a page's dominant full-page
raster is in a format PdfPig cannot hand over (JPEG 2000, JBIG2, CCITT) and
the page may be a photograph, PDFium (through PDFtoImage) renders that whole
page. The render is kept as a JPEG at quality 85, within 40,000,000 pixels,
and the engine is named in the reading's version.

- Only the dominant raster of a full-page-raster page is rendered. A
  photograph on a readable page stays out.
- The rendered page becomes a photograph only when the scan classifier
  (below) says photograph.
- A page that draws only white is blank. The white check stops at the first
  non-white pixel.
- Any failure falls back to the document-page and OCR path.

## Scanned pages and OCR

A PDF page with fewer than 80 readable characters and one raster covering at
least 80% of it is a full-page raster. Its colour decides what it is: when at
least 40% of the sampled pixels are near-white it is a scanned document page,
otherwise it is a photograph that fills the page. A raster that cannot be
decoded counts as a document page. The verdict and the measured share are
recorded on the receipt.

- A scanned document page keeps no image and goes to Azure Document
  Intelligence `prebuilt-layout`, called by the Worker only.
- Photograph pages, readable pages, corrupt, encrypted and non-renderable
  input are never sent. Ordinary images are never OCR'd.
- Every scanned page on a mailbox, manual-upload or Principal API receipt is
  OCR'd, one operation per retained PDF, whether or not the Principal is
  already known. Automation sources are not OCR'd.
- Each operation is tied to one intake asset, its content hash, its length
  and its page numbers. The provider operation, pinned API and model,
  response hash, page coordinates and confidence are kept. A blank page is a
  page, not a failure.
- The operation and its output are kept before any reading runs. A failed
  reading or a receipt version conflict retries against the kept output
  without resubmitting pages. Completion is acknowledged only after the
  readings are recorded. When retries run out the failure stays visible and
  the output stays kept.
- The OCR text is always read by the third-party report reader, document by
  document, so a scanned engineer report can fill an Audit. The instruction
  reader reads it only when the receipt still needs a Principal, and
  instruction validation still runs afterwards. OCR output never allocates a
  Case on its own, and low confidence never silently becomes an accepted
  field.
- OCR output from separate sources is never combined into one
  identification; such an instruction needs staff review.
- Estimates are never OCR'd. See [estimates](estimates.md).

## Document types

A Case document's type is one of: Original source, Instruction, Image,
Correspondence, Engineer report, Audit report, CE estimate, External
estimate, Repair invoice, Valuation Evidence, Other. There are no staff-added
custom types.

- **CE estimate**: an estimate Collision Engineers produced, including a
  Glass's session's XML export, calculation sheet PDF and rejected XML.
- **External estimate**: a repairer's or another provider's estimate,
  including the file the estimate import stores.
- **Repair invoice**: the repairer's invoice for the repair. Pegasus never
  sets it; only staff (on upload or Change type) and the Automation Actor do.
- **Valuation Evidence**: every valuation document, such as a guide
  valuation report and market research findings and files. Market research
  is not a type of its own. Valuation Evidence the Automation Actor filed is
  marked as AI.
- **Image**: only a JPEG or PNG file.

### Type at filing

| Route | Type |
| --- | --- |
| A new Case's received message | Original source |
| A new Case's mailed attachments | Instruction, unless what the attachment prints gives another type (below); a standalone Audit's identified original report is Audit report |
| A follow-up message filed on its Case | Original source for the message, Correspondence for attachments |
| Photographs from any route | Image |
| A staff upload to a declared Case | The type chosen for that file (any but Original source, Image and Audit report); Other when none was chosen |
| The estimate import's stored file | External estimate |
| A Glass's session's files | CE estimate |
| A guide valuation report or market research | Valuation Evidence |
| `pegasus_document_add` | The type it names; it takes every type, and Image needs JPEG or PNG bytes |

What a new Case's mailed attachment prints is read from the text intake kept
for it, never from its file name:

- An Audatex costing that prints no assessment number (the invoice form
  Exclusive Repair Network sends) is an External estimate, never a Repair
  invoice.
- A photo sheet, a PDF whose pages carry only photographs, is Other. Each
  photograph in it is still filed as an Image.
- A document a report signature claims stays Instruction, and an Audatex
  report that prints its assessment number stays Instruction for the Worker
  to type by its header.

A file imported from where it already sits in Case Files keeps its type.

### Type read from an Audatex estimate's header

When the Worker first recognises a filed file as an Audatex estimate, the
company printed above the assessment number on page one sets its type: a
header naming Collision Engineers makes it a CE estimate, any other header an
External estimate, and a header that cannot be read leaves the type as filed.

- It sets the type only on the Case's files of that version whose type
  nobody chose: a mailed attachment still Instruction, Correspondence or
  Other as intake filed it, a staff upload left on Other, and the file the
  Repair Spec import filed.
- It never changes a type staff or the Automation Actor chose, a type changed
  after filing, a generated file, an Original source or an Audit report.
- A version already recorded as an estimate is never read again for its
  header.
- The change is system work in the Case history, on the line
  "Estimate read: <file>" with the types set in its before and after. It
  waits while a member of staff is editing the Case, and records nothing on a
  closed or archived Case.
- The same reading fills an empty mileage and VIN; see
  [estimates](estimates.md).

### Changing a type

Staff and the Automation Actor may change a filed document's type.

- Any type but Original source may be chosen. A typed reason of up to 500
  characters is required.
- Only a JPEG or PNG file may become an Image. A file already of the chosen
  type is refused.
- An issued report's documents and an Audit report document may be retyped.
- The Documents tab's Change type never lists Audit report: Mark as original
  report is the one route on the page. The Automation Actor's `set_type` may
  name Audit report, under Mark's own rules.
- An Audit report document changed to another type brings back Original
  report missing ([cases](cases.md)).
- A change has the same guards as any Case change (edit lease, expected Case
  version, operation key) and moves the Case version, so it is on the Case's
  timeline. A change to or from Image marks a report whose images it changes
  as stale. On a Garage authorisation & invoice Audit, a change to or from
  Repair invoice also marks the current report stale
  ([reports-and-sending](reports-and-sending.md#the-initial-report)).
- The type control is on the Case page's Documents tab; a Triage Case's Files
  tab offers view and download only.

### Images complete

Adding a confirmed JPEG or PNG as Image (through `pegasus_document_add`, a
video snapshot or a type change) marks the Case's images complete, as its own
Case change after the filing's. See [cases](cases.md) for what images
complete moves.

## Original report

An Audit of an original engineer's report needs that report filed as the
Case's Audit report document.

- Staff set it with Mark as original report. The document is read first; a
  document that cannot be read is still marked and its cells stay hand
  entered.
- The Worker recognises it among files filed on an open Audit whose original
  report is missing: exactly one file matching a known report signature is
  recorded, as a staff Mark would be. None, two or more, or an unreadable
  file leave it for staff. While the Case is being edited the recording waits
  for the editor and retries; the filing that found it does not wait.
- A standalone Audit's original report identified at intake is filed as the
  Audit report when the Case is created.
- The reading fills the Original report cells
  ([case-workspace](case-workspace.md)). When the report states a mileage and
  the Case has none, it is stored as the Case mileage sourced to the report
  and moves the Case on as a lookup would. A mileage the Case holds is never
  replaced.
- A Garage authorisation and invoice Audit has no original report.

## Custody in Box

Box is the custody system for every accepted Case file. SQL keeps each
document's identity, versions, provenance and the Box folder that holds it.
Intake staging keeps the original bytes until the handover to Box is
verified. Derived images and cache copies serve processing and display, are
rebuilt from the kept source, and are never a second custody owner.

### Folders

- Every Case has a Box folder named by its permanent reference, directly
  under the approved custody root. A Triage Case has one too.
- A Case folder is flat, with two exceptions. An Inspection + Audit Case's
  Audit has an `a.{Case/PO}` subfolder inside the Case folder, made by Create
  audit, which holds the Audit's reports. A `market-research` subfolder
  holds the Advert Evidence Pack and advert screenshots of market research
  submitted from Pegasus Desktop; it is made when a submission first needs
  it, and a Case with no Box folder yet is refused a submission's files.
- Every other file, images included, sits in the Case folder. An
  Inspection + Audit Case has one set of documents that its Inspection and
  Audit share; nothing is copied.
- Each document records which folder holds it, and is always found through
  that record, never from a reference prefix. An Audit report waits as
  pending custody until the audit folder exists.
- A Case file's Box name starts with its Case document number. A photo
  link's items are named by number, story position and label (see
  [photo-capture](photo-capture.md)).
- The submission's Market Valuation Evidence report is filed in the Case
  folder and listed in Documents. What the `market-research` subfolder holds
  is listed only in the market research space, which says who uploaded each
  submission ([findings-and-settlement](findings-and-settlement.md)).

### A new Case's files

Initial custody files the received message and numbers the instruction's
files from 2; the numbers are part of their Box names.

- A document filed on the Case before initial custody completes cannot reach
  Box, because there is no folder yet. If it holds one of those numbers and
  has no Box file, it moves to the Case's next free number when custody runs.
- If Box fails after the reference is allocated, the Case stays Not ready (a
  Triage Case keeps its Triage state) with the failure shown. The reference
  is never rolled back, reused or reallocated. A numbering collision gives the
  same reason as any storage failure: "Case evidence could not be stored
  because the storage service was unavailable."
- A failure here is one that survives the upload's own resends
  ([Retries](#retries)): the Case is Not ready only when the last attempt
  fails. A file Box kept but did not confirm is recognised by its name and
  bytes instead of being filed twice.
- A failed initial custody, and a failed Audit folder, are retried only by
  the Automation Actor's `retry_custody`. There is no retry on any page and
  no automatic business retry.

### Later filing

- Filing never waits for a Case edit lease. A member of staff's association
  (Add evidence, Create case, Link to Case), a staff upload, a video snapshot
  and the pipeline's own filing all file at once, and the Case version moves
  under whoever holds the lease. Automatic association and the image merge
  still yield to a live lease ([intake](intake.md),
  [image-intake](image-intake.md)).
- A follow-up matched to a Case files its message, attachments and selected
  photographs as Case documents with intake provenance. A partial write keeps
  its pending identities and resumes through reconciliation; a replay never
  duplicates files or repeats the readiness change. Association, Case
  eligibility and edit authority are checked again when delayed custody
  completes.
- A version is recorded as pending before it is filed, so a filing that
  fails stays pending and is offered again by reconciliation
  ([Retries](#retries)).
- Box offers no way around Pegasus's authorisation. Report sent does not
  lock a Case's files ([cases](cases.md)).

### Holding

The Box holding folder is only for intake whose destination is not settled
automatically: Unidentified and refused material, Triage requests, a manual
upload whose destination is still to be chosen, a failed or suppressed
allocation, and material a member of staff links later.

- Intake that automation files to a new Case, a matched Case or a Vehicle
  images record, an upload to a declared Case, and a photo link's receipt go
  straight to their destination and never through holding.
- The holding decision is taken after destination automation. Holding upload
  is skipped while an image group is still pending
  ([image-intake](image-intake.md)).
- A held source, its documents and its photographs each carry verified
  content and confirmed Box file and version ids. Holding requires Box's
  `sha1` on the uploaded file and fails closed when Box omits it; there is no
  fallback read-back.
- When staff link held material to a Case, copies are filed on the Case and
  the holding copies stay as retained intake.
- Each intake asset records the folder its confirmed copy is in (holding, the
  Case folder or the Vehicle images folder), and reads expect that folder.
  Unknown or pending holding custody is unfinished work, not success.
- An orphaned or unmatched staging blob is deleted 24 hours after it was
  first seen, unless it is the only copy of a completed item's source.
- Re-evaluation reads retained bytes after checking their hash and length.
  Missing or corrupt bytes fail closed.

### Vehicle images folders

A Vehicle images record has its own Box folder from registration, named by
its Image reference, directly under the custody root. It holds every
registered photograph and its source PDF in stored order, each identified by
its asset.

- Storing it is queued work. A Box failure never blocks or rolls back a
  registration or a merge; it retries on its own schedule
  ([Retries](#retries)), then the failure is recorded on the record.
- When the record merges into a Case ([image-intake](image-intake.md)), the
  folder's files move into the Case folder and the emptied folder is
  removed. A name the Case folder already holds takes the record's reference
  in front. Removal is non-recursive, so unexpected content makes the fold
  fail closed.
- Moved files keep their Box file and version ids. The fold records each
  photograph as a Case image and each other file the record came from (such
  as the source PDF) as a Case document. Nothing is uploaded again and a
  replay records nothing twice.

### Old system folders

The old system's case folders sit outside the custody root. Pegasus only
searches them, for the Pre-Pegasus case lookup: Box's search for the term
as an exact phrase over the folders' names and the names and text of what
is filed in them, each hit answered as the job folder it is filed in,
names and identities only. The job folders sit two levels below the
old-system folder; a match above them is not answered. The folders are
named by the firm's own Case reference, and a reference-shaped term
matches a folder by its own name only as a whole token. Pegasus opens
nothing below them and writes, moves or files nothing there
([mailbox](mailbox.md)).

## How Box is read and written

**Reads.** Every read of a file checks the file itself: its parent folder and
whether it is in the trash. A trashed file is refused. Metadata and content
are asked for together and the content is discarded unless every check
passes. The proof that a folder sits under the approved root is remembered
for 10 minutes, so a folder moved or trashed in Box directly may be noticed
up to 10 minutes late. A not-found, trashed or outside-root answer drops what
was remembered. The Box access token is renewed in the background.

**Writes.** A write never uses that memory.

- Before a piece of work files into a Case folder it reads the folder once:
  it must carry the Case's name, sit directly under the root and not be in
  the trash.
- A document filed on its own reads its folder and each folder above it up
  to the root. A batch of writes into one folder (such as a report and its
  fee note) shares one read for that batch only. A Vehicle images fold shares
  one read of each of its two folders for the fold only. Any fence failure
  drops the shared read.
- An upload does not look for its name first. Box's answer must name the
  folder that was read as the parent. When Box refuses a name it already
  holds, Pegasus accepts the existing file only when it has the same length
  and bytes in that folder.
- A file over 50 MB is uploaded in parts. A part upload that fails sends
  DELETE on its upload session; a failed abort is only logged.
- Folder create, rename and delete, and file move and delete, check the
  whole path to the root every time.
- Box does not report a file's type, so the type is not compared.

### What Pegasus changes in Box

Every change is inside the approved custody root; the holding folder sits
below it. Nothing outside the root is written.

- **Creates folders.** A Case folder and a Vehicle images folder directly
  under the root, and an Audit's `a.{Case/PO}` folder inside its Case
  folder, are each made under a temporary name (`.pegasus-create-` and a
  token) in their parent, then renamed to their final name against the
  folder's ETag. A folder already carrying the final name is used once its
  name and place are checked; a final name held by another folder fails
  closed. The `market-research` subfolder is made directly, and an existing
  one is reused.
- **Uploads.** New files into a Case folder, an `a.` folder, the
  `market-research` subfolder, the holding folder or a Vehicle images
  folder, and new versions of a series file
  ([Regenerated documents](#regenerated-documents)).
- **Renames files.** Only a series file whose document's name changed, as
  part of its new version.
- **Moves files.** Only a Vehicle images fold: each file moves from the
  Vehicle images folder into the Case folder, keeping its Box file and
  version ids, and takes the record's reference in front of its name when
  the Case folder already holds that name.
- **Deletes**, and only these:
  - after a fold, the emptied Vehicle images folder (non-recursive, so
    anything left inside makes the fold fail closed) and the
    `pegasus-case-binding.json` file in it, if there is one;
  - a file Pegasus has just created whose record then failed to save and
    that no saved version references. It is deleted only while it is still
    in its folder at the version Pegasus created, with the same bytes;
    otherwise it is kept and the failure reported;
  - a failed part upload's upload session.
- The custody root itself is never removed. Removing a document and a new
  version delete nothing in Box.
- Box has no copy. A Triage Case's files copied onto its instruction Case
  ([intake](intake.md)) are read, checked against their hash and uploaded
  again as the Case's own files. Pegasus makes no shared links or
  collaborations.

### Retries

Only Box's 429 (rate limit) and 5xx answers are retried; any other failure
is the answer at once.

| What | Retry |
| --- | --- |
| An upload of a new Case's initial files or a Vehicle images folder's files, a holding upload, and every read of a Case document's content from Box | Within the call, three attempts in all. The wait is 250 ms, then 500 ms, or Box's `Retry-After` when longer, never over 10 seconds. Reads also share a limit of four Box reads at a time per process. A read whose bytes fail their check is not retried. |
| Any later Case filing (uploads, generated documents, follow-up and Glass's or valuation files) | No resend within the call. The version stays pending and reconciliation offers it again after 1, 2, 4 and 8 minutes, then every 10 minutes, after a failed filing and after finding its Case with no Box folder yet alike (one history row for each attempt). A newly recorded version is left to its own request for two minutes first. |
| A series upload Box answers 412 (another version arrived) | The file is read again and the upload retried once; a second 412 leaves the version pending ([Regenerated documents](#regenerated-documents)). |
| Automatic intake evidence promotion | Any HTTP failure from Box is transient and goes back to intake's own bounded retry before the item fails ([intake](intake.md)). |
| Storing a Vehicle images folder, its fold into a Case, and the copy of a Triage Case's files | A dependency failure, lost lease or cancellation retries after 1, 5 and 15 minutes, 1 hour and 6 hours, then fails visibly. A fold waiting for a folder still being stored waits 30 seconds without spending an attempt. |
| A failed initial custody or Audit folder | Never automatic; only the Automation Actor's `retry_custody`. |

## Regenerated documents

A regenerated document replaces the earlier one as the next version of the
same Box file, and every earlier version stays viewable in Box. A series is
one of these, in one Case folder:

- a work's report, its fee note, its image pack, or its Principal invoice;
- the Repair Spec printout for one estimate;
- one source's guide valuation report for one registration;
- one Glass's estimate's XML export, calculation sheet PDF or rejected XML.

Rules:

- Each regeneration is its own document version in Pegasus, holding its own
  Box version.
- When the document's name differs from the name the file carries after its
  number, the new version renames the file to the document's number and
  name.
- The file is read first: a current version that already holds the same
  bytes is an earlier attempt's, and nothing is uploaded.
- The upload names the file's etag. If Box took another version in between,
  Pegasus reads and retries once; on a second refusal the document stays
  pending for reconciliation, and the caller is told it is still being filed
  to Box, not that it failed.
- A series file not live in the folder, or a regeneration filed after a
  newer one of its series (filed or still pending), is filed as a file of its
  own. Reconciling an older version never overtakes a newer pending one.
- Box keeps 50 versions of a file. Opening, resending or exporting a
  generation whose version Box has dropped is refused with a sentence saying
  Box does not hold that version.

## Removing a document

Staff remove a document logically, with a reason, under the usual edit lease
and Case version guards. The version stays in SQL and in Box; nothing in Box
is touched. A removed document that was the newest of its series stays the
series file's current Box version until the next regeneration, which goes on
the same file.

## Viewing and downloading

Reads go through the logical document and version, so authorisation and the
exact version are checked whatever the physical source.

- **Preview** shows a file over the page and is never an audited download.
  **Save as** (and the viewer's Download) is the audited download of the
  stored file.
- Only images, PDFs, MP4 and MOV are ever served for display. SVG and every
  other type are downloads only.
- A PDF that arrived as `application/octet-stream` is known by its `.pdf`
  name and previewed as `application/pdf`; its download keeps the stored file
  and type.
- Every read re-verifies the content hash and serves only confirmed custody.
  A known file whose custody is unconfirmed answers with its availability,
  never staging bytes; an unknown identity is not found. The one exception
  is the upload review, which shows an uploaded image from its verified
  intake bytes before custody confirms it ([intake](intake.md)).
- A gallery never hides an image whose custody is pending or failed: it shows
  a placeholder naming the file and its custody state. The Images and
  Documents tabs list every current, non-removed file whatever its custody,
  and offer thumbnails, tags, Crop, Preview and Save as only where the bytes
  are held.
- A retained intake image is shown inline only when it is JPEG, PNG or WebP.
- Export is the one Case export (below), not a per-document action.

### Word documents

A `.doc` or `.docx` file is previewed as a PDF rendering of its confirmed
version, made by Box from its own copy. A file is Word by its media type, or
by its name where it arrived as `application/octet-stream`.

- A Case document's rendering is made at the first Preview, behind the busy
  state, and kept in the rebuildable cache for 30 days after last use. A
  request waits up to 3 seconds for a rendering still being made, then
  answers that it is not ready yet. Background preparation is added only if
  measured first views exceed the 3-second budget.
- The rendering is never the document: Save as and Download give the Word
  file. A view writes no history.
- A file not yet in Box, or one Box cannot render (protected, damaged, or a
  version that is not the file's current one), says "Preview
  unavailable" and is left to Save as.
- The Case page and a Triage Case show Case documents, Word renderings
  included, through one route and rule. Word, PDF and image attachments in
  the message dialog are viewed before a Case as after
  ([mailbox](mailbox.md)); those renderings are not kept.

### Video

A confirmed MP4 or MOV is previewed inline, and is always downloadable. The
preview answers byte-range requests so the viewer can seek. A seek in a warm
preview reads only its range from the cache copy verified when it was
published, pinned to that copy's ETag; a copy that cannot be pinned is read
whole and verified.

### Caches

- A file is written to the cache when it is filed, after Box confirms it and
  its record is saved, so its first view asks Box for nothing. A cache write
  that fails is logged and never fails the filing. A write gives up after
  5 seconds, and once one fails the rest in the same scope (one request, one
  queued work item or one reconciliation run) are skipped.
- A cached file is kept 14 days after its last use, a plain gallery
  thumbnail and a Word rendering 30 days, a rotated or cropped thumbnail
  24 hours.
- The Worker's minute sweep makes the plain thumbnail of each newly filed
  image, and of its saved rotation and crop, a few at a time. An image it
  cannot render gets its thumbnail on first view.
- Cache entries are addressed by content hash, so they are immutable and safe
  to share. A small thumbnail serves galleries and tiles; the full image
  serves the viewer and Crop.
- A browser may keep a private copy of an image or PDF preview for a week,
  only when the address names the exact bytes (the document version, plus
  the renderer for a Word rendering; an intake image's hash, plus crop
  version and renderer for its tile). Any other address is sent
  `private, no-store`. A saved download is never kept.

## Video snapshots

On an open Case that is not a Triage Case (not closed, not archived), staff
viewing a confirmed MP4 or MOV may press "Take snapshot", in or out of Edit
mode.

- The current frame is captured at its own resolution, up to 4096 pixels on
  its longest side, and filed as a JPEG Image uploaded by staff and In
  report.
- It is named `{video-stem}-frame-{mm}m{ss}s.jpg`, with `{ms}ms` added for a
  second frame in the same second and " (2)", " (3)" for the same
  millisecond, up to 120 characters.
- It is Case filing: it neither waits for nor ends a live edit lease, and the
  viewer stays open at the same playback time.
- Success says "Snapshot added to Images."; failure says "The video snapshot
  could not be saved."
- Video on a Triage Case or not yet on a Case offers no snapshot.

## Image tags

Tags classify Case images and are separate from custody. The shared
vocabulary has Overview, Close-up, Third party and Reflection built in and
not deletable. An image may carry any number of tags.

- Staff with the casework right may add a tag of up to 40 characters, unique
  ignoring case and runs of whitespace, in one of six fixed tints. A
  duplicate is refused. Adding to the vocabulary takes no lease and no Case
  version, and every picker on the page offers the new tag at once.
- Applying or removing a tag has the Case change guards (edit lease,
  expected Case version, operation key), moves the Case version and writes a
  Case timeline event. It works while the Case is being edited, posts in
  place, and carries the new version and lease into the open Save.
- Tagging an image Third party or Reflection takes it out of the report;
  staff may put it back in. Overview and Close-up decide where an image in
  the report prints ([reports-and-sending](reports-and-sending.md)).
- A new image is In report, except a photo link's additional information
  ([photo-capture](photo-capture.md)).
- A Third party image is left out of the Case export.

## Case export

Every standard Case offers **Export case** in its Actions menu, in every
state, Closed included. Any staff member who may do casework may use it. It
needs no Sign-off Engineer, readiness item, image or Principal setting. A
Triage Case answers not found; Unidentified items and Vehicle images records
are not Cases and have no export.

The download is `{reference}.zip` (the Pegasus Case reference). It holds
`{reference}.json` and an `Images/` folder, nothing else, and carries the
archive's SHA-256 as `Content-Digest`.

The JSON is deterministic UTF-8 with these keys in this order:

1. `Work Provider` (the Case's Principal)
2. `VRM`
3. `Vehicle Model`
4. `Claimant Name`
5. `Reference` (the Principal's reference, not the Case reference)
6. `Incident Date`
7. `Instruction Date` (the Case's Received date, `dd/MM/yyyy`)
8. `Inspection Date` (the export date when blank, as a named system default)
9. `Inspection Address`
10. `Accident Circumstances`
11. `VAT Status`
12. `Mileage`
13. `Mileage Unit`

- Values are the Case's current values. A suggestion is exported and keeps
  its Suggested provenance. Any other empty field, VAT and mileage included,
  is written empty.
- `Images/` holds every current, confirmed JPEG or PNG Image that is not
  removed and not tagged Third party, in Case document order. A Case with
  none exports the JSON alone.
- Images are written one at a time with one read ahead, at most two in
  memory, and the archive is written sequentially.
- A successful export writes one replay-safe `case_exported` history record
  (Case version, mapping identity, values and provenance, archive and image
  hashes). It changes no state, version or lease and is not a hand-off to an
  Engineer. A replay returns the stored record and writes nothing new.
- Any failure (a Box read, an image failing its hash check) refuses the
  export with "The case could not be exported." Nothing is recorded and the
  Case is unchanged.
- The export is a download for staff to use as they choose. Pegasus never
  claims anyone received it.

## States

| Thing | States |
| --- | --- |
| Source file | Received and staged, then in destination custody (Case folder, Vehicle images folder, or holding while no destination is settled) |
| One file's custody | Pending, then Confirmed or Failed |
| OCR operation | Submitted, output kept, then read; or visibly failed |
| Vehicle images folder | Queued, written, then folded into a Case on merge |
