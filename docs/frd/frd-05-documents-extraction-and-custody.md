# FRD-05: Documents, extraction, and custody

> Owner capabilities: AI-04, DOC-01 to DOC-05, DOC-07, DOC-08, EXT-14, INT-10 to INT-12, INT-14 to INT-16 · Source PRD: [Pegasus product requirements](../prd/pegasus-product.md) · Design: [design](../design/README.md)

## Short version

- Pegasus reads PDF, DOC, DOCX, EML and MSG files, keeps attached images,
  and keeps MP4 and MOV video without reading it.
- Original bytes are saved before anything is extracted from them. Macros and
  active content are never run.
- A page that is one big raster with almost no text is a scanned document
  page when the raster is mostly paper-white, otherwise a photograph that
  fills the page. Scanned document pages go to Azure Document Intelligence
  OCR and keep no image. Photographs, corrupt or encrypted files and readable
  pages never go to OCR.
- Box is where a Case's files live for good. Staging areas and caches are
  temporary and never prove custody.
- A gallery never hides an image whose custody is still in progress; it shows
  a placeholder with the custody state.

## Purpose

This document says which files Pegasus accepts, how it extracts text and
images from them, where the files are kept, and how images are read back and
tagged. Upload limits are in
[FRD-18](frd-18-manual-upload.md#upload-limits).
The Principal API envelope is owned by
[FRD-09](frd-09-principal-and-intermediary-routes.md#principal-api-and-contract-boundary).

## Behaviour

### Documents, extraction, and custody

#### Supported source boundary

The intake boundary covers PDF, DOC, DOCX, EML and MSG source files, attached
images, MP4 and MOV video evidence, and route metadata. Support is proved
only by the actual application caller and current evidence, never by an
imported workspace or plan.

One engine owns each readable format. PDF uses PdfPig (ADR-0040, ADR-0003).
For photo PDFs only, when a stream is not JPEG or PNG, PDFtoImage over
PDFium renders that full page to a raster image, which is treated as the
photograph; scans and text PDFs are untouched (ADR-0081). DOCX uses OpenXml.
EML uses MimeKit. DOC and MSG use the CollisionDocNet-derived compound-file
readers brought in by ADR-0025, and those readers handle only those two
formats. Video is kept and labelled for review; it is never treated as
readable text.

Pegasus must:

- keep the source bytes before deriving anything from them;
- parse in isolation and enforce limits on depth, count, size,
  decompression, relationships and cancellation;
- return structured text, images and provenance, with explicit partial,
  unsupported or technical-failure outcomes;
- keep the extraction engine, package, version and policy provenance;
- never run macros, active content, external relationships or embedded
  instructions;
- tell scan-like material apart from corrupt, blank, unsupported or encrypted
  material, and a scanned document page from a photograph that fills the
  page;
- keep accepted MP4 and MOV evidence without sending it to OCR or image
  cropping, offer a safe preview only for a browser-supported encoding, and
  always offer download.

#### Qualified OCR

A page with fewer than 80 embedded characters and one raster covering at
least 80% of it is a full-page raster. Its colour says what it is
([ADR-0061](../adr/0061-ocr-every-scanned-document-page.md)): mostly
paper-white is a scanned document page; anything else is a photograph that
fills the page. A scanned document page keeps no image and goes to the
approved Azure Document Intelligence `prebuilt-layout` boundary. A
photograph page is an ordinary image page and is not sent. The verdict and
the measured share are recorded on the receipt. Corrupt, encrypted and
non-renderable inputs are never sent to OCR. Pages with readable embedded
text stay on the ordinary PDF path and are neither sent nor replaced.
Estimate imports use their deterministic parsers only. A scan-like,
ambiguous or unsupported estimate is refused; there is no OCR fallback.

Every scanned document page on a mailbox, manual-upload or Principal API
receipt is OCR'd, one operation per retained PDF, whether or not the
Principal was already known from the message. Automation sources are not.
Each OCR operation is tied to exactly one authorised intake asset, its
content hash, its length and the selected page numbers. Pegasus keeps the
provider operation, the pinned API and model, the response hash, page
coordinates and confidence. A blank page is a page, not a failure.

The OCR text is read two ways. The third-party report reader always reads
it, document by document, and records what the report says beside the
retained file; this is how a scanned engineer report fills an Audit
([FRD-16](frd-16-case-record-workspace.md#original-report)). The
instruction reader reads it only when the receipt still needs a Principal.
Instruction validation still runs afterwards. Low confidence or missing
structure never silently becomes an accepted field. A submission with no
provider identity stays visible and is not blindly repeated.

An instruction with scanned pages from more than one retained source still
needs staff review for the instruction decision: Pegasus does not combine
OCR output from separate sources into one identification. Each document's
report reading stands on its own.

The provider operation identity and page output are kept before any
reading runs. The provider finishing is not the same as the work finishing.
If a reading fails or the receipt version conflicts, Pegasus retries against
the kept output without resubmitting pages. Completion is acknowledged only
after the report reading is recorded and, where it ran, an analysed,
no-profile or ambiguous instruction outcome has been recorded. When
bounded retries run out, the failure stays visible and the original output
stays kept.

#### Staging and custody

Receipt and staging are one state. Accepted Case custody is another.

A follow-up message that was matched to a Case automatically, with or
without photographs, has a separate Case-filing step (operator, 23 September
2026). Its original message, attached documents and selected photographs
become Case document occurrences with intake provenance and the right
source, correspondence or image role. Case promotion
has its own stable Case, receipt and asset operation identities. A partial
write keeps its pending document identities and resumes through the normal
custody reconciliation. A confirmed replay neither duplicates files nor
repeats the readiness transition. The current association, Case eligibility
and edit authority are checked again when delayed custody completes. Failures
stay visible for normal recovery. Reconciliation offers a version whose filing
failed again after 1, 2, 4 and 8 minutes, then every 10, so one bad file does not
repeat every minute.

- Network, local or Azure staging is temporary processing storage. It never
  proves Case custody.
- An orphaned or unmatched staging blob is deleted 24 hours after it was
  first seen; a completed item whose source is not retained elsewhere keeps
  its staging blob (operator, 16 October 2026).
- Box is the required custody system for accepted Case files. Every Case uses
  its permanent reference for its Box folder, and keeps its source emails,
  instruction documents, images, correspondence and reports there.
- If Box fails after the reference is allocated, the Case stays `Not ready`
  (a Triage Case keeps its Triage state) with the failure shown and a
  retry or recovery started by staff or the Automation Actor recorded. The
  reference is not rolled back, reused or reallocated. No background or
  automatic business retry is allowed. A Box failure here is one that
  survives the upload's own resends: an upload of a Case file that Box
  answers 429 or 5xx is sent again within the same filing, at most three
  attempts in all, as holding custody's are, and a file Box kept but did
  not confirm is recognised by its name and bytes rather than filed twice
  (operator, 30 November 2026; R1341).
- Initial custody numbers the instruction's files from 2, and the numbers
  are part of their Box names. A document filed on the Case before initial
  custody completes cannot reach Box, because the Case has no folder yet. If
  it holds one of those numbers, it moves to the Case's next free number when
  custody completes (R719, 6 November 2026).
- A photo link's items file flat in the Case's Box folder, with no
  subfolder, each named by its Case document number, its story position and
  a plain label, as `014 02-201 Front driver corner closer.jpg` (operator,
  9 and 12 November 2026; R775, R1000;
  [FRD-28](frd-28-guided-photo-capture.md#baskets-and-names)). Its
  inspection images arrive In report and its additional information does
  not ([Image tags](#image-tags)). A full-size original files as the next
  version of the same Case image.
- A Case's Box folder has one subfolder, `market-research` (operator, 24
  November 2026; R1238, which amends R775 for this one subfolder only). It
  holds the Advert Evidence Pack and the advert screenshots of market
  research submitted from Pegasus Desktop; the submission's Market Valuation
  Evidence report is filed in the Case's folder with the Case's documents.
  The subfolder is made when a submission first needs it, and a Case whose
  Box folder is not there yet is refused a submission's files. What the
  subfolder holds is listed only in the market research space of the
  Valuation section, never in the Documents list, and is no source of the
  report (operator, 26 November 2026; R1313;
  [FRD-24](frd-24-engineer-findings-damage-valuation-and-settlement.md#market-research-requests)).
- Staff may add manually received WhatsApp evidence with its source and
  channel provenance. That does not switch on a WhatsApp integration.
- Staff viewing a confirmed MP4 or MOV video on an open Standard or Audit Case
  may capture the current video frame as a JPEG `Image` (`StaffUpload`,
  `InReport = true` by default), named `{video-stem}-frame-{mm}m{ss}s.jpg` (with
  `{ms}ms` at the same second and `" (2)"`, `" (3)"` at the same millisecond,
  up to 120 characters; operator, 11 November 2026; [R964](../rulings.md)).
  Taking a snapshot is Case filing under [R727](../rulings.md) and neither
  waits on nor ends an active edit lease
  ([FRD-14](frd-14-record-edit-leases.md#case-edit-lease)).
- Case and file changes use the normal role, lease and version guards.
  Report sent does not lock correspondence or files; a query on a Report
  sent Case follows
  [FRD-13](frd-13-case-lifecycle-and-workflow.md#report-sent-and-queries).
  Box offers no way around application authorisation.
- Default local development must not change any Outlook mailbox or Box
  location. The separately approved Box integration-test profile, and
  explicitly approved non-production test deployments, may create and update
  controlled non-corpus files only in the approved disposable test subtree
  recorded in
  [operations](../operations.md#approved-box-integration-test-target). They
  must not delete, move, copy or share Box content. Outlook tests use
  immutable local copies or an explicitly approved test mailbox and
  operation.
- A custody transition records the source identity, content hash, target
  identity and version, actor or caller, time, and failure or retry state.
  It never deletes the source proof early.

An incoming custody claim uses the occurrence's operation identity to find
its own source record. Intake claims update the matching receipt and asset
pair directly; they do not probe unrelated source records or need wider
Worker permissions. Receipt and asset GUIDs are typed identities, never matched by
filename, source label or formatted string. The designated Box holding
folder is only for intake whose destination is not settled automatically
(operator, 23 September 2026): Unidentified and refused material, Triage,
a manual upload whose destination is still to be chosen, a failed or
suppressed allocation, and material a member of staff links later. Intake
that automation files to a new Case, to a matched Case or to a Vehicle
images record, and an upload whose Case was declared before the upload
([FRD-18](frd-18-manual-upload.md#upload-for-a-declared-case)), goes
straight to that destination's Box folder and never through holding. A
photo link's receipt is never held: it files on its Case as it arrives, or
waits for its capture to settle and goes to the Vehicle images record its
batch becomes (operator, 9 November 2026; R776;
[FRD-28](frd-28-guided-photo-capture.md#routing-and-filing)). When
a member of staff later links held material to a Case, its copies are filed
on that Case; the holding copies remain as retained intake. The holding
decision is taken after destination automation; a held source, its
documents and its selected photographs each carry verified content and
confirmed file and version IDs. Skip Box holding upload while a group member
is `GroupPending` (keep all members in retained blob storage until the
group's routing or staff decision settles) (that is, only if the group
resolves to Unidentified) (operator, 19 October 2026; R382). For the intake
escape window, Core owns the window with one clock: one Core rule decides
when the window closes, using the store's clock, the SQL server's clock
(`SYSUTCDATETIME()` in the query), not the process clock; the group's
stored ReceivedAtUtc is the start of the window; the adapter only reads it
(operator, 22 October 2026; R191, R379).
One receipt's holding retention is a batch sharing one proof of the holding
folder, and up to four of its files are retained at once; a Box 429 is waited
out before that call is tried again (12 October 2026).
Each intake asset records the Box folder its confirmed copy is in (holding,
the Case root or the Vehicle images folder), and reads expect exactly that
folder. Unknown or pending holding custody is unfinished work, not success.
The existing bounded retries reuse the same asset and operation identities.
Exhausted failures stay visible for staff recovery. A Case-filing replay has
five attempts, then record and keep completed: the existing
transient-failure class count, spaced like the live filing path, from 30
seconds out to two hours, so a short Box or SQL outage does not exhaust
them; a non-transient fault still stops at once; then a `replay_exhausted`
history row is recorded and the work item keeps its completed state so
later replays still run (operator, 22 October 2026; R190, R378;
[FRD-22](frd-22-pre-case-gates-matching-and-association.md#matching-conflicts-and-reversible-association)).
Re-evaluation reads the
retained source bytes after checking their hash and length. Missing or
corrupt bytes fail closed.

A Vehicle images record has its own Box folder from registration. The folder
is named for the record's permanent Image reference, sits directly under the
approved custody root, and keeps every registered photograph and its source
PDF in stored order. Each file is identified by its asset, so several
photographs from one PDF cannot collide. The storage is queued work behind
the registration. A Box failure never blocks or rolls back a registration or
a merge. The images stay authoritative in intake source retention
throughout, and the queued work re-arms itself with bounded backoff on
dependency failures before it records a terminal failure honestly on the
record. When the record merges into a formal Case
([FRD-19](frd-19-image-led-intake-and-pairing.md#pairing-and-merge)), the
folder's contents move into that Case's Box folder, beside its other files,
and the emptied folder is removed. A file whose name the Case folder already
holds takes the record's reference in front of its name. The removal is
non-recursive, so unexpected content makes the fold fail closed instead of
being destroyed. Each moved file keeps its Box file and version identity.
When the fold completes it records each photograph it moved as a Case image
document under that identity (operator, 27 September 2026), and each other
file it moved that the record was registered from, such as the PDF the
photographs came in, as a Case document (operator, 28 September 2026), which
staff may then mark as an Audit's original report. Nothing is
uploaded again, and a replay records nothing twice. The fold is system
work, which keeps the session
([FRD-14](frd-14-record-edit-leases.md#case-edit-lease)). The record's
lifecycle state and merge or closure history stay in SQL whatever happens to
custody.

### Custody and staging distinctions

Box is durable file custody. Azure processing bytes and the idle cache are
temporary. A file is written to the cache when it is filed, so its first view
is a cache hit and asks Box for nothing. The copy is written after Box has
confirmed the file and the record of it is saved. A copy that cannot be
written is logged and never fails the filing: the first view reads Box and
writes the copy then. A write gives up after five seconds. Once one write has
failed, the rest of the writes in the same scope are skipped. A scope is one
Web request, one queued work item, or one whole run of the Worker's
reconciliation timer. One timer run can file up to 50 pending versions, so one
failed write there leaves all the rest to their first view. A store that is
down therefore never holds intake for long. A cached file is kept 14 days after its last use. A
plain gallery thumbnail is kept 30 days after its last use. SQL keeps the arrival, idempotency and provenance
identities. Receipt, logical access and definitive association are three
separate claims. A temporary file or a cache hit never establishes an
accepted Case association.

The `a.` audit folder of an Inspection + Audit Case nests under that Case's
folder. It is never a sibling of that folder. Image-origin references stay
distinct from formal Case identity while their custody is resolved.

### Custody and derived reads

Box owns durable Case-document custody. Intake staging keeps the original
bytes until the handover to custody is verified. SQL keeps identity, version
and provenance. A derived image or cache copy serves processing or
presentation and can be rebuilt from the kept source; it is never a second
custody owner. Reads go through the logical occurrence and version interface,
so the current authorisation and exact version checks apply whatever the
physical source. Staging is not erased before verified handover, except that
an orphaned or unmatched staging blob is deleted 24 hours after it was first
seen; a completed item whose source is not retained elsewhere keeps its
staging blob (operator, 16 October 2026). No new store is invented for this
separation (ADR-0045).

An Inspection + Audit Case has one set of documents; its Inspection and its
Audit share them and nothing is copied. Create audit makes Pegasus create an
`a.{Case/PO}` subfolder under the Case's Box folder. Each document records
which folder holds it: the Case folder, or the audit folder for a report of
the Audit. An Audit report waits as pending custody until the audit folder
exists, then is filed there; reconciliation retries it. Once a generated
report's file is filed, the Worker settles the report's own record as stored,
so nobody presses Generate report again
([FRD-11](frd-11-reports-correspondence-and-reviewed-proposals.md#report-generation-entry-point)).
Every other file, including images, stays in the Case folder. A document is
always found through its recorded folder, never from a reference prefix
([ADR-0056](../adr/0056-one-case-per-work-data-and-triage-case-type.md),
[FRD-01](frd-01-case-identity-and-lifecycle.md)).

A Triage Case has standard Case custody: its own Box case folder, its
retained request source and staff uploads
([FRD-03](frd-03-triage.md#normal-workflow-and-completion-evidence)).

The old system's case folders sit under Box folder `3220448509`, outside
the custody root. Pegasus reads them in one way only: Box's search, for the
term as an exact phrase in the folders' names and in the names and text of
what is filed in them, answered as the job folders, which sit one level
below `3220448509` in its own folders (Reports, Website Audatex Requests),
behind `pegasus_old_system_folder_search`, for the Pre-Pegasus case lookup
([FRD-08](frd-08-email-mailbox-and-background-processing.md#mail-categories-and-correction),
[FRD-10](frd-10-mcp-automation-and-actor-boundary.md#tool-inventory)). It
returns names and identities; Pegasus reads nothing below that folder as
content, and writes, moves or files nothing there (operator, 30 October 2026,
R561; 1 December 2026, R1413). Those folders are named by the firm's own Case
reference, and a reference-shaped search term matches a folder by its own
name only as a whole token (operator, 2 November 2026, R592).

An inline image preview is served through this same cached content path,
never as an audited download. Every read re-verifies the source content hash
and serves only confirmed custody, except a seek in an MP4 or MOV preview,
which reads only its range from the cache copy verified when it was
published, pinned to that copy's ETag; a copy that cannot be pinned is read
whole and verified (operator, 12 November 2026; [R999](../rulings.md)). The one exception is the upload review,
which shows an uploaded image from its intake bytes, staged or retained,
before custody confirms it, re-verifying the hash the same way (operator, 28
October 2026, R463; [FRD-18](frd-18-manual-upload.md#the-reviews-shape)). A cache entry is addressed by content
hash, so it is immutable and safe to share. A smaller thumbnail serves
galleries and tiles; the full image serves the viewer and crop. No gallery
omits an image whose custody is still in flight or has failed. It shows a
placeholder naming the file and stating its custody state until custody
resolves. The Case's own Images tab draws the same placeholder. It is built
from `CaseFiles.Current`, every current image occurrence that has not been
logically removed, whatever its custody state, and offers the thumbnail,
viewer link, tags and Crop only on Confirmed ones. The Documents tab lists
the same set, each row stating its custody, and offers Preview and Save as
only where the bytes are held; inline MP4 and MOV previews support HTTP
byte-range requests so the viewer can seek cleanly before capturing a frame,
each costing its slice (R999). Export is the one Case export
([FRD-07](frd-07-case-export.md#export-case)), not a per-document action
(operator ruling, 15 October 2026).

A Word document (.doc or .docx) has a Preview although no browser draws one
(operator, 11 November 2026, R949). The viewer is given a PDF rendering of
the confirmed version. Box makes it from its own copy of that version, and
Pegasus keeps it in the same rebuildable cache, beside the thumbnail, until
it has gone 30 days unused. A document is taken as Word by its media type,
or by its `.doc` or `.docx` name where it arrived without one. The rendering
is a preview like any other: never an audited download, and never the
document, so Save as and the viewer's Download give the stored Word file. It
is offered on the Case page and on a Triage Case, and, in the message dialog,
for a mail attachment wherever Box holds the file, with a Case or without one
(operator, 25 November 2026, R1275, which replaces R950 there; R1280). A mail
attachment's rendering is asked of Box at each View and is not kept. A Case
document's is made at the first Preview, behind the
busy state, and kept; background preparation is built only if a measured
first Preview is over its budget
([engineering](../engineering.md#simplicity); R951). A rendering still being
made is waited for. Where Box makes none (a protected or damaged file, or a
version Box no longer holds as the file's current one) the Preview is
refused and the document is left to Save as.

A PDF is likewise known by its `.pdf` name where it arrived as
`application/octet-stream`, as AX's instructions do, and its Preview is
served as `application/pdf`; Save as gives the stored file unchanged
(operator, 25 November 2026, R1246).

The Worker makes the plain gallery thumbnail of each newly filed image, and the
thumbnail of its saved rotation and crop, in the background, a few at a time on
its existing sweep. The first view then reads a small cached rendering. Nothing the user sees changes. An image the
background cannot render gets its thumbnail on first view, as before.

Every read of a file from Box checks the file itself: which folder holds it
and whether it is in the trash. A trashed file is refused. The file's
metadata and content are requested together, and the content is discarded
unless every check passes. The check that the folder sits under the approved
Box root is remembered for 10 minutes. So a folder moved out of the root, or
trashed, in Box itself may be noticed up to 10 minutes late. A not-found,
trashed or outside-root answer drops what was remembered. The Box access token
is renewed in the background before a request would need to renew it.

A write never uses that memory. Before a piece of work files anything into a
Case folder, it reads that folder once. The folder must carry the Case's name,
sit directly under the approved root and not be in the trash. The piece of
work reads its Case folder once, however many files it files. A document filed
on its own is different. Its folder may be the Case folder or the Audit's `a.`
folder inside it. That folder is read, and so is each folder above it up to
the approved root, to check that it is under that root and not in the trash.
This is done for each document, except that a batch of document writes into one
folder shares a single read of that folder and its ancestry for the batch only,
never for the 10-minute memory (operator ruling of 10 October 2026). Generate
report files the report and its fee note as one such batch, so their Case
folder is read once for both (9 November 2026, applying that ruling). A folder
trashed or moved partway through a batch may therefore be noticed late; any
fence failure on a write into the folder drops the shared read. The fold of a
Vehicle images folder into a Case likewise shares one read of each of its two
folders for the fold only, never for the 10-minute memory (operator ruling of
15 October 2026). An upload
does not look for its name first. Box's answer to the upload must name the
folder that was read as the file's parent. A name Box already holds comes back as Box's own refusal. Pegasus then
accepts the file that holds it only when it is a file of the same length, in
that folder, with the same bytes.
A file over 50 MB is uploaded to Box in parts (operator ruling of 15 October
2026).

**Regenerated documents are Box versions.** A regenerated document replaces
its earlier one as the next version of the same Box file, which keeps its
first name, and every earlier version stays viewable in Box (operator, 4
November 2026; R664). When the document's own name differs from the one the
file carries after its document number, as a report's can under its
Principal's report names, the new version renames the file to the
document's number and name, so Box names it as Case documents do (operator,
6 November 2026; R755). The documents that do so are those of one series in
one Case folder: a work's report, its fee note and its image pack; its
Repair Spec for one estimate; one source's Glass's or Brego valuation report
for one registration; and one Glass's estimate's XML export, calculation-sheet
PDF and rejected XML. Each regeneration is still its own document version in
Pegasus, holding its own Box version. Earlier versions are kept within the
Box plan's own version limit, 50 versions at 16 November 2026
([R1085](../rulings.md)). The file is read first: a current version that
already holds the same bytes is the earlier attempt's, so nothing is
uploaded again. The upload names the file's etag; a version Box took in
between is read and compared once more, and then the document stays pending
for reconciliation, and whoever asked for it is told it is still being filed,
not that it failed (operator, 8 November 2026; R764). A series file no longer
live in the folder, or a regeneration filed after a newer one of its series,
filed or still pending, is filed as a file of its own (R765, 8 November 2026).
A document removed in Pegasus stays its series file's current Box version
until the next regeneration, which goes on the same file (operator,
8 November 2026; R763). Files filed before 4 November 2026 stay as they are.

Box does not report a file's type, so the type is not compared. A not-found,
trashed or outside-root answer to any of these reads drops what was
remembered. Folder create, rename and delete, and file delete, still check the
whole path every time.

A browser may keep a private copy of an image or PDF preview for a week. It
keeps one only when the address names the exact bytes. For a Case document
that is the document version, and for a Word document's PDF rendering also
the renderer. For an intake image it is the image's content
hash, and for its tile also the crop version and renderer. Any other address
is sent with `private, no-store`, so a changed image is never shown from an
old copy. A saved download is never kept.

Unidentified and Vehicle images records likewise show selected photographs
whatever the source file's media type: the photo count, thumbnails or
custody placeholders, the VRM outcome, and the original PDF as a separate
file. A known file whose custody is unconfirmed returns an explanatory
availability response on direct access, not a generic not-found page. No
download bypasses confirmed custody by serving staging bytes. An unknown
identity still returns not-found.

### Image tags

Image tags classify Case images. They are separate from Box and SQL file
custody. The shared vocabulary has `Name`, `Colour` and `IsBuiltIn`. A join
records which tag sits on which image occurrence, with `AppliedByKind`,
`AppliedBySubjectId`, `AppliedAtUtc` and the operation key. The seeded,
non-deletable tags are Overview, Close-up, Third party and Reflection. An
authorised staff member may add a custom tag of up to 40 characters, unique
against every existing name ignoring case, with one of six fixed design
tints. An occurrence may carry any number of tags.

Tags carry meaning for the report (operator, 26 September 2026). A new
image is in the report, except a photo link's additional information (the
accident scene, the other vehicle, paperwork and video), which arrives not In
report; the other vehicle's photos also arrive tagged Third party (operator,
9 November 2026; R775;
[FRD-28](frd-28-guided-photo-capture.md#baskets-and-names)). The first
image in the report tagged Overview prints as the Overview, at place 1, and
the first other one tagged Close-up as the Close-up, at place 2; the rest
print as supporting images (operator, 7 October 2026). The Overview prints
again first on the image pages, before the Close-up and the supporting
images (R660, 4 November 2026; #1902). Tagging an image Third party or
Reflection takes it out of the report; staff may put it back in ([FRD-06](frd-06-vehicle-and-engineering-evidence.md)).

Applying or removing a tag on a Case image has the same guards as any other
Case change: the current Case edit lease, the expected Case version and an
operation key for replay. It bumps the Case version, so the tag is on the
record's timeline. Adding to the shared vocabulary takes no lease and no Case
version, because it is not a Case fact. It needs the casework right and an
operation key. A duplicate name, compared ignoring case, is refused rather
than creating a second entry.

Tagging works while the Case is being edited (operator, 28 September 2026).
Apply, remove and New tag post at once, in place. They never ask the operator
to save the Case, and they leave the sections as the operator has them.
Apply and remove move the Case version and the edit lease, so the page
carries the new version and lease into the Save form, and the next Save
still holds the operator's changes. New tag moves neither: it adds to the
vocabulary, and every picker on the page redraws to offer the new tag. The
edit session carries on. With no script, the same buttons post normally and
the page comes back on the Images tab. In report follows the same rule
([FRD-16](frd-16-case-record-workspace.md)).

Third party replaces the former one-way `ThirdPartyVehicleConfirmedAtUtc`
flag and keeps the image out of the Case export
([FRD-07](frd-07-case-export.md#export-case)).
The migration that introduced tags turned every recorded confirmation into a
Third party tag on the same occurrence, keeping its original moment, actor
and operation key, then dropped the three flag columns and their index.
There is no way back from a tag to the flag.

### Document types

A Case document's type is one of Original source, Instruction, Image,
Correspondence, Engineer report, Audit report, CE estimate, External
estimate, Repair invoice, Valuation Evidence and Other. Estimate and
Valuation Evidence are the operator's words (22 October 2026; R215):
"Estimates (retrieved from Glass's) should be tagged as estimates. Valuation
from Glass's (and cazana, and market research) all go under a "Valuation
Evidence" type of document". Estimate was split on 17 November 2026
([R1139](../rulings.md)): CE estimate is an estimate Collision Engineers
produced, External estimate is a repairer's or another provider's, and Repair
invoice is the repairer's invoice for the repair.

CE estimate is a Glass's session's XML export, calculation-sheet PDF and
rejected XML. External estimate is the estimate import's stored file in any
format, Audatex included. Repair invoice is never set by Pegasus: staff
choose it on Upload or Change type, and the Automation Actor names it
([R1140](../rulings.md)). A file imported from where it already sits in Case
Files keeps its type, as does an intake file the Worker recognised as an
estimate (operator, 22 October 2026; R221), unless its header types it as
below. Valuation Evidence is a Glass's, Brego or Cazana guide
valuation report and the findings a Market research job files: Market
research is part of Valuation Evidence and is no longer a type of its own
(operator, 22 October 2026; R220). The report, the pack and the screenshots
of market research submitted from Pegasus Desktop are Valuation Evidence too
(R1313). There are no staff-added custom types, and
`pegasus_document_add` takes every type (operator, 22 October 2026; R222);
adding a document as `Image` requires JPEG or PNG bytes and, once confirmed in
Box custody, marks the Case's images complete ([R964](../rulings.md);
[FRD-13](frd-13-case-lifecycle-and-workflow.md#readiness-and-review)).

Staff and the Automation Actor may change a filed document's type to any
type but Original source, with a typed reason of up to 500 characters; an
issued report's documents and an Audit report document may be retyped, and
only a JPEG or PNG file may become an Image (operator, 22 October 2026;
R204), which likewise marks a confirmed Case's images complete
([R964](../rulings.md)). A change to Audit report is Mark as original report's act
([FRD-16](frd-16-case-record-workspace.md#files)): the Documents tab's
Change type never lists Audit report and the Automation Actor's `set_type`
may name it (operator, 30 October 2026; R562). An Audit report
document changed to another type brings back Original report missing. A
change has the same guards as any other Case change and bumps the Case
version, so it is on the record's timeline (operator, 21 October 2026).

The migration that introduced the two types re-tagged the documents already
filed by their source identity (operator, 22 October 2026; R219): an estimate
import still Other and a Glass's session file still Original source became
Estimate; a guide valuation report still Other and every Market research
document became Valuation Evidence. A document staff marked as the original
report kept Audit report. The re-tag is forward-only.

The migration that split Estimate (17 November 2026;
[R1139](../rulings.md), [R1153](../rulings.md)) retyped the documents already
filed: the files a Glass's session retained became CE estimate and every
other Estimate became External estimate, the declared type of an upload not
yet filed included. An Audatex estimate Collision Engineers produced before
the split therefore reads External estimate until staff change it. The
migration is non-additive and forward-only, and Case history keeps the type
name each earlier change recorded.

A new Case's mailed attachments are filed as Instruction, but for the
Audit report a standalone Audit names and an attachment whose own text
gives it another type (operator, 27 November 2026; [R1336](../rulings.md),
[R1337](../rulings.md), [R1338](../rulings.md)). Read from the text intake
kept for a mailbox receipt's attachment, never its file name: an Audatex
costing that prints no assessment number, the invoice form Exclusive Repair
Network sends, is an External estimate; a photo sheet, a PDF whose pages
carry only photographs, is Other, and each photograph in it is still filed
as an Image. A document a report signature names is neither, and an
Audatex report that prints its assessment number is filed as Instruction
for the Worker to type by its header, below. Files filed before this
rule keep their types; staff correct them with Change type. The estimate
reader does not read the invoice form yet (#2239).

A filed Audatex estimate takes its type from the company page one names
above its assessment number (operator, 17 and 26 November 2026;
[R1140](../rulings.md), [R1281](../rulings.md), [R1285](../rulings.md)):
Collision Engineers makes it a CE estimate, any other company an External
estimate, and a report that prints no header there keeps the type it was
filed with. The Worker sets it when it first recognises the file as an
estimate, on each of the Case's files of that version whose type nobody
chose: a mailed attachment as intake filed it (Instruction or
Correspondence: an Audatex estimate is not an instruction), an upload left
on Other, and the file the Repair Spec import's drop filed as External
estimate. A type staff or the Automation Actor chose, on Upload or Change
type, is never overwritten, nor is an original source or an Audit report.
An estimate recognised before 26 November 2026 is not read again for it.
The change is system work on the Case's history, "Estimate read: <file>"
([R1282](../rulings.md)), and waits while staff edit the Case; a Garage
authorisation and invoice Audit it gives an External estimate moves on at
the Worker's next sweep ([FRD-13](frd-13-case-lifecycle-and-workflow.md)).
The same reading fills the Case's empty mileage and VIN
([FRD-25](frd-25-repair-estimates-imports-and-glasss-sessions.md#retained-pdf-estimate-import)).

A file a member of staff uploads to a declared Case
([FRD-18](frd-18-manual-upload.md#upload-for-a-declared-case)) takes the
type they chose for it on its row, one choice per file, from Instruction,
Correspondence, Engineer report, CE estimate, External estimate, Repair
invoice, Valuation Evidence and Other;
Other when none was chosen (operator, 30 October 2026; R564, R565). Image is
never chosen because a JPEG or PNG is always an Image, and Audit report is
Mark as original report's after filing. The chosen type is carried with the
file's receipt from staging to filing and recorded on the processed receipt.
Every other route keeps the role it files today: a received instruction is
Original source, its attachments Correspondence.

## States and transitions

| Thing | States | Notes |
| --- | --- | --- |
| Source file | Received and staged → destination custody (Case, Vehicle images folder, or holding while no destination is settled) | Staging is never proof of custody |
| OCR operation | Submitted → output kept → analysed, no-profile or ambiguous; or visibly failed | Retries reuse the kept output |
| Custody of one file | Pending → Confirmed; or Failed | Galleries show the state until Confirmed |
| Vehicle images folder | Queued → written; folded into a Case on merge, its photographs recorded as Case images | A Box failure never blocks the record |

## Edge cases and fail-closed behaviour

- Corrupt, encrypted or non-renderable input is never sent to OCR.
- A scan-like or ambiguous estimate is refused with no OCR fallback.
- A Box failure after allocation, once an upload's three attempts are
  spent (R1341), leaves the Case Not ready; staff or the Automation Actor
  retry it.
- Missing or corrupt retained bytes fail closed during re-evaluation.
- Unexpected content in a Vehicle images folder makes the fold fail closed.
- Unconfirmed custody returns an availability response, never staging bytes.
- A duplicate tag name is refused.

## Acceptance evidence

Core tests cover the format boundary, limits, OCR binding and tag rules.
Integration tests cover custody claims, holding only for unsettled intake,
direct filing to the Case and Vehicle images folders, thumbnails
and placeholders, and the Box integration-test profile against the approved
test subtree. Deployment and live acceptance are separate evidence tiers
([engineering](../engineering.md#required-evidence-tiers)).

## Links

- Capabilities: `AI-04`, `DOC-01`–`DOC-05`, `DOC-07`, `DOC-08`, `EXT-14`,
  `INT-10`–`INT-12`, `INT-14`–`INT-16` in [capabilities](../capabilities.md).
- Related FRDs: [FRD-01](frd-01-case-identity-and-lifecycle.md),
  [FRD-07](frd-07-case-export.md),
  [FRD-09](frd-09-principal-and-intermediary-routes.md),
  [FRD-13](frd-13-case-lifecycle-and-workflow.md),
  [FRD-18](frd-18-manual-upload.md),
  [FRD-19](frd-19-image-led-intake-and-pairing.md).
- Technical constraints:
  [ADR-0003](../adr/0003-pdfpig-for-first-qdos-slice.md),
  [ADR-0025](../adr/0025-integrate-renderer-and-extractor-into-the-application.md),
  [ADR-0040](../adr/0040-qualified-document-intelligence-ocr.md),
  [ADR-0045](../adr/0045-document-custody-and-derived-caches.md),
  [ADR-0056](../adr/0056-one-case-per-work-data-and-triage-case-type.md),
  [ADR-0061](../adr/0061-ocr-every-scanned-document-page.md).
