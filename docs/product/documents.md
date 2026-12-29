# Documents

Every file held on a Case is a Case document: the received e-mail, its
attachments, photographs, uploads, generated reports and fee notes, valuation
reports and estimate files. This doc covers how Pegasus reads those files,
what type each one has, how they are kept in Box, how they are viewed and
downloaded, image tags, and the Case export. Staff, Engineers, the Worker and
the Automation Actor all file and read documents through the same rules.

## In short

- Box holds every Case file for good. Staging areas and caches are
  temporary, rebuildable and never prove custody. A generated report
  recorded on its way to Box is opened from the Report section and sent from
  the copy Pegasus keeps for filing it, checked against its hash, which is
  the file Box is given.
- Original bytes are kept before anything is read from them, and active
  content is never run.
- Scanned document pages go to OCR. Photographs, readable pages and
  estimates never do.
- Every document has one type. Staff and the Automation Actor may change it,
  with a reason, to anything but Original source.
- An [image already on the Case](#images-already-on-the-case) stays out
  when it arrives again, even after removal. Staff can override on Upload.
- A regenerated document is the next Box version of the same file.

## Missing Case folder

When Box confirms that the Case's recorded folder is absent or in the trash,
and the approved root can still be read, filing for that Case waits and Files
and Health show the hold. Pending material remains kept; Pegasus does not make
a new Case folder. An operations alert e-mail asks for the original folder to be restored.
Pegasus rechecks the same folder at most every ten minutes and filing resumes
automatically once Box proves it is back. A permission refusal, timeout,
throttling, service failure, absent recorded folder ID or missing child folder
is not proof that the Case folder is missing and keeps its existing path. A
renamed folder or one moved within the approved root continues to accept
ordinary document filing; a folder outside the approved root is refused as
before.

During the hold Pegasus can prepare a newly linked receipt and resume
recording pending files after an interruption. A receipt waiting for
another filing to finish recording a picture pauses until the folder
returns. The Worker can keep filing receipts for other Cases. The usual
limits on automatic filing still apply. If staff withdraw a pending
receipt, another eligible copy of its picture can still take its place.

When a Triage Case loses its folder, copying its files to the instruction
Case pauses. The instruction Case can still take pictures from elsewhere
if the copy has yet to start filing them. When copying resumes, Pegasus
checks what the instruction Case now holds and leaves out any repeats.

## Readable files and extraction

Pegasus reads PDF, DOC, DOCX, ODT, EML and MSG files, keeps attached and inline
images and the archives attached to a message (opening ZIP ones), and keeps
MP4 and MOV video without reading it.

- One engine owns each format: PdfPig for PDF, the Open XML SDK for DOCX,
  an in-house XML package reader for ODT (and OpenDocument files named DOC),
  MimeKit for e-mail, and an in-house compound-file reader for DOC and MSG.
  The extraction engine, package versions and policy version are recorded
  with each reading.
- The source bytes are kept before anything is derived from them. Reading
  runs under fixed bounds (nesting depth, part count, decoded size, archive
  files, package relationships, image pixels, a deadline). What happens to a
  source that breaks a bound is [intake](intake.md)'s. An attachment the
  reader does not keep is named (below); it never stops the rest of the
  message being read. An image budget (image objects or extracted image bytes),
  or a single picture over 100 million pixels, stops only the extraction of
  further images: the embedded text is read in full, the receipt records the
  limit's sentence as its failure, and the source is routed, its sender
  identified, classified and its instruction extracted, but held for sorting,
  allocating nothing and outside image automation.
- Macros, active content, external relationships and embedded instructions
  are never run or fetched.
- A reading returns text, images and provenance, with explicit partial,
  unsupported or failed outcomes. Corrupt, encrypted, blank and unsupported
  material are told apart from scans.
- Each attachment, file inside an attached archive, inline image, DOCX image,
  OpenDocument image and PDF image object is its own asset occurrence with its
  hash and provenance. A collage is never split.
- The Word compound-file reader reports an unexpected header minor version
  instead of refusing the file, and does not read mini-stream allocation
  entries that point past the end of the mini stream.
- Video is kept and labelled for review. It never goes to OCR or cropping. A
  video attached to a message is kept as an uploaded one is, up to 100 MB,
  measured as it is decoded and never refused for the length of its encoding,
  and is recorded with the media type its name says when its sender declared
  another. A video never takes the decoded size that documents and
  photographs share, so a large one never crowds an instruction out.
- **Archives.** An archive attached to a message is kept itself as a document,
  up to the same 100 MB as a video and outside the message's decoded size:
  only the files read out of it count against it. A ZIP archive is opened,
  and each file in it is kept and read as an attachment of the same message: a
  photograph by the photograph rule ([image-intake](image-intake.md)), a PDF or
  Word document as a document, a video as video; a file with no bytes is not
  kept. The archive's directory is
  read before any file is, and every file must read to the length it declares.
  An archive holding more than 128 files in all the message's archives, empty
  files counted, or one whose files would expand past what remains of the
  message's decoded size, is not opened and is kept itself. An archive inside
  an archive is kept as a file and not opened. An archive that cannot be
  opened, perhaps because it is password-protected or damaged, is kept and not
  opened. RAR and 7Z archives are kept as they are and not opened. In every
  case the rest of the message is read in full. An archive a member of staff
  uploads on its own is not a supported kind.
- **Passed-over files.** A file a message carries that Pegasus does not keep
  or does not open is named on the receipt's evidence ([intake](intake.md)),
  which the Intake log shows, and, once the message's files are filed on a
  Case, as one line on that Case's history for each file:
  "{file} was not kept: this file type is not read." · "{file} was not
  kept: it is larger than the video Pegasus keeps." · "{file} could not be
  opened: it may be password-protected or damaged; its files are not on the
  Case." · "{file} was not opened: it holds more files, or expands larger,
  than Pegasus opens." · "{file} was not opened: it is an archive inside an
  archive." · "{file} was kept but not opened: Pegasus does not open this
  kind of archive." A file inside an archive is named as the archive's name
  and its own. A Triage Case has no Case history and names nothing.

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
  input and ordinary images are never sent for document OCR.
- The switched-off dashboard reader runs locally in background work for photographs arriving on a Case or linked to it while the reader is enabled; it records a per-picture reading or decline and whether the picture was labelled as a dashboard. Enabling it does not scan photographs already on Cases. It sends no photograph to the document OCR provider.
- A dashboard photograph has a 60-second reading limit. A native model call cannot be interrupted, so the limit is enforced between stages and when the call returns; an overrun result is discarded and recorded as timed out.
- Every scanned page on a mailbox, manual-upload or Principal API receipt is
  OCR'd, one operation per retained PDF, whether or not the Principal is
  already known. Automation sources are not OCR'd.
- Each operation is tied to one intake asset, its content hash, its length
  and its page numbers. The provider operation, pinned API and model,
  response hash, page coordinates and confidence are kept. A blank page is a
  page, not a failure.
- OCR, and the evaluation that follows it, read the copy intake
  retained while the file's Box custody is still pending, checked against its
  recorded hash and length, so a scan is read without waiting for Box.
  What staff open is unchanged: see [viewing and
  downloading](#viewing-and-downloading). A source that
  is neither in custody nor retained is retried on the OCR schedule; the
  operation keeps the codes of its last twelve failures so a delay's cause
  can be read afterwards.
- The operation and its output are kept before any reading runs. A failed
  reading or a receipt version conflict retries against the kept output
  without resubmitting pages. Completion is acknowledged only after the
  report reading is recorded and any evaluation it calls for is queued. When
  retries run out the failure stays visible and the output stays kept.
- The OCR text is always read by the third-party report reader, document by
  document, so a scanned engineer report can fill an Audit.
- A scanned letter works like a readable one. When OCR completes for a file
  still waiting for it, the file is evaluated again with the OCR text in the
  place of the scan: the same letter readers, the same rules for making,
  joining or holding a Case, and the same reasons shown. A scan that matches
  no letter reader ends with the reason a readable page would. The readers
  that read a Word letter by its table cells (OAK, ALS and the SS request
  sheet) read a scan by the cells OCR found. The file is
  evaluated once for each completed OCR operation, and a file that already
  has a Case is not evaluated again.
- An e-mail or upload that staff have settled or changed after OCR completed
  and before its evaluation ran is not evaluated by it: one whose details they
  corrected, or that they linked to a Case, dismissed, discarded or closed,
  stays as staff left it, and its files are held or filed as any other's are.
  One staff linked and then unlinked is not evaluated by OCR completing
  either. Staff's Re-evaluate reads the OCR text all the same.
- A word OCR read with less than 80% confidence, or with no confidence
  stated, is an unsure word. The figure is OCR's own statement of how well it
  read the word; it scores no route, classification or match. A value that
  needs an unsure word, on whichever page the word stands, is left empty, like
  a field a readable letter leaves blank, and is no key to a Case.
- A value left empty that way is still printed in the letter, so nothing
  weaker takes its place: not an unlabelled registration, a default, another
  telephone number, the sender or the letter's text. Where the field is
  printed twice and one reading is unsure, a different sure one is taken only
  if it is printed first, on an earlier page or in an earlier document. For
  the inspection date it is taken only if it is printed last.
- The text read for a Claim Source's or Repairer's name leaves unsure words
  out. Search finds the page as OCR read it.
- OCR output from separate sources is never combined into one
  identification; such an instruction needs staff review.
- Estimates are never OCR'd. See [estimates](estimates.md).

## Document types

A Case document's type is one of: Original source, Instruction, Image,
Correspondence, Engineer report, Original report, CE estimate, External
estimate, Repair invoice, Valuation Evidence, Other. There are no
staff-added custom types.

- **Original report**: the report an Audit of an original engineer's report
  audits ([Original report](#original-report)). It is stored, and named to
  the Automation, as `AuditReport`; Collision Engineers' own Audit report is
  a report Pegasus produces, not this type.

- **CE estimate**: an estimate Collision Engineers produced, including a
  Glass's session's XML export, calculation sheet PDF, rejected XML and
  rejected calculation sheet PDF.
- **External estimate**: a repairer's or another provider's estimate,
  including the file the estimate import stores.
- **Repair invoice**: the repairer's invoice for the repair. Pegasus sets it
  for vMobility's repair invoice alone ([type at filing](#type-at-filing));
  any other is set by staff (on upload or Change type) or the Automation
  Actor.
- **Valuation Evidence**: every valuation document, such as a guide
  valuation report and market research findings and files. Market research
  is not a type of its own. Valuation Evidence the Automation Actor filed is
  marked as AI.
- **Image** is the type for a photograph. The routes below decide which
  files they accept as Image.

### Type at filing

| Route | Type |
| --- | --- |
| A new Case's received message | Original source |
| A new Case's mailed attachments | Instruction, unless what the attachment prints gives another type (below); a video or an archive is Other; a standalone Audit's identified original report is Original report |
| A follow-up message filed on its Case | Original source for the message, Correspondence for attachments |
| Photographs from any route | Image |
| A staff upload to a declared Case | The type chosen for that file (any but Original source, Image and Original report); Other when none was chosen |
| A WhatsApp file filed to its Case (File to Case, or File ready media to Case from a contact's feed) | Other; a JPEG or PNG is an Image (below) |
| The estimate import's stored file | External estimate |
| A Glass's session's files | CE estimate |
| A guide valuation report or market research | Valuation Evidence |
| `pegasus_document_add` | The type it names; it takes every type, and Image needs JPEG or PNG bytes |

What a new Case's mailed attachment prints is read from the text intake kept
for it, never from its file name, with vMobility's Collection note the one
exception (below):

- A video or an archive prints nothing and is Other, as a photo sheet is.

- An Audatex costing that prints no assessment number (the invoice form
  Exclusive Repair Network sends) is an External estimate, never a Repair
  invoice.
- A photo sheet, a PDF whose pages carry only photographs, is Other. Its
  photographs are checked individually for filing as Images.
- The documents that come with a vMobility repair each have their own type:

  | Document | Type | Known by |
  | --- | --- | --- |
  | GT Estimate's estimate | External estimate | Its title "Estimate Report w/o images", with "GtEstimate Web" |
  | vMobility's repair invoice | Repair invoice | An invoice from vMobility Group Limited that charges a Labour row |
  | vMobility's engineer's fee invoice | Other | An invoice from vMobility Group Limited that charges an Engineering Fee row |
  | Authority Note | Other | Its title, with "Authority Details" and a VMG claim number |
  | Collection note | Other | A PDF with no text named "Collection" or "Collection note", beside a document of the same message that prints a VMG claim number, the same one where the file name carries it |

  A file that matches more than one row, or also carries an engineer's
  report, takes no type from this table. None of their figures is read. The
  engineer's report and the photo report that come with them follow the
  rules for reports and photo sheets here.
- On an Audit of an original engineer's report, a third-party engineer's
  report Pegasus recognises (any known report signature, Audaglass included,
  in the reading intake recorded from the file's text or its OCR) is the
  report being audited, never an Instruction: it is filed as Other, and
  once the message's files are filed the Worker records the one report among
  them as the Original report ([Original report](#original-report)). Two or
  more stay Other for staff to choose with Mark as original report.
- On any other Case, a document a report signature claims stays Instruction,
  and an Audaglass report's signature takes no part in filing, so an
  Audaglass report that lists its photographs by file name is Other by the
  photo sheet rule, and any other stays Instruction.
- An Audatex report that prints its assessment number stays Instruction for
  the Worker to type by its header.

A file imported from where it already sits in Case Files keeps its type.

### Type read from an Audatex estimate's header

When the Worker first recognises a filed file as an Audatex estimate, the
company printed above the assessment number on page one sets its type: a
header naming Collision Engineers makes it a CE estimate, any other header an
External estimate, and a header that cannot be read leaves the type as filed.

- It sets the type only on the Case's files of that version whose type
  nobody chose: a mailed attachment still Instruction, Correspondence or
  Other as intake filed it, a staff upload left on Other, the file the
  Repair Spec import filed, and a WhatsApp document filed to its Case, by
  staff or by the Automation Actor, which File to Case and File ready media
  to Case offer no type for.
- It never changes a type staff or the Automation Actor chose, a type changed
  after filing, a generated file, an Original source or an Original report.
- A version already recorded as an estimate is never read again for its
  header.
- The change is system work in the Case history, on the line
  "Estimate read: <file>" with the types set in its before and after. It
  waits while a member of staff is editing the Case, and records nothing on a
  closed or archived Case.
- The same reading fills an empty VIN and offers its mileage to the
  [mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage); see
  [estimates](estimates.md).

### Changing a type

Staff and the Automation Actor may change a filed document's type.

- Any type but Original source may be chosen. A typed reason of up to 500
  characters is required.
- Only a JPEG or PNG file may become an Image. A file already of the chosen
  type is refused.
- An issued report's documents and an Original report document may be
  retyped.
- The Documents tab's Change type never lists Original report: Mark as
  original report is the one route on the page. The Automation Actor's
  `set_type` may name `AuditReport`, under Mark's own rules.
- An Original report document changed to another type brings back Original
  report missing ([cases](cases.md)).
- A change has the same guards as any Case change (edit lease, expected Case
  version, operation key) and moves the Case version, so it is on the Case's
  timeline. A change to or from Image marks a report whose images it changes
  as stale. On a Garage authorisation & invoice Audit, a change to or from
  Repair invoice also marks the current report stale
  ([reports-and-sending](reports-and-sending.md#the-initial-report)).
- The type control is on the Case page's Documents tab; a Triage Case's Files
  tab offers view and download only.

### Images already on the Case

Before filing an incoming **Image**, Pegasus checks the SHA-256 of its
stored bytes against the destination Case. The check applies whatever the
declared media type, including WebP if filed as Image. It leaves each
route's accepted file types alone. A file filed as Other, Valuation
Evidence or any other type goes through as usual. This includes research
screenshots, photo link paperwork and the documents photographs came from.

- The same bytes under another name, in another message, in the same batch
  or from another route are the same picture. A different Case can take
  it. Cropping, rotation and tags leave the stored bytes alone. Previews
  and thumbnails play no part. A compressed copy and its full-size original
  can have different bytes and both file. There is no visual matching.
- Any current Case document with those bytes counts, even if its type has
  changed. Earlier image versions and pictures staff removed still count.
  A pending copy counts while Pegasus keeps its bytes for filing on this
  Case. Pending mail that has moved to another Case no longer counts here.
  Pegasus then files the oldest eligible copy still linked here. A receipt
  that has used up its filing attempts stays out. A hand add, a completed
  Vehicle images merge and the instruction that created the Case do not run
  again when the pending copy goes away. Staff can add the picture again.
  A failed version does not count.
- **Take snapshot** in the viewer still files the frame staff chose.
  **Change type** to Image creates no new filing. Both count in later
  checks. Changing a picture away from Image leaves its bytes on the Case.
- Pegasus leaves out a repeat and files the rest. It leaves existing
  copies alone. Staff can [override on Upload](intake.md#duplicate-pictures-on-upload)
  to add a separate copy, including after removal. The removed version
  stays removed.

### Images complete

Adding a confirmed JPEG or PNG as Image (through `pegasus_document_add`, a
video snapshot or a type change) marks the Case's images complete, as its own
Case change after the filing's. See [cases](cases.md) for what images
complete moves.

## Original report

An Audit of an original engineer's report needs that report filed as the
Case's Original report document.

- Staff set it with Mark as original report. The document is read first; a
  document that cannot be read is still marked and its cells stay hand
  entered.
- The Worker recognises it among files filed on an open Audit whose original
  report is missing, the files its instruction e-mail filed when the Case was
  created included: exactly one file matching a known report signature is
  recorded, as a staff Mark would be. None, two or more, or an unreadable
  file leave it for staff. Two or more are each Other: one still filed as an
  Instruction (a scan whose OCR completed after filing) is changed to Other
  by the system, on the Document type changed line a Change type writes, with
  the reason "More than one report was recognised, so staff choose the
  original report.".
- The Worker records, or changes to Other, only a file whose type nobody
  chose, as the [Audatex header](#type-read-from-an-audatex-estimates-header)
  rule says, and a file uploaded on its own and attached to the Case, filed
  as its Original source: never a type staff or the Automation Actor chose
  when filing it (a type chosen for a file added from the Case page included)
  or changed since.
- Where the Worker cannot tell (the same file filed twice, a file that could
  not be read, staff marking an original before the Worker read the files),
  it records and changes nothing more: the Case shows Original report
  missing until staff use Mark as original report, and staff change any
  other report's type themselves.
- While the Case is being edited the recording, or the change to Other, waits
  for the editor and retries; the filing that found it does not wait.
- A standalone Audit's original report identified at intake is filed as the
  Original report when the Case is created. Intake decides which attachment
  is a report by the same known report signatures the Worker reads: it
  identifies the one recognised report when that report states its outcome,
  or, when no attachment is a recognised report, the one attachment that
  states an outcome. Two or more recognised reports, or an attachment whose
  scanned pages still wait for OCR, leave it unidentified, and the Worker's
  recognition decides once the files are filed.
- When intake left it unidentified only because a scan waited for OCR, the
  Worker applies the same rule once the scans are read, on the Audit that
  message created: with no recognised report among the message's files, the
  one file other than the instruction (the QDOS `AUDIT REPORT NOTIFICATION`
  or PCH's Connexus Audit Report request) that states an outcome is recorded
  as the Original report, and its outcome fills the Original report outcome.
  Two such files, or none, leave it for staff.
- The reading fills the Original report cells
  ([case-workspace](case-workspace.md)). A mileage the report states is a
  document figure sourced to the report, placed by the
  [mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage); one it fills moves the Case on as a lookup
  would.
- A total-loss title is the report's own verdict: the Connexus and Exclusive
  narrative reports that print "Total Loss Report", with its "Cat" annotation,
  as the report's own heading are engineer reports, and their Original report
  outcome comes from that title line (operator, 7 December 2026: "we should be
  reading these reports for outcome, yes") — never from a repair cost, a
  percentage of pre-accident value, or a body that cites an earlier total-loss
  report. A document that only mentions a title in prose — an instruction
  letter awaiting the report — is not the report. The salvage category the
  title or the SALVAGE paragraph prints is kept on the reading's record of the
  report; a vehicle history that records or quotes an earlier category is not
  the report's.
- A Garage authorisation and invoice Audit has no original report.

## Custody in Box

Box is the custody system for every accepted Case file. SQL keeps each
document's identity, versions, provenance and the Box folder that holds it.
Intake staging keeps the original bytes until the handover to Box is
verified. Derived images and cache copies serve processing and display, are
rebuilt from the kept source, and are never a second custody owner. A
generated document keeps the copy it is filed from, under its own hash; the
report and its companions are opened and sent from that copy, verified
against the version's hash and length, while their filing is pending
([reports-and-sending](reports-and-sending.md#sending-a-report)).

### Folders

- Every Case has a Box folder named by its permanent reference, directly
  under the approved custody root. A Triage Case has one too.
- A Case folder is flat, with two exceptions. The Audit that Create audit
  adds to an Inspection + Audit or standalone Audit Case has a subfolder
  inside the Case folder, named by its
  [Audit reference](cases.md#create-audit) (`a.{Case/PO}`, or `ap.{base}` on a
  standalone Audit Case), which holds the Audit's reports. A
  `market-research` subfolder holds the Advert Evidence Pack and advert
  screenshots of market research submitted from Pegasus Desktop; it is made
  when a submission first needs it, and a Case with no Box folder yet is
  refused a submission's files.
- Every other file, images included, sits in the Case folder. An
  Inspection + Audit Case has one set of documents that its Inspection and
  Audit share; nothing is copied.
- Each document records which folder holds it, and is always found through
  that record, never from a reference prefix. An Audit report waits as
  pending custody until the audit folder exists.
- [Undo audit](cases.md#undo-audit) keeps the Audit's folder, its files and
  the original filing operation. A late confirmation still belongs to it.
  Creating the Audit again uses the same folder and operation, even while
  filing is pending.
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
  photographs as Case documents with intake provenance, leaving out
  [images already on the Case](#images-already-on-the-case). A partial write keeps
  its pending identities and resumes through reconciliation; a replay never
  duplicates files or repeats the readiness change. Association, Case
  eligibility and edit authority are checked again when delayed custody
  completes.
- A version is recorded as pending before it is filed, so a filing that
  fails stays pending and is offered again by reconciliation
  ([Retries](#retries)). A document added directly to a Case with no Box
  folder yet (through `pegasus_document_add`, WhatsApp filing, a Repair Spec
  estimate drop or an AI market research job completion: every direct filing
  other than Pegasus Desktop market research above) is likewise staged and
  recorded pending for reconciliation. Mail-linked files and those directly
  added files recorded for the Case's main folder while it has no Box folder
  yet (and before any upload call begins) are filed on the next sweep once the
  Case folder exists, without waiting the two-minute grace. Confirmation in
  Box completes the Case's images or ends a garage wait when the file
  qualifies. If someone is editing the Case, the garage wait ends on a later
  sweep once the edit lease is no longer held.
- A document Generate report makes (the report, its separate fee note, the
  Principal's own invoice and the companion documents) is staged and recorded
  pending in the same way, and the press ends there: no request uploads it.
  The next sweep files it to Box once its folder exists, without waiting the
  two-minute grace, and the report's own record is then marked stored
  ([reports-and-sending](reports-and-sending.md)).
- When mail moves to another Case its pending records stay on the first
  Case. Once that Case has a Box folder, reconciliation records the move
  once and stops trying. Filing can resume if the mail returns and the
  picture has not arrived by another route. The other Case checks the
  pictures against its own files.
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
- When staff link held material to a Case, Pegasus files it on the Case,
  leaving out pictures the Case already holds. The holding copies stay
  as retained intake.
- Each intake asset records the folder its confirmed copy is in (holding, the
  Case folder or the Vehicle images folder), and reads expect that folder.
  Unknown or pending holding custody is unfinished work, not success.
- “Once Box confirms the folder does not exist, the affected uploads stop and
  wait for someone to repair the setting, instead of retrying until they
  fail.” A confirmed 404 on the configured holding folder's own identity
  check parks queued work without spending an attempt. Automatic work resumes
  after a read-only proof confirms the configured folder is present; an
  inconclusive proof leaves it parked. The check does not write to Box.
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
- When pictures are split off to another record
  ([image-intake](image-intake.md#image-intake-records)), storing the new
  record's folder moves their files there from the original's folder. They
  keep their Box file and version ids and nothing is uploaded again.
- When the record merges into a Case ([image-intake](image-intake.md)),
  photographs the Case already holds stay in the record's folder with its
  Box binding. The other files move into the Case folder. Only an emptied
  folder is removed. A name the Case folder already holds takes the
  record's reference in front. Removal is non-recursive, so unexpected
  content makes the fold fail closed.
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
  fee note) shares one read for that batch only; its documents are filed
  together and take their Case document numbers in turn. A Vehicle images
  fold shares one read of each of its two folders for the fold only. Any
  fence failure drops the shared read.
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
  under the root, and an Audit's `a.` or `ap.` folder inside its Case
  folder, are each made under a temporary name (`.pegasus-create-` and a
  token) in their parent, then renamed to their final name against the
  folder's ETag. A folder already carrying the final name is used once its
  name and place are checked; a final name held by another folder fails
  closed. The `market-research` subfolder is made directly, and an existing
  one is reused.
- **Uploads.** New files into a Case folder, an `a.` or `ap.` folder, the
  `market-research` subfolder, the holding folder or a Vehicle images
  folder, and new versions of a series file
  ([Regenerated documents](#regenerated-documents)).
- **Renames files.** Only a series file whose document's name changed, as
  part of its new version.
- **Moves files.** Only a [Vehicle images fold](#vehicle-images-folders)
  moves files. Pictures the Case already holds stay in the source folder.
- **Deletes**, and only these:
  - after a fold that moved all the files, the empty Vehicle images folder
    and its `pegasus-case-binding.json` file, if there is one. Unexpected
    contents prevent removal.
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
| Any later Case filing (uploads, generated documents, follow-up and Glass's or valuation files) | No resend within the call. The version stays pending and reconciliation offers it again after 1, 2, 4 and 8 minutes, then every 10 minutes, after a failed filing and after finding its Case with no Box folder yet alike (one history row for each attempt). A newly recorded version is left to its own request for two minutes first, except a version no request uploads: a mail-linked or directly added file recorded for the Case's main folder before that folder existed and before any upload began, or a document Generate report recorded for the Worker to file. The next sweep offers it once its folder is there, and if that upload does not complete the two-minute grace and failure waits apply as normal. |
| A series upload Box answers 412 (another version arrived) | The file is read again and the upload retried once; a second 412 leaves the version pending ([Regenerated documents](#regenerated-documents)). |
| Automatic intake evidence promotion | Any HTTP failure from Box is transient and goes back to intake's own bounded retry before the item fails ([intake](intake.md)). |
| Queued holding custody after a 404 on the configured holding folder's own identity check | The work item waits without spending an attempt. Automatic recovery resumes it after a read-only proof confirms the folder is present; an inconclusive proof leaves it waiting. |
| Storing a Vehicle images folder, its fold into a Case, and the copy of a Triage Case's files | A dependency failure, lost lease or cancellation retries after 1, 5 and 15 minutes, 1 hour and 6 hours, then fails visibly. A fold waiting for a folder still being stored waits 30 seconds without spending an attempt. Once the Vehicle images folder is ready, a fold waiting on a [failed Case folder](image-intake.md#pairing-and-merge) stays off the timer until the Case folder is recorded. |
| A failed initial custody or Audit folder | Never automatic; only the Automation Actor's `retry_custody`. |

## Regenerated documents

A regenerated document replaces the earlier one as the next version of the
same Box file, and every earlier version stays viewable in Box. A series is
one of these, in one Case folder:

- a work's report, its fee note, its image pack, or its Principal invoice;
- the Repair Spec printout for one estimate;
- one source's guide valuation report for one registration;
- one Glass's estimate's XML export, calculation sheet PDF, rejected XML or
  rejected calculation sheet PDF.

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

Staff remove a file logically from either the **Documents** tab or the
**Images** tab using **Remove file** with a reason, under the usual edit lease
and Case version guards. Removing an image returns to the Images tab and drops
the image from the Images tab, the Pop out window and the report image lists,
marking any current generated report stale. The version stays in SQL and in
Box; nothing in Box is touched, and the removed
image's bytes still count for duplicate suppression
([Images already on the Case](#images-already-on-the-case)). Removing the last
image of a Case in Review with no Engineer marks its images incomplete
([cases](cases.md#readiness-not-ready-to-review)); any other removal leaves the
images-complete state unchanged. A removed document
that was the newest of its series stays the series file's current Box version
until the next regeneration, which goes on the same file.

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
  never staging bytes; an unknown identity is not found. Two staff reads are
  served before custody confirms: the upload review shows an uploaded image
  from its verified intake bytes ([intake](intake.md)), and opening a
  generated report from the Report section, or sending it, while its filing
  is still pending serves Pegasus's own recovery copy verified against the
  version's SHA-256 and length, with no cache entry ([reports and
  sending](reports-and-sending.md)). The same document in Files shows its
  usual placeholder until Box confirms it. OCR and
  the evaluation after it, which show nothing, also read the
  retained copy before custody ([scanned pages and
  OCR](#scanned-pages-and-ocr)).
- A gallery never hides an image whose custody is pending or failed: it shows
  a placeholder naming the file and its custody state. The Images and
  Documents tabs list every current, non-removed file whatever its custody,
  offer thumbnails, tags, Crop, Preview and Save as only where the bytes are
  held, and offer **Remove file** while editing on every current file on both
  tabs.
- A retained intake image is shown inline only when it is JPEG, PNG or WebP.
- Export is the one Case export (below), not a per-document action.

### Word documents

A `.doc` or `.docx` file is previewed as a PDF rendering of its confirmed
version, made by Box from its own copy. A file is Word by its media type, or
by its name where it arrived as `application/octet-stream`.

- A Case document's rendering is made in the background when the file is
  filed, so a first Preview finds it ready, and is kept in the rebuildable
  cache for 30 days after last use. The Worker's minute sweep makes one
  rendering per run beside the photograph thumbnails, as the system worker
  through the viewer's own renderer: Box still making it is tried once more
  the next run and then left for a day, and a version it could not make one
  for, or could not keep in the cache, is left to its first view. A rendering
  the sweep did not make in time is made at the first Preview, behind the busy
  state ("Loading…", then "Still loading…" after five seconds): a request
  waits up to 3 seconds for a rendering still being made, then answers that
  it is not ready yet (`202` with a 2-second `Retry-After` to the viewer,
  `503` to a plain link). That answer is an expected wait, logged as
  information and not as an exception; for a Word rendering (`renderer=`),
  the viewer on Case, Triage and message attachments keeps trying for 30
  seconds from View (covering both `202` waits and up to two transient `503`
  retries, while allowing a PDF already arriving to finish) before showing
  "Preview unavailable", whereas report and ordinary PDF previews keep their
  unbounded request and two `503` retries.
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
  24 hours. A photograph's picture prepared for a report is kept as long as
  the file it is made from, 14 days after its last use, and a release keeps
  these pictures unless it changes how a picture is prepared.
- The Worker's minute sweep makes the plain thumbnail of each newly filed
  image, and of its saved rotation and crop, a few at a time. An image it
  cannot render gets its thumbnail on first view.
- The same sweep prepares up to 12 report print pictures for in-report images
  filed in the last 30 days, including the page-one picture for an Overview,
  after thumbnails and within their 20-second budget. Generate report prepares
  any picture the sweep missed.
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
7. `Instruction Date` (the Case's Instruction date, `dd/MM/yyyy`)
8. `Inspection Date` (the export date when blank, as a named system default)
9. `Inspection Address`
10. `Accident Circumstances`
11. `VAT Status` (Yes, No or empty)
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
  export with "The case could not be exported.", except a version Box no
  longer holds, which is refused with
  [the sentence that says so](#regenerated-documents). Nothing is recorded and
  the Case is unchanged.
- The export is a download for staff to use as they choose. Pegasus never
  claims anyone received it.

## States

| Thing | States |
| --- | --- |
| Source file | Received and staged, then in destination custody (Case folder, Vehicle images folder, or holding while no destination is settled) |
| One file's custody | Pending, then Confirmed or Failed |
| OCR operation | Submitted, output kept, then read; or visibly failed |
| Vehicle images folder | Queued, written, then folded into a Case on merge |
