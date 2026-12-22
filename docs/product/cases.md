# Cases

A Case is Collision Engineers' permanent record of one piece of work for a
Principal. This doc says what a Case is (its type, Principal and Case/PO)
and how it moves through work: readiness, the Engineer handoff, holds, the
report, queries, closing, correcting and returning to work. Staff take these
acts from the Case page ([case-workspace](case-workspace.md)); the
Automation Actor takes the same acts through Core
([automation](automation.md)).

## In short

- Three Case types share one sequence per Principal per year. A Case/PO is
  never reused and a Case is never deleted.
- A Case moves Not ready → Review → With Engineer → Report sent. Held is a
  pause and Closed is one of four dispositions. Query is not a state.
- Not ready becomes Review by itself from stored facts. Assign Engineer is
  the only way on from Review; Report sent requires a report stored or
  storing and a recorded send mark or exact retained Sent evidence.
- A Case under the wrong Principal is closed as Created in error and linked
  to a replacement Case.

## Case types

| Type | The work | Case/PO |
| --- | --- | --- |
| Inspection | Collision Engineers assesses the vehicle and can add an Audit of its work. | `QDOS26001`, Audit report `a.QDOS26001` |
| Audit (standalone) | Collision Engineers audits another firm's report or a garage's repair and may add a second Audit reviewing its own work. | `a.QDOS26002`, second Audit `ap.QDOS26002` |
| Triage | An assessment asked for without a definitive instruction. | `t.QDOS26003` |

- A request for our own report and a later Audit starts as an Inspection.
  Create audit adds work to that Case. A profile can suggest the action.
  Only work that exists has a report row or reference. The assessment
  outcome never changes a type or a reference.
- A Triage Case needs an established Principal and a known registration.
  Its workflow is [intake](intake.md)'s; it has no Case state or Case data
  and never becomes an instructed Case. The rest of this doc is about the
  two instructed types.

**Works.** A Case's working values (Case data, assessment, damage,
estimates, valuations, decisions, report wording) belong to a work: its
Inspection, or on a standalone Audit its primary Audit. Every instructed
Case can have one active further Audit. Identity, state, Engineers, files,
history, tasks and queries are held once for the Case. Once the second work
exists it drives the Case's state, queues, Actions menu and report acts; the
primary work is still edited, and its report generated and sent, from its
own view (Inspection view on an Inspection, primary view on a
standalone Audit), which never moves the Case
([case-workspace](case-workspace.md)). Readiness, Due by, lists, queues and
intake matching read the primary work's values; once the Audit work exists
no save on either view moves them. Third-party original-report facts are
kept with each marked report; a standalone Audit's first marked report also
gives its primary work its original firm, date, outcome and roadworthiness
([case-workspace](case-workspace.md#original-report)).

**Audit workflow.** A standalone Audit takes its Principal's Audit workflow
when created and keeps it; a later change to the Principal's setting
([principals](principals.md)) never alters an existing Case. Every other
type holds Original engineer report.

- **Original engineer report**: while no original report is filed and no
  standalone-Audit evidence was kept at intake, the Case shows **Original
  report missing** until a filed document is recorded as the original
  report, the Original report document type
  ([documents](documents.md#original-report)). It is listed with the Case's
  requirements but does not hold the Case in Not ready.
- **Garage authorisation & invoice**: the Audit of a garage's repair. It
  waits for no original report, so Original report missing never applies;
  staff may still mark one, as on any open Case. Its waits are
  [below](#garage-authorisation--invoice-audits).

## References

- **Format** `{principal code}{YY}{sequence}`: YY is the Europe/London year
  of allocation; the sequence is at least three digits, `1000` on after
  `999`, with no upper limit.
- **One sequence.** Every Case of a Principal, Triage included, takes the
  next number of that Principal's sequence for the year, starting at `001`.
  A number never wraps and is never reused. One transactional allocator
  locks the sequence, so concurrent creators never share a number.
- **Prefix**: none for Inspection, `a.` for a
  standalone Audit, `t.` for Triage.
- **Audit reference.** An Inspection's further Audit report is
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
  error Case keeps its reference. An Audit reference belongs only to that
  Case. Undo followed by Create audit gives the new work the same reference.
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
- A one-off is an Inspection or standalone Audit, never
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

- Its Principal, Case/PO and type, fixed at allocation, and the Audit
  reference while a further Audit stands.
- Source links, origin and, per work, typed Case data (Principal, claimant,
  claim, vehicle, accident, instruction with received date and VAT status,
  inspection) with provenance ([intake](intake.md)).
- Its own copy of its accepted parties and inspection address, never
  rewritten by directory edits ([contacts-and-access](contacts-and-access.md)).
- Its workflow, documents, correspondence, findings, reports, storage
  location, Inspect at and one history.

A Case is never deleted; its identity and history survive every outcome.
Pegasus imports no predecessor Cases or application data (reference register
data may be loaded) and invents no historical Cases from old mail.

### Received date

The day the Case was received, Europe/London: its instruction's receipt, or its
creation when staff create it directly.

- Staff may change it on the Case
  ([case-workspace](case-workspace.md#case-details)), and History records the
  change as for other Case data.
- Everything that gives a Case's Received date takes the changed one: the Case
  record, the lists with their received filters and order, Work Centre, a
  Contact's latest Case, the Case list report's Instructed date, the Case export's
  `Instruction Date`, the date the report says instructions were received, and
  the Automation tools' Case search and reads.
- The Case list spreadsheet shows Received as Instructed date beside a Created
  date no edit changes, and filters by Created date.
- The Case's WhatsApp tab still starts a contact's messages from when the Case
  was in fact received: a changed date is for display and the report only.
- A change marks stale every generated report of the Case that prints it, the
  Inspection's as well as the Audit's.
- Report turnaround still runs from the instruction's receipt
  ([administration](administration.md)).
- Changing it moves neither the Inspection date nor Due by.

### Inspection date

The date the report says the damage was assessed, held per work.

- A new Inspection Case's Inspection date is the date it
  was received (its Received date, Europe/London), for every Principal and by
  every route, in place of any date its instruction gives.
- A standalone Audit's is the date of its first marked original report, as
  staff correct it, never the Received date. Where that report is read
  ([Original report](case-workspace.md#original-report)) its date replaces the
  instruction's, tagged Extracted; until then it is the date the instruction states, or blank
  where it states none. When another report becomes the first its date
  follows; one with no date, or none left, leaves the date as it is. On a
  Garage authorisation & invoice Audit a marked report never changes it.
- A different date a person types while creating the Case stands instead.
- Staff may change or clear it afterwards; nothing writes over what they set.
- A Correct principal replacement copies the original's primary work, and
  Create audit copies the primary work's. A Triage has none.
- Due by is a different date and stays the instruction's
  ([Due by and chasing](#due-by-and-chasing)).

## Creating a Case by hand

New case (Create case) and `pegasus_case_create` create a Case with no
received item; creation from a received item is [intake](intake.md)'s.

- Types offered: Inspection, Audit and Triage. A Triage
  asks only for the Principal and the registration.
- The registration is required, and for a one-off the claimant's name. A
  missing claimant name or claim number refuses nothing: the instruction
  starts incomplete, naming them.
- The principal code box offers active Principals' codes, except `PRIVATE`,
  as browser completions; any code may be typed and is checked on create.
- The tick **Private customer** makes a one-off: it hides the principal
  code, withdraws Triage and makes the claim number optional. The name field
  stays **Claimant** and a **Claimant address** box appears.
- A hand-made standalone Audit starts with Original report missing; the
  files chosen may include the report. On a received item Create case offers
  Audit for an item classified as one or a PCH receipt. The connector
  starts PCH instructions with Inspection even on direct creation. A Triage
  keeps its own type.
- A **Files** panel takes files, each with a document type; one press
  creates the Case, then files them through the declared-Case upload.
  The Files notice links to [Upload review](intake.md#duplicate-pictures-on-upload)
  for each picture already held.
- A hand-made Case starts with its images incomplete.

## States

| Label | Stored state | Meaning |
| --- | --- | --- |
| Not ready | `NotReady` | Something required is missing; chasing runs. |
| Review | `Review` | Nothing missing holds it; waiting for an Engineer. |
| With Engineer | `ReportPreparation` | An Engineer, or nobody (Unassigned), is preparing the report. |
| Report sent | `ReportSent` | Last stage, still editable, never a closure. No Completed state exists. |
| Held | `Held` | Paused by staff with a reason. |
| Closed | `PrincipalCancelled`, `CollisionEngineersRejected`, `CreatedInError`, `SourceEmailUnlinked` | One of the four [dispositions](#closed-dispositions). |

- Screens, queues and filters use the labels from one presentation map;
  stored names never show.
- **Query** is the stage word of an open Case with at least one open query,
  whatever its state ([Queries](#queries)).
- Damage, valuation, estimates, settlement and the report are always
  viewable, and editable by staff with casework rights in Not ready, Review,
  With Engineer and Report sent; read-only while Held or Closed.
- A closed Case is read-only until returned to work; an archived one for
  good.
- Each lifecycle act is one Core use case whoever calls it (Web, Worker,
  Principal API, MCP). It needs casework rights, the current version and an
  edit lease
  ([case-workspace](case-workspace.md)). A stale version or lease, or an
  unauthorised actor, changes nothing; a replayed operation applies once.

## Readiness: Not ready to Review

**What is required.** Each Principal uses one **workflow profile**
([principals](principals.md#workflow-profile)): nine switches, set on
Workflow configuration ([administration](administration.md)). The Default
profile starts with all nine on. A Case is decided by the profile its
Principal uses now.

| In asking order | Missing when | Switch | Holds the Case at Not ready |
| --- | --- | --- | --- |
| Document storage failed | The Case's first filing failed and is not confirmed since; one still running has not failed ([documents](documents.md#a-new-cases-files)) | None | Yes |
| Original report missing | An Audit has no original report | None | No, it only informs |
| Claimant name, Claim reference (not for a private one-off), Vehicle registration, Vehicle make, Vehicle model, Vehicle mileage, Incident date, Inspection address | The Case's own accepted data does not answer it | One each | Yes |
| Images | They are not complete ([below](#when-images-become-complete)) | Yes | Yes |
| External estimate | A Garage authorisation & invoice Audit has no confirmed one on its way in | None | Yes |

Photographs on an automatically accepted instruction count towards Images.

**Cleared once.** The instruction is complete once all eight of its items
have been answered, whatever the profile asks for, and stays so, also when a
photo link, a vehicle capture or a registration supplied by linking images
answers the last. From then on only the registration and the mileage are
asked for again when cleared, and until the Case has entered Review the make
and the model with them. Complete images never become incomplete; staff
cannot mark them so.

**The automatic route.** A Case created automatically from a definitive
instruction is asked for the same items from its own data as any other. Its
images are complete when the instruction carried photographs.

**Inspection address.** With Inspect at empty, Inspection address is a
missing item on every route, and the report is blocked until staff choose
Inspect at ([reports-and-sending](reports-and-sending.md)).

**The move.**

- A Not ready Case with no Engineer moves to Review inside the write that
  supplied the last thing holding it (a save, a lookup, a filing, its
  storage confirmed, a release from hold, an estimate's type corrected so
  that a mileage conflict resolves), from stored facts only, recording the
  profile and its version. One with an Engineer never moves by itself.
- A Case held only by an item its profile no longer asks for, after a
  profile is saved or its Principal is given another, moves on a later
  Worker run with the history line "Workflow configuration updated" by the
  system. One open for editing waits for the session to end.
- The items stand only on the way in. A profile that asks for more moves no
  Case back: past Not ready what is missing is only listed.
- A storage failure is the one thing that takes a Case back, and only one in
  Review with no Engineer. Any other Case stays where it is and shows the
  failure.
- A Case that had been past Not ready, was closed and was returned to Not
  ready by staff moves at the next staff save of its data, on the page or
  through the connector, whatever the save changed, once nothing holds it.
  Lookups, filings, a release from hold and the Worker leave it there.
- A claim posted from a screen is never evidence; there is no staff act of
  reviewing and no line of its own.

**Naming what is missing.** Each item is named on its own, in asking order;
never a score, percentage or count. Where it stands alone it reads
"{name} missing", except "Document storage failed". A list joins them in asking order, for example "Vehicle mileage,
incident date and images". The Case page, the Cases list, Search, the
Work Centre and the connector name the same items
([work-centre](work-centre.md), [case-workspace](case-workspace.md)).

### What Review needs

A staff act that puts a Case in Review, or assigns one from it, is refused
while images are asked for and not complete, or while the instruction was
never complete and an item the profile asks for has no answer. A
registration or a mileage cleared after that refuses neither act.

### When images become complete

Each completion is recorded once in the history, with its actor, and never
clears another requirement, assigns an Engineer or skips Review.
A [picture left out as a duplicate](documents.md#images-already-on-the-case)
does not count as a newly filed photograph or complete images on its own.

- Follow-up photographs matched to a Case: once the selected photographs and
  required source files are confirmed in custody. Pending or failed filing
  never counts.
- A merged Vehicle images record: when the merge files its photographs
  ([image-intake](image-intake.md)).
- A photo link: once per capture, when it settles
  ([photo-capture](photo-capture.md)).
- A JPEG or PNG filed directly as Image (video snapshot,
  `pegasus_document_add` or retype) once confirmed in Box custody. A
  retype's line reads "{file name} changed to Image completed the Case's
  images."

## Assign Engineer

- In Review or With Engineer, **Assign Engineer** hands the Case to any
  enabled staff account or Unassigned; **Take** assigns an Unassigned Case
  to the taker. No reason; the line reads "Taken by {name}", "Assigned to
  {name}" or "Set to Unassigned".
- One operation sets the Engineer, resolves the Sign-off Engineer and moves
  a Review Case to With Engineer. From Review it is refused while the Case
  lacks [what Review needs](#what-review-needs).
- It is the only route on from Review; the Automation start-work command can
  also hand a Review Case to its already-assigned enabled Engineer.
- The first entry into With Engineer records First sent to Engineer. The
  Case export never moves a Case.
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
  Case that nothing holds enters Review, shown by the release's own line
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
past-work report evidence link that leaves the Case's stage alone does not count. Initial report sends without a hold, archive, report evidence
unlink and garage authorisation undo do not count.

The date is the office day and month, with the year when it differs from the
current office year. Hovering shows the full office date and time. The column
appears on every Case queue, is not sortable, and is absent from Triage and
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
- A Case with no further Audit moves to Report sent on its primary report.
  Create audit stays available on eligible Cases and returns the Case to
  With Engineer.
- While the further Audit stands, the Case's Mark report sent takes that
  Audit report's evidence. The primary view takes the primary report's
  evidence on its own work, with no change of state.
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
  is refused while the Case lacks [what Review needs](#what-review-needs),
  or its document storage has failed.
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

**Opening**, only while the Case is Report sent and not archived:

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
  may change the category of any open or Done (non-withdrawn) query on a
  Case that is not archived, with no edit lease, expected version or reason;
  the change is recorded in the Case's history.
- While any query is open the Case reads Query and the Next action is
  **Answer query** ([case-workspace](case-workspace.md)), whatever the
  state, including after the Case leaves Report sent.
- Each open query is marked done on its own: **Mark done** on its row
  (`pegasus_case_query` mark_done), or a **Reply** with **Mark query done**
  ticked (`pegasus_mail_send` markQueryDone), which marks that message's
  query done when the reply's Sent item is observed; a reply without the
  tick marks nothing done. The Case reads Query until none is open.
- Mark done and Assign need an open query on a non-archived Case. Any staff
  role and the Automation Actor may reopen a Done query (resolved, not
  withdrawn), with no reason, while the Case is neither archived nor closed.
- Unlinking an e-mail withdraws the open query it raised and no other.
  Withdrawn queries are not listed; there is no withdraw button.
- The received query and the actual reply are kept as Case correspondence.

## Create audit

**Actions** lists Create audit for every instructed Case, including an
Inspection and a standalone Audit of either workflow. Triage has no work.
Staff with authority
to change the Case can act in Not ready, Review, With Engineer or Report
sent. No reason is needed. The command checks the lease and version, the
assigned Engineer's enabled account, and that no further Audit stands.
Held, closed, Created in error and archived Cases cannot take the action.

On a Garage authorisation & invoice Audit, **Send the final report first.**
The primary work needs a matched Sent e-mail carrying its non-initial
generation or an active report-sent mark for that generation. A PDF, the
stage, a filed invoice, an initial send, submission awaiting Sent or a
withdrawn mark cannot meet that test.

On an Inspection the **Third party insurer** the instruction named is read
first, from the primary work, with that insurer's current **Audit reports**
setting ([administration](administration.md#workflow-configuration)). Where
it withholds the Audit it refuses, whatever the Claim Source allows: Hastings
starts on "Audit not produced — Hastings rule (no audit on any Case).". Where
it does not, the Claim Source's own setting decides.

The primary work's Claim Source sets **Audit reports**
([contacts-and-access](contacts-and-access.md)). Read the current setting
for every Case, including a standalone Audit, when the action is offered
and again under the Case lock. **Do not produce an audit report** withholds
the Audit. **Do not produce an audit on Total loss** withholds it only on
Collision Engineers' own Total loss outcome for that primary work. A
third-party finding alone cannot withhold it. **Allow audit reports** or no
Claim Source adds no restriction.

**Next action** suggests Create audit beside Send report once the primary
report is stored, until an accepted send or an active mark. The Principal's
current [workflow profile](administration.md#workflow-configuration) holds two
prompts: one for Inspections and one for standalone Audits on Original
engineer report. A Garage authorisation & invoice Audit follows neither.
**Always** prompts for any outcome. **On Total loss** uses Collision
Engineers' primary outcome or the first marked original report's outcome.
A previous vehicle-history loss does not count. **Never** leaves the choice
in Actions. For Inspections the initial settings are Always for QDOS, On
Total loss for PCH and Never for Default; for standalone Audits they are On
Total loss for PCH and Never for the rest. A change reaches existing Cases on
their next read. Where the Claim Source withholds an otherwise suggested
Audit, Send report carries the reason.

Before the first report is made or when it is stale, an eligible Case offers
Create audit beside Generate report when the Principal's grid would change
the primary report. The Case's recorded outcome decides the grid row. While
that offer shows, Create audit, from there or from the Actions menu, makes no
report and opens the first report's own Report section, so the next Generate
report makes that report.

If Create audit would change an unsent primary report, it stales that work's
current generation. If the report was deliverable it also presses Generate
report for the primary work; a failed press leaves the Audit created and the
old report stale. Once any version of the primary report has been sent or may
have left, Create audit leaves it alone. An approval stays with the primary;
the replacement bytes are not approved by that earlier approval.
If a send that was Sending at Create audit later definitively fails and no
other send evidence counts, the first report Create audit left alone goes
stale when the Principal's grid at Create audit would have changed the parts
it left out. The next Generate follows the settings then in force.

Create audit makes these changes together under the Case's edit lease.

- It adds the Audit work under `a.{Case/PO}` for an Inspection or `ap.{base}`
  for a standalone Audit, replacing the leading `a.`.
- It copies Case data with provenance, the assessment (fee, damage and
  decisions), estimates with their lines, guide valuations, the applied
  Engineer's Value and report wording. It leaves third-party original-report
  fields, open AI proposals and estimate revision snapshots on the primary
  work. Files are shared. A later original-report mark, recognition or
  retype changes only the primary work's values.
- It leaves some decisions open according to Collision Engineers' own
  primary outcome. After Total loss the guide cards keep their values and
  the category stands. No valuation is Selected. Retail, Trade, Engineer's
  Value and Salvage value start empty. After Repairable, Cash in lieu or
  Contract repair it copies every repair spec with none Current. With no
  outcome it resets nothing. Report readiness lists what the Audit needs.
- It moves the Case to With Engineer, keeping its Engineer and Sign-off
  Engineer, and leaves the primary report's approval and Sent evidence with
  the primary work.
- It starts or reuses the Audit's [Box subfolder](documents.md).
- It writes one line, "Audit {Audit reference} created by {name}".

Each Audit work bills its own fee. A change prepared before Create audit
or Undo audit is stale.

### Undo audit

Anyone who may change Case data can undo the active further Audit before
its report is sent. Undo needs a reason, the work id from that view, the
current Case version and its edit lease. It is unavailable while Held,
closed or archived. A standing send, mark or operation that can still send
that report, even as the second attachment, prevents Undo. A failed or
cancelled send leaves the choice open.

Undo records "Audit {reference} undone by {name}" and the reason. The
primary work resumes its previous stage and, if Not ready, its chase
standing and reason; in any other stage nothing is chased. Its own Sent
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

The undone work leaves the views, queues, active fees, reports and sends.
History, inactive work and filed bytes remain. Retrying one of its reports
finishes filing bytes already recorded for it, and is refused where there are
none. Creating again starts a new work from the primary with the same
reference and [folder](documents.md).
A replay of any create or undo returns that operation's original result.
An old dialog cannot undo a replacement.

## Garage authorisation & invoice Audits

These steps belong to the primary work. A further Audit uses the ordinary
Audit report, with its own fee and [ULA Invoice](reports-and-sending.md#the-ula-invoice)
where due. It has no authorisation step, initial report or invoice hold.
A delayed initial-send observation cannot hold it. Changing the Repair
invoice type affects the primary report's invoice rule alone.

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
Held, closed or archived. Only the authorisation is taken back: the Case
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
| Source email unlinked | Unlinking the e-mail whose acceptance created the Case ([intake](intake.md)) | Yes |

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
  without opening the e-mail. With it ticked, the Case closes as normal and
  the page returns with the e-mail dialogue open on the Case rejection
  template for staff to edit and send immediately; rejection e-mails cannot
  be scheduled
  ([reports-and-sending](reports-and-sending.md)). A rejection reply to the
  instruction offers **Delete case correspondence**, starting ticked; staff
  can untick it. A new rejection message without an instruction has no tick.
  Closing never waits for or sends the e-mail; a refused close, Principal cancelled or no tick opens
  nothing.

### Correct principal

The only wrong-Principal correction (reason), on a Case not closed or
archived, naming an active, different Principal code.

- In one transaction the original becomes Created in error, linked to a new
  replacement Case under the corrected Principal, same type, own number. The
  original's open tasks are cancelled with the correction's reason. Neither
  identity changes; neither reference is reused.
- The replacement copies the original's primary Case data with provenance,
  recording the corrected Principal as Confirmed by staff correction. It
  starts in the state the original was created in, with no Engineer, no
  second Audit work, no Audit reference and none of the original's findings,
  estimates or valuations; a standalone Audit takes the corrected
  Principal's Audit workflow. An original report identified at intake is read
  again for the replacement, so it starts with that report's own values and
  none of staff's corrections to them. The original stays Created in error with its
  works and fields as they were.
- Refused: `PRIVATE` ("A one-off case is created from New case."), a second
  correction, a Triage Case (its Principal is fixed with its `t.` Case/PO),
  and a Case from the Principal API, which keeps its credential's Principal
  ("A Case that came in through the Principal API keeps its Principal."):
  such a mistaken instruction is closed or rejected.

### Return to work

A closed Case other than Created in error, not archived (reason). The
destination is required; Core refuses a request without one.

| Destination | Rule |
| --- | --- |
| Not ready | A fresh chase is scheduled, the reason as what is missing. What moves it on is [Readiness](#readiness-not-ready-to-review)'s. |
| Review | Refused while the Case lacks [what Review needs](#what-review-needs), or its document storage has failed. |
| With Engineer | Keeps its Engineer; with none, Unassigned. |
| Report sent | Only with retained report Sent evidence or an active report-sent mark; otherwise Core refuses. |

### Archive

- Only a closed Case (reason), once its required custody is confirmed and
  no required durable work is outstanding. An open task blocks it:
  "Complete or cancel every open task first." A second archive is refused.
- An archived Case is read-only for good: no Return to work, no edits, no
  queries; automatic association and staff Link to case never link material
  to it. Nothing is deleted; it stays viewable.

## Due by and chasing

- **Due by** is the accepted inspection deadline (the instruction's
  inspection date, not the Case's [Inspection date](#inspection-date)) unless
  staff set one. Clearing that restores it. A further Audit keeps the
  primary work's deadline.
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
An open task blocks only Archive; Correct principal cancels the original's
Scheduled and open tasks; after-send tasks start at
[Report sent](#report-sent), after which the Next action lists the open
tasks.

- **Scheduled.** A task can be added for a stage: Not ready, Review, With
  Engineer or Report sent (Held and the closed states cannot be chosen). It
  is Open at once when the Case is at that stage or past it (Not ready before
  Review before With Engineer before Report sent); otherwise it is Scheduled
  and opens in the save that moves the Case into that stage or beyond it. A
  Scheduled task is not an open task: it blocks no Archive and is not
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
| Not ready | Review | Nothing missing holds it, no Engineer (automatic) |
| Review, no Engineer | Not ready | Its document storage failed (automatic) |
| Review, With Engineer | With Engineer | Assign Engineer or Take; from Review also the start-work command |
| Not ready, Review, With Engineer | Held | Place on Hold |
| With Engineer (garage Audit) | Held, "Awaiting repair invoice" | Initial report's send accepted (automatic) |
| Held | Previous state, or on from Not ready; from Review with no Engineer, Not ready while its document storage is failed | Release Hold; for the repair invoice hold also a confirmed Repair invoice |
| With Engineer | Report sent | Report Sent evidence linked or report marked sent |
| Report sent | With Engineer | Return to Engineer |
| With Engineer, Report sent | Review | Return to Review |
| Not ready, Review, With Engineer, Report sent | With Engineer | Create audit on an eligible instructed Case |
| Not ready, Review, With Engineer | Primary work's standing | Undo audit (reason), before the further report is sent |
| Not ready, Review, With Engineer, Held | Principal cancelled, Collision Engineers rejected | Close case |
| Any open state | Created in error; Source email unlinked | Correct principal; unlinking the e-mail that created the Case |
| Closed (not Created in error), not archived | Chosen stage | Return to work |
| Closed | Archived | Archive |
