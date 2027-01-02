# Cases

A Case is Collision Engineers' permanent record of one piece of work for a
Principal. This doc says what a Case is (its type, Principal and Case/PO)
and how it moves through work: readiness, the Engineer handoff, holds, the
report, queries, closing, correcting and returning to work. Staff take these
acts from the Case page ([case-workspace](case-workspace.md)); the
Automation Actor takes the same acts through Core
([automation](automation.md)).

## In short

- Four Case types share one sequence per Principal per year. A Case/PO is
  never reused and a Case is never deleted.
- A Case moves Not ready → Review → With Engineer → Report sent. Held is a
  pause and Closed is one of four dispositions. Query is not a state.
- Not ready becomes Review by itself from stored facts. Assign Engineer is
  the only way out of Review; Report sent requires a report stored or
  storing and a recorded send mark or exact retained Sent evidence.
- A Case under the wrong Principal is closed as Created in error and linked
  to a replacement Case.

## Case types

| Type | The work | Case/PO |
| --- | --- | --- |
| Inspection | Collision Engineers' Engineer assesses the vehicle and reports to the Principal. | `QDOS26001` |
| Audit (standalone) | Another firm inspected the vehicle; Collision Engineers audits that work (and, on Original engineer report, may add a second Audit reviewing that Audit). | `a.QDOS26002`; second Audit `ap.QDOS26002` |
| Inspection + Audit | An Inspection that may also be audited on the same Case, after Create audit. Not every one needs an Audit. | `QDOS26001`; Audit report `a.QDOS26001` |
| Triage | An assessment asked for without a definitive instruction. | `t.QDOS26003` |

- A type never changes, and
  the assessment outcome never changes a type or a reference.
- A Triage Case needs an established Principal and a known registration.
  Its workflow is [intake](intake.md)'s; it has no Case state or Case data
  and never becomes an instructed Case. The rest of this doc is about the
  other three types.

**Works.** A Case's working values (Case data, assessment, damage,
estimates, valuations, decisions, report wording) belong to a work: its
Inspection, or on a standalone Audit its primary Audit. Create audit gives
an Inspection + Audit Case, or an Original engineer report standalone Audit
Case, one second work, its Audit. Identity, state, Engineers, files,
history, tasks and queries are held once for the Case. Once the second work
exists it drives the Case's state, queues, Actions menu and report acts; the
primary work is still edited, and its report generated and sent, from its
own view (Inspection view on Inspection + Audit, primary view on a
standalone Audit), which never moves the Case
([case-workspace](case-workspace.md)). Readiness, Due by, lists, queues and
intake matching read the primary work's values; once the Audit work exists
no save on either view moves them. Third-party original-report facts belong
exclusively to a standalone Audit Case's primary work.

**Audit workflow.** A standalone Audit takes its Principal's Audit workflow
when created and keeps it; a later change to the Principal's setting
([principals](principals.md)) never alters an existing Case. Every other
type holds Original engineer report.

- **Original engineer report**: while no original report is filed and no
  standalone-Audit evidence was kept at intake, the Case shows **Original
  report missing** until a filed document is recorded as the original
  report, the Original report document type
  ([documents](documents.md#original-report)). It is listed after the Case's
  requirements and does not hold the Case in Not ready.
- **Garage authorisation & invoice**: the Audit of a garage's repair, with
  no original report. Original report missing never applies, and recording
  original report figures is refused with "An original report can be
  recorded only for an Audit of an original engineer report." Its waits are
  [below](#garage-authorisation--invoice-audits).

## References

- **Format** `{principal code}{YY}{sequence}`: YY is the Europe/London year
  of allocation; the sequence is at least three digits, `1000` on after
  `999`, with no upper limit.
- **One sequence.** Every Case of a Principal, Triage included, takes the
  next number of that Principal's sequence for the year, starting at `001`.
  A number never wraps and is never reused. One transactional allocator
  locks the sequence, so concurrent creators never share a number.
- **Prefix**: none for Inspection and Inspection + Audit, `a.` for a
  standalone Audit, `t.` for Triage.
- **Audit reference.** An Inspection + Audit Case's Audit report is
  `a.{Case/PO}`, and the second Audit created on a standalone Audit Case
  replaces its Case/PO's leading `a.` with `ap.` (`ap.PCH26012-p`,
  `ap.AB12CDE`), marking the second audit of an Audit Case whatever its
  outcome. It is not a Case/PO and consumes no number. The Audit report is
  printed, named and sent under it
  ([reports-and-sending](reports-and-sending.md)).
- **When.** A reference is allocated only once the Principal and Case type
  are settled and the registration is known (for a one-off, the customer's
  name too). Missing detail or images do not stop allocation; they keep the
  Case Not ready. A manual-upload proposal reserves nothing until accepted.
  Material that cannot become a Case is [intake](intake.md)'s.
- **Fixed.** Pegasus never changes or reuses a Case/PO. A Created in
  error Case keeps its reference. An Audit reference belongs only to its
  Case and is used again only there: an Audit undone before its report is
  sent and then created again has the same reference ([Undo audit](#undo-audit)).
- **Principal code replaced** ([principals](principals.md)): the new code
  continues the same sequence for the rest of that year; later years start
  at `001`. The old code is deactivated for good; both stay on record.

**Temporary `-p` suffix.** While the Configuration switch **Add -p to new
Case/PO** is on ([administration](administration.md)), every Case/PO minted
ends in `-p` after its prefix and number or registration (`QDOS26158-p`,
`a.QDOS26158-p`, `t.QDOS26158-p`, `AB12CDE.2-p`); an Audit reference
follows its Case/PO (`a.QDOS26157-p`, `ap.PCH26012-p`). Off, new ones mint
without it and Cases that carry it keep it. It stops Pegasus references
colliding with old-system case numbers: sequences are not seeded from the
old system, and the switch stays on while the two numberings can overlap.
History, issued reports and sent mail written before a Case took the suffix
keep what they recorded.

### One-off Cases for private customers

- The standing Principal record **Private customer**, code `PRIVATE`,
  administered in Contacts like any Principal
  ([contacts-and-access](contacts-and-access.md)), holds every one-off Case
  for a private individual with no instructing organisation.
- A one-off is an Inspection, Inspection + Audit or standalone Audit, never
  a Triage, and starts only from New case or `pegasus_case_create`. Receipt
  acceptance and Correct principal refuse `PRIVATE` with "A one-off case is
  created from New case."
- Its Case/PO is the normalised registration, `AB12CDE`; a later one-off of
  it is `AB12CDE.2`, then `.3` (one more than the highest held, the bare
  registration counting as 1, suffixed or not). A standalone Audit is
  `a.AB12CDE`, sharing the repeat: after `a.AB12CDE` a later Inspection is
  `AB12CDE.2` and a second Audit `a.AB12CDE.2` or higher.
- It still takes a number from the `PRIVATE` sequence, which nothing prints.
- It needs the customer's name and registration. The claim number plays no
  part: the instruction is complete and the report allowed without it, and
  Your Ref is left out when there is none.

## What a Case holds

- Identity (Principal, Case/PO, type, Audit reference), fixed at
  allocation.
- Source links, origin and, per work, typed Case data (Principal, claimant,
  claim, vehicle, accident, instruction with Instruction date and VAT status,
  inspection) with provenance ([intake](intake.md)).
- Its own copy of its accepted parties and inspection address, never
  rewritten by directory edits ([contacts-and-access](contacts-and-access.md)).
- Its workflow, documents, correspondence, findings, reports, storage
  location, Inspect at and one history.

A Case is never deleted; its identity and history survive every outcome.
Pegasus imports no predecessor Cases or application data (reference register
data may be loaded) and invents no historical Cases from old mail.

### Instruction date

The day the Case was received, Europe/London: its instruction's receipt, or its
creation when staff create it directly.

- Staff may change it on the Case
  ([case-workspace](case-workspace.md#case-details)), and History records the
  change as for other Case data.
- Everything that gives a Case's Instruction date takes the changed one: the Case
  record, the lists with their Instruction date filters, Work Centre, a
  Contact's latest Case, the Case list spreadsheet, the date the report says
  instructions were received, and the Automation tools' Case search and reads.
- The Case's WhatsApp tab still starts a contact's messages from when the Case
  was in fact received: a changed date is for display and the report only.
- A change marks stale every generated report of the Case that prints it, the
  Inspection's as well as the Audit's.
- Report turnaround still runs from the instruction's receipt
  ([administration](administration.md)).
- Changing it moves neither the Inspection date nor Due by.

### Created date

The date and time the Case was created on Pegasus, Europe/London. No edit changes it.

- The Case page shows the date and time read-only, the Case queues show the date in a column that sorts, and the Case list spreadsheet shows the date and uses it as its date filter.

### Inspection date

The date the report says the damage was assessed, held per work.

- A new Inspection or Inspection + Audit Case's Inspection date is the date it
  was received (its Instruction date, Europe/London), for every Principal and by
  every route, in place of any date its instruction gives.
- A standalone Audit's is the date of its original report, never the Instruction
  date. Where that report is read
  ([Original report](case-workspace.md#original-report)) its date replaces the
  instruction's; until then it is the date the instruction states, or blank
  where it states none. A Garage authorisation & invoice Audit has no original
  report.
- A different date a person types while creating the Case stands instead.
- Staff may change or clear it afterwards; nothing writes over what they set.
- A Correct principal replacement copies the original's primary work, and
  Create audit copies the primary work's. A Triage has none.
- Due by is a different date and stays the instruction's
  ([Due by and chasing](#due-by-and-chasing)).

## Creating a Case by hand

New case (Create case) and `pegasus_case_create` create a Case with no
received item; creation from a received item is [intake](intake.md)'s.

- Types offered: Inspection, Audit, Inspection + Audit and Triage. A Triage
  asks only for the Principal and the registration.
- The registration is required, and for a one-off the claimant's name. A
  missing claimant name or claim number refuses nothing: the instruction
  starts incomplete, naming them.
- The principal code box offers active Principals' codes, except `PRIVATE`,
  as browser completions; any code may be typed and is checked on create.
- The tick **Private customer** makes a one-off: it hides the principal
  code and withdraws Triage. The name field stays **Claimant** and a
  **Claimant address** box appears.
- A hand-made standalone Audit starts with Original report missing; the
  files chosen may include the report. Create case on a received item offers
  Audit only for an item classified as one.
- A **Files** panel takes files, each with a document type; one press
  creates the Case, then files them through the declared-Case upload.
  The Files notice links to [Upload review](intake.md#duplicate-pictures-on-upload)
  for each picture already held.
- A hand-made Case starts with its images incomplete.

## States

| Label | Stored state | Meaning |
| --- | --- | --- |
| Not ready | `NotReady` | Something required is missing; chasing runs. |
| Review | `Review` | Everything required is present; waiting for an Engineer. |
| With Engineer | `ReportPreparation` | An Engineer, or nobody (Unassigned), is preparing the report. |
| Report sent | `ReportSent` | Last stage, still editable, never a closure. |
| Held | `Held` | Paused by staff with a reason. |
| Closed | `PrincipalCancelled`, `CollisionEngineersRejected`, `CreatedInError`, `SourceEmailUnlinked` | One of the four [dispositions](#closed-dispositions). |

- Screens, queues and filters use the labels from one presentation map;
  stored names never show.
- **Query** is the stage word of an open Case with at least one open query,
  whatever its state ([Queries](#queries)).
- Damage, valuation, estimates, settlement and the report are always
  viewable, and editable by staff with casework rights in Not ready, Review,
  With Engineer and Report sent; read-only while Held or Closed.
- A closed Case is read-only until returned to work.
- Each lifecycle act is one Core use case whoever calls it (Web, Worker,
  Principal API, MCP). It needs casework rights, the current version and an
  edit lease
  ([case-workspace](case-workspace.md)). A stale version or lease, or an
  unauthorised actor, changes nothing; a replayed operation applies once.

## Readiness: Not ready to Review

**What is required.**

- Workflow configuration has two switches, both on by default: require
  instructions, require images ([administration](administration.md)).
- Every creation route checks the Case's own accepted fields. In asking
  order these are Claimant name, Claim reference (except for a private
  one-off), Vehicle registration, Vehicle make, Vehicle model, Vehicle
  mileage, Incident date and Inspection address.
- Images complete ([below](#when-images-become-complete)). Photographs on
  an automatically accepted instruction count towards this requirement.
- A Garage authorisation & invoice Audit needs a confirmed External estimate.

**Cleared once.** Supplying the last required field completes the
instruction, including when it comes from a photo link, a vehicle capture
or a registration supplied by linking images. Clearing a field later does
not reopen it. Complete images stay complete, with one exception: removing
the last image file from a Case in Review with no Engineer marks its images
incomplete, and readiness applies as for any Case without images: where
images are required it returns to Not ready with Images missing and a chase
scheduled, shown by the removal's own History line. Any other Case stays
where it is.

**The vehicle gate.** A Case entering Review needs its registration, make,
model and mileage whatever the switches say, even if it has already met
its instruction requirements. A vehicle lookup, staff edit or recognised
original report that supplies the last missing item moves the Case on.
So does correcting an estimate's type when that resolves a mileage conflict.
Clearing a vehicle field after Review never sends it back to Not ready.

**Inspection address.** An empty Inspect at leaves Inspection address
missing on every route. It also blocks the report until staff choose
Inspect at ([reports-and-sending](reports-and-sending.md)).

**The move.** When every requirement is met, a Not ready Case with no
Engineer moves to Review inside the write that completed it (a save, lookup,
filing or release from hold), from stored facts only, recording the
readiness policy and version. A Case held only by a requirement that
Workflow configuration has switched off moves to Review on a later
Worker run, with a history line by the system; one open for editing waits for
the session to end, and one returned to Not ready after it had met its
requirements is left there. A claim posted from a screen is never
evidence. A Not
ready Case that has an Engineer never moves to Review by itself. Saving unchanged or unrelated data never
unlocks an action or resets readiness.

**Naming what is missing.** The Case names each missing field separately,
in asking order, then Images and External estimate when required. Each row
reads "{name} missing". The Next action names the first outstanding item.
The [Cases list and Search](work-centre.md), the [Case page](case-workspace.md)
and the connector use the same names.

### When images become complete

Each completion is recorded once in the history, with its actor, and never
clears another requirement, assigns an Engineer or skips Review. A photograph
that arrives for a Case whose images are already complete completes nothing
again: the images add no history line and no new Case version, and readiness
is not worked out at that moment. A file the reader passed over in the same
message still gets [its own line](#case-history).
A [picture left out as a duplicate](documents.md#images-already-on-the-case)
does not count as a newly filed photograph or complete images on its own.
When the filing of a received message's files completes the images, a
photograph is a file whose type on the Case is Image: one
[changed to another type](documents.md#images-already-on-the-case) does not
count.

- Follow-up photographs matched to a Case: once the selected photographs and
  required source files are confirmed in custody. Pending or failed filing
  never counts. A removed file is
  [nothing left to file](intake.md#filing-what-is-associated): staff removing
  the last file Box still owed completes the images on the photographs that
  are left, while the association still files on the Case, and the line is
  recorded for the system. A photograph changed to another type is still
  one of the files to confirm; with no other photograph the filing completes
  and the images do not.
- Photographs left out as duplicates and filed after all, because the copy
  that held them left the Case: once every one still on the Case as an Image
  is confirmed in Box custody. Staff removing the last one Box still owed, or
  `pegasus_document_action`'s `set_type` changing it to another type,
  completes the images as Box's confirmation does, and the line is recorded
  for the system. With none left, nothing is completed.
- A merged Vehicle images record: when the merge files its photographs
  ([image-intake](image-intake.md)).
- A photo link: once per capture, when it settles
  ([photo-capture](photo-capture.md)).
- A JPEG or PNG filed directly as Image (video snapshot,
  `pegasus_document_add` or retype) once confirmed in Box custody. A
  retype's line reads "{file name} changed to Image completed the Case's
  images."
- A picture added with [Override on Upload](intake.md#duplicate-pictures-on-upload):
  once confirmed in Box custody. Its line reads "Confirmed image addition
  completed the Case's images.", recorded for the member of staff who
  pressed Override, or for the system when a later sweep confirms the file.

## Assign Engineer

- In Review or With Engineer, **Assign Engineer** hands the Case to any
  enabled staff account or Unassigned; **Take** assigns an Unassigned Case
  to the taker. No reason; the line reads "Taken by {name}", "Assigned to
  {name}" or "Set to Unassigned".
- One operation sets the Engineer, resolves the Sign-off Engineer and moves
  a Review Case to With Engineer. From Review it is refused unless the
  instruction and images are complete, as the switches require.
- It is the only route out of Review; the Automation start-work command can
  also hand a Review Case to its already-assigned enabled Engineer.
- The first entry into With Engineer records First sent to Engineer.
- An Unassigned With Engineer Case needs an Engineer before report work:
  "Report preparation requires an assigned Engineer."

**Sign-off Engineer.** Only enabled accounts flagged as Sign-off Engineer
are eligible ([contacts-and-access](contacts-and-access.md)). The Case's is
its recorded pick when eligible, else the assigned Engineer when flagged,
else Administration's default Sign-off Engineer, else none; no name is built
into the software. A save records a pick only when staff choose someone
other than the one shown; choosing Unassigned removes a recorded pick so the
default applies again. Assign Engineer stores the one it resolves to. The
issuing Engineer is not automatically the signatory
([reports-and-sending](reports-and-sending.md)).

## Holds

- **Place on Hold** (reason) runs only from Not ready, Review or With
  Engineer; Core refuses others with "A case can be held only from Not
  ready, Review or With Engineer."
- It may carry a **Review on** date (Europe/London, today or later): the
  Case is due for a decision at the end of it, or else at the Held target
  ([work-centre](work-centre.md)). It reads, for example, "Held · review on
  24 Sep".
- A hold keeps the reason it was placed with while it stands. The Case
  page's Next action shows it under the hold
  ([case-workspace](case-workspace.md#next-action)), and the Cases list's
  quick detail reads it as the Case's Current work
  ([work-centre](work-centre.md)).
- **Release Hold** (reason) returns the Case to its previous state and
  clears the hold's reason and review date. Holding
  Not ready keeps the remaining chase interval; release resumes it.
- A release to Not ready re-checks readiness in the same act. An ordinary
  Case with everything met enters Review, shown by the release's own line
  (after-state Review, no new sentence). A garage Audit whose External
  estimate was filed while it was held enters Review in a line of its own
  after it, in the sweep's words.
- One hold is placed by Pegasus, not staff: the
  [repair invoice hold](#garage-authorisation--invoice-audits) of a garage
  Audit whose initial report was sent. Only it is released by a file.

## Last Update

The Cases list shows the latest stage move, assignment or staff Case note in
**Last Update**. Stage moves count whether made by staff, a connector, System
or AI. Notes count when written by staff, including through a connector, and
show the start of the note. Saves, queries, estimates, files, tasks and other
actions do not count. Each assignment act counts, including assigning the same
Engineer or Unassigned again. A later note or assignment takes the place of a
stage move; History keeps its own words.

The column uses these words: **Created**, **Moved to Review**, **Moved to Not
ready**, **Moved to With Engineer**, **Assigned to {engineer}**, **Unassigned**,
**On hold**, **Hold released**, **Garage authorised**, **Report sent**,
**Returned to Review**, **Returned to engineer**, **Reopened**, and **Closed**.
Reopened is used for every destination; Closed covers each terminal outcome.
An Engineer taking a Case reads Assigned to {engineer}. A Case that enters
With Engineer without a new assignment reads Moved to With Engineer. A
past-work report evidence link that leaves the Case's stage alone does not count. Initial report sends without a hold, report evidence
unlink and garage authorisation undo do not count.

The date is the office day and month, with the year when it differs from the
current office year. Hovering shows the full office date and time. The column
appears on every Case queue, sorts by that date and time in both directions, and is absent from Triage and
Unassigned Images.

On **With Engineer**, an open scheduled report is shown above the Last Update
line. A booking waiting to send shows **Scheduled** and its UK local time;
dispatch shows **Sending**; a booking needing attention shows **Send · Review
required** or **Send outcome unknown**. The Last Update line remains beneath
the tag. Expanding the row adds a **Scheduled report** fact linked to Files →
Correspondence.

## Urgent Cases

Any signed-in member of staff can mark a Case urgent or clear the mark, as
with Case alerts. Each change is recorded in Case history with who and when.
The mark stays until staff clear it or the current work's report is sent,
whichever comes first. Past-work evidence and a garage initial-send acceptance
do not clear it. A later re-opening does not bring it back; staff can mark a
Report sent Case urgent again.

Case queues have an **Urgent** toggle beside the filters. Selecting it shows
urgent Cases and turns the toggle brand red; selecting it again clears the
filter, so Urgent on its own shows no Clear button. Find, Principal, Engineer and sort changes keep the active Urgent
filter.

## Report sent

- **Mark report sent**, or the Worker's automatic link of the report's Sent
  evidence, moves a With Engineer Case to Report sent. Staff can record the
  act when Pegasus has not detected the e-mail: choose **E-mail** and an
  approved sending mailbox, or **WhatsApp**. The current work must have an
  assigned Engineer and a latest non-initial assessment report generation
  whose report is stored or storing. For E-mail, a matching retained Sent item
  is linked automatically; when several match, staff choose one by sent time.
  With no match, Pegasus records a report-sent mark without inventing mail
  evidence.
  Exact linked evidence is refused when already linked to a Case, dated in
  the future, or sent before the current report approval or the Case's entry
  into With Engineer; for the Audit report, also when sent before the Audit
  was created.
- An Inspection + Audit Case or standalone Audit Case with no created Audit
  work moves to Report sent on its primary report like any Case; Create
  audit stays available (on eligible Cases) and returns it to With Engineer.
- Once the created Audit work exists, the Case's Mark report sent takes the
  Audit report's evidence; the primary work's view (Inspection view on
  Inspection + Audit, primary view on a paired standalone Audit) takes the
  primary report's, on its own work, with no change of state.
- **After-send tasks.** When Report sent is recorded from a Pegasus report
  send, one open, unassigned task per description in that send's after-send
  list (from the Principal's sending rules) is created in the same
  transaction, in the sender's name; a replay creates no more. It is system
  work: an editor keeps their session. A report-sent mark creates the same
  Principal-rule tasks in the marker's name. Returning to Engineer preserves
  them.
- **Return to Engineer** (reason) moves Report sent to With Engineer and
  removes the current work's Sent link in the same step. The earlier e-mail
  stays in correspondence and History. If it carried both reports, the
  first report keeps its link. The Overview's Report sent line clears and
  automatic mileage readings can apply again, just as on Unlink. The next
  send can link and move the Case to Report sent. A report-sent mark stays
  until staff remove it. With no Engineer the Case returns Unassigned. An
  Engineer's account must exist and be enabled. Receiving or answering a
  query does not require a return.
- **Return to Review** (reason) runs from With Engineer or Report sent; it
  is refused unless the instruction and images are complete, as the
  switches require.
- **Unlink report evidence** (reason) removes a wrong Sent link on a With
  Engineer Case and leaves the state unchanged. **Remove report sent mark**
  (reason) also requires With Engineer, after **Return to Engineer**. It
  retires that work's mark and keeps its History and tasks.
- If an e-mail is first retained while a mark is active, it stays unlinked.
  After staff return and remove the mark, the exact message can be linked as
  its replacement only when its original discovery time fell inside that
  mark's active interval. The link keeps the mark's tasks and does not add
  them again. If no retired mark covers discovery, linking follows the usual
  after-send task rules.

## Queries

A query is a record on a Case, never a state: from the Principal, a
third-party insurer or the claimant, a dispute or amendment request
included.

**Categories.** Every query carries a required category type, and for TPI
Query and Client Query one of its allowed categories:

| Category type | Categories |
| --- | --- |
| TPI Query | PAV, Salvage, Repair Costs, Consistency |
| Client Query (the claimant's query, not the Principal's) | PAV, Salvage, Repair Costs |
| Miscellaneous | none |

**Opening**, only while the Case is Report sent:

- a received e-mail whose classification sets Opens query (a criterion, not
  a mail category: [mailbox](mailbox.md)) joining the Case by automatic
  association or staff link, unless that message holds a non-withdrawn
  query; recorded as "Matched query criteria" with the category carried by
  that criterion (Client Query, PAV for the QDOS pre-accident-value dispute
  sentence);
- **Open query** on a received e-mail holding no non-withdrawn query, so a
  message holds at most one, choosing its category;
- **Open query** on a linked inbound WhatsApp message holding no query on
  the Case, choosing its category and optional details;
- **Log query** (Actions menu or `pegasus_case_query`): channel (E-mail,
  Phone, WhatsApp, Other), category and details.

An e-mail joining a Case whose report is not sent opens no query. A
classification correction neither opens nor withdraws one.

**Working.**

- A new query is Unassigned until taken or assigned. Assign and Take need no
  lease, version or reason; the assignee must be enabled and, if not the
  actor, is notified ([work-centre](work-centre.md)).
- Staff and the Automation Actor (`pegasus_case_query` `change_category`)
  may change the category of any open or Done (non-withdrawn) query,
  with no edit lease, expected version or reason;
  the change is recorded in the Case's history.
- While any query is open a Case that is not closed reads Query, including
  after it leaves Report sent. Its Next action is **Answer query** once no
  earlier step stands ([case-workspace](case-workspace.md#next-action)).
- Each open query is marked done on its own: **Mark done** on its row
  (`pegasus_case_query` mark_done), or a **Reply** with **Mark query done**
  ticked (`pegasus_mail_send` markQueryDone), which marks that message's
  query done when the reply's Sent item is observed; a reply without the
  tick marks nothing done. The Case reads Query until none is open.
- Mark done and Assign need an open query. Any staff
  role and the Automation Actor may reopen a Done query (resolved, not
  withdrawn), with no reason, while the Case is not closed.
- Unlinking an e-mail withdraws the open query it raised and no other.
  Withdrawn queries are not listed.
- The received query and the actual reply are kept as Case correspondence.

## Create audit

Available on an Inspection + Audit Case, or a standalone Audit Case on the
Original engineer report workflow, in Not ready, Review, With Engineer or
Report sent, whether or not its primary report is sent. No reason or
outcome. Core refuses, in this order: another Case type ("Only an
Inspection + Audit or Audit case can have an audit created from it."); a
Garage authorisation & invoice Audit ("A garage audit cannot have an audit
created from it."); Created in error; the Audit already exists;
Held ("A held case cannot have an audit created from it."); closed ("A
closed case cannot have an audit created from it."); no assigned Engineer
("Report preparation requires an assigned Engineer."); then, on Inspection +
Audit Cases only, the Third party insurer rule (Hastings takes precedence)
and the Claim Source's rule. The Engineer's account must exist and be enabled.

On an Inspection + Audit Case, Create audit reads the read-only **Third party
insurer** from the instruction. Hastings refuses with "Audit not produced —
Hastings rule (no audit on any Case)."

The Claim Source's rule is the **Audit reports** setting on the Claim Source
the Case names ([contacts-and-access](contacts-and-access.md)), read when
Create audit runs on an Inspection + Audit Case (never on a standalone
Audit). Do not produce an audit report refuses every such Case; Do not
produce an audit on Total loss refuses a Case whose Inspection outcome is
Total loss, and not one with another or no outcome; Allow audit reports
never refuses. The refusal reads "Audit not produced — {Claim Source} rule
(no audit on any Case)." or "(no audit on Total loss).", for staff and the
Automation alike. A Case with no Claim Source is unaffected by this rule;
Hastings still applies. A Case that already has its Audit is not affected.

On an eligible, unpaired PCH standalone Audit Case (Original engineer
report workflow) whose primary work records a Total loss in either the
third-party original report's outcome or Collision Engineers' outcome,
**Create audit** is the Next action at the same moment and in the same way
as an Inspection + Audit Case — once the first report is stored or storing
and unsent, with **Send report** beside it
([case-workspace](case-workspace.md#next-action)). Once a send is accepted
Create audit leaves Next action. This rule never
reads vehicle-history previous total loss. An Inspection + Audit Case
already takes that step whatever its outcome.

Next action never offers Create audit while its step is Generate report: the
first report is made first. Create audit from the Actions menu, pressed while
that is the step and the Principal's grid would change the first report, makes
no report and opens that report's own Report section, so the next Generate
report makes it. The Case's recorded outcome decides the grid row.

If Create audit would change an unsent primary report, it stales that work's
current generation. If the report was deliverable it also presses Generate
report for the primary work; a failed press leaves the Audit created and the
old report stale. Once any version of the primary report has been sent or may
have left, Create audit leaves it alone. A current version for whose report no
file was ever recorded is the exception: Create audit and Undo audit mark it
out of date even then, so the next Generate follows the settings then in
force. An approval stays with the primary; the replacement bytes are not
approved by that earlier approval.
If a send that was Sending at Create audit later definitively fails and no
other send evidence counts, the first report Create audit left alone goes
stale when the Principal's grid at Create audit would have omitted a part it
printed. The next Generate follows the settings then in force.

In one operation, under the lease and current version, it:

- adds the Audit work under `a.{Case/PO}` (Inspection + Audit) or
  `ap.{base}` (standalone Audit, replacing the leading `a.`) and copies the
  primary work's values into it: Case data with provenance, assessment (fee,
  damage, decisions), estimates with their lines, guide valuations, the
  applied Engineer's Value and report wording, but not third-party
  original-report fields, open AI proposals or estimate revision snapshots.
  Files are shared; a late original-report mark, recognition or retype
  writes only the primary work and stales only its generation;
- leaves open what the Audit decides again, from Collision Engineers'
  primary outcome: after Total loss no valuation is Selected (guide cards
  keep their values; Retail, Trade and Engineer's Value start empty) and the
  Salvage value is empty, the category kept; after Repairable, Cash in lieu
  or Contract repair every repair spec is copied with none Current; with no
  outcome nothing. The Audit's report readiness then names what is to be
  made;
- moves the Case to With Engineer, keeping its Engineer and Sign-off
  Engineer, and leaves the primary report's approval and Sent evidence with
  the primary work;
- starts the Audit's Box subfolder (`a.{Case/PO}` or `ap.{base}`,
  [documents](documents.md));
- writes one line, "Audit {Audit reference} created by {name}".

A replay creates no second Audit; an edit prepared before it is refused as
stale. Each Audit work bills its own fee.

### Undo audit

Anyone who may change Case data can undo the Audit that Create audit added,
before its report is sent. Undo needs a reason, the id of that Audit's work,
the current Case version and its edit lease. It is unavailable while Held,
Report sent or closed. A standing send, mark or operation that can
still send that report, even as the second attachment, prevents Undo. A
failed or cancelled send leaves the choice open.

Undo records "Audit {reference} undone by {name}" and the reason. The
primary work resumes its previous stage and, if Not ready, its chase
standing and reason; in any other stage nothing is chased. The history of an
Audit created before that standing was kept does not hold it: such a Case is
chased again at the usual interval from the Undo. The primary work's own Sent
evidence or current mark, including one added since Create audit, puts it at
Report sent. If its earlier mark or evidence no longer stands it returns
from Report sent to With Engineer.

If an unsent primary report left out parts because the Audit followed it,
Undo stales it. If it was deliverable Undo also presses Generate report for
the primary work, so the report carries every part again; a failed press
leaves the Audit undone and the old report stale. A primary report that has
been sent or may have left is kept as issued. If a send that was Sending at
Undo later definitively fails and no other send evidence counts, that report
goes stale. A second Create audit reads the report afresh.

The undone work, with whatever was saved on it, leaves the views, queues,
reports and sends, and bills no fee. History, the inactive work and filed
bytes remain. Retrying one of its reports finishes filing bytes already
recorded for it, and is refused where there are none. A Glass's session made
on it is not resumed ([estimates](estimates.md#audits)). Creating again
starts a new work from the primary with the same reference and
[folder](documents.md#folders). A replay of any create or undo returns that
operation's original result. An old dialog cannot undo a later Audit.

## Garage authorisation & invoice Audits

1. **The garage's estimate.** Entering Review also needs a confirmed
   External estimate; until then **External estimate missing**. The gate
   stands only on the way in.
2. **Authorise garage.** With Engineer, with an Engineer, not yet authorised
   and no waiving Outcome, the Next action is **Authorise garage** with one
   button, **Mark done**: no dialog, no reason. The Engineer authorises the
   garage outside Pegasus. The history records who and when, with "Garage
   authorised." The Case stays With Engineer, and unless a confirmed Repair
   invoice is already filed its next report is the
   [initial report](reports-and-sending.md#the-initial-report).
3. **The repair invoice hold.** A send of the initial report that is
   accepted (Submitted or Sent) adds the History line "Initial report sent."
   and then puts the With Engineer Case on hold, reason "Awaiting repair
   invoice", both in the sender's name: no lease, no chase. The send does
   this; if that fails, observing the Sent item in Sent Items does. A send
   that fails adds neither, and one send is never recorded or held twice. The
   Held step offers Release Hold and Upload
   ([case-workspace](case-workspace.md#next-action)).
4. **The repair invoice.** A confirmed Repair invoice releases that hold
   back to With Engineer with its Engineer, whatever that account's state;
   the next report is the real one. A hold staff placed is not released by
   a file. Released by hand instead, the Case is With Engineer and its initial
   report can be changed and regenerated before the invoice is filed. Once an
   initial and a real report have been sent, removing the confirmed invoice
   leaves Generate refused with "Repair invoice" until one is filed.

**Moves.** Upload, Change type and custody confirmation move the Case in
their own act. The Worker's one-minute sweep moves it for every other route
(an e-mailed attachment, say) and for a file filed during someone's edit
session, once it ends. Each move is its own line: "A confirmed External
estimate was filed." into Review, or "A confirmed Repair invoice was filed."
off the hold.

**Total loss and Cash in lieu** waive Authorise garage and the invoice:
neither holds the report and no ULA Invoice is made. A Case already on the
repair invoice hold stays held until staff release it. Repairable and
Contract repair need both.

**Undo garage authorisation** (reason) runs once authorised, on a Case not
Held or closed. Only the authorisation is taken back: the Case
keeps its state and Engineer, and a current initial report goes stale.

**Fixed wording.** Report readiness lists "Authorise garage" with "Case
record · The garage has not been authorised.", until met or waived
([reports-and-sending](reports-and-sending.md)). Refusals: "Authorise
garage is not offered on this Case." and "Undo garage authorisation is not
offered on this Case." The mail classification evidence line for a ULA
standalone Audit is "The selected ULA instruction is a standalone Audit."
([mailbox](mailbox.md)). A filed Audatex estimate fills an empty VIN and offers its
mileage to the [mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage) on any Case
([estimates](estimates.md)).

## Closing, correcting and returning to work

### Closed dispositions

| Disposition | Reached by | Return to work |
| --- | --- | --- |
| Principal cancelled | Close case | Yes |
| Collision Engineers rejected | Close case | Yes |
| Created in error | Correct principal | Never |
| Source e-mail unlinked | Unlinking the e-mail whose acceptance created the Case ([intake](intake.md)) | Yes |

Each reads **Closed**. The disposition and reason are in the history, whose
line is the event's expansion, for example "Case closed collision engineers
rejected". Closing deletes no evidence and stops the chase schedule.

### Close case

- The one adverse action (reason): it offers the outcomes Core allows,
  Principal cancelled and Collision Engineers rejected. A missing or unknown
  outcome is refused, never defaulted.
- It runs from Not ready, Review, With Engineer and Held. Core refuses
  Report sent with "A case can be closed only before its report is sent.",
  and the Actions menu does not offer it there.
- Open tasks do not block it.
- **Rejection e-mail.** While the outcome is Collision Engineers rejected,
  and only where staff mail is available, the dialog shows the tick
  **E-mail the Principal**, ticked. Staff may untick it; the Case then closes
  without opening the e-mail, and its history records **Rejection e-mail not
  sent**. With it ticked, the Case closes as normal and the page returns with
  the e-mail dialogue open on the Case rejection template for staff to edit
  and send immediately; rejection e-mails cannot be scheduled
  ([reports-and-sending](reports-and-sending.md)). Closing that dialogue
  without sending — including leaving the page while it is open, or closing
  it after a failed or cancelled send — records **Rejection e-mail not sent**
  in the Case history. A rejected close through the Automation MCP, while
  staff mail is unavailable, or when no composer can be offered, leaves the
  history without that line, as does the full-page composer left unsent. No
  composer is offered when no mailbox can send, or when the instruction e-mail
  has no reply address; the ticked close then opens the message or new-message
  dialogue without a composer. A rejection reply to the instruction offers
  **Delete case correspondence**, starting ticked; staff can untick it. A new
  rejection message without an instruction has no tick. Closing never waits
  for or sends the e-mail; a refused close, Principal cancelled or no tick
  opens nothing.

### Correct principal

The only wrong-Principal correction (reason), on a Case not closed,
naming an active, different Principal code.

- In one transaction the original becomes Created in error, linked to a new
  replacement Case under the corrected Principal, same type, own number. The
  original's open tasks are cancelled with the correction's reason. Neither
  identity changes; neither reference is reused. The replacement's Created date is when the replacement was created. Its Instruction date is copied when the Case came from a received item or staff set the date; a Case entered by hand whose date was never changed takes the day of the correction.
- The replacement copies the original's primary Case data with provenance,
  recording the corrected Principal as Confirmed by staff correction. It
  starts in the state the original was created in, with no Engineer, no
  second Audit work, no Audit reference and none of the original's findings,
  estimates or valuations; a standalone Audit takes the corrected
  Principal's Audit workflow. The original stays Created in error with its
  works and fields as they were.
- Refused: `PRIVATE` ("A one-off case is created from New case."), a second
  correction, a Triage Case (its Principal is fixed with its `t.` Case/PO),
  and a Case from the Principal API, which keeps its credential's Principal
  ("A Case that came in through the Principal API keeps its Principal."):
  such a mistaken instruction is closed or rejected.

### Return to work

A closed Case other than Created in error (reason). The
destination is required; Core refuses a request without one.

| Destination | Rule |
| --- | --- |
| Not ready | A fresh chase is scheduled, the reason as what is missing. |
| Review | Refused unless the instruction and images are complete, as the switches require. |
| With Engineer | Keeps its Engineer; with none, Unassigned. |
| Report sent | Only with retained report Sent evidence or an active report-sent mark; otherwise Core refuses. |

## Due by and chasing

- **Due by** is the accepted inspection deadline (the instruction's
  inspection date, not the Case's [Inspection date](#inspection-date)) unless
  staff set one; clearing that restores it. On an Inspection + Audit Case it
  follows the Inspection.
- **Overdue** shows beside Due by, by the Work Centre's rule
  ([work-centre](work-centre.md)), only while Not ready, Review, With
  Engineer or Held.
- **Chase interval**: Workflow configuration, whole days 1 to 365, default
  7, Europe/London. Entering Not ready schedules the first chase that many
  days later at the same local time; each recorded chase schedules the next.
  A changed interval applies to schedules calculated after it. Leaving Not
  ready other than by a hold, or closing, stops the schedule.
- **Chasing is manual** ([reports-and-sending](reports-and-sending.md) owns
  the chaser). A chaser's observed Sent item on a Not ready Case with a
  chase scheduled records the chase (E-mail, addresses, Sent, sent time,
  sender); otherwise it is only correspondence. Staff may also record a
  chase by hand (channel, recipient, outcome, note). A recorded chase is not
  proof of delivery.

## Case tasks

A task has a description (no length limit), an optional enabled assignee
and the states Scheduled, Open, Completed and Cancelled, worked in the Tasks
dialog ([case-workspace](case-workspace.md)). It has no due date or reminder.
Correct principal cancels the original's
Scheduled and open tasks; after-send tasks start at
[Report sent](#report-sent), after which the Next action lists the open
tasks.

- **Scheduled.** A task can be added for a stage: Not ready, Review, With
  Engineer or Report sent (Held and the closed states cannot be chosen). It
  is Open at once when the Case is at that stage or past it (Not ready before
  Review before With Engineer before Report sent); otherwise it is Scheduled
  and opens in the save that moves the Case into that stage or beyond it. A
  Scheduled task is not an open task and is not
  counted as outstanding work. It can be assigned or cancelled, not
  completed. A task that was completed or cancelled is never reopened by a
  later stage.
- **Closing.** A Case that is closed, Principal-cancelled, rejected, created
  in error or unlinked cancels its Scheduled tasks in the same save.
- **Takes over Next action.** A task for the current stage, or a stage task
  with the take-over choice, is the Case's Next action while it is open
  (never on a Held Case, whose step stays). The system's opening and
  cancelling of a Scheduled task is recorded in the action history, not in
  the Case's version.

## Cancellation messages

An incoming cancellation ([mailbox](mailbox.md)) never changes a Case by
itself; staff or the Automation Actor decide: Hold with it as the reason,
Close as Principal cancelled, or Release. While a linked message is
classified Cancellation and the Case is open, the Next action names
**Cancellation received** with Open message and the Engineer is notified;
correcting the classification clears it.

## Case history

Every act above is kept permanently: who (staff, Automation Actor or
Worker), when, why, the state before and after, and any evidence; nothing
erases earlier history. Acts marked "(reason)" require one. Assign Engineer,
Take, Create audit, Authorise garage and the query acts take none: Core
writes their lines. A Case save's line names the fields changed
([case-workspace](case-workspace.md)). When a message's files are filed on
the Case, each file the reader passed over gets its own line, in the words
[documents](documents.md) gives.

## Transitions

| From | To | By |
| --- | --- | --- |
| Not ready | Review | Every requirement met, no Engineer (automatic) |
| Review, With Engineer | With Engineer | Assign Engineer or Take; from Review also the start-work command |
| Not ready, Review, With Engineer | Held | Place on Hold |
| With Engineer (garage Audit) | Held, "Awaiting repair invoice" | Initial report's send accepted (automatic) |
| Held | Previous state, or on from Not ready | Release Hold; for the repair invoice hold also a confirmed Repair invoice |
| With Engineer | Report sent | Report Sent evidence linked or report marked sent |
| Report sent | With Engineer | Return to Engineer |
| With Engineer, Report sent | Review | Return to Review |
| Not ready, Review, With Engineer, Report sent | With Engineer | Create audit (Inspection + Audit, or Original engineer report standalone Audit; one Audit at a time) |
| Not ready, Review, With Engineer | Primary work's standing | Undo audit (reason), before the Audit's report is sent |
| Not ready, Review, With Engineer, Held | Principal cancelled, Collision Engineers rejected | Close case |
| Any open state | Created in error; Source e-mail unlinked | Correct principal; unlinking the e-mail that created the Case |
| Closed (not Created in error) | Chosen stage | Return to work |
