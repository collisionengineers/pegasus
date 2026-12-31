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
- A manual upload whose photographs read one registration registers an Image
  intake record straight away, even when an eligible Case already carries that
  registration; the upload still offers **Add to an existing case**, and the
  matching Case's page shows the unassigned record. An undecided manual upload
  whose files are already held on one Case is closed automatically
  as discarded instead of registering a duplicate.
- An Image intake record is never a Case/PO. It merges into one Case, or staff
  close it with a reason. Nothing is deleted or reused.

## What counts as a photograph

One Core policy decides which images are photographs, before any image is
kept as its own asset. Its purpose is to keep vehicle photographs and filter
out everything else a source carries: signatures, logos, letterhead,
charts and other recurring graphics. It applies to every image a source carries: attached,
inside an attached ZIP archive,
inline in an e-mail body, or embedded in a PDF, `.docx` or OpenDocument Text
file (whether named `.odt` or `.doc`). Pictures inside an old-format Word
97-2003 `.doc` binary are not read.

- A directly uploaded image is always kept.
- Any other image is a photograph only when it is a JPEG or PNG whose
  shortest side is at least 200 pixels and whose longest-to-shortest side
  ratio is below 3.
- An image inline in an e-mail body must reach a shortest side of at least
  400 pixels and a ratio below 2.5, because signature art is sent inline.
- File size plays no part. An image whose size cannot be read is kept.
- A photograph that a PDF stores as a stack of strips, as "Microsoft: Print To
  PDF" does, is put back together before any of these rules judges it, and is
  one image. Images on one page are strips of one picture only when each one's
  bottom edge lies on the next one's top edge from corner to corner, with no
  gap, and they have the same width in pixels, colour space and bit depth. A
  row of pixels two strips share is counted once. The joined picture is kept
  as a JPEG at quality 85 and meets the scanned page rule and the reader's
  limits as one image, except that the limit of 512 image objects counts its
  strips. Images that do not fit together, or a stack with a
  strip that cannot be read, are each judged alone. A stack in which any one
  image passes the size and ratio above by itself is joined only when the
  joined picture passes them too and stays within the reader's limits on one
  picture and on extracted image bytes; otherwise its images are each judged
  alone. Whole photographs of one width placed flush under each other follow
  the same rule: three landscape ones of 1025 × 769 become one image of
  1025 × 2307, and three portrait ones of 210 × 297 stay three, because
  210 × 891 is over the ratio.
- Letterhead art is never a photograph: an image placed on every page of a
  PDF of two or more pages, and a picture placed in a `.docx` or OpenDocument
  document's header or footer. A picture in the body of a `.docx` or
  OpenDocument document is judged by its size.
- The every-page test does not apply inside a photo sheet
  ([documents](documents.md)), which Pegasus knows by the photograph file
  names it lists and by no report signature claiming it. A sender's file can
  hold each photograph twice, and the sheet then prints the same photographs
  on every page. Its pictures are judged by size, shape and the known
  graphics, and a repeated one is shown once.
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
no instruction draft or extracted instruction fields, no instruction in its
e-mail body and no recognised non-image document. It may be an image, a PDF
of photographs or an e-mail carrying photographs.

- A received e-mail that matches no accepted mail route has nothing read from
  it. When a Principal's instruction profile recognises its body, forwarded and quoted
  text included, the e-mail is not image-only material: it registers no Image
  intake or Unidentified item and waits in No Case Found. The recognition sets
  no Principal, reads no field and routes nothing. A body with only covering
  text does not stop registration.

- A source carrying a PDF, a Word or OpenDocument file (.doc, .docx or .odt)
  or a report the
  third-party report profiles recognise is a **document carrier**. It is
  filed as a document and never registers an Image intake or an Unidentified
  item, whatever its issuer. A PDF counts when it is carried by an e-mail or
  has a text layer; a PDF uploaded on its own with no text layer (a PDF of
  photographs) and a vehicle-capture document are not carriers, and a Word or
  OpenDocument file uploaded on its own is the source, not a carried file. A document
  inside an attached ZIP archive is carried like an attached one.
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
| One registration that matches exactly one eligible formal Case | Filed on that Case as evidence, with no Image intake or Box folder | Registers one Image intake ([below](#manual-uploads-that-match-a-case)) |
| One registration that matches no eligible Case | Registers one Image intake | Registers one Image intake |
| One registration that matches several eligible Cases | Registers one Image intake | Registers one Image intake ([below](#manual-uploads-that-match-a-case)) |

- A Case matches when its confirmed registration equals the read exactly. A
  read one character longer than a standard registration whose fifth
  character is a `1` is retried without that character. A
  read one character short matches only when it is the sole candidate, and
  the Case's registration is then the one recorded.
- Eligible formal Cases are pre-report instructed Cases
  ([intake](intake.md)). A Triage Case never takes photographs before they
  register; it can take a registered record through the merge.
- For every source, each photograph offers the usable read from the
  largest plate before the 0.80 bar is applied. Confidence breaks an area
  tie. A plate without bounds has zero area. A more confident read of a
  smaller plate cannot replace an unsure read of the largest one.
- A confident read contained in a longer confident read of the same receipt
  or group is not a distinct registration: `AK24` beside `AK24UYD` is
  `AK24UYD`.
- Mail already linked to a Case files its original message, documents and
  photographs on that Case with no registration needed
  ([documents](documents.md)).

## Image submission groups

A multi-file manual upload, a WhatsApp burst and a photo link's batch that
settles without one eligible Case are each one **submission group**.
An e-mail is one receipt, never a group. A damage close-up with no visible plate stays with the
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
  stored receipt time. A timeout leaves the identification open. If the
  complete WhatsApp burst later identifies one registration, Pegasus
  registers Vehicle images and resolves the open Unidentified item to
  that record.

## Manual uploads that match a Case

Staff confirm every image destination on a manual upload; matching only
supplies suggestions ([intake](intake.md) owns the upload pages).

- A single image or a group whose photographs read one registration registers
  an Image intake record straight away with its Box folder, even when one or
  more eligible Cases already carry that registration.
  The record carries the registration as read, and staff correct a misread
  registration on the record.
- The upload still offers **Add to an existing case** with the matched Cases,
  which links and merges the registered record. Every Case with
  that registration also shows matching unassigned Vehicle images on its page
  so staff can review and link them there.
- An undecided manual upload whose image members' bytes are all already held by
  currently-associated receipts on one Case (whose filed documents
  have not been logically removed) never registers a duplicate Image intake.
  When every file in the upload is already on that Case, Pegasus closes the
  upload automatically as discarded — every retained file stays kept, it never
  registers later even if the Case copy is unlinked, and its upload page shows
  the discarded state. When a mixed upload also holds material not on that Case
  (such as an estimate), no Vehicle images record registers and the upload
  stays open for staff to handle the unmatched file.
- Once staff have linked or unlinked any member of a manual group, the group
  keeps their per-member decisions: it neither registers an Image intake nor
  routes remaining members to Unidentified, and gains no automatic link. It
  merges only once every member is linked.
- A discarded upload registers, holds and associates nothing, and a replay of
  its work cannot change that. For an automatic discard staff may still
  [override one picture on Upload](intake.md#duplicate-pictures-on-upload).
  The upload stays discarded.

This check decides what happens to the whole undecided upload. Once a
destination is known, [filing checks each picture](documents.md#images-already-on-the-case)
against that Case, including removed pictures, even when only part of
the upload matches.

## Photo link batches

A photo link's photos arrive one receipt per item
([photo-capture](photo-capture.md)). A capture for a known Case, or one whose
typed registration already matched one eligible Case, files each new photo
on that Case as it arrives and forms no group.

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

- A **burst** is one sender's pictures in a chat for one vehicle, however many.
  The vehicle is the registration the sender typed nearest to a picture: the
  nearest message from the same sender in the same chat, within 15 minutes
  before or after, that names exactly one registration (a picture's own
  caption counts as nearest of all). Two different registrations exactly as
  near leave the picture without one. Consecutive pictures with the same
  typed registration are one burst however far apart they are; a picture
  with a different typed registration starts a new burst. Pictures with no
  typed registration are cut by the old rule: no gap over 75 seconds, or one
  WhatsApp album. A group's image with no author is its own burst. The pass
  reads the list of unfiled pictures by pages of 600 until it ends, so a
  burst is judged on all its pictures: no page edge cuts one and no limit on
  the pages can stall one. For its wait, a send is one sender's pictures in a
  chat with no pause over two minutes, with an album kept together; this does
  not change the filing sets above. Its 90-second quiet wait starts at the later
  of the send's last message and newest file arrival. An unstaged file holds
  only its own filing set. A cached file can hold that set until an hour from
  the later of its message time and the first file arrival in the send; every
  unstaged file waits at least five minutes from retention. A missing file is
  left out after its wait, and a later arrival settles as a burst of its own.
  Without a recorded arrival in its send, the existing message-time wait
  applies. Only images
  received (not sent by Collision Engineers) of JPEG or PNG type count.
- When every message in the burst has a standing link made by staff or
  Automation and exactly one Case is common to all of them, the pictures go
  to that Case as they would for a staff choice. Pegasus
  ignores revoked messages. At settlement this choice needs no plate
  read. The Intake log's reason is "Destination: the Case the WhatsApp
  message is linked to."
- The typed registration, or without one the 75-second gap and album,
  determines which pictures travel together.
  None of them gives a picture the Case link of a neighbouring message. A merge
  links the record's own photographs and the messages that are not pictures
  within 15 minutes before or after each of them, never another picture
  (see [WhatsApp](whatsapp.md)).
- A burst with a typed registration goes by it. The registration is stored
  on the burst's claim and becomes the submission group's declared
  registration, so the pictures register Vehicle images for that registration
  and no plate is read; a typed registration wins over a conflicting plate.
  The record's History shows "Automatic registration of the whole submission
  group from the registration typed in the chat." for such a set; a set
  identified by its plates, and a photo link's set, keep "Automatic
  registration of the whole submission group from a confident
  vehicle-registration read on its retained image evidence."
  A link that staff or Automation made on every picture in the burst to one
  Case is never overridden: the burst goes to that Case. A system link to a
  Case whose registration is not the typed one does not choose the Case for
  the burst; it is ignored, and a late link check never moves the record to
  such a Case. A system link to the Case that carries the typed registration
  still files the burst there. A burst a staff member chose by hand keeps its
  own rules. Staff linking or unlinking every picture between the listing and
  the claim stops the claim, and the next pass reads the links again.
- Only a link staff or Automation made files a burst to a Case, at
  settlement and afterwards. A link the system made does not, whatever it
  rests on (a quoted reply, a Case or claim reference or the message's own
  registration): the burst is identified by its typed registration or, with
  none, by its plates, and pairs with the Case that carries that
  registration. The exception is a system link to the Case that carries the
  burst's typed registration. A merge's own links cannot send a record to
  the Case. Neighbour links made before release 1.26.0 stand until staff end or
  confirm them. Staff confirm an old neighbour or album link, a system link
  or a merge's nearby chat link by linking that message to the same Case.
- Before anything is created for it (no plate read, no claim, no Vehicle
  images record, no Box folder), a burst every picture of which Pegasus
  already holds is marked and left alone. The check comes before the files'
  sizes are read and before any plate is. A picture is held when its bytes
  (SHA-256) are on any Case (one whose report was sent or
  that is closed included, a Triage Case included, and a picture staff took off
  the Case still counts) as the Case's own held-picture lookup finds it: a
  confirmed copy, or a pending one whose content is kept. A reservation with no
  copy yet, or a pending version with no stored content, does not count, so the
  set goes through. A picture is also held when it is among the photographs a
  Vehicle images record still awaiting instruction shows (its own and its registered members', as its page lists them: a staged
  sibling that never registered on it does not count, and a photograph an e-mail
  carried counts by the photograph, not by the e-mail). A burst linked to a
  Case is judged on that Case's pictures alone, so a staff link is never
  skipped because another Case holds the bytes. A burst with even one picture
  not held goes through whole, as before, so the new pictures keep the plate
  picture that identifies them, and the duplicates are left out when it merges
  into the Case. Where the plates cut a burst into vehicles, each vehicle's run
  is judged the same way after the cut and before any size cut, so one vehicle
  held and another not file only the other; a run cut by size is judged as the
  whole run it is. A picture with no hash recorded is never judged held. The
  mark (`wa-already-held`, distinct from the mark of a file that can never be
  filed) is taken under the same row conditions and lock order as a claim, in a
  serializable transaction, and only while every picture is still held and the
  destination is still the one judged; a skip is only ever taken on proof, so
  when a picture was restaged, claimed, revoked or linked since, or a record closed, nothing is marked and the burst is judged again
  on the next pass. A picture whose file is published afresh (different bytes)
  after it was marked loses the mark and is listed again; the same bytes again
  change nothing. A burst marked this way takes none of a pass's slots or plate
  reads: a pass lists 50 more bursts than it has slots, and the held ones met
  before the slots fill are marked without using a slot, so a backlog of
  pictures already filed does not hold back new ones; the rest wait for the
  next pass. Only the automatic route is stopped: staff
  can still send the pictures by hand with **Send to Vehicle images**.
- A burst with no typed registration and no staff or Automation link on
  every picture is cut by the plates its pictures read before it is
  claimed. Each picture's plate is read once, from the staged file, and the
  read is kept on the message; the group later records that same read
  instead of reading the picture again, so the roster and the group's
  identification agree. A read at or above 0.80 counts as usual, and an
  unsure read can take the confirmed registration of the chat's Cases linked
  by staff or Automation as described below. The plate cut never divides an
  album; one album with two accepted registrations goes to Unidentified. A
  later album that has plate reads, all of them unaccepted, starts a set of its
  own when the open set has one accepted registration and none of the album's
  reads matches it under the existing registration match rule; when one of
  them matches, the album stays with the open set, however near in time another
  vehicle is. An open set without an accepted registration takes a later album
  with unaccepted reads. An album with no plate read is counted with the nearest
  accepted plate in time, the earlier of two exactly as near: it joins the open
  set when that is the open set's vehicle and otherwise starts a new set. A set
  that an unsure album started counts as the vehicle of the set it was cut from,
  so a later album with no plate read joins it unless another accepted vehicle
  is nearer in time. A later
  picture or album whose accepted read matches the earlier
  set rejoins that set across the separated unsure album, before any other
  accepted vehicle; the unsure album stays separate. A loose picture without an
  accepted read follows the nearest accepted read, with a tie going to the
  earlier one. The
  75-second gap is measured at the
  initial grouping from the last picture of the sender's open burst, including
  the unsure album's last picture. The existing cut for accepted registrations
  and the 75-second rule for loose pictures stay.
  Consecutive pictures of one vehicle are one
  burst; a different vehicle starts a new one, and a vehicle that appears
  again after another starts one of its own. A truncated read of a longer
  plate is the same vehicle. A picture or album without an accepted read is
  counted with the nearest accepted plate in time, the earlier of two exactly as
  near. For an album the later-album rule then decides the set: one with
  unaccepted reads stays with the open set or starts its own, and one with no
  plate read joins the open set, an unsure album's own set included, when it is
  counted with that set's vehicle. Subject to the later-album rule, a run whose
  pictures read no plate or one vehicle stays one burst, and a run with no
  plate is one Unidentified item. If any
  picture's read failed or the reader was unavailable, the run is not cut: it
  is claimed whole and the group reports the failure. A run is read for at
  most 20 pictures a minute across all bursts; a burst with pictures still
  unread waits for the next minute. A burst staff chose by hand is never cut.
  Only when every picture of a vehicle has been assigned to it is a set too
  large for one submission (200 MB with its multipart overhead) cut, in
  picture order, into as many submissions as it needs; the sizes come from the
  staged files' properties, not from downloading them. A size cut is transport,
  not grouping: a staff or Automation link decides a destination only when it
  stands on every surviving picture of the run as it was grouped before the cut (the
  vehicle's set where the plates cut it, the whole burst where not), so a link
  on some pictures never files one part, and the late-link sweep files a
  part of a cut run only when the links stand on every surviving picture of all
  its parts, never by the links of its own pictures. Every part of a burst is
  claimed in one step before any is filed, so a stop in between leaves each
  part pending, and each is filed with the same typed registration or Case. A
  part cut from an unlabelled vehicle's run keeps that vehicle's plate read
  from the whole run, so a part whose own pictures show no readable plate
  still files for the vehicle by its photographs ("identified from its
  photographs"), never as typed text. When any picture of the run failed to
  read or the reader was unavailable, the run is checked by staff as it is
  when whole: every part of it becomes an Unidentified item (technical
  processing failure), whichever side of the cut the failed read is on; no
  part files by a plate and none takes a plate from the run.
- Each minute the Worker checks up to five qualifying submissions, oldest
  first, separately from ordinary pairing. It checks the original set of
  messages again before linking the receipts.
- An Awaiting instruction Vehicle images record merges into the Case
  even if its registration differs. The Case keeps a registration it
  already has. Every message still counts in the choice apart from revoked
  messages, even if a file could not be read. The merge takes the
  photographs registered on that record. An open Unidentified group
  resolves to the Case and its retained files follow, including files
  the reader could not read, as they would at settlement. The usual
  [staff link and merge rules](#image-intake-records) apply.
- A partial or ambiguous choice leaves the record alone. So does any
  earlier link or unlink of a receipt the record holds, a discarded
  submission, a closed or merged record or a resolved item. A decision
  about a separate file outside the Vehicle images record stays in place
  and leaves that record free to move. A live edit takes no place
  in the five.
  A failed or interrupted attempt waits at least 15 minutes and gives
  untried records their turn. Ending a message link after filing leaves
  the pictures on the Case.
- Pegasus identifies an automatic burst without a declared Case or typed
  registration from its photographs.
  A read at or above 0.80 counts as usual. For a lower read of a photograph's
  largest plate, Pegasus checks the confirmed registrations of
  Cases with a standing message link made by staff or Automation in that chat
  at identification. As
  for a photo link, the current work's confirmed value takes precedence
  over the instruction fact. A suggestion alone cannot confirm a plate.
  A Triage Case supplies its own registration. A staff or Automation link
  on an earlier request for pictures counts; a link Pegasus made itself (by a
  merge, by filing a picture, or by automatic association) does not.
  The [usual match rules](vehicle-checks-and-valuations.md#number-plate-reading-vrm-recognition)
  apply. A Case can supply a missing character. It cannot replace a different
  one. If the matching Cases all have the same registration, that registration
  counts. Otherwise the unsure read adds nothing. Its recorded text and
  confidence stay as read.
- One distinct registration registers Vehicle images, which pair with the
  one eligible Case that carries it. The chat confirms a read without
  choosing a destination. No registration or conflicting registrations make
  one Unidentified item. A later link leaves this identification in place
  and follows the separate linking rules above. Nothing creates a Case,
  and a one-image burst routes as a group. Its reason is "WhatsApp image:
  identified from its photographs; no instruction was read." A burst
  identified by its typed registration has the reason "WhatsApp image:
  identified from the registration typed in the chat; no instruction was
  read."
- Staff can send selected chat pictures to Vehicle images
  ([whatsapp](whatsapp.md#files-into-image-intake)) as one set, whether or not
  the chat's files are wanted. The set uses staff-upload identification: an
  unsure plate is not confirmed by a Case linked in the chat. The set is not
  cut by count, and its Intake log keeps the burst's reason.
  A message already claimed or filed is never claimed again.
- An image whose file cannot be read, or is larger than a file may be, or
  whose burst names a submission that no longer matches, is set aside: it is
  not tried again, and the Worker logs a warning with how many.
- Before submitting a burst, Pegasus durably claims its ordered messages,
  submission token and declared Case (writing each message's `MediaBurstKey` in
  the same transaction), so retries after a crash or overlapping passes replay
  the original burst rather than allocating a message twice; a pending claim
  whose staged file is temporarily missing waits without blocking other bursts
  or overwriting tokens of already-published receipts. After an hour from the
  claim, a set with no received pictures releases missing pictures and files the
  held pictures, including when its submission group is empty. A set with a
  received picture is never shortened. Claimed messages and pending staged
  files are held back from retention purge. Once the receipt
  exists, the message keeps it (`IntakeReceiptId`) so it is not filed twice and
  is not purged while the item exists.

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
record page reads "Awaiting instruction" and "Merged into
Instruction-initiated Case".

- Registration is the pipeline's automatic act (system worker) or a reasoned
  staff act. Merge and closure are named, reasoned history events.
- Staff closure needs a reason and is never automatic. Merged and
  Staff-closed records are read-only.
- While the record awaits instruction, staff with the casework right and
  the Automation Actor may record, replace or clear the known Principal.
  "Not known" is a real choice. This needs no reason. Both may close the
  record with a reason. Once merged or closed, even a page left open in
  Edit cannot change the Principal, registration, notes or photographs.
- **Principal from the chat.** When a record's photographs came from a chat
  confirmed to a Principal's organisation and exactly one active Principal
  stands behind it, the pairing records that Principal as the record's known
  Principal on the pass that finds the Case, before any candidate is counted,
  and never over one already recorded. A chat with no Principal, or several,
  and a chat confirmed to a Claim Source or Repairer, records nothing: the
  record's page lists the Principals suggested and staff or the Automation
  choose ([whatsapp](whatsapp.md#where-it-appears)). The system acts without
  the record's edit lease, as a merge does. The chat is read from the first
  message the record's token names, so a chat confirmed to one Principal is
  known before any candidate is counted, whether or not the running sweep has
  marked the burst; with only another Principal's Case carrying the plate,
  nothing merges. A token whose first message is gone or revoked names no
  chat, and the record pairs as an unlinked chat would. Where two Principals'
  Cases share the plate, the timer lists the record for the pass only while
  its chat is confirmed to a Principal contact, since that is what can settle
  it; a record whose chat names no Principal stays unassigned for staff. A
  record from an identified chat with no known Principal pairs as before,
  without a scope.
- Staff with the casework right may correct the registration of a record
  Awaiting instruction while editing it. The correction is a named history
  event that states the old and the new registration, the Image reference
  and the record's Box folder keep their names, and pairing runs again on the
  corrected registration. A replay of the original registration still returns
  the record. Merged and Staff-closed records cannot be corrected.
- **Split images** is for a record whose pictures show two vehicles. While
  editing a record Awaiting instruction, staff with the casework right tick
  pictures, press Split images, and give the other vehicle's registration and
  a reason. The ticked pictures become a new Vehicle images record under that
  registration, with its own next Image reference, and pairing runs on it. The
  original keeps its reference, its registration, its known Principal and the
  rest of its pictures; the new record starts with no known Principal.
  - A picture that is a file of its own can be ticked: one of a WhatsApp set,
    a multi-file upload or a photo link, and one attached to an e-mail or
    placed in its text. A picture inside a PDF or a Word file stays with its
    document and has no tick. At least one picture must stay.
  - When the file the record was registered from is itself a picture, that
    picture has no tick, because it carries the record's identity. To keep the
    other vehicle there, split the rest off and correct the original's
    registration. A record registered from an e-mail has no such picture.
  - An e-mail that holds the same picture more than once shows it once. Its
    tick moves every copy together, and the new record shows it once too.
  - The e-mail stays whole with the original record. A picture split off it
    gets a received file of its own, dated as the e-mail, and the new record
    has no link to the e-mail: its History names the original record. The
    Inbox message still lists and opens every attachment. The picture is not a
    received e-mail: the Intake log and the count of e-mails received leave it
    out. Re-evaluating the e-mail does not bring it back, and the picture
    itself cannot be re-evaluated.
  - It is not offered once a picture is linked to a Case, once the record is
    merged or closed, or while the record's Box folder is not stored.
  - Each record's History names the other: "Images split to {reference}." or
    "Images split from {reference}.", then the reason. A reason has at most
    440 characters. Each picture keeps its file, crop, tags and readings.
    The pictures move to the new record's Box folder
    ([documents](documents.md#vehicle-images-folders)).
- The record opens read-only, and Edit record holds its edit scope for every
  change to it, a photograph's crop, rotation and tags included, exactly as
  Edit does on a Case
  ([case-workspace](case-workspace.md#triage-vehicle-images-and-unidentified-scopes)).
- Chase-due is derived, never stored: a record Awaiting instruction is due
  once its registration time has stood for the configured chase interval,
  the same whole-day value a Not ready Case's first chase uses
  ([cases](cases.md)). It has no hold, no stop and no chaser draft.
- No relative age is shown for either half of a pairing; each keeps its own
  received or registered time.
- Records are searchable by Image reference or registration and show their
  state by name. Cases lists those Awaiting instruction under Unassigned
  Images ([work-centre](work-centre.md)).
- A photo link's record names Photo link as its source and shows what the
  sender typed. A WhatsApp record names its Image Source and shows the
  Suggested Principal separately from the known Principal
  ([whatsapp](whatsapp.md#where-it-appears)). Open Triage appears when a
  Triage Case shares the origin receipt. A link to a Case without its
  reference reads "Open case".

### The two record pages

Vehicle images and [Unidentified](#unidentified-items) have a short ribbon
and four tabs with counts. Files opens first. The `#` in the address remembers
the tab through a refresh or a save. Without script all four sections show.

- **Files** puts the gallery and retained files with their custody beside
  Summary. Each photograph opens its original from its tile.
- **Correspondence** always has a tab. Open the retained e-mail by its
  subject, including an uploaded .eml ([mailbox](mailbox.md#the-message-dialog)),
  or read the burst's [WhatsApp conversation](whatsapp.md#where-it-appears).
  A known empty list counts zero. An unavailable chat or a failed read
  shows the failure and omits an unknown count.
- **Notes** holds the Note box and Add note while Vehicle images awaits
  instruction or the Unidentified item is open. The Case's writers and
  2,000-character limit apply. A note needs no edit lease and changes
  neither the record version nor its place in the queue. It stays with its
  writer and time, separate from the customer's own note on a photo link.
  Merge, resolution and closure leave the notes visible without a form.
  Reopening an Unidentified item restores Add note. Register images shows
  the item's notes on the Vehicle images record too, with the Unidentified
  reference linking back to the original. A [Case's Notes](case-workspace.md#notes)
  reads through the completed merge or a direct link to the item.
- **History** puts events and registration readings in one list in time
  order. Vehicle images reads the origin receipt alone. Unidentified reads
  the group's members in order, keeping that order for simultaneous
  readings. The row shows the read, result and decision and offers Dismiss
  where the open item allows it. "Registration corrected" appears once
  with the old and new registrations.
- Notes and History show the newest entries first, grouped by day. Each
  pages independently in groups of 50, counting readings with the events.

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
- **Manual uploads.** A Case that existed when the images registered stays a
  staff decision, offered on the upload and on that Case's page. Only a Case
  created afterwards pairs by itself, and a Case that existed plus a later one
  is not a unique match.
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
  and any Triage Case. A staff decision is a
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
- **The fold.** Photographs the Case already holds stay in the
  [record's Box folder](documents.md#vehicle-images-folders) with its
  binding. Each new photograph becomes a Case image and each other file
  the record came from (such as the source PDF) a Case document, each
  with the next document number. Crop, rotation and tags travel with the
  photograph. The fold is system work, holds no staff lease and files
  nothing twice on replay. If storing the Case folder fails, the fold
  waits without spending an attempt. Storing the folder on retry wakes
  the fold as soon as both folders are ready.
- **Interrupted moves.** If a move loses its reply, Pegasus checks the
  file's location before deciding whether the Case holds it. A
  [missing Case folder](documents.md#missing-case-folder) pauses those
  checks until the same folder is back. A missing Vehicle images folder
  alone leaves the Case free to receive other files. Pegasus keeps each
  uncertain move reserved until it can account for the file.
- **Pictures already held.** When a Vehicle images merge or a direct link
  from an Unidentified item leaves out pictures, it adds one line to the
  [destination's History](case-workspace.md#files), including when staff
  started it. WhatsApp is silent.
- **What the Case keeps.** In Files, Images keeps the Image reference
  linking back to the record and a Summary of its source, even after the
  photographs have joined the Case's gallery. The known and suggested
  Principals stay visible there. Neither changes the Case's Principal.
  Reversing the receipt link after a merge leaves the Image reference and
  Summary on the Case that received the photographs. Its [Notes](case-workspace.md#notes)
  include the record's notes and those of its original Unidentified item,
  under each note's original writer and time. The linked e-mail appears in
  Correspondence. A chat's messages, including those on either side of the
  photographs, get [Case links](whatsapp.md#case-links) at merge.
- **Empty fields.** A staff link that completes a merge fills a missing
  registration from the record, except for a photo link, whose typed
  registration only routes it. [Standing photo links](photo-capture.md#case-fields)
  and [linked chats](whatsapp.md#parties-from-a-chat) can supply a Claim
  Source or Repairer. These fills leave facts, confirmed values and boxes
  staff cleared alone. They apply to the current work on the instruction
  Case. Triage and ended Cases take no such fill.
- **Images complete.** A fold that files at least one new photograph
  completes the Case's images, so a Not ready Case with nothing else
  missing moves on ([cases](cases.md)). A record made
  by a photo link whose capture already completed the Case's images does not
  complete them again. A Triage Case records no image completeness.
- **Seen.** Pairing shows as the derived Associated with Case label on the
  origin receipt, the merge event on the Case's history, and a Vehicle
  images paired Needs attention item ([work-centre](work-centre.md)). A
  photo link's capture is the only one that notifies anyone personally
  ([photo-capture](photo-capture.md)).

Association, reversal and correction each record attributable relationship
evidence and never close or create a Case. The Case/PO, the Image
reference, the source relationships and the chronology all stay.

## Unidentified items

Unidentified is the one place for images Pegasus has kept but cannot place.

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
- One item covers one source occurrence or one submission group. A member
  leaves its group only by Split images; each member keeps its own file name,
  receipt, custody and chronology.
- Mailbox photographs that register a Vehicle images record leave the Inbox's
  No Case Found scope immediately (and stay out if staff later close the
  record). Until the record merges into a Case, the Inbox shows its Image
  reference linking to `/VehicleImages/{id}` and reads **Vehicle images** (or
  **Closed** once staff close it) across the list, message dialog and Type
  select; once linked or merged, the message follows the Case
  ([mailbox](mailbox.md)).
- Mailbox photographs that become Unidentified keep their message's
  classification; the message links to the same item. A photo-only e-mail
  with no Case and no Vehicle images record is listed both in No Case Found
  and as Unidentified until it is linked.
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
  it with a free-text reason, reopen it with a reason, and split images off
  it. An upload group's
  item is linked from its upload's own page. The Automation Actor lists and
  looks items up by exact U-reference, and resolves, closes, reopens,
  registers images, splits images and dismisses readings through the same
  Core commands.
- **Editing.** The item opens read-only. Edit holds its edit scope and offers
  the changes, as on a Case; which actions need it is
  [case-workspace](case-workspace.md#triage-vehicle-images-and-unidentified-scopes)'s.
  Sending it to AI, a note, opening what was received and answering it need
  none. Reopen holds the scope for that one command. The Automation Actor's
  acts, and any from another page, are refused while a member of staff is
  editing the item.
- **Register images** on an upload group's item registers the whole group as
  one Image intake under the registration staff enter, while no member has
  reached a Case or an Image intake. The item resolves to that record. For an
  Unidentified item whose photographs came from a WhatsApp chat, the record
  shows any UK vehicle registration named in the chat within fifteen minutes
  before or after any of the burst's photographs, together with the messages naming it. Register images prefills the
  one agreeing pending plate reading when the photographs produced one, stays
  blank when the photographs produced conflicting pending readings, and falls
  back to the chat's single registration only when the photographs offered no
  pending reading. Staff always confirm; nothing registers by itself from chat
  text.
- **Split images** on an item registers only the ticked pictures, as a new
  Vehicle images record under the registration staff enter, with a reason. It
  is offered with Register images, on an upload group's item and on one
  e-mail's alike, for the same kinds of picture as on a
  [Vehicle images record](#image-intake-records), while the item holds more
  than one. At least one picture must stay. The
  item stays open with the rest, and its History and the new record's name
  each other. A pending reading of a ticked picture that agrees with the
  registration is confirmed.
- **Resolving** needs an operation key, the expected version, a reason and a
  destination that exists. Each resolution appends permanent history with
  actor, time, target and before and after state. A replay returns the
  original result; reusing an operation key for a different change fails
  closed.
- **Close with reason** is the item's one refusal: for readable material
  that must not become a Case. The item keeps its U-reference and is listed
  under Closed. Its chip reads "Closed" and the outcome reads
  "Closed · {reason}".
- **Reopen** withdraws a resolution, a closure or a destination, and writes a
  "Resolved to Open" history row. The withdrawn destination stays in the
  history.
- **Automatic resolution.** When an open item's origin receipt reaches a real
  destination (a formal Case, a registered Image intake or an opened Triage),
  Pegasus resolves the item to it: in the receipt's own processing pass, in
  the staff link that gave it the destination, or by a sweep for receipts
  promoted elsewhere. When staff or Automation attach an upload group,
  the open group item resolves in the same transaction if every original
  reaches the same Case or Triage Case. A failed original keeps the item
  open. An item this reconciliation resolved is reopened, and
  re-resolved where a destination remains, when a later manual association
  changes the receipt's destination. A resolution by staff or any other
  actor is never revisited. A receipt that is still unidentified is never
  force-closed.
- An upload whose Case was declared before the upload never becomes
  Unidentified.

**The record.** The [four tabs](#the-two-record-pages) sit under a ribbon
with the U-reference as its heading and "Needs attention" in it. Files
keeps the retained material in the main column and the actions in one
aside card.

- The record shows the U-reference, reason, bounded safe detail, source or
  group, custody and the next permitted actions. It never shows the positive
  rationale for some other category.
- Edit stands in the ribbon. While the viewer edits, Resolve lists Link to
  Case first, with Close with reason set apart at the end; read-only it offers
  Send to AI alone.
- "Original file unavailable" shows only when the original is not stored.
  The Source row in Summary shows only when it differs from Kind.
- A post from a stale page (an act on an item closed meanwhile, for
  example) changes nothing and shows "The action was not applied because the item
  changed or the action is not permitted. Reload and try again." Leave on an
  upload that does not offer it writes nothing and returns to Upload.

## Pre-Case images

Photographs on an Image intake record or an Unidentified item carry the
same stored crop, rotation and tags as Case images. Staff with the casework
right can prepare them on a record awaiting instruction or an open item,
while they are editing it. A save checks the owner's state and edit scope,
and the crop checks the image's version.
When Register images resolves the item, the Vehicle images record owns
preparation, and keeps it when the item is reopened: the reopened item offers
no crop and no tag. A pre-Case tile shows the image as cropped and rotated. The
viewer and Open file still read the original. When the image becomes a Case
document (a Case created from its message, a merge, or a linked message's
photographs filed on its Case) its crop, rotation and tags travel with it. A
Triage Case's page offers no crop and no tag. Tag meanings are
[documents](documents.md)'.
