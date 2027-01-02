# WhatsApp

Collision Engineers' WhatsApp chats and messages, read from WhatsApp Desktop
on one or more office PCs by a small background reader on each, which sends
them to Pegasus. Pegasus keeps them for staff to link to contacts and Cases.
It never sends anything to WhatsApp or changes anything in it, and WhatsApp
never creates a Case.

## In short

- A reader runs on each office PC that has one, beside WhatsApp Desktop
  signed in to Collision Engineers' account. It reads that application's
  local data without changing it and sends messages, receipts and images to
  Pegasus over HTTPS. WhatsApp Desktop's session and settings are left as
  they are.
- Several readers fill each other's gaps and nothing is stored twice: a
  message has one provider id whichever PC sent it, a file is kept once
  under its SHA-256, and a photograph goes to Image Intake once. What one
  PC has not downloaded, another may have.
- Text from every chat is kept. Images and documents are kept only from
  chats whose files are wanted (a chat with a confirmed contact link while
  the setting for linked chats is on, or a chat staff switched on by itself)
  and of messages that stand linked to a Case.
- A phone number may suggest that a chat belongs to a contact; staff confirm
  or dismiss the suggestion.
- The WhatsApp pages and feeds require at least one reader configured
  under `WhatsApp:Readers:<id>:Token` ([configuration](../engineering/configuration.md)).
  Otherwise the endpoints answer 404 and a record that came from WhatsApp
  shows an unavailable conversation.

## What Pegasus keeps

- **The directory**, kept permanently: each chat (a group or a one-to-one
  conversation) with its name, its last activity and its unread counts; each
  group's members with their phone numbers and whether they administer the
  group; and the identities WhatsApp uses for a person with the phone number
  and names they stand for.
- **Messages**, with their text or caption, sender, time, type, delivery
  state, quoted reply, reactions, edits and revocations, the registrations
  the reader found in them, a shared location's words (to 500 characters) and
  coordinates, a poll's or an event's name (to 300 characters), the small JPEG
  of up to 16 KiB WhatsApp keeps in
  an image or video message, and per-recipient receipts for group messages,
  with the recipient's name.
  Each message has one provider id, so a batch sent twice stores once. Pegasus
  records each reader's first and most recent receipt of a message for as long
  as the message is retained; messages kept before this record existed have no
  known reader attribution.
  WhatsApp sends an HD photograph as two messages: the standard copy, then a
  larger HD copy attached to it, a picture message whose parent is that
  picture's own message in the same chat. Pegasus keeps the standard copy
  only. An album is kept as its pictures, each a message of its own; the
  message that stands for the album itself, which carries no words and no
  file, is not kept.
- **Images and documents** from chats whose files are wanted (below) and those
  of messages that stand linked to a Case, held in the intake staging
  container by their SHA-256 until they are filed on a Case or expire.
- **Chat–contact links**, one per chat and contact, each *Suggested*,
  *Confirmed* or *Dismissed*, with its evidence, who decided it and when.
- **Case links**, one per message and Case while the link stands, with who
  made it, why and when, and who unlinked it.
- **Each reader's own report**: keyed by its configured reader id, recording
  the machine name, whether WhatsApp is open, how many keys it loaded and how
  many records it could not decrypt or decode, its last WAL write time, its
  last report and its last accepted batch.
  Its free disk space and whether its store was recreated are recorded with
  the report and change no state; the Automation's status read carries the
  second.

## What the reader sends

Each configured reader presents its own `WhatsApp:Readers:<id>:Token` as a
bearer token to four endpoints under `/api/whatsapp`; a refused token is a
security event, the answer is never a redirect to sign-in, and the surface
allows 120 calls a minute from one address.

- `GET /api/whatsapp/state` and `POST /api/whatsapp/heartbeat` answer with the
  retention days, the chats whose files Pegasus wants and up to 100 single
  files asked for. When both sources have files waiting, up to 50 slots are
  reserved for messages linked to a Case and up to 50 for missing files
  in deferred pending claims; unused slots go to the other source. Recovery
  files are asked for by their frozen hashes, independent of the message's
  current cache flag or Case link. A claim whose file already exists does not
  consume a recovery request. Each reader has its own linked-file and recovery
  scan positions; each answer continues after that reader's last position and
  wraps once. Mixed answers start with a linked file. The bounded recovery
  scan rotates independently of the Worker's deferral order, and a healthy
  frozen member consumes a presence check but no request slot. A heartbeat
  also records the reader's report, once a minute when nothing else is due.
- `POST /api/whatsapp/ingest` takes up to 250 messages and 500 directory
  items, up to 4 MiB: the directory (identities, chats, group members), the
  messages, receipts, and which files that reader's PC has cached. A file
  one reader has reported cached stays so whatever another reader reports. A
  message that already exists is updated, never stored twice, whichever
  reader sent it first; an edit, a reaction, a
  delivery state or a revocation changes the stored message, and a revocation
  or an edit time is never cleared by a later batch. An HD copy or an album's
  own message in a batch is taken without being stored
  ([what Pegasus keeps](#what-pegasus-keeps)); a file sent for one is answered
  as for a message Pegasus does not hold. A timestamped edit takes
  precedence over an unversioned one, and a later edit time takes precedence
  over an earlier one. At the same edit time, each supplied non-null value
  replaces that field while omitted fields stay as stored; an older or
  unversioned snapshot cannot replace content after a timestamped edit. A
  revocation removes message content.
  Reactions and
  registrations a batch leaves out stay as stored, and a list sent empty
  clears them; a small JPEG, a place, a poll's or an event's name or a
  recipient's name a batch leaves out stays as stored. A small JPEG over 16 KiB,
  or not a JPEG, and coordinates that are not both on the globe are left out and
  the message taken. A member Pegasus does not know is ignored, so the reader can
  be updated first. A batch with a missing
  key, a key too long for its column or too many items is refused whole.
- `PUT /api/whatsapp/media/{providerMessageId}` takes one JPEG, PNG, WebP or
  PDF of up to 25 MiB for a message Pegasus holds, from a chat whose files are
  wanted or for a message that stands linked to a Case. A pending frozen claim
  can also be restored when a reader supplies its exact staged hash. Each
  upload must match the SHA-256 the reader names. It is kept once under
  its hash in the intake staging container. A concurrent expiry removes a
  staged file only when no retained message or pending burst member names it
  after the upload is recorded. If the message disappears after the PUT,
  Pegasus checks those same references under the hash lease before removing the
  unreferenced upload. A frozen-file restore does not replace a different
  current file pointer; a current pointer is recorded only when the upload
  matches the current hash, if one is advertised. Retention keeps a skipped
  burst member while its own durable staged or processed receipt still names
  the member token; a skipped member without such a receipt can expire.
  Pegasus records each successful
  reader upload, including repeated PUTs, and the number of bytes received. If
  a local staging file is incomplete, a later upload whose bytes match its
  hash replaces that file.

A chat's files are wanted when a contact link to it is confirmed and the
setting that receives photos from linked chats is on, or when staff switched
that chat on by itself; a chat switched off is never wanted.

A message that stands linked to a Case, by the system or by staff, asks for
its own file whatever its chat: a file of a kind and size Pegasus takes that
a reader's PC has cached, Pegasus does not hold and the sender has not
revoked. Each reader is asked, and the one that has the file sends it. Unlinking the message ends the ask.

Collision Engineers' own numbers (`WhatsApp:OwnNumbers`,
[configuration](../engineering/configuration.md)) make a message theirs
wherever it was sent from.

## Chat links

A chat is linked to a contact (a Principal, Claim Source or Repairer) in one
of three states: *Suggested*, *Confirmed* or *Dismissed*.

- **Suggestions** are made about hourly, by the Worker, for every chat and
  every active contact, from the strongest evidence a chat has:
  1. a phone number of the one-to-one chat, or of a group member, that is
     the contact's telephone number (numbers are compared as digits, with
     `00` removed and a leading `0` read as `44`; a chat or member the
     reader knows only by an `@lid` id uses the number the reader mapped it
     to);
  2. at least two group members a contact's confirmed chat also has;
  3. a direct chat's verified business name (when its normalised name key,
     at least three characters, uniquely matches one active contact and does
     not disagree with a phone or chat-name match; group chats do not use
     member verified business names) or a chat named as the contact, compared
     by the name key ([contacts and access](contacts-and-access.md)) with
     "Collision Engineers" also left out; for `<Person> (<contact name>)` the
     part in brackets is tried first, then the whole name. A name two
     contacts share suggests neither, and a name key shorter than three
     characters is never compared.

  A chat–contact pair loaded from the audit of the old system is a
  suggestion like any other, with the evidence `audit` and a summary of what
  the audit found (`contact_details`, `mail`, `messages` or `name_only`); it
  is offered in the order phone, `contact_details` and `mail` first, `messages`
  next, then `name_only` with a name, and a pair that has a link in any state
  is never suggested again. A chat may also carry a category, exactly
  one of `Business`, `CE internal` or `Private`, or none: the audit gave the
  first ones, and staff set a chat's own.

  Collision Engineers' own numbers are no evidence. A contact is not
  suggested for a chat already confirmed to another contact of its type. A
  suggestion never makes or changes a contact, and a suggestion alone makes
  no chat's files wanted. At most 500 suggestions are recorded an hour.
- **Confirm, Dismiss and Unlink** are for every member of staff, and not for
  the Automation Actor. Confirm makes
  a suggested, dismissed or new link confirmed; a chat may be confirmed to
  one contact of each type at most, and a link to an inactive contact is
  refused. Dismiss turns a suggestion down.
  Unlink ends a confirmed link; it becomes dismissed. A dismissed pair is
  never suggested again; a member of staff can confirm it later. Each
  decision names who made it and when, goes to history, and is safe to send
  twice with the same operation key. A decision made from an out-of-date
  view is refused.
- Each decision is made from the chat on the WhatsApp page or from the
  contact's own page (below); both are the same decision.
- A **note** on a link says how the chat relates to the contact, for example
  that it is the person at the firm. Up to 300 characters; sent blank, it
  clears.

## Case links

A message is linked to a Case, one link per message and Case while it
stands, by the system or by staff. A link records who made it, why and when,
and who ended it and why; ending one keeps the row, so the message is kept
past retention with it and the system never links it again.

- **A link after Image Intake.** The [burst rule](image-intake.md#whatsapp-bursts)
  applies whenever the links are made. If every message in the original
  set, apart from revoked messages, has a standing link made by staff or
  Automation and exactly one
  Case is common to them all, the Worker takes the open Vehicle images
  record or Unidentified item to that Case. It checks each minute, so
  linking the messages can finish before the pictures arrive. Unlinking
  a message afterwards leaves the Case's files alone.
- A choice at settlement or afterwards counts staff links and Automation
  links. A system link does not file a burst, whatever the message's own quoted
  reply, reference or registration supports: the burst is identified by
  its typed registration or its plates (see
  [image-intake](image-intake.md#whatsapp-bursts)). A merge's links for
  photographs or nearby chat do not count. Links made
  before this release because another message shared the album or came
  from the same sender within 75 seconds still stand until staff end or
  confirm them. An old link based solely on that neighbour
  (`burst_or_album_sibling`) cannot make a late choice. Linking that
  message or a nearby chat message from a merge to the same Case by hand
  confirms the standing link. It records who chose it, when and why,
  adds the usual History entry and counts as already linked.
- **At a Vehicle images merge** the Case takes the correspondence the
  record shows: the record's own photographs and the text, video, voice
  notes, files and other messages that are not pictures sent near them.
  In the merge transaction Pegasus links the photographs' own messages and
  the retained conversation in that chat within 15 minutes before or after
  each of the record's photographs, both ends included. Overlapping
  stretches join into one; photographs sent far apart take the chat near
  each and nothing in the time between them. The record's members set the
  times, including those whose receipt is ready before the reader has
  marked the message. **Another picture is never linked by a merge**, even
  inside a stretch: an image, whether sent as a photograph or as a file of
  any image media type, reaches a Case only through its own set, its own evidence or staff.
  A sticker is not a picture. A neighbour never extends a stretch. A
  pending or failed merge supplies no link. A picture
  [split off](image-intake.md#image-intake-records) to another record belongs
  to that record: its message follows that record's Case, never the Case of
  the set it was sent in, and its links do not choose a Case for that set.
- These are ordinary standing links by `whatsapp-association`, with reason
  `image_on_case` for the photographs' messages and `image_correspondence`
  for the others. Even **No Case needed** or **Pre-Pegasus** keeps its mark
  and gets the link. A revoked message takes no new link. A link already
  made stands, even if it is to another Case. In that case the record
  still shows the message and its Case link, and the destination Case's
  linked feed omits it. Staff can Unlink as usual. An ended link prevents
  any further automatic link.
- **Late messages and earlier merges.** Every minute the same association
  sweep looks for retained, unrevoked messages with no Case link in any
  state. It takes up to 50 newest retained since three minutes before the
  last run (the newest 50 on restart), then up to 50 oldest first from
  where it stopped, starting again after the last page. A message that is
  not a picture, sent inside a stretch, qualifies even when retained later;
  a picture that arrives later is not linked. This also links the
  still-retained correspondence of records merged before this rule
  applied. Only a completed merge can give a marked message an automatic
  link. Expired text is gone.
- A completed merge takes precedence over text and quoted replies.
  A photograph follows its own merge. Where the surrounding
  message has no link and two completed merges would put it on different
  Cases, staff decide. A direct receipt link from Unidentified does
  not complete a Vehicle images merge or link its surrounding chat.
- **Other automatic links** require an undecided message with evidence
  of its own. Pegasus looks for Cases (including Triage) linked
  to the message it quotes, named by a Case or claim reference in its text,
  or matching its one typed vehicle registration. Sharing an album or
  arriving close together from the same sender never supplies a Case.
  A reference shaped like a plate does not count as a registration. A
  registration staff cleared matches nothing. The sets that offer a Case
  must have exactly one Case in common. The chat's contact never breaks
  a tie.
- **A plate read is evidence, not a signal.** A raw photographic plate read
  supplies evidence to staff and the classifier, as a term to search Cases
  with; the automatic association does not link a message from that read
  alone. The classifier's own limits on it are under
  [Classifier](#classifier).
- **Staff** link up to 100 messages to one Case in one request, or end one
  message's link to a Case. A message
  already on the Case is left as it is unless staff are confirming a nearby
  chat link or an old neighbour link as above. Repeating a request after
  staff have unlinked a message leaves it unlinked. A request that links
  or confirms messages leaves one entry in the Case's history.
- A revoked message cannot be newly linked to a Case or marked by staff or
  Automation. A standing link made before revocation can still be unlinked.
  If a Link or Mark selection includes deleted messages, the other messages
  are processed and the notice reports **Left unchanged: 1 message deleted.**
  (or **Left unchanged: {n} messages deleted.**). For example, Link reports
  **Linked to QDOS26214. Left unchanged: 1 message deleted.** Mark reports
  **Marked 2 messages as No Case needed. Left unchanged: 1 message deleted.**
  Mark combines other skipped messages in one clause, for example
  **Marked 2 messages as No Case needed.
  Left unchanged: 1 stands linked to a Case, 1 message deleted.** A selection
  consisting only of deleted messages receives the existing action-not-applied
  notice. On the Case, a skipped deleted message has no ready file to file.
- **Marking** a message that is undecided and stands linked to no Case as
  `NoCaseNeeded` (chatter that belongs to no Case) or `PrePegasusCase` (a job
  dealt with before Pegasus held Cases) records who decided and when, with
  one history entry for each message marked, and takes it out of the count of
  messages that need a Case. Up to 100 are marked at once, either through the
  Automation or by casework staff on `/WhatsApp` via the bulk selection bar's
  **No Case needed** and **Pre-Pegasus** buttons (one click, no Case edit
  lease). Mark leaves a message with a decision or a standing Case link
  alone. Marked messages show a grey triage pill
  (**No Case needed** or **Pre-Pegasus**) in the thread, mixed selections
  report what was marked and left unchanged, re-marking an already-marked
  message reports nothing changed, and marking changes how long a message is
  kept not at all.
- The reasons a link records are the signals that agreed, such as
  `quoted_reply` or `vehicle_registration`, or the staff member's reason, or
  `staff`.
- **Acting only on what was read** (`eligibleOnly`, with the version each
  message read at) is for an Automation caller that links or marks only what
  it has read and left undecided. Inside the write, holding the message as a
  mark, a link and the rule's own link each hold it in turn, a message is
  linked or marked only while it is still undecided, not revoked, without a
  Case link in any state, in a chat the chat list shows by default, and at the
  version read; of a type a Case can be about; a photograph only once its
  intake is finished, as the undecided listing reads that; for a link, into
  a Case that is open: one with a workflow, at a known
  stage and not ended (cancelled, rejected, created in error or its source
  e-mail unlinked) — a Triage Case, which has no workflow, is not; and not
  while the automatic association's own signals, read at the write, name
  another Case for a link or any Case for a mark. A link on a neighbouring
  message cannot block either action just because the messages share an
  album or arrived close together. The age of the listing alone cannot
  settle this check. A link to the Case the rule names proceeds, since
  it is the rule's own effect. Every other message is left
  and reported:
  `decided`, `stands_linked`, `was_unlinked`, `revoked`, `changed`,
  `hidden_chat`, `rule_points_elsewhere`, `burst_pending` or
  `ineligible_type`. Such a link asks for no follow-on. Once the batch
  links a message, an identical retry makes no further links. It reports
  standing and ended links as they stand now and the original reason for
  skipping a message that still has no link. Ordinary automatic
  matching checks for a mark again under the message lock. Only a completed
  Vehicle images merge supplies an automatic link regardless of the mark.

## Classifier

The WhatsApp classifier reviews undecided messages left unsettled by the
automatic association (through the `eligibleOnly` reads and writes above),
linking a message to one open Case, marking it `NoCaseNeeded` or
`PrePegasusCase`, or leaving it undecided for staff. Its own Automation client
is limited by the server to its reads, run record and guarded link and mark
([automation](automation.md#the-automation-actor)).

Its instructions are one skill file,
[`skill/whatsapp-classifier/SKILL.md`](../../src/pegasus-whatsapp-classifier-agent/skill/whatsapp-classifier/SKILL.md).
The build copies it beside the compiled code, and the agent reads it when it
starts and sends the whole text as its system prompt. A missing or empty file
fails the build, and fails the start.

The production classifier Function App starts a WhatsApp sweep at seven
minutes past each hour, taking up to ten eligible windows. The mail timer and
its Administrator requests run separately. Both timers use the same dry-run
setting. A dry run records the proposals and leaves the messages and the
next write sweep’s progress alone.

Administration › Mail classifier shows the runs of both classifiers. If
recording the start or finish fails, the agent logs the failure and carries
on. A failed WhatsApp sweep also fails its Functions invocation, including
when Pegasus is unavailable. The WhatsApp timer can be stopped on its own
without affecting mail through `PEGASUS_WHATSAPP_CLASSIFIER_DISABLED`
([runbook](../runbook.md#release-deployment-inputs)).

- **Order.** Each sweep takes the newest waiting messages first, up to its
  ten-window limit, and then carries on through the backlog from its saved
  place. Every attempted window (decided, left for staff or failed on read)
  counts toward the ten. If the ten-window batch fills from the newest
  messages, the saved place in the backlog stays where it was.
- **Undecided windows.** When a sweep ends without a verdict for a window (for
  example on its turn or cost limit, or an error result that does not throw),
  the saved place does not move past it, so the next sweep offers it again
  without waiting for a whole walk. A window counts a failed try when a
  completed sweep leaves it undecided, or when an early-ended sweep opened it
  (returned its messages) without giving it a verdict; a window the model
  never opened in an early-ended sweep counts nothing. After three tries a
  window is set aside until it changes, and the saved place moves past it.
- **Time limit.** A sweep has 12 minutes from its start, reading included.
  After six it takes no further windows and decides the ones it has; the next
  sweep goes on from the first window not taken. A sweep with under a minute
  left before the model is called, or that reached no eligible window in its
  six minutes, ends as failed.
- **A request refused for rate.** A sweep reads more than the Automation's
  requests a minute allow. A request refused with 429 is sent again after the
  wait the refusal names, at most three times and never more than a minute
  each; the refusal came before any tool ran, so no link or mark is repeated.
  The mail classifier shares that allowance and does the same.
- **A chat or PDF that could not be read.** A chat's details that arrive
  unreadable, a PDF Pegasus answers it cannot read for text, or a PDF whose
  file Pegasus answers it does not hold leaves the message for staff. Any
  other failed window read — during collecting or when the model re-reads a
  window — is tried again on a later sweep; it counts a failed try against its
  message only when Pegasus answered afterwards in the same sweep (a later
  window read succeeded, or, at the end of collecting when none did, one more
  window read — of a window already read in the sweep, or the next waiting
  one — succeeded). An outage, including one that starts mid-sweep or after
  collecting, counts nothing. After three tries the message is set aside until
  it changes and the saved place moves past it.
- **Conflicting Case evidence in a PDF file name.** When a PDF attachment's
  file name names one Case's reference and a vehicle registration that belongs
  to a different Case, the two signals disagree and the classifier leaves the
  message undecided for staff rather than linking by either signal or marking
  it.
- **Mixed-vehicle photo burst.** When usable plate reads across a photo burst
  match two or more different Cases, the classifier leaves the entire burst
  undecided for staff rather than linking individual photos whose own plate
  read matches one Case. The classifier never links a picture; pictures reach
  a Case through their own set (typed registration or plates) or through staff.
- **Bare acknowledgement between different Cases.** A bare "Thanks" (carrying
  no vehicle, Case, or job detail) sitting between messages about two different
  Cases is marked `NoCaseNeeded`, since an acknowledgement needs no Case
  whichever Case it follows.
- **Short reply after a request about one Case.** A short reply right after a
  request or messages about a single Case (such as "I will, thanks mate!"
  shortly after a Case request, or a brief "Thank you" after one Case's images,
  without its own explicit Case reference or registration) is left undecided
  for staff. The automatic association cannot link it by proximity.
  The classifier leaves it unlinked and does not mark it `NoCaseNeeded`.

## Files into Image Intake

Ticking **Automatic image intake** or switching a chat on under
**Manage › File collection** can bring in eligible pictures sent before
the change. Pegasus looks back
through messages it still holds. For unlinked messages that can reach
back up to 14 days, depending on [retention](#retention). Linked messages
can be older. The reader still needs the file if Pegasus has yet to
receive it.

If the [Case already holds the picture](documents.md#images-already-on-the-case),
Pegasus leaves it out silently. This applies to automatic intake, a burst
that reaches a Case through Vehicle images, **File to Case** and **File
ready media to Case**. No duplicate notice, History line or override is
shown. Other files and the message's Case link are unaffected.

Before a set is claimed at all, automatic intake also skips a set every
picture of which Pegasus already holds, on any Case (a
confirmed copy or a pending one with its content kept; a picture staff took off
the Case included) or among the photographs a Vehicle images record still
awaiting instruction shows ([image-intake](image-intake.md#whatsapp-bursts)): no
plate is read and no Vehicle images record, Box folder or Unidentified item is
created. A set with one picture not held goes through whole. Staff can still
send such pictures by hand with **Send to Vehicle images**.

Where a reader has sent the files of a chat whose files are wanted, its
received JPEG and PNG images go to Image Intake as bursts, described in
[image-intake](image-intake.md#whatsapp-bursts), with channel *WhatsApp*.
When a burst has no declared Case, a standing link made by staff or Automation
on any message in the chat can confirm an unsure read of a photograph's largest plate. The read
must match just one distinct confirmed registration among the linked
Cases. This identifies the vehicle without choosing a Case for
filing or creating a message link.
A set has no limit on its number of pictures. With no typed registration or
declared Case, plates may cut it between albums or individual pictures;
the plate cut never splits an album. A later album that has plate reads, all of
them unaccepted, starts a set of its own when the open set has one accepted
registration and none of the album's reads matches it; when one of them
matches, the album stays with the open set, however near in time another vehicle
is. An open set without an accepted registration takes a later album with
unaccepted reads. An album with no plate read is counted with the nearest
accepted plate in time, the earlier of two exactly as near: it joins the open
set when that is the open set's vehicle and otherwise starts a new set. A set
that an unsure album started counts as the vehicle of the set it was cut from,
so a later album with no plate read joins it unless another accepted vehicle is
nearer in time. A later
picture or album with an accepted read matching the earlier set rejoins it
across the separated unsure album, before any other accepted vehicle; the
unsure album stays separate. A loose picture without an accepted read follows
the nearest accepted read, with a tie going to the earlier one. The 75-second gap
is measured at initial grouping from the last picture in the sender's open
burst, including the unsure album's last picture. The existing cut for accepted
registrations and the 75-second rule for loose pictures stay.
The size of one submission
(200 MB with its multipart overhead) can also cut a set, in picture order, into
several, each filed under the same typed registration or Case
([image-intake](image-intake.md#whatsapp-bursts)).
A send for the file wait is one sender's pictures in a chat with no pause over
two minutes, with an album kept together; filing sets stay as described above.
Pictures with the same timestamp use the last reported reader row id as a
stable tie-break, missing ids last, then message id. A row id is not a
cross-reader picture order.
A cached but unstaged file holds only its own filing set for up to an hour
from the later of its message time and the first file arrival in its send; every
unstaged file waits at least five minutes from retention. The send-wide 90-second
quiet wait starts at the later of the send's last message and newest file arrival.
Without a recorded arrival in its send, the existing message-time wait applies.
A missing file is left out after its wait, and a later arrival settles as a burst
of its own. A
message sent by Collision Engineers is never filed. Each settled burst's
ordered messages, submission token and declared Case are claimed durably before
submission, so a retry after a crash or concurrent passes replay the original
burst without filing a message twice, any earlier or later message arriving
outside a claimed burst settles as a burst of its own, a pending claim whose
staged file is temporarily unavailable waits without blocking unrelated bursts
or unlinking already-published receipts; a cached reader is asked for a missing
claimed file again by its frozen hash, and the matching upload restores the
same staged key so that the original claim can resume. After an hour from the
claim, a set with no received pictures releases missing pictures for later
selection and files the pictures Pegasus holds, including when its submission
group is empty. Once a picture has been received, the set is never shortened. Claimed messages and
their pending staged files are held back from retention purge until settled. A
claim skipped after a member's staged or processed receipt was recorded keeps
that member's token and message until the receipt can be linked; skipped
members without a receipt remain eligible for retention. Documents from a chat
are kept and never filed by themselves: a member of staff files one, or the
Automation does as a follow-on of its link
([Work from a message](#work-from-a-message)). A video's or voice note's file
is never taken: its message is kept without it.

**Send to Vehicle images.** For the pictures of a chat that no automatic route
brought in (the chat's files are not wanted, Automatic image intake is off, or
a link was ended), casework staff select them on `/WhatsApp` and use the bulk
bar's **Send to Vehicle images**. It works whether or not the chat's files are
wanted. The selected received JPEG and PNG pictures, up to 100 messages at a
click, are claimed in time order as one set, the same durable claim a settled
burst has with no declared Case, and the Worker's minute step files it as channel
*WhatsApp* with the chat's Image Source. It follows staff-upload identification
([image-intake](image-intake.md#whatsapp-bursts)): a Case linked in the chat
cannot confirm an unsure plate. One registration read from
the pictures makes a Vehicle images record, none or conflicting readings make
one Unidentified item whose registration staff set as they do for any upload.
The set is not cut by a number of pictures: "a set is anything. defining it
with a number is going to cause issues?" (operator, 15 December 2026). Only
the files' sizes can cut it, where together they would pass what one
submission may hold, and the notice then says how many sets. A picture whose file Pegasus does not yet hold is asked of
the reader by its hash, as a claimed burst's missing file is, when the office PC
has it cached; one the office PC does not hold is left unchanged. Left
unchanged, with the notice's **Left unchanged:** clause: a message sent by
Collision Engineers, one that is not a JPEG or PNG picture, a deleted one, one
already in Vehicle images (its message holds a burst key or an Image Intake
receipt, so a second click or a retry never files a picture twice; a picture
the automatic route left alone because Pegasus already holds it is not one of
these), one that
stands linked to a Case (**File to Case** is its route) and a file not on the
office PC. A link that was ended does not block a picture. An eligible picture
marked **No Case needed** or **Pre-Pegasus** is sent and keeps its mark. Each
message sent has one history entry naming the member of staff who sent it and when, as a mark has;
the Intake log's reason is the burst's own, so it does not name them.

## Reading

What a page shows of the retained messages is read, never changed, by Staff
and the Automation actor.

- On the WhatsApp page and in the Case's WhatsApp tab a picture held
  in Vehicle images or Unidentified shows its record's reference as a
  link. A closed Vehicle images record keeps the link. A file left out
  of that record because it could not be read links to its own Unidentified
  item when it has one. Once the pictures go to a Case, the Case link and
  **Filed in Images** show where they are.
- A **Case's** WhatsApp messages are the ones that stand linked to it, newest
  first, each with the Cases it stands linked to; the count is the number of
  messages that stand linked. For one of the Case's contacts, everything said
  in the chats confirmed to that contact can be read too, linked to the Case
  or not. The Automation message list can narrow these and a chat's messages
  to inbound or outbound, to messages the reader reports unread in the chat,
  and to messages sent before an exclusive time; a configured own-number sender
  is outbound. Its standalone undecided queue keeps its own eligibility rules.
- The **chat list** is the chats by latest activity, with each chat's message
  count, how many of its messages need a Case (not revoked, undecided and no
  Case link in any state), its latest message and its suggested and confirmed
  contacts. It can be limited to groups, to direct chats, to chats with unread
  messages or marked unread, to chats with a suggested contact or to chats with
  messages that need a Case; to chats with a confirmed Principal, Claim Source
  or Repairer contact, with a suggested contact and no confirmed one, or with
  none; and to a category; and searched by chat name, by the words of a
  message, a
  caption or a file name, by a registration recorded on a message (read without
  spaces or hyphens), by the name of a suggested or confirmed contact, or, with
  a text of digits, by any part of a phone number of the chat or of a group member (a
  leading `00`, `0` or `44` is ignored). It also says how many chats match in all. Unless a
  category is asked for, Private and CE internal chats
  are left out and chats with no category are kept; asking for a category
  lists the chats of that category, those two included; asking for *All*
  lists every chat.
- The **Suggested links** listing on `/WhatsApp` reads one row per suggested
  chat–contact link across the filtered chats (including chats already
  confirmed to another contact type, so a chat with two suggestions appears
  twice), ordered strongest evidence first — phone, shared group members,
  verified business name or chat name, then audit evidence
  (`contact_details`/`mail`, `messages`, `name_only`/other) — with
  deterministic paging and the total count of matching suggested links, while
  the Automation's `SuggestedLinks` scope keeps its chat-list shape and
  latest-activity order.
- A **thread** is a chat's header (its members and contacts) and its messages
  newest first, with the receivers of what Collision Engineers sent.
- A **window** is one message and up to 20 messages before and after it in
  its chat, oldest first; it alone also carries, per message, the plate reads
  of its photographs as the Image Intake record kept them (the registration
  read, its confidence, the reader's outcome and whether staff confirmed or
  dismissed it). A plate read names no Case: it is a term to search Cases with.
- The **details of a page** on a Case are the receipts of the page's outbound
  messages and each page chat's confirmed contacts: two reads, whatever the
  page holds, and none for an empty page.
- A Case's **contacts** are those of its Principal's organisation and the Claim
  Source and Repairer the Case names that have a confirmed chat, each with its
  name and role. They are the contacts whose feeds the Case can read; a Case
  with none says so.
- A contact's feed can be narrowed to messages since a date, to messages whose
  words or registrations hold a text, to messages that name a registration
  (read without spaces or hyphens and without regard to case, in the words of
  the message or in what it quoted; it applies with the text, not instead of
  it), and to messages not linked to a given Case. A message also says
  whether its link to a Case asks for its file, whether it carries a small JPEG
  that can be opened, the Cases it stands linked to (with what was filed or
  recorded from it), the links to Cases staff ended, and whether its chat has a
  confirmed contact and a file setting of its own. A message also says whether
  it is undecided or marked as needing no Case or as a pre-Pegasus job, and
  its version, which moves on every edit, reaction, revocation and file
  arrival: a link or mark asked to act only on what the caller read expects it.
- The **undecided messages nothing is still settling for**, across every chat
  the list shows, are read with `undecidedOnly` on the message list, alone:
  not revoked, undecided and with no Case link in any state, newest first and
  paged as the list is; only those of a type a Case can be about (not album
  containers, call logs, protocol, system and notification types, or an
  unknown type); only those retained for longer than a burst waits for a file
  (one hour) and the rule's three-minute look-back together, so no burst among
  them is still settling; and, for a photograph, only once its burst was set
  aside as unfileable or as [already held](#files-into-image-intake), or its
  intake is finished: no Image Intake record of its
  receipt, or of a submission group it belongs to, awaits a Case, no
  Unidentified item of either is open, and every intake work item of its
  staged receipt and of its groups' members' completed or failed for good (a
  work item still retrying holds it, whatever its age). This does not say the
  automatic association has linked what it can: a caller acting after the rule
  asks the rule again when it writes (below). It is the listing such a caller
  works from.
- The messages **Pegasus kept in a window**, across every chat the list shows,
  are read with `retainedAfterUtc` (exclusive) on the message list, alone or with
  `retainedUntilUtc` (inclusive): those of a type a Case can be about, newest
  first by sent time and paged as the list is. A message a reader delivers late
  is among those of the time it was kept, which a
  [rundown](automation.md#rundowns) reads by. Every message says when Pegasus
  kept it.
- A page is at most 100 messages, 50 unless asked; the next page is asked for
  by the last message's time and id. A search reads at most 100 characters.
- A message's **file**, or the small JPEG it carries, can be opened when Pegasus
  keeps it and the message is not revoked; any other message has nothing to
  open.

The Automation reads and works these messages through twelve tools under its
own `automation.whatsapp` scope ([automation](automation.md#whatsapp)); none
sends a message, and a file reaches the Automation as native content through
the download tool only: Pegasus offers no URL for a WhatsApp file's original
bytes.

`pegasus_whatsapp_reader_comparison` compares one to three distinct `readerIds`
over a `fromUtc` inclusive to `untilUtc` exclusive window. It returns each
reader's message and media counts seen only by that reader or shared, mean
first-receipt lag for each, and retained media PUT count and bytes including
retries.

An Administrator can set, for one chat, whether its files are received into
Image Intake (on, off, or following the standing setting), from the version
they read; the setting leaves a history entry and is safe to send twice with
the same operation key. Collection settings are an Administrator's: a chat's
own under **Manage › File collection** on the WhatsApp page, and the standing
setting, **Automatic image intake**, under Administration › Configuration
([Retention](#retention)).

Any member of staff can set a chat's category (Business, CE internal or
Private) under **Manage › Category** on the WhatsApp page, from the version
they read, and the Automation sets it through
`pegasus_whatsapp_chat_set_category`. The change leaves a history entry and is
safe to send twice with the same operation key; a chat that already has the
category is left as it is. From then on a Private or CE internal chat is left
out of the chat lists, the landing page, a contact's **Link a chat** and the
messages waiting for a decision. Its messages already linked to a Case stay
linked, and the chat still opens from a link to it or under its own category.

## Work from a message

Staff work from a message that stands linked to a Case, and its link keeps
what they made. When Automation links a message to file it or record a
chase, Pegasus checks the Case version and edit lease before recording the
link. If the filing or chase fails after that, the same request can complete
it under a lease at the current Case version.

- **File to Case**: the file Pegasus holds for the message (not revoked) is
  added to the Case as an image or as a document, through the Case's own way
  of adding a document, under the Case's edit lease. An image is filed with the
  Case's images; a document with its other documents. The file keeps the name
  WhatsApp gave it, or one made from when the message was sent. A picture
  [already held](#files-into-image-intake) creates no new Case file.
  A kept picture also shows **Filed in Images** when the Case owns the
  same stored bytes through another filing, including a Vehicle images
  merge. The Case tab checks that Case. The WhatsApp page checks each
  linked Case for the filing dialogue. A selection leaves those pictures
  out silently. A folder move alone or a failed version does not count.
  A removed picture still shows as filed and is not offered again.
  Staff can [override on Upload](intake.md#duplicate-pictures-on-upload)
  to bring it back.
  The badge also covers pictures already on the Case before this check
  began. Pegasus reads those files without changing them.
  When a file is added, its identity is kept on the link, so a message is
  filed once and asking again adds nothing. On a Case with no Box folder
  yet, the file is recorded on the Case
  (Case Files shows it as Storing) and files itself once the folder exists;
  the notice and the message's badge say filed all the same. Only a JPEG or PNG can be filed as an image; any other file (a PDF,
  a WebP picture) is filed as a document. A file name the Case's document store
  would refuse (over 255 characters, a path, a control character) is replaced
  by the generated one. On `/WhatsApp`, casework staff can file either a
  single linked message carrying ready media (via its inline **File to Case**
  button) or a multi-message selection (via the bulk bar's **File to Case**
  button and modal, targeting only Cases the selected messages stand linked
  to). Because `/WhatsApp` holds no open Case edit session, Pegasus briefly
  claims the target Case's edit lease for each file and releases it
  immediately; closed, Held, and Triage Cases refuse, colleague-held
  edit leases refuse cleanly naming the editor with **Retry**, unheld or
  refused files are listed in a warning notice, and if the edit lease is lost
  mid-batch earlier filings stand and **Retry** files only the remaining
  files without duplicating.
- **File ready media to Case** with **Link to Case** in **All from contact**:
  an unticked choice beside **Link to Case** on every standard
  Case. While an open, non-Held Case is being edited under its edit lease, the
  choice can be ticked, and a line beside it counts ready files on the
  selection (**Files ready to file on 1 of 1 selected message.** when one
  message is selected, **Files ready to file on {ready} of {selected} selected
  messages.** otherwise, or **No selected message has a file ready to file.**
  when none is ready or none is selected). Ticked, linking the ticked messages
  also files
  each one's held file once, as **File to Case** files it, under the same edit
  lease (because a member of staff's write ends that lease, it is claimed again
  between files, as the holder's next write would claim it; if the Case becomes
  closed or Held before the next file, earlier filings stand and the
  rest are not tried). Already-filed messages are left as they are. The outcome
  notice reads **Linked {n} message(s) to this Case.** followed by **{n}
  file(s) filed to Images** and/or **{n} file(s) filed to Documents.** when
  files were filed; when any selected file could not be filed (waiting for
  upload, not on office PC, video, audio, not collected, or a filing refusal),
  a warning notice adds **{n} file(s) was/were not filed: {name} ({reason}).**
  using each file's existing media state word or the existing **File to Case**
  refusal text (text-only and revoked messages are not listed); when ticked
  with no ready or unfiled files, the notice adds **No selected message had a
  file ready to file.**. Without an edit session, or on a closed or Held Case
  (even while holding an edit lease), the choice stays visible and cannot be
  ticked, with **Start editing the Case to file media** beside it, while **Link
  to Case** still works. If the edit session ended before submit or mid-batch,
  the messages are still linked, any files already filed are reported (untried
  files are not listed), and **Start editing the Case to perform this action.**
  shows. A Triage Case shows no choice, and the choice is not offered on
  `/WhatsApp`.
- **Chase** and **Query**: a chase recorded, or a query opened, from the
  message goes through the Case's own chase and query with the channel
  WhatsApp, and is kept on the link. A message's link keeps one of each. A
  chase is kept on the link in the same write as the chase itself: a link
  that ended before the write, or one that already keeps a chase, refuses the
  chase and nothing is recorded.
  Both are staff actions on a linked message: no wording in a chat records
  a chase, opens a query, notifies an Engineer or moves a Case's chase
  schedule. On `/WhatsApp`, eligible linked outbound messages offer an inline
  **Record chase** button when the Case is *Not ready* with scheduled due
  work, opening a modal (`Case`, `Recipient` prefilled with the chat name,
  `Outcome`, `Content`) that briefly claims and releases the Case's edit lease
  and refuses cleanly if the Case is not *Not ready*
  (*A manual chase can be recorded only while a case is Not ready.*), if a
  colleague is editing it, or if already recorded; eligible linked inbound
  messages offer an inline **Open query** button opening a modal (`Case`,
  required `Category`, optional `Details`) that needs no edit lease and
  refuses cleanly if the report is not sent (*A query can be opened only once
  the report is sent.*) or if already recorded. The Case page's Files ›
  WhatsApp feed asks for the same required `Category` and optional `Details`
  when opening a query from a linked inbound message. Both act on linked
  messages only and offer a Case selector when a message stands linked to more
  than one Case. The shared commands on both the viewer and Case tab require
  an outbound message for a chase and an inbound message for a query; the
  office account and configured own numbers count as outbound. A query opened
  from a WhatsApp message links back to `/WhatsApp` at that message from the
  Case's Queries section.
- **Receipts raise no work.** Work Centre has no item for a WhatsApp chase
  that was delivered and not read, or read and not answered, and Management
  Reports has no WhatsApp responsiveness figures: both wait until staff have
  recorded WhatsApp chases for a while. When they are built, a group
  message's reply clock starts when it is sent, and any reply from outside
  Collision Engineers clears it.

## Retention

- A message with no Case link, and the file staged for it, are kept for the
  number of days set under Administration › Configuration, 1 to 14, 14
  unless changed, and then deleted. A message whose link staff ended still
  has a link row and is kept. The check runs about hourly and deletes
  at most 500 messages at a time, with the staged files no remaining message
  names. The same check deletes, whatever its age, an HD copy or an album's
  own message that Pegasus still holds: one stored before its standard copy
  arrived, or before Pegasus stopped keeping them.
- A message that has a Case link in any state, a message an Image Intake
  item was made from, the files filed from them, and everything in the
  directory are kept permanently. A merge link protects surrounding chat
  in just the same way, even after Unlink. Appearing on a record before
  merge gives a neighbouring message no extension.
- **Automatic image intake** is the standing setting for chats linked to a
  contact, on by default, a tick box in the WhatsApp panel of
  Administration › Configuration that saves with the retention days and
  leaves a history entry. While it is on, the files of a chat with a
  confirmed contact link are collected and its received photographs go to
  Image Intake, including [eligible earlier pictures](#files-into-image-intake).
  While it is off, text from every chat is still kept, and
  those chats' files are neither asked for nor taken and nothing of theirs
  goes to Image Intake. A chat's own setting, when it has one, wins either
  way, and a message that stands linked to a Case asks for its own file
  whatever the setting. Production starts with it off
  ([runbook](../runbook.md#whatsapp-reader)).

## Parties from a chat

About every minute the system fills a Case's empty Claim Source or Repairer
from the contact of the chats its messages stand linked from.

- A chat's contact fills a Case when a message of that chat stands linked to
  it (including the links made at merge or by the sweep), the chat's link
  to a Claim Source or Repairer is
  confirmed and that contact is active. A Principal's chat fills nothing. A
  Claim Source must also be linked to the Case's Principal, checked as the
  candidates are counted and again as the fill is written, so one linked and
  one unlinked contact is no tie; a Repairer needs no such link.
- Only an empty party is filled. Where the Case already holds a Claim Source
  or Repairer, or only its name, or staff emptied the box, nothing is written.
  Two different eligible contacts of one type leave that party empty for
  staff. This count includes a firm named by a merged
  [standing photo link](photo-capture.md#case-fields). An existing phone
  number, e-mail or address, or one staff cleared, also stays as it is.
- None of this happens without a link: a chat's confirmed contact fills no
  party of a Case that none of its messages stands linked to, and it never
  breaks a tie between two Cases a message could belong to.
- The fill writes the contact's record, version and name (and, for a Claim
  Source, its telephone and e-mail; for a Repairer, its address, as linking a
  Repairer by hand does, so Repairer location is one of the Case's Inspect at
  options) as facts whose source is *WhatsApp chat
  contact*, advances the Case once for each party filled and leaves a history
  entry, `whatsapp_party_filled`, for each. Whoever is editing keeps their session, and a Save
  prepared before the fill keeps it. A Case that ended without a
  report (cancelled, rejected, created in error or its source e-mail
  unlinked), or a Triage Case, takes none.

## Where it appears

- **Correspondence on a record.** Vehicle images and Unidentified show
  the [burst and surrounding chat](#case-links) with the Case's pictures,
  replies, reactions and receipts. Opening the tab loads the latest page,
  then earlier messages as on the Case. With no reader configured or no
  surviving first message to identify the chat, the record shows a failed
  read and omits the unknown count. The record offers no Case actions.
  On the Case the links count
  under **Files › WhatsApp** and the usual File to Case, Record chase,
  Open query and Unlink rules apply. Linking a message alone puts no
  picture in Images.
- **Vehicle images and Unidentified records.** A Vehicle images record made
  from a chat, and an Unidentified item made from one, show their **Image
  Source** (the chat's confirmed contacts by type, who sent and the chat, or
  *No confirmed contact*) and a **Suggested Principal** (the active Principals
  behind those contacts), read from the chat's messages and never stored, so
  linking the chat again later changes what an old record shows. On an
  Unidentified item, the record also shows any UK registrations named in chat
  messages within fifteen minutes before or after any of the burst's
  photographs, and the messages naming them, to
  offer a plate-first prefill for **Register images**: a prefill only, since
  a registration named in neighbouring messages never links a message by
  itself, and staff confirm it. (A registration the sender typed for an
  automatic burst does identify the burst's vehicle: see
  [image-intake](image-intake.md#whatsapp-bursts).) The table follows the
  page of messages on screen. Without script it lists all the messages
  naming a registration within the same interval. The intake tools the
  Automation reads carry the same only for a client that also holds the
  WhatsApp scope. When a Vehicle images record made from a chat completes a
  merge into a Case, its confirmed Repairer or Claim Source contact's address
  is also offered under the Case's **Inspect at** with a one-line notice when
  it differs from the Case's recorded physical address
  ([case-workspace](case-workspace.md#inspection-details)). The record's own
  rules are [image-intake](image-intake.md#image-intake-records)'s.
- **The landing page.** Where at least one reader is configured, **WhatsApp**
  stands after Inbox in the left rail and the command palette for every member
  of staff and opens `/WhatsApp/Overview`. Its header carries the readers'
  status, **All chats** (opens the chat view) and Refresh. The status reads
  current while any configured reader is current, and shows a warning only when
  none is current; the chat view's header shows the same.
  - **Waiting** counts the suggested links, the chats that need a Case and the
    unread chats. Each figure opens the chat view on the tab of that name and
    equals the number that tab lists. Beneath stand the first five
    **Suggested links** and the first five **Needs Case** chats, as the chat
    view shows them, each list with a link to the whole of it. **Confirm** and
    **Dismiss** act on the landing page in one click and stay there.
  - **Activity** gives two figures, each for today and for the last 7 days,
    today included, in office days. **Pictures received** counts each picture
    sent to Collision Engineers and not deleted by its sender, collected or
    not, on the day it was sent. **Messages linked to Cases** counts each
    message with a standing Case link, made by Pegasus or by staff, on the day
    it was linked; a message linked to two Cases counts once. Messages with
    no Case link are deleted after the days set in Administration
    ([retention](#retention)) and are then no longer counted; the longer
    figure is always the last 7 days.
  - Beneath, **Pictures received** shows the latest twelve sets of pictures
    of those days, a set being what the thread groups as one album: its chat,
    sender and time, the number of photos, the Vehicle images or Unidentified
    record or the Cases that hold it, and where its files are when that is the
    same for all of them. **Messages linked to Cases** has one row for each
    chat and Case, at most ten, latest link first, with the latest message and
    how many were linked.
  - Private and CE internal chats are left out of every figure and list. With
    no other chat known the page reads *No chats yet.* When the Waiting or the
    Activity half cannot be read it says *WhatsApp messages could not be
    loaded.* and the other half still shows.
- **Administration › Integrations** (Administrators only) shows a **WhatsApp**
  panel where at least one reader is configured under
  `WhatsApp:Readers:<id>:Token`, listing every configured reader (named by its
  configured id and last reported machine name, including readers that have
  never reported) with its state and last recorded report time, and an **Open
  WhatsApp** link to the landing page.
- **The chat view.** `/WhatsApp`, titled **Chats** under the eyebrow
  **WhatsApp**, with **Back to WhatsApp** to the landing page; a Case's **Open
  in WhatsApp** link opens it at a message. The rail marks **WhatsApp** on
  both pages. The left pane offers scope tabs (**All chats**,
  **Needs Case**, **Unread**, **Groups**, **Direct**, **Suggested links**),
  search, and two filters
  (**Contact** and **Category** with one *Business* entry, which lists the
  Business chats together with those that have no category)
  over a compact chat
  list; an empty deployment shows *No chats yet.* **Suggested links** shows
  one row per suggested contact link across all matching chats (including
  chats already confirmed to another contact type), ordered strongest
  evidence first (phone, shared group members, verified business name or chat
  name, then audit), showing the chat's name and type, the suggested contact
  and role, and its evidence sentence. Every member of staff gets **Confirm**
  and **Dismiss** on each row (the same decision as the **Manage** menu and
  the contact's own page), or *Unlink existing {role} first.* with **Dismiss**
  and no **Confirm** where that contact type is already confirmed to the
  chat. When no suggestions match, the view
  reads *No suggested links.* with no footer; otherwise the footer counts
  suggested links (*Showing 1–1 of 1 suggested link* for one match,
  *Showing {from}–{to} of {total} suggested links* for more than one). The thread pane shows the
  chat's confirmed contact (linked to its contact page for Administrators,
  without the relationship note), its group description when present, a
  **Select** toggle revealing the bulk bar (**Link to Case**, **File to
  Case**, **No Case needed**, **Pre-Pegasus**, **Send to Vehicle images**
  and **Clear**, available to all casework staff), and a **Manage** menu for
  every member of staff holding linked-contact actions (**Edit note**,
  **Unlink**, **Add contact link** / **Link to contact**), suggested-contact
  decisions (**Confirm** omitted where that role is already linked,
  **Dismiss**), for Administrators only, the per-chat **File
  collection** override (*Follow setting*, *On*, or *Off*), and the chat's
  **Category** (*Business*, *CE internal* or *Private* with **Save**, a chat
  with none showing *Business*; a save reads *Category updated.*).
  Messages group by day and sender run (one sender's messages no more than
  ten minutes apart) with Collision Engineers' office
  account labelled **Collision Engineers** (and colleagues' own numbers
  keeping their name on the outbound side), consecutive images from one sender
  with the same Case links and triage decision grouped and selected as an album (an album counts as
  one selected item in the bulk bar while linking, filing and marking still submit every
  underlying photo message; a part with only
  an inline thumbnail takes its cell in the grid; when every part of an album
  shares one not-held state it is shown once on the album's foot line, and
  otherwise each unheld tile carries its state beneath the preview), quoted replies linking to
  in-thread parents, shared locations showing their text and coordinates as
  plain text (no map or outbound link), polls and events showing their name,
  unknown message types carrying a fallback label, kept files in the shared
  viewer (`/WhatsApp/Media/{messageId}`, `NoStore`), unheld image or video
  thumbnails drawn as non-expanding previews
  (`/WhatsApp/Media/{messageId}?thumbnail=true`, `NoStore`) with their
  not-held state word, revoked messages showing none of those, members and
  receipts in dialogs, Case chips with unlink, a chip for each registration
  read from the message's own text that opens Search for that registration,
  grey triage pills
  (**No Case needed** / **Pre-Pegasus**) on marked messages, and inline
  bubble buttons (**File to Case**, **Record chase**, and **Open query**) on
  eligible linked messages opening shared modal dialogs.
- **A Case's Files.** On a Case, a Triage Case included, **Files** has a
  **WhatsApp · N** tab. N, the count of linked messages, is one read on the
  Case page where WhatsApp is configured; the linked messages and the **All
  from contact** feed, with linking and unlinking, load when
  the tab opens. Both lists show, as the WhatsApp page does, a message's
  reactions, whether it was edited, and, for what Collision Engineers sent,
  its delivery state and a **Receipts** dialog; beside the sender a label names
  the message's chat, its confirmed contact and that contact's role. In **All
  from contact**,
  **Select** shows a tick beside each message not on the Case, and the bar's
  **Link to Case** links every ticked message at once; a message already on
  the Case, or a deleted one, takes no tick. On a standard Case,
  an unticked **File ready media to Case** choice stands beside **Link to
  Case**: tickable while editing an open, non-Held Case with a live ready-file
  count line and an outcome notice naming what was filed and any unfiled file
  with its state or refusal reason, and visible but disabled with **Start
  editing the Case to file media** beside it without an edit session or on a
  closed or Held Case (a Triage Case shows no choice;
  [Work from a message](#work-from-a-message)).
  Where no reader is current, the tab shows the reader's state as a notice
  above the tabs, with the words Administration › Integrations uses. **Open in
  WhatsApp** opens the
  chat of the newest message shown; an Engineer's inspection-day details
  (gate codes, keys, who is on site) are read by opening the chat that way,
  and the Case has no separate section for them. On a standard open Case,
  linked messages also
  offer **File to Case** (under the Case's edit lease; JPEG/PNG filed to Images,
  other files to Documents), **Record chase** on outbound messages of a *Not
  ready* Case with scheduled due work (under the edit lease), and **Open query**
  on inbound messages once the report is sent.
- **Administration › Contacts › a contact.** The Contact tab has a
  **WhatsApp** panel: the chats confirmed to the contact, each with **Unlink**,
  then those suggested for it with their evidence, best first, each with
  **Confirm** and **Dismiss**; a chat's name opens it on the WhatsApp page.
  **Link a chat** offers, as a name is typed, up to 15 chats not confirmed to
  the contact whose name holds it, newest activity first and without Private
  and CE internal chats, and choosing one confirms it. An
  inactive contact has no Confirm and no Link a chat. The link's note is not
  shown. The Contacts list has a **WhatsApp** column with the number of chats
  confirmed to each contact. Each is one read, and neither is drawn nor read
  where no WhatsApp reader is configured.
- **Administration › Configuration** has a WhatsApp panel with the number of
  days messages not linked to a Case are kept and the **Automatic image
  intake** tick box ([Retention](#retention)), on its own Save like the other
  panels. The panel shows only where at least one WhatsApp reader is
  configured.
- **Administration › Health** has one WhatsApp row per configured reader
  ([administration](administration.md#service-health)).
  Each row is a report of that reader's last report and raises no alert.
