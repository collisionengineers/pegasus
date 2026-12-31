# Case workspace

The Case page at `/Cases/{id}` is where staff read and work one Case: its
facts, the Engineer's findings, the report, files, notes, tasks and queries.
The Automation Actor, and staff through a connector or signed in from Pegasus
Desktop, change the same record through the same Core commands and the same edit lease. This doc
says what the page does and how the edit lease guards every change.
Lifecycle is in [cases](cases.md), findings in
[findings-and-settlement](findings-and-settlement.md), estimates in
[estimates](estimates.md) and sending in
[reports-and-sending](reports-and-sending.md).

A Case with outstanding scheduled e-mails has a **Scheduled e-mails** link
and count in its ribbon, opening Files → Correspondence.

## In short

- One scrolling page of sections, Queries last; every section can always be
  read.
- Editing is one page-wide session over one edit lease; every change saves
  as it is made, and Done ends the session.
- One Actions menu offers only what Core permits; Next action names the one
  next step.
- A second editor asks the holder to hand over; after 45 seconds unanswered
  the member of staff who asked may Take over anyway. Staff take over an
  Automation lease at once. A Vehicle images record is asked for the same
  way.
- Every change carries the lease token and the version loaded; a superseded
  lease, or a save over a value the system filled after the page loaded, is
  refused and nothing is overwritten.

## Sections

A Triage Case at the same address renders the Triage Case page instead
([intake](intake.md)).

| Section | Domain rules |
| --- | --- |
| Case details: Case, Claim source and Principal cards, Accident circumstances | here |
| Claim: the Claimant card | here |
| Original report | here |
| Inspection details | here |
| Vehicle, with Damage and Valuation inside it | [vehicle-checks-and-valuations](vehicle-checks-and-valuations.md), [findings-and-settlement](findings-and-settlement.md) |
| Repair Spec | [estimates](estimates.md) |
| Decisions | [findings-and-settlement](findings-and-settlement.md) |
| Report | [reports-and-sending](reports-and-sending.md) |
| Files: Documents, Images, Correspondence | [documents](documents.md) |
| Notes: Notes and History tabs | here |
| Queries | here; query lifecycle in [cases](cases.md) |

- Damage and Valuation have no section-row link of their own; Vehicle's
  covers them. Original report appears only on a standalone Audit of an
  original engineer's report, never on a Garage authorisation & invoice
  Audit; once that Case has its second Audit it is on the
  [primary view](#inspection-and-audit-views) only. Tasks is a dialog, not a
  section ([Tasks](#tasks)).
- `?section=` jumps to a section in one movement, made at once, with the
  section under the section row. A jump to a blocker's field outlines the
  field and centres it only when it lies more than half a screen down its
  section, so the page never backs into the section before.
- On a phone the ribbon scrolls away and the section row stays, as one button
  that names the section in view and opens the list of sections. Facts read two
  to a line and are edited one to a line. Without script the links stand in the
  page.
- Reading and editing show the same fields in the same places. Each value
  carries its source tag (Extracted, AI, E-mail, Lookup, Matrix, Principal,
  Principal API, Automatic, Photo link, Triage) in both modes, a staff value none, and keeps it until staff
  change the value ([intake](intake.md) owns provenance).

A Case save lands only in Not ready, Review, With Engineer and Report sent;
there every section edits under the lease, the Engineer sections (Damage,
Valuation, Repair Spec, Decisions, Report) by every enabled staff role. Core
refuses a save in Held and in a closed state ("The Case
cannot be saved in its current state."). On a closed Case, **Edit Case** and section-head
**Edit** are absent. On a Held Case, an edit session is for Files (documents,
tags and **In report**) and scheduled chases only: Case fields, Engineer
sections, section-head **Edit**, image preparation (Crop, Rotate, order, drag
and Full page) and the DVLA/MOT lookup are absent or read-only. An open query
is a mark, not a state.

## Ribbon and aside

The ribbon shows the Case/PO as the heading, the
registration, claimant, Principal and Engineer; chips for the state ("Held ·
review on {date}" when a hold has one), the Case type, "{name} is editing"
while a colleague holds the lease, and the Engineer's recorded outcome,
roadworthiness and repair cost as a share of the Engineer's Value; Original
case or Replacement case on a corrected Case ([cases](cases.md)); Edit Case,
or Editing with its status word (Saving…, Saved {time}, or why the last
change failed) and Done; Send photo link, absent on a closed
Case and while photo capture is off ([photo-capture](photo-capture.md));
and the Actions menu.

- With no Engineer an open Case reads "Unassigned" and a Report sent or
  closed Case "Not recorded"; the Cases list's quick detail reads "Not
  assigned".

The aside holds **Pinned notes** first while a note is pinned
([Notes](#notes)); **Views** once an Inspection + Audit or standalone
Audit Case has its Audit; **Linked cases** while a Triage Case is linked (its `t.` Case/PO,
state and current finding); **Figures** (Repair cost inc VAT, Engineer's
Value, Repair cost of value); **Original report** on the created Audit's
view;
**Next action**; and **Report not ready** while anything is outstanding.
On a phone Next action comes first, above Pinned notes.

### Next action

AI drafts ready on the Case come first, each with its action. Then one step.
On the [primary view](#inspection-and-audit-views) it is the primary
report's own, a Held Case included; otherwise the first that applies:

1. Closed: none, and no card unless something else shows.
2. An open task that takes over Next action, except on a Held Case, whose
   step stays the hold: the task is the step in place of every step that
   follows, its description with Complete (when tasks may change; returns to
   the Case without opening the Tasks dialog) and a link to the Tasks dialog.
   With several, the oldest is the step; on Report sent the open-tasks list
   below omits the task already drawn as the step.
3. Review, or With Engineer with no Engineer: Assign Engineer, opening the
   Actions menu's dialog, with Take beside it while Unassigned; named with
   no control where the menu does not offer it.
4. In Not ready the step names only the first outstanding Case requirement,
   for example “Claim reference missing”. Saving that field advances the
   step to the next missing item. With none outstanding the state gives its
   own step. Held: the hold, whatever requirement is outstanding: the state
   chip's text with its review date ("Held · review on 24 Sep"), the reason
   the hold was placed with beneath it, and Release Hold, opening the
   Actions menu's dialog (named without it while a colleague edits). The
   [repair invoice hold](cases.md#garage-authorisation--invoice-audits)
   also offers Upload after it, opening Upload for this Case as Add evidence
   does, where the Repair invoice that releases it is filed.
5. An open query: Answer query, whose control is Reply (composer opened with
   Mark query done ticked) when the oldest open query came by e-mail and
   staff mail is available, else Mark done.
6. Report not ready: its first blocker. On a Garage authorisation & invoice
   Audit With Engineer with an Engineer, Authorise garage comes first, with
   one Mark done that posts at once with no dialog or reason (named without
   it while a colleague edits).
7. Generate report until the report is stored or storing. It reads
   Generate initial report while the report the Case would make next is an
   [initial report](reports-and-sending.md#the-initial-report). Create audit is
   not offered with this step.
8. Stored or storing, not sent: on an Inspection + Audit Case with no Audit,
   or an unpaired PCH standalone Audit Case on the Original engineer report
   workflow whose primary original report or Collision Engineers' outcome is
   Total loss ([cases](cases.md#create-audit)), Create audit with Send report
   beside it; otherwise Send report, which reads Send initial report while
   the report is one. While editing
   Send report opens its dialog; reading, it jumps to Report. Where the
   Case's Claim Source withholds the Audit ([cases](cases.md#create-audit)),
   Create audit is not the step: Send report is, with one line beneath it,
   "Audit not produced — {Claim Source} rule (no audit on Total loss)." or
   "(no audit on any Case).".
9. A send accepted since the Case last came back to the engineer ends the
   send step for that work, even before the Sent poll links it. A linked
   Sent item or an active report-sent mark also ends the step. [Return to
   Engineer](cases.md#report-sent) clears the current work's link and leaves
   a mark in place. With the revised report stored and no mark, the Case
   offers Send report again.

- A requirement or blocker step shows what is missing, its source and why,
  with one control to where it is cleared. A link to a field outlines it
  and focuses it while editing.
- The Damage markers step has **View images** beside its control once an
  image can be read, opening the window Pop out opens.
- Once Report sent is recorded, and on a closed Case,
  open tasks follow the step, oldest first: each description opens the Tasks
  dialog, and each task offers Complete in one press (when tasks may change;
  returns to the Case without opening the dialog). A cancellation message
  linked to an open Case adds Cancellation received with Open message.
- A stale generation adds the dismissable warning "A newer fact changed
  after this generation. Generate again before delivery."
- The Cases list's Current work names the same step
  ([work-centre](work-centre.md)).

### Report not ready

- Lists everything outstanding, the step's item included: every outstanding
  [Case requirement](cases.md#readiness-not-ready-to-review), then the
  remaining report blockers under the section that clears each. A field
  missing from both appears once, as a requirement. Each link shows its
  source and why it is outstanding.
- Headed "Report not ready" while a blocker remains, else "Outstanding
  requirements".
- Rows run in page order, section by section, then by where the clearing
  field sits; a blocker no section clears comes last under Accounts (a link
  only for an Administrator).
- Claimant name links to Claim. Claim reference and Incident date link to
  Case details. Registration, make, model and mileage link to Vehicle.
  Inspection address links to Inspection details. Images missing links to
  Case details. Original report missing and External estimate missing link
  to Files. A missing Overview or report image opens Files on Images.
  The fee lines open Report on Fee.

## Actions menu

- Offers only what Core permits for the state and viewer, in and out of a
  session. Create audit alone is always listed on an Inspection + Audit or
  Audit Case, greyed with Core's refusal on hover when refused (the Claim Source's
  rule reads as that same line). Undo audit is offered only while Core allows
  it, with the same Case authority.
- Inside a session an item keeps it: the page holds the next lease and stays
  editing, unless the action closed the Case. Outside one it runs
  under a lease claimed for that action and consumed by it; a refused or
  abandoned action frees it.
- While a colleague holds the lease only Tasks, Log query, Send chaser and
  Send photo link remain.

| Item | Offered | Asks |
| --- | --- | --- |
| Assign Engineer | Review, With Engineer | Eligible enabled staff (the viewer first, "Name (you)") or Unassigned |
| Tasks | Always | |
| Case alerts | Not closed, and no colleague editing; no lease ([Case alerts](#case-alerts)) | Alert text |
| Mark report sent | With Engineer, assigned Engineer and a current report, not an initial one, stored or storing; either the current or primary report view | Channel; approved sending mailbox for E-mail; choose among matching detected e-mails when several exist |
| Log query | Report sent | Channel (E-mail, Phone, WhatsApp, Other), Category (TPI Query: PAV, Salvage, Repair Costs, Consistency; Client Query: PAV, Salvage, Repair Costs; Miscellaneous), details |
| Return to Review | With Engineer, Report sent | Reason |
| Return to Engineer | Report sent | Reason |
| Undo garage authorisation | Authorised Garage authorisation & invoice Audit, not closed or Held; a current initial report goes stale | Reason |
| Return to work | Closed other than Created in error | Destination stage, reason |
| Unlink report evidence | With Engineer with Sent evidence recorded, as Core allows ([cases](cases.md)) | Reason |
| Remove report sent mark | With Engineer after Return to Engineer, where the work has an active mark | Reason |
| Send chaser | Not closed, staff mail available; no lease ([reports-and-sending](reports-and-sending.md)) | |
| Record chase | While editing, with a chase scheduled ([cases](cases.md)); recording it ends the edit session | Recipient, channel, content, outcome |
| Place on Hold / Release Hold | Place on Hold: Not ready, Review or With Engineer; Release Hold: Held | Reason; optional Review on date |
| Correct principal | Not closed, where the Case's origin allows | |
| Create audit | Inspection + Audit or Audit Case; lands on the Audit view, or on the first report's Report section when Next action is Generate report and the Principal's grid would change that report. The dialog states the Case/PO, the [Audit reference](cases.md#create-audit) and the Engineer. When it will replace the unsent first report, it says "This replaces the unsent first report." | Nothing |
| Undo audit | [An Audit whose report is not sent](cases.md#undo-audit), while the Case is open and not Held. Returns to the primary work. When it will replace the unsent first report, it says "This replaces the unsent first report." | Reason |
| Close case | Outcomes Core permits | Outcome, reason; "E-mail the Principal" for Collision Engineers rejected |

## Editing and saving

- Edit Case, or an editable section head's Edit, enters one page-wide edit
  mode without moving the page.
- A cell saves when it is left; a composite editor (Repair Spec grid,
  Damage plan, Valuation calculator and cards, Report wording) when focus
  leaves it or after a short pause. Ctrl S saves now; without script the
  ribbon's Save now is the save.
- Each save is the one Case save: Case fields, Repair Spec, guide cards and
  valuation calculation together under one version. Nothing else has a save
  of its own, and an unchanged spec or card is not rewritten.
- One save is in flight at a time; a change made meanwhile saves when it
  lands. An action (Done included) or a link away waits for it; Refresh
  during a save is declined. A refused or unconfirmed save stops what waited. A
  value the browser cannot accept is not sent; the status word says so.
- A save's answer redraws the ribbon, notices, aside and dialogs and carries
  the version, token and key the next save sends; nothing reloads. A save
  that landed while the Case moved on as its answer was read is still
  confirmed as saved: that answer keeps the page's aside and names the
  save's own version on every form, so the next save reconciles what system
  work changed meanwhile, and the page catches up, aside included, once the
  Case reads as it stands.
- The server acknowledges a save separately from its page redraw. If the
  redraw fails, the save stays confirmed, the page says once "Your change was
  saved, but the page could not be refreshed. Reload the page to see it."
  and each heartbeat reads the Case again until a read succeeds. A press that
  was waiting for that read is not carried out, and the page says "The server
  could not confirm the action." instead. If the answer is lost, the page
  checks the save's operation key up to four times. It never resends that
  save. After confirmation it reads the Case once to catch up. If the check
  was inconclusive or the read failed, the next change needs a fresh Case
  read before it can save. The heartbeat continues after those checks end.
  If the heartbeat or edit watch reports a lease change, the page reads the
  Case once. If someone took over, editing ends and the values stay on
  screen to copy.
- If the answer to a changed Repair Spec is lost, the page cannot match
  the posted rows to saved lines. It marks the estimate unconfirmed and
  leaves it out of later saves, including on tab close. Other sections can
  still save. Anything waiting for that save stops. Pressing Done again
  ends editing and discards any unsent estimate changes. Edit then draws
  the saved estimate and allows changes again.
- Done ends editing and releases the lease.
  Leaving the Case by a link lands any unsent change, ends edit mode and
  releases the lease; a link within the Case keeps editing. Closing the tab,
  Back or a typed address sends an unsent change as the page hides, with no
  prompt, and the lease lapses by server time.
- A Case save needs no reason; holds, releases, corrections and a return to
  engineering record one. A session leaves one History entry naming every
  field it changed.
- A document action (tag, New tag, In report) posts in place and redraws its
  tile; the other sections follow as after a save.

### Refusals

- A refusal refuses the whole save, keeps every typed value, says why in
  the status word and a notice, and the next change tries again.
- A save over a newer value shows "Your change was not applied" with each
  proposed value beside what the Case now holds; nothing is merged or
  forced.
- A refused value shows Core's sentence, prefixed by the field's label when
  it names none ("Vehicle registration: The value cannot exceed 20
  characters."). An unreadable value reads "{Field} is invalid." ("Mileage
  is invalid."), after "The mileage unit is invalid." for the unit.
- A decision's partner field (salvage category and value, the unroadworthy
  reason, the contract sum) is a readiness item, never a save refusal.
- Changed report wording saved while the report cannot be projected refuses
  that whole save and stays on screen; later saves leave it out, so they
  land, until the Case draws its blocks again and the page sends it once more,
  or the Engineer changes it again
  ([reports-and-sending](reports-and-sending.md)).

### Catching up

- System work moves the version under the session without ending it. When
  a save's answer or the heartbeat shows the Case moved on, or a save is
  refused or unconfirmed, the page catches up once nothing is in flight.
- It redraws the ribbon, notices, aside, closed dialogs and every section
  holding no unsent value, keeping the place, focus, typing, open menus and
  the aside's scroll. If a colleague now holds the Case, every section stays
  as it is so typing can be copied.
- A guide card's notice survives a redraw. It goes when Get valuation is
  pressed again, a calculation succeeds or editing ends, or when the redrawn
  card holds figures or the save recorded the calculation.

### Field rules

- The page and the Automation tool share the Case save: an omitted value is
  unchanged, an empty one clears. The page posts every field it shows.
- A control posted as an untouched Case reads it, over no recorded value,
  records nothing and is not named in the save's history line: the damage
  markers and impacts empty, Skip impacts off, and each report content
  switch at its default (Disclose guide source, PAV commentary and
  Include unrelated damage off; Include statement of truth and Desktop
  Assessment on). A switch staff change is recorded.
- Emptying a box records that staff cleared it: it stays empty, and the
  extracted or looked-up value is then neither shown nor used (mail linking,
  Recent cases search and the estimate fallback included), though history
  keeps it.
- Due by is the exception: staff's override of the instruction's deadline;
  emptying it brings the instruction's deadline back.
- System mileage sources follow the work's
  [mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage).
  An explicit staff clear stays empty. An unchanged mileage posted by an old
  page does not undo a system fill; an explicitly typed value is staff's,
  even when it matches an existing number.
- In edit, the Mileage source is a list of the figures kept for the car,
  Custom first; a picked figure is staff's choice and keeps its source, and
  the Create Case screen offers the readings
  found the same way
  ([Mileage source list](vehicle-checks-and-valuations.md#mileage-source-and-the-report-sentence)).

## Section rules

### Case details

- Case card: Claim reference (the Principal's claim number; Our ref is the
  immutable Case reference on the ribbon), Incident date, Instruction date,
  Created date, Due by,
  Sign-off Engineer, the mailbox and time a report was sent, and the derived
  Matter line (nature of incident, claimant, incident date).
- Instruction date is a date, with no time
  ([Instruction date](cases.md#instruction-date)).
  Staff change it in the Case form; a Case always has one, so an emptied box
  changes nothing. In the primary view of a Case that has its Audit it only
  reads.
- [Created date](cases.md#created-date) stands beside it, greyed and uneditable, with its date and time.
- Due by shows staff's date, else the instruction's deadline. Overdue shows
  beside it only on an open Case (Not ready, Review, With Engineer, Held),
  from the persisted due instant under the Work Centre's rule, so it can
  show beside a future Due date.
- Sign-off Engineer shows who will sign the report, the default signer
  included, even on an untaken With Engineer Case; it edits with the Report.
- Claim source card: the Claim source, chosen from active Claim Sources with
  those linked to the Case's Principal first under its code and the rest
  under "Other claim sources"; nothing is hidden, and Create case orders it
  the same way. An inactive recorded source keeps its option.
- Contact phone and e-mail are copied from the chosen source; Contact name
  is typed on the Case, and a name a Case already copied stays. A page save
  changing the source ignores the posted contact boxes (they are the old
  source's); an Automation call naming a source and a contact applies that
  contact, and refuses a contact when the Case has no source.
- The Claim source's every-case notes (read-only, absent when none) stand
  beside this Case's Claim source notes; a panel headed "Principal" holds
  the Principal's every-case notes beside this Case's Principal notes. The
  Triage Case page shows the Principal's notes too. Accident circumstances
  closes the section.
- A Principal form's
  "Contact details if not client" stays extracted and fills no Case field.

### Claim

The Claimant: name, contact, address and **Claimant VAT registered** (—, Yes
or No). Anyone who can edit the Claim can set it. An instruction's recognised
VAT wording fills the choice; unrecognised e-mailed wording leaves it empty.
The same choice supplies the Valuation calculation. **In hire** records whether the
claimant's vehicle is in hire. Staff set it with the other Case facts (Not
told, Yes or No); it carries no source tag, a Case never set reads Not told,
and it is read-only wherever Case facts are. Sending rules read it
([reports-and-sending](reports-and-sending.md)).

**Third party insurer** is filled by intake alone, with a recognised
insurer's name (Hastings is the one recognised) and the source tag of the
instruction it came from. An insurer not recognised, or none, leaves it empty.
Staff neither type nor change it, in or out of an edit session, and no tool
writes it; `pegasus_case_get` reads it ([automation](automation.md)). On
Inspection + Audit Cases, Create audit reads it: Hastings withholds the Audit
([cases](cases.md#create-audit)). No report prints it.

### Original report

- Author, date, roadworthiness and repairable status of the original report,
  edited in the session. Authors are offered from Core's third-party report
  profiles, others typed; a new firm is a code change.
- A filed report fills them, read from the file, never the e-mail: at
  acceptance from intake's reading of the retained report; when files reach
  an open Audit listing Original report missing and exactly one is a
  recognised report (none, several or an unreadable one records nothing,
  except as [documents](documents.md#original-report) says for a scan that
  held intake back); for a scan once its OCR completes; and on Mark as
  original report.
- A fill is tagged Extracted, lands only on a cell nobody recorded on
  purpose and never clears one. A cell stays blank when the report prints
  nothing, two values, or a word its list lacks. Repairable status never
  reads Cash in lieu or Contract repair, and alone falls back to the intake
  verdict (literal wording or the Principal API's declared verdict) when the
  report prints no outcome; when the two disagree a later report fills
  nothing.
- The report's date is also the Audit's
  [Inspection date](cases.md#inspection-date), tagged Extracted: the same
  readings fill it, in place of a date the instruction or an earlier report
  gave, never one staff typed, set or cleared.

### Inspection details

- Inspection type is Image Based Assessment on every Case; nothing posts it.
- Inspect at offers Image Based Assessment, Claimant address, Repairer
  location, Storage location, the address of any active confirmed Repairer or
  Claim Source contact whose WhatsApp chat supplied Vehicle images that
  completed a merge into this Case (named by contact and type, and both when
  two supplied images), the Principal's reviewed locations, previous addresses
  for this Principal and Manual entry; an option with no value on the Case is
  not listed. A Case with no merged WhatsApp images gets no Image Source
  option, and the Case's own Claim Source alone is not offered here. The pick
  is not stored: the page matches the recorded address, the first match
  winning.
- When a merged WhatsApp Image Source holds an address that differs from the
  Case's recorded physical inspection address, Inspection details shows the
  one-line notice "Merged images came from {sources}, whose address differs
  from the recorded inspection address." (cleared live while editing if staff
  pick or enter a matching address). Nothing changes by itself, a settled
  address is never rewritten by a merge, and the Automation never accepts the
  Image Source address.
- Manual entry focuses the address box with its text selected and saves
  nothing until an address is typed.
- Inspect at stays empty when no place came with the instruction unless
  logic can fill it; an always-Image-Based-Assessment Principal fills it
  ([principals](principals.md)). Changing it is an ordinary edit, recorded
  in history, with no reason.
- Repairer: those linked to the Principal first under its code, the rest
  under "Other repairers". While a directory Repairer is linked its name and
  address boxes save as this Case's own; a save keeps the link without
  recopying, and an inactive linked Repairer keeps its option.

### Vehicle, Damage, Valuation and Decisions

- A mileage with no stated unit is in miles, shown as Miles and recorded as
  the default. Changing only the unit while a mileage is present makes that
  figure, in the chosen unit, the staff figure
  ([mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage)). A unit chosen with no
  mileage saves nothing but stays chosen; a typed mileage saves both, and a
  reload before then returns to Miles.
- Lookup-only facts are read-only. **Look up DVLA & MOT** opens a dialog
  comparing the Case with DVLA and DVSA, row by row, and puts none of their
  values on the Case until **Use selected**. The press also checks the Case's
  mileage against the MOT history it brought
  ([mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage)).
  A press looks up the registration typed in the box and waits for that box's
  save; the dialog is answered in place, and without script by
  `?dialog=vehicle-lookup`.
- Leaving the registration cell with a changed value asks "Change the
  registration?" before the save is sent: Change registration saves it and
  clears the vehicle details, valuations and Experian check, Cancel puts the
  saved registration back and stops anything that waited for it. Look up DVLA
  & MOT or Done pressed straight from the changed cell waits for the answer.
  Without script the Save refuses the change and the page asks, by
  `?dialog=registration-change`
  ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md#the-lookup-dialog)).
- Damage's Incident narrative is read-only. A markers blocker jumps to the
  plan, an impacts blocker to the impact rows.
- Get valuation fills its card in place. Clicking a card holding a retail
  (or Enter or Space on it) chooses it, and the next save records the
  calculation and writes Retail and Trade from it.
  A save is refused when the Engineer's Value does not match the chosen
  card's figure. Adopting Brego or a prior total loss deduction automatically
  ticks and fills PAV commentary (source tag Automatic, updated or cleared when
  later adoptions or Engineer's Value changes supersede it) while staff or
  Automation have not edited, emptied or unticked it; an Experian write-off pre-selects −20 %
  Previous total loss when no valuation has been saved yet and clears on a
  registration change
  ([findings-and-settlement](findings-and-settlement.md),
  [reports-and-sending](reports-and-sending.md)). AI market research returns
  without the lease and never ends the edit.
- While editing, the unroadworthy reason shows the sentence's fixed opening
  greyed before the box; reading shows the whole sentence; a bank wording
  put into an empty box is not capitalised.

### Repair Spec

- Import (keyboard-reachable) or a file dropped on the section takes exactly
  one supported PDF, XML or JSON. From read mode the server claims the lease
  against the posted version first. A dropped file already in Files, and a
  Documents row's Import as repair spec, import the stored file with no
  second copy.
- Glass's opens its window on the press, on its waiting card, and posts the
  launch into it only after any unsent change has landed; a refused or lost
  save makes no provider request.
- Send to AI creates an Estimate job; it is not shown without an Engineer's
  Value.

### Report

- Image use, order, rotation and crop live on the image tiles in Files.
- The card reads "No generation yet.", then "Generated" with date and time
  and one chip: Stored, Storing, Storage failed, Not confirmed or Not
  generated. Once stored or storing it offers Open report (opened in the
  viewer by itself once after Generate report), Open fee note and Garage
  figures ([reports](reports-and-sending.md#generating-a-report)).
- A document recorded on its way to Box is treated as a stored one for
  everything the page offers and says after a press (operator, 19 December
  2026: "Yes, as before"); only its chip reads Storing. The press reads
  "The report was generated." (or "The Repair Spec was generated.", "The
  images were generated."), and Generate Repair Spec, Generate images and
  Generate report's follow-on for an outstanding fee note, ULA Invoice or
  required companion are offered as for a stored report. Only a press with
  a document custody could not account for warns "The report is still being
  filed to Box."
- Generate report is offered in and out of edit mode when nothing blocks;
  while something blocks the head reads "Not ready".
- For an [initial report](reports-and-sending.md#the-initial-report) the
  card is headed "Initial report", and Generate and Send, with the Send
  dialog's title and button, read Generate initial report and Send initial
  report.

### Files

- Documents, Images and Correspondence tabs, all in the page; when WhatsApp is
  configured, a fourth **WhatsApp · N** tab loads linked messages and the
  **All from contact** feed lazily, each message with its delivery, edit and
  reaction marks as on the WhatsApp page. A picture still held by a Vehicle
  images record or Unidentified item links to its reference. On a
  standard Case that feed's **Link to Case** carries an unticked **File ready media to Case**
  choice (tickable while editing an open, non-Held Case, with a ready-file
  count line and outcome notice; shown disabled without an edit session or on a
  closed or Held Case; omitted on Triage;
  [whatsapp](whatsapp.md)). Add evidence
  opens Upload for this Case. When a picture was left out, follow the
  Files notice to [review each picture on Upload](intake.md#duplicate-pictures-on-upload).
- When one or more [pictures already on the Case](documents.md#images-already-on-the-case)
  arrive by e-mail, photo link, Vehicle images or an Unidentified item,
  History shows “A duplicate image was found.” once for the arrival.
  The same applies to a Triage copy, Automation and Principal API filing.
  The line appears on the destination's own timeline, including a Triage
  Case's History. A merge started by staff has the same line and no
  Upload controls. WhatsApp leaves out repeats silently.
- Documents, while editing: remove; Change type (type and reason, posted at
  once under the session's lease); Mark as original report on an Audit
  listing Original report missing; Import as repair spec on a confirmed file
  read as an estimate.
- Images: while the lease is held a tile offers In report (posted at once,
  so readiness reads it without a save), order, Tag, Crop, Rotate and Print
  on its own page.
- After [Vehicle images merges](image-intake.md#pairing-and-merge),
  Images keeps a link by Image reference and a Summary with the record's
  registration, Registered time, Principal and source. Read the original
  and its custody, the chat's contacts, senders and Suggested Principal,
  or the photo link's firm and customer there. Follow the reference for
  the record's own History. Once filed, the prepared photographs appear
  once in the Case gallery. Other files go to Documents.
- A linked source e-mail, including an uploaded .eml, appears in
  Correspondence. The record's [linked chat](whatsapp.md#case-links)
  appears under WhatsApp, including messages around the photographs.
  These messages have the same paging and actions as any other link.
- Take snapshot: on a Case that is not closed, a confirmed MP4
  or MOV in the viewer offers Take snapshot, in or out of Edit mode, without
  waiting on or ending any lease. The frame files as a JPEG Image, in the
  report by default, named `{video-stem}-frame-{mm}m{ss}s.jpg`; the video
  stays open, and the page says "Snapshot added to Images." or "The video
  snapshot could not be saved." Taking a snapshot is a deliberate filing.
  The frame counts in later checks for duplicate pictures.
- Pop out opens the images in one window per Case, `/Cases/{id}/Images`; it
  holds no lease and posts nothing. Zoom is exactly twice the fitted displayed
  image or selected crop.
- Correspondence lists every e-mail linked to the Case; the subject opens
  the message dialog over the Case, where Reply, Reply all and Forward
  compose. Once the report is sent a received row with no query offers Open
  query (opening a compact dialog that asks for the query's category;
  [mailbox](mailbox.md)).

### Notes

- A Notes tab (every Case note) and a History tab (every other history
  entry, report downloads and previews included), each with its count. The
  note box sits above the tabs and needs no session, and the section opens
  on Notes. A chase reads back on History.
- Notes includes entries from every Vehicle images record merged into
  the Case and the Unidentified item each came from. An Unidentified
  item linked straight to the Case contributes its notes while that link
  stands. Each note keeps its writer, time and text. The Image or
  Unidentified reference opens its source at Notes. The Case reads the
  originals alongside its own entries before counting and paging. A group
  with several receipts contributes each note once. No note is copied.
  Only a Case's own notes can be pinned.
- Newest first, a heading per day, each entry's time, actor and words. A
  reason equal to its label is printed once; no label is rewritten. An entry
  by the Automation Actor carries the AI tag; actor names are unchanged.
- 50 entries a page, Newer and Older, no ceiling. Both lists are in the
  page; script shows one, the `#` part remembers it, and without script both
  show.
- Notes has no Record chase button: it is an
  [Actions menu](#actions-menu) item.
- A Case note can be pinned as it is added (**Pin to sidebar**, beside Add Case
  note), or pinned and unpinned by the pin at the end of its row, without a
  session. The pin is filled while the note is pinned; its word, **Pin** or
  **Unpin**, names it and shows when it is pointed at or focused. A pinned row
  carries a navy bar and the word **Pinned**. A closed Case takes
  no pin or unpin. History records each, with the note's text. The Automation
  Actor pins and unpins through its tool and adds a note pinned (operator,
  21 December 2026: "Allow the Automation Actor").
- While a note is pinned, **Pinned notes** is the first card in the right
  sidebar (after Next action on a phone), standing out by a navy edge and a pale navy heading (no amber and
  no warning triangle, which are the alerts'), newest pinned first. Each note
  is headed by its writer and when it was written, beside the pin that unpins
  it. A note longer than five lines (three once the sidebar folds) is cut,
  with **Show more** and **Show less**; without script it reads whole. A list
  longer than the card scrolls inside it. At 1440px and narrower the card
  takes the full width. With nothing pinned the card is absent.
- A pin or unpin is said by a toast alone; a page without script shows the
  notice. Unpinning offers **Undo** for eight seconds, longer while it has the
  focus or the pointer; Undo pins the note again, so it goes to the top. For
  one second after an unpin from the card another mouse press on a card pin
  does nothing, so a double click cannot unpin two notes. A keyboard unpin
  lands on Undo from the card, and stays on the row's pin in Notes.

| History entry | Words |
| --- | --- |
| Assign Engineer | "Taken by {name}", "Assigned to {name}" or "Set to Unassigned" |
| Document type set | "Document type changed" |
| Original report recorded | Its reason alone: "Original report: {file}" |
| Sent-mail tidy | "Case e-mails moved to Deleted Items", "Case e-mails not moved", "Instruction moved to Deleted Items", "Instruction not moved", each with its count sentence, also on a Triage Case's page ([mailbox](mailbox.md)) |
| Take over | "Edit lease taken over from {name}." ("from AI." for the Automation Actor) |
| Hand-over | "Edit lease handed over to {name} at their request." |

### Urgent mark

Case Actions offers **Mark as urgent** or **Clear urgent mark** to staff under
the same conditions as Case alerts, without taking an edit lease. The
Automation Actor marks and clears the mark through its tool under the same
conditions. A marked
Case has a persistent **Urgent** banner. History says **Case marked as urgent**
or **Urgent mark cleared**. When the report is sent the mark clears with the
existing sent entry, with no extra line. The Cases list shows the marker and
has an **Urgent** filter.

### Case alerts

- Any member of staff, and the Automation Actor through its tool, raises,
  acknowledges or cancels an alert (up to 500 characters); none takes a lease.
  An active alert is owed to each person, the raiser included, until that
  person acknowledges it. Cancel removes it for everyone, on one press.
- The Automation Actor's acknowledgement counts for itself alone (operator,
  21 December 2026: "Itself alone, migration approved (Recommended)"): it is
  kept by actor kind and subject, so its own `acknowledgedByYou` is true across
  the sessions of that client, and it never acknowledges for a person. Every
  member of staff is still shown the alert until they acknowledge it or it is
  cancelled, and "{n} of {m} staff" counts enabled staff only. A connector or
  Pegasus Desktop acknowledges for the signed-in person.
- Opening a Case with an active alert the signed-in person has not
  acknowledged opens the **Case alert** pop-up on page load (oldest first,
  initial focus on the heading, amber banner, **Cancel alert** and
  **Acknowledge**). Closing the pop-up dismisses it until the page is next
  loaded; in-place redraws, commits and catch-up polls do not reopen it. The
  raiser is shown their own on their next load, not as they raise it.
- **Generate report** and **Send report** first show **Check the Case
  alerts**: every active alert, acknowledged or not, oldest first, read at the
  press, with **Go back** and a button reading as the one pressed does. It
  warns and never blocks; going on records nothing and acknowledges nothing.
  - Send report is checked before the e-mail is composed, from the Report
    head and from either Send report in Next action; a composer reopened
    after a refused send is not asked about again.
  - Generate report is checked each time it is pressed, once any change not
    yet sent has been saved; **Go back** generates nothing.
  - With no active alert, or when the alerts cannot be read or are not
    answered within five seconds, the press goes straight on.
  - Not checked: Generate Repair Spec, Generate images, Preview draft, Mark
    report sent, Send chaser and replies. Automation sees no check. The check
    is the page's own: without script, Generate report posts unasked.
- **Actions → Case alerts** (carrying the active count `Case alerts (n)` when
  non-zero) opens the lazy-loaded **Case alerts** dialog with the compose row,
  the active alerts table (`Alert`, `Raised`, `Acknowledged` as "{n} of {m}
  staff" over enabled staff accounts that can open Cases), and the past alerts
  table (`Alert`, `State` with cancellation actor and time). No ribbon mark is
  shown.
- A closed Case takes none of these and shows no pop-up. While a
  colleague is editing, an alert can be acknowledged only (**Cancel alert** is
  omitted from the pop-up and **Case alerts** is omitted from Actions).
- History records raise, acknowledge and cancel, with the alert's text.

### Tasks

- The Actions menu's Tasks dialog (each open task in Next action opens it
  from its description too, and its Complete finishes it in place when tasks
  may change). Tasks belong to the Case, so both views show one list; a post
  returns with `?dialog=tasks`.
- Open tasks first, then Scheduled ones (amber for Open, navy for Scheduled,
  green for Completed, neutral for Cancelled). Each row names the task (with
  a **Next action** chip while Open or Scheduled and set to take over), its
  **When**, its assignee and its state. An open task offers Complete, Cancel
  task and Assign (enabled named staff); a Scheduled task offers Cancel task
  and Assign only. Add task adds one. Each records a fixed reason. In a
  session they post under its lease; outside one each claims the lease for
  one command.
- Add task asks When: **Ordinary task** (the default), **Current stage
  (takes over Next action)**, or **When {Stage} is reached** for a stage the
  Case moves through (Not ready, Review, With Engineer, Report sent). A stage
  task also has **Take over Next action when stage is reached**, unticked by
  default and revealed when a stage is chosen. A Scheduled row reads
  "Scheduled task · {when}". The toast after adding a Scheduled task is
  "Task scheduled.". The When select posts `ordinary`, `current` or
  `stage:{Stage}` (the handler also accepts `stage` with a separate stage
  name) and whether the task takes over.
- Held or closed Cases, and a Case a colleague is editing, show
  the list without actions. A task held by a disabled account reads
  Unassigned and has no option of its own.

### Queries

- Every non-withdrawn query, open first. With none open: "No active queries
  on this case".
- Each row shows State (Query or Done, with the completion time and person
  below the Done chip once resolved), Category (category type and category
  together; clicking it opens the Change category
  dialog), Message, Raised (time and who raised it together), Assigned to
  (opening the assign dialog, with Take when the viewer does not hold it),
  and its actions.
- The Message column shows what raised the query:
  - for an e-mail query: the E-mail tag, sender, received time, the subject
    link (opening the Inbox e-mail dialog over the Case), and the opening
    excerpt of its cleaned text;
  - for a query opened from a WhatsApp message: the WhatsApp tag, chat name,
    sender, message time, message text (plus any typed details), and an
    **Open in WhatsApp** link to that message in `/WhatsApp`;
  - for a staff-logged query: its channel tag and details.
- Reply and Mark done on an open mail query while staff mail is available;
  Mark done on any other open query; Reopen on a Done query unless the Case
  is closed. No edit session is needed.

## Inspection and Audit views

An Inspection + Audit or standalone Audit Case whose Audit exists has two
views; no other Case has any. The primary view is the first report's: the
Inspection, or a standalone Audit Case's first Audit.

- The Views card's rows are "Inspection · {Case/PO}", or on a standalone
  Audit Case "Audit · {Case/PO}", with a "Report sent" chip (dot included)
  when that report was sent, and "Audit · {Audit reference}"
  ([cases](cases.md#create-audit)) with the Case's state chip ("Report sent"
  with the dot too).
- `?view=audit` (the default) addresses the Audit. The primary view is
  `?view=inspection` on an Inspection + Audit Case and `?view=primary` on a
  standalone Audit Case. A read naming the other type's key opens the default
  view; a write naming it is not found and changes neither report.
- Every write names its view, writes that view's work and returns to it.
  One lease and one version serialise both.
- The Audit view edits the Audit; Actions, Next action, readiness and Report
  follow it.
- The primary view edits the primary report's own values before and after it
  is sent, changing nothing of the Case's state, due date, completeness or
  matching. Its Report generates and sends that report, and Mark report sent
  records the primary report on its own work without moving the Case; a sent
  report may be sent again. Its Next action is that report's step, gone once
  a send is accepted unless the report goes stale.
- Files, Notes and Tasks are shared.
- The Original report card, on the created Audit's view, reads the newest
  primary generation's frozen snapshot: Repair cost inc VAT; Salvage value
  and Settlement (pre-accident value less salvage) only for a Total loss;
  Engineer's Value with, when it came from a card, its guide in brackets.
  Until the primary report exists every figure is the absent glyph.

## Edit leases

### Holding a Case lease

- One server-owned lease per Case. Edit Case claims it at the current
  version, so a page drawn before system work or a colleague's save still
  enters edit, redrawn; only a claim expecting a newer version is refused.
- It lasts five minutes; the open page heartbeats every minute. A heartbeat
  or save finding the holder's lease lapsed, nobody having claimed it,
  carries on with the same token. Heartbeats keep a lease, as does a Case save
  from the holder's session (below). The Automation
  renew tool is a heartbeat returning the same token. Others see who holds it,
  never a time.
- The lease is the person's, not the window's: opening the Case again or
  pressing Edit resumes it, same token, nothing recorded. Nobody takes over
  their own lease.
- Only the Case page resumes. A one-off change from elsewhere claims the
  lease for that command and always releases it, so it is refused while any
  lease is live. A failed release never changes the command's outcome.
- Every staff change carries the token and the version loaded, checked in
  the transaction, and ends its token, so a matching token proves no staff
  change landed meanwhile.
- A Case save from the holder's session renews the lease and issues its next
  token inside the save. Actions-menu items, estimate commands and document
  actions end it, and the page claims the next. A write that closes the Case
  ends it.
- A holder's second window shares the lease; a save in one makes the other's
  next heartbeat fail, and it catches up keeping its typing. Leaving by a
  link from either ends edit mode in both.
- Create audit is a staff change: a change prepared before it is refused.
- Disabling an account leaves its Case leases to lapse.

### Asking to edit and taking over

| Holder | A member of staff | The Automation Actor |
| --- | --- | --- |
| Member of staff | Asks; Take over anyway after 45 seconds unanswered | Asks and waits; never forces |
| Automation Actor | Take over at once | Refused |

- The ribbon offers Ask to edit, then reads "Waiting for {name} to answer…",
  or "{name} declined." with Ask to edit again.
- The holder's page shows "{name} has asked to edit this Case." with Accept
  and Deny only: no close control, Escape does nothing. A hidden tab flashes
  "{name} asks to edit" in its title and raises a desktop notification where
  permitted; permission is asked once, on the first gesture in edit mode.
- Pages learn of requests and answers by a long poll of up to about 25
  seconds per editing or waiting tab, woken by an in-process per-Case signal
  and read from the database; no server push.
- Accept lands unsent changes and hands the lease over in one transaction;
  the holder's page redraws read-only, "Case locked - {name} is editing."
  Deny closes the dialog; the requester gets nothing until it asks again.
- After 45 seconds the requester's ribbon offers Take over anyway, only to
  the member of staff who asked, only while the asked holder still holds
  and has not answered, with no time cap and no reason.
- One request per Case: others are refused while it is pending, and one
  whose window passed gives way to the next. It ends when the holder
  changes, the lease lapses or the holder presses Done; the holder's saves
  leave it standing.
- With two holder tabs the first answer wins. A leaving requester withdraws
  by beacon. A lapsed lease ends the request and the requester is offered
  Edit.
- An Automation lease otherwise lapses within five minutes or ends when an
  Administrator stops the automation client ([automation](automation.md)).
- A hand-over or takeover is history and never moves the version. The old
  holder's next heartbeat or save is refused, their typing stays to copy,
  and they reload to edit.

### The Automation Actor, connectors and Pegasus Desktop

- The Automation Actor never resumes: each session claims and is refused
  while a lease is live unless it asks. A write without a token claims for
  one command; a write under its lease keeps it until released or lapsed.
- Staff through a connector or signed in from Pegasus Desktop (operator,
  21 December 2026: "make desktop follow the connector lease rule"): the
  lease is its person's and follows the staff rules. A call resumes the
  lease they hold or claims a free Case for one command, and is refused
  while someone else holds it; asking waits for the colleague with no Take
  over anyway and no Automation takeover. A begin on a Case resumes the
  lease whatever version it sends; a begin on a Triage Case or Vehicle
  images record resumes the scope they hold with the version checked. A
  write through either keeps the lease, so one token carries several, until
  it is ended or lapses, which ends the person's own window's edit too.
  That window, when it read the Case before the last such write, is refused
  as changed and reloads; a write from the person's own page still ends the
  lease, except a Case save, which keeps it and issues its next token. A
  refused command leaves a resumed lease as it was. Stopping the
  automation client refuses the connector and leaves its person's leases
  alone; it leaves a Desktop sign-in's leases alone.

### System work

- System work (custody, filing, a video snapshot, a lookup filling empty
  fields, a mail correction or association raising a query, a reply
  resolving one, an automatic link) advances the version and leaves the
  lease standing. Automatic processing never holds a staff lease.
- No filing waits for a lease: staff association (Add evidence, Create case,
  Link to Case) and the pipeline's filing land at once.
- Automatic association, the image merge and recording an original report
  from filed material yield to a live lease; the recording retries once the
  lease ends.
- Append-only records (receipts, dispatch, document processing) cannot
  change Case state around the version check.

### Triage, Vehicle images and Unidentified scopes

Everything that is worked as a Case is edited one way (operator, 24 December
2026: "everything thats a case needs the same read only -> press edit /
lease model that we use for the main cases"). A Triage Case, a Vehicle images
record and an Unidentified item open read-only; Edit claims the record's edit
scope, and the page then offers the record's changes.

- A scope follows the Case lease rules above: five minutes with a one-minute
  heartbeat; a lapsed matching token carries on; opening the record again or
  pressing Edit resumes your own with the same token; a claim is
  refused only for a newer expected version; a claim replayed with the same
  operation key and details returns the same token while live and expired
  after. Cancel and leaving by a link release it and change nothing. Nothing
  is saved without it, and others see who is editing.
- Ask to edit, Accept, Deny and Take over anyway after 45 seconds are the
  Case's, with the record named in the holder's question ("{name} has asked to
  edit this Triage record."). Staff take an Automation-held scope at once; the
  Automation Actor asks and waits and never forces; staff through a connector
  or Pegasus Desktop ask and wait with no Take over anyway. A hand-over is
  history in the record.
- A save checks holder, token and version in its own transaction, renews the
  scope and leaves it, its token and any request against it standing. A save
  that closes the record ends it.
- The version a save presents is the record's own, exactly. A page drawn
  before system work moved it is refused once as changed, where a Case accepts
  the save; the record opened again carries the same edit on and saves.
- A record in a state that takes no change offers no Edit:

| Record | Edit is offered | Changes that need it | Need none |
| --- | --- | --- | --- |
| Triage Case | While open; once `Completed`, for Record correction only | Assign, Record finding, Record correction, Complete Triage, Cancel Triage, Link case, Unlink case, linking or unlinking response evidence | A note, Send chaser and Reply with finding, Open file, Add evidence, Reopen |
| Vehicle images | While Awaiting instruction | Principal, registration, Split images, Close with reason, crop, rotation and tags | A note, opening files and messages, opening Add to an existing case |
| Unidentified item | While open | Link to Case, Create case, Register images, Split images, Open the Triage, Close with reason, Dismiss a reading, crop, rotation and tags | A note, opening, answering or requesting again, Send to AI, Reopen |

- Reopen is offered on the closed record without Edit and holds the scope for
  that one command, as a closed Case's reopen holds its lease.
- Send to AI starts a job that proposes a destination and changes nothing on
  the item, so it runs whoever is editing.
- A one-off change from elsewhere (a link from the Inbox or an upload, Create
  case, a connector write) claims the scope for that command and releases it,
  also when the change is refused, so it is refused while a colleague holds it.
  A member of staff who is already editing the Triage Case links to it from the
  Inbox or an upload under the scope they hold, which stands afterwards. A
  refused link names who is editing.
  The one exception is an Inbox link whose failure leaves the outcome unknown:
  it keeps its claim, so the same confirmation can be retried, and the claim
  lapses within five minutes.
  A change to any of the received material behind an Unidentified item or a Vehicle
  images record (linking it, registering it, creating a Case or a Triage from
  it) is refused while somebody else edits that record. A link and an Edit
  pressed at the same moment never both go through: either the link meets the
  edit and is refused, or Edit is refused as changed once the link stands,
  because the link is about to close the record. A lapsed edit does not stop
  a link. Once the link stands, a lapsed edit is not carried on or handed
  over. What a save under it does depends on the change:
  - Still made, without renewing the edit: Principal and registration on a
    Vehicle images record; crop, rotation, tags and Close with reason on
    either record.
  - Refused with "Editing expired before this change was saved. Reload and try
    again.": Link to Case, Register images, Split images, Open the Triage and
    Dismiss a reading on an Unidentified item.
  - Refused as images that cannot be split: Split images on a Vehicle images
    record, because its pictures have a Case.

  A link holds the record this way for five minutes at most, so a record
  nothing has closed by then takes an edit. Three Unidentified items take one
  at once: an upload with a file that failed, an upload with a file still being
  processed, and an item reopened while its link stands. Automatic resolution
  closes the last two under that edit: the upload when its last file completes,
  the reopened item when it next reaches it. A connector or Desktop write by
  the person holding the scope runs under it.
- System work never yields to a scope: merging, pairing, filing, a recorded
  reply and automatic resolution go on, and where they move the record's
  version the edit stands. The automatic link that closes a Triage Case and the
  automatic resolution that closes an Unidentified item end the edit left on
  the record. An edit left on a Vehicle images record the system closed is no
  longer renewed, and lapses.
- A scope covers its record only; a command touching a Triage Case and an
  instruction Case checks both. The page's Link case and Unlink case claim the
  instruction Case's lease for that one command.
- Disabling an account or revoking its sessions clears its scopes.

### History and refusals

- Holders are named by staff account name, the Automation Actor as "AI", an
  unreadable one as another member of staff, never by an identifier.
- History: takeovers, hand-overs, deliberate recoveries and failed saves
  that matter. Telemetry: renewal, expiry, heartbeats, polling, requests,
  denials, withdrawals and silence.
- Core refuses a change whose lease is missing, released, held by someone
  else or superseded, or which would overwrite a value the system filled
  after the page loaded it. The editor keeps their values and reloads to
  carry on. A lost leaving beacon costs nothing: the holder's next claim
  takes the lease back, and otherwise it lapses within five minutes.
