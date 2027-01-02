# Reports and sending

This area covers the documents Pegasus generates from a Case's accepted facts
(the report, its fee note, the Principal's own invoice and companion
documents) and every e-mail sent from Pegasus, with the Sent evidence that
proves it went. Staff use it from the Case page and the Inbox, the Automation
Actor through the same commands; Administrators set each Principal's report
names and sending rules.

## In short

- Core picks the outcome and computes every figure; the renderer only draws.
- Generating, sending and Report sent are separate recorded events.
- Only staff with casework rights or the Automation Actor send, from a
  send-ready Outgoing approved mailbox. Staff can schedule a send.
- A Principal's sending rules plan the report's recipients and files; the
  sender reviews them. Only the exact Sent item proves a send.

## Who sends

- Only a signed-in member of staff with casework rights, or the Automation
  Actor under the `automation.send` scope ([automation](automation.md)),
  starts a send. A Principal cannot send.
- The sender must stay current (enabled casework account, or enabled
  Automation registration) at every provider step, or the send fails. A
  staff send always opens a dialogue first; no button sends on its own.
- Staff choose **Immediately** (the default) or **At a specific time** for
  Send report, replies, reply-all and forwards. Automation, chasers and
  rejection e-mails remain immediate-only. Due chaser drafts never send
  themselves.
  With script, the date and time box appears for **At a specific time**;
  without script it remains visible and optional, so staff can clear it when
  choosing **Immediately**. The dialogue and **Scheduled e-mails** show no
  timezone suffix. Times are entered and displayed as UK local minutes and
  stored in UTC. Invalid or past times are refused with **Choose a future time.**
- Choose any future UK minute. A missing spring minute is refused and a
  repeated autumn minute uses the later occurrence. The Worker dispatches
  during that minute in the original staff member's name. A missed minute
  requires review. Provider acceptance and Sent evidence can arrive later.
  A missed minute is shown as **The scheduled time has passed.** A booking
  that cannot be read is shown as **The scheduled e-mail could not be read.**
  A definite failure is shown as **The e-mail was not sent.**
  A definite provider refusal is shown as **The e-mail was refused.**
- **Files → Correspondence → Scheduled e-mails** renders as an expandable
  **Scheduled e-mails (n)** panel above the correspondence table: each row
  summarises the UK time, subject, recipient preview, attachment count and
  status chip (amber with a left rule when needing review or unknown), and
  expands to show any hold/failure warning notice (with inline **Check Sent
  Items** for unknown outcomes), From/To/Cc, the message body and attachment
  file names. Staff with casework rights can cancel or reschedule before
  dispatch using the **Send at** input and **Reschedule** when the original
  booking can still be sent; otherwise **Cancel and compose again.** is shown
  beside danger **Cancel**. To change content, cancel and compose again.
- A Case with outstanding bookings has a **Scheduled e-mails** link and count
  to Correspondence. The Work Centre's **Scheduled e-mails** tab shows all
  outstanding bookings to casework staff, including the owner, due time,
  status and reason; the list has search and paging and is independent of Mine.
  A submitted send stays visible until matching Sent evidence arrives.
- On the Cases list's **With Engineer** tab, an open scheduled report booking
  appears as a compact tag above Last Update. It reads **Scheduled** with the
  UK local booked time, **Sending**, **Send · Review required**, or **Send
  outcome unknown**, according to the booking state. The expanded row's
  **Scheduled report** fact links to Files → Correspondence and shows the full
  UK local timestamp. Sent or cancelled bookings no longer appear in the list.
  When a Case has more than one open report booking, review or unknown comes
  before sending, which comes before a pending send; within each status group
  the earliest due time appears first, with booking id as the stable tie-break.
- An unknown outcome offers **Check Sent Items**. Until the exact sent email
  is found, it stays **Send outcome unknown** with **The send result is not yet
  known.** and the report remains blocked. A send that stops before it is sent
  (while the draft or an attachment is being prepared) is not unknown: it is
  **Review required** with **The e-mail was not sent.**
  Nothing is sent again automatically.
- Booking freezes the reviewed send, including attachment versions and
  mailbox generation. A report uses the edit lease at booking. Dispatch
  checks the Case's changes, report readiness, mailbox and sender eligibility
  again. Changes hold the send for review. Rescheduling changes time alone.
  An uncertain provider outcome must never be sent again automatically.
  If a scheduled attempt is interrupted, the recorded send stage determines
  whether it needs review or its outcome is unknown. A send that may have
  reached the provider is not retried; later matching Sent evidence resolves it.
- A booking holds if the Case is closed, on hold or changed, the matched
  suggested recipients or Principal's report sending rules changed, the report
  is no longer ready, or a selected attachment changed or is unavailable.
  Changed means changed by a person since the booking: a member of staff in
  Pegasus, Pegasus Desktop or their connector. Anything else holds a booking
  only through the other reasons, such as a fill that makes the report no
  longer ready. That includes Pegasus's own background work (reading a filed
  estimate, a vehicle lookup, an automatic fill) and a Principal API
  submission. It also includes what the Sent poll does by itself in a
  sender's name: the after-send tasks of a Sent item it links, and a query
  marked done when the reply is seen in Sent Items. A change Pegasus cannot
  attribute counts as a person's.
  All applicable reasons are shown; closed or on hold replaces the general
  Case-changed reason. Addresses that did not match a suggestion stay as typed;
  nothing is replaced automatically. Rejection replies and new rejection
  messages are immediate only; a scheduling attempt or existing booking is
  held with **The Case is closed.**
  The other hold reasons are **The Case is on hold.**, **The Case has changed.**,
  **The recipients' details have changed.**, **The Principal's report sending rules have changed.**,
  **The report is no longer ready to send.**, and
  **One or more selected attachments changed or are no longer available.**
  A sender, mailbox or original-message hold says **The staff account is no longer available.**,
  **The mailbox has changed or is no longer available.**,
  or **The original message is no longer available.**
- A second booking or immediate send of either exact generated report is
  refused while that report has an outstanding booking. A fresh generation is
  a different report. The refusals are **This report is already scheduled.
  Cancel the scheduled e-mail first.**, **This report is already being sent.**,
  or **Send outcome unknown. Check Sent Items first.**, according to its state.
  A booking is also refused while an immediate send of that report is underway
  or accepted but not yet matched in Sent Items, with **This report is already
  being sent.** An unreadable booking blocks report sends on that Case with
  **The scheduled e-mail could not be read. Check Scheduled e-mails first.**
  Other Cases and ordinary correspondence are unaffected.
- The send and the Case's Notes record whether staff or Automation sent it.

## Report outcomes and content

| Outcome | Recommended settlement | Needs |
| --- | --- | --- |
| `total_loss` | Engineer's Value less salvage value | Salvage category and value (Category N/A prints neither) |
| `repairable` | Calculated repair cost | |
| `cash_in_lieu` | Calculated repair cost, as cash in lieu | |
| `contract_repair` | Agreed contract sum, a cap that cannot rise, beside Core's VAT-inclusive repair total | Agreed contract sum |

- Core selects the outcome from the accepted finding; no caller or renderer
  picks one or supplies a settlement. Missing, unknown or conflicting outcome
  data fails before rendering. Labour hours are panel plus paint hours, the
  same number on the headline, the Labour Hours row and the Case page.
- When the Case has an Audit, the primary report omits the court parts its
  Principal selected for that report's outcome. FAO The Court is omitted
  from the report, both fee notes and the image pack's typed addressee; the
  statement page is omitted in full, including its signature and
  qualifications; the addendum fee paragraph is omitted from both fee notes.
  The Audit report and a Case without Audit work follow the normal content
  switches. The setting is frozen with the report.
- Every heading, label and sentence is the template's
  (`reference/rendererref1`) or the old case manager's wording, never a
  placeholder; the one exception is the `TOTAL LOSS` badge without a
  category. Every page carries the template's header, footer and type.
- **Report For** follows the Principal's Report sending addressee: its name
  and address, or typed lines. In name-and-address mode the report's FAO tick
  starts on and adds `FAO The Court`; the fee note's separate tick starts off.
  The image pack never adds the FAO line. Typed lines print on all three
  documents without an additional FAO line. An addressee left with no line
  prints no `Report For:` or `Bill To:` label either: that side of the band
  is blank. A one-off Case
  under the Private customer record is addressed, on the report and the fee
  note's Bill To, to the Claimant's name and address (name alone without
  one), with no Your Ref when there is no claim number. It uses the Private
  customer Principal's FAO ticks even when that record has typed lines.
- The statement of truth is Core's accepted wording; no Case edits it. Its
  Glass's guide sentence prints only with **Disclose guide source** on and a
  Glass's guide used: a current Glass's card holds a retail or trade figure,
  or the latest applied calculation was made from a Glass's card, even one
  cleared since. **Include statement of truth** off leaves out its heading and
  the two court declarations; unless the grid omits the whole page, the
  parts-price caveat, fee-note paragraph and sign-off still print. The Case
  page shows the statement read-only, and shows none for a report whose
  recorded outcome omits the statement page.
- Vehicle Details prints the template's eight facts; unprinted facts
  (transmission, colour, MOT expiry, equity) stale nothing. "Vehicle
  located at:" prints the place, or Image Based Assessment, whether or not
  the report carries the Desktop Assessment section.
- **Desktop Assessment** opens page 2, before the wording blocks, while its
  tick under Report wording is on, and is left out when it is off. A new
  Case of a Physical address Principal starts with it off; any other Case,
  including every Case made before 8 December 2026, starts with it on. It
  is set once, when the Case is made: a later change to the Case's Inspect
  at or to the Principal's Inspection mode does not move it.
- Repairs Required lists Repair lines only; Audatex "Specialist …" labour
  lines print as Specialist by hours under Additional Operations. Glass's
  included operations stay in the Repair Spec grid and do not appear in the
  report's Additional Operations list; Other lines with hours or a price remain.
- The sign-off is the Case's Sign-off Engineer: name and signature image
  (required) and qualifications (optional) from that account, never typed
  identity. Who may be chosen is in [cases](cases.md); the account's data in
  [contacts-and-access](contacts-and-access.md).
- The report date is the Case's Report date (for MP and AX, filled at intake
  from the instruction), else the generation day, never written back. Instructions
  received is the Instruction date. Dates are London.

## Report wording

The narrative is a list of blocks, in this order until the Engineer moves
one: Nature of Incident, Engineer's Comments, Supplementary damage, PAV
commentary, Unrelated damage, Vehicle History Check, Pre-Incident Condition,
Settlement (Contract Repair on a contract repair) and Salvage.

- A block composes from the Case's facts until the Engineer writes its
  wording. The Engineer may rename, move, take off and put back blocks and
  add a paragraph ("New paragraph" until named). Wording equal to the
  composed sentence or heading is no change.
- The settings list ticks Desktop Assessment first, then each offered
  block, then Disclose guide source and Include statement of truth (which
  starts on). The
  PAV commentary tick reads "PAV commentary"; it and Unrelated damage print
  exactly while ticked.
- PAV commentary prints the PAV commentary text (up to 4,000
  characters), else the applied valuation's reason, never "Engineer's Value
  applied."; readiness accepts either.
- When a valuation calculation is adopted against Brego or with a prior total
  loss deduction, Pegasus automatically ticks PAV commentary and fills
  `"Value based on Brego"` and/or `"10% deducted for previous total loss."` /
  `"20% deducted for previous total loss."` (Brego first, then the deduction
  on a second line when both apply), carrying the source tag Automatic, while
  staff (or Automation) have neither typed their own commentary, unticked the
  switch nor emptied previously filled commentary (ticking the switch with no
  text typed does not block the fill). While it still holds that fill, a later
  adoption or change to the Engineer's Value
  (via the Case form save or `pegasus_assessment_update`, including typing a
  manual override, clearing it, or restoring the applied figure) updates the
  wording or unticks and clears it when no matching calculation applies. Once
  staff or Automation write, empty or untick it, Pegasus leaves
  both alone; Create audit on a Total loss Inspection omits the auto-filled
  rows when opening valuation for the Audit work.
- Nature of Incident is one sentence per impact naming a severity and a
  location, in small letters ("The vehicle has suffered moderate
  collision/impact damage to the right rear."), one to a line in entry
  order; with none the block is not offered. The Case's Incident narrative
  reads this block.
- Engineer's Comments composes the mileage sentence for the recorded source
  (an estimate prints "The mileage has been calculated from online data."),
  then, when unroadworthy, "Please note the vehicle is unroadworthy" with the
  reason and one full stop, then the charges sentence, each its own
  paragraph. The Engineer's comments are its wording.
- The charges sentence follows the recovery charge and storage per day. A
  figure prints with the pound sign, thousands separators and pence; blank or
  zero is not a charge, and with neither there is no line:
  - Both: "We understand recovery and storage charges are accruing at
    {recovery} and {storage}pd, plus VAT."
  - Recovery charge only: "We understand recovery charges of {recovery} have
    been incurred, plus VAT."
  - Storage per day only: "We understand storage charges are accruing at
    {storage}pd, plus VAT."
- Supplementary damage is the Current repair spec's statement, Vehicle
  History Check the recorded check verbatim, Salvage the category's
  paragraph. A value the wording does not cover fails before rendering.
- Changes are held per work, saved only when changed, and frozen by each
  generation. A save carrying wording while the report cannot be projected
  is refused whole: "The report is not ready, so its wording cannot be saved
  yet. Nothing in this save was stored. Your wording is still on the page."
  The page leaves that wording out of later saves; once the Case draws its
  blocks again it sends what the Engineer wrote, once, and if that is
  refused it waits for the Engineer.

## Images on the report

- The Overview prints on page 1 beside the damage diagram and again first on
  the image pages, then the Close-up, then the rest in the Engineer's order.
  Full page gives an image its own page; on the Overview it applies to the
  image-page copy only.
- Images print two to a row, rows never split, whole after the Engineer's
  crop and rotation, as print-resolution copies; none is refused for size.
- The renderer opens a source only when printing it, at most two at a time,
  and returns the page count, so nothing reopens a PDF to count pages.
- A Principal whose "Report carries vehicle images" is off gets reports
  without images (frozen per generation); the images document has them.

## Generating a report

**Generate report** on the Report section is offered to every enabled staff
role while the Case is writable and nothing blocks. Outside edit mode it
takes the edit lease for that one generation (a colleague's live lease
refuses it); in edit mode it saves first. The Automation Actor's
`generate_report` runs the same command. One press makes, from one frozen
generation:

1. the report, which ends with its fee note in the same file;
2. the separate fee note, from the same frozen date and fee;
3. the ULA Invoice where due ([below](#the-ula-invoice));
4. each companion the Principal's sending rules would require at send, the
   images document before the figure breakdown.

The documents are made together: each is
drawn in that order and recorded while the next is drawn, and the press
ends once every document is recorded. No upload is waited for: the Worker's
pending-custody sweep files each document to Box on its next run, and the
report's own record is marked stored once its file is in Box
([documents](documents.md)). A report that cannot be frozen or drawn makes
none of the others. Each document stands or fails alone, and Generate report
is offered again while one is outstanding. The section menu's Generate makes
the Repair Spec or images alone. A companion that fails shows beside the
report's success; the Automation call fails.

- **Report filing fails, companion filed.** The report reads Storing or
  Storage failed with the usual sentences. A generation is confirmed once its
  report is stored and can be sent once its report is recorded: a report
  reading Storing is sent from the copy Pegasus keeps for filing it, and one
  reading Storage failed, Not confirmed or Not generated cannot be sent. A
  companion filed beside it stays filed. The next Generate report replays the
  report's key and makes nothing twice; a document stored or recorded is not
  made again.
- **Companions.** The Repair Spec (figure breakdown) is drawn from the
  estimate the generation pinned and fails closed if that has moved on. The
  images document is the report's images alone, in its rows and page style.
- **Fee note VAT number.** A fee note prints "VAT No: " and the Principal's
  fee note VAT number (free text, at most 20 characters, as typed) in its
  company block and footer, else 262 0937 10. It is frozen with the
  generation and stales nothing ([principals](principals.md)).
- **Bank details.** A fee note prints its Payment Details grid (Account
  Name, Bank, Sort Code, Account Number, Payment Reference and Remittance
  Email) unless the Principal's "Show bank details on fee note" is off, when
  the whole grid is left off. It is frozen with the generation the same way
  and stales nothing ([principals](principals.md)).
- **Freeze.** A generation freezes the Case version, signatory, Current
  estimate, Engineer's Value and applied valuation (with its guide), content
  switches, report date, wording, fee, VAT number, whether the fee note
  prints bank details, source documents and each
  image's order, rotation and crop.
- **Staleness.** A generation goes stale when an accepted report fact,
  its source evidence or its signatory changes, or when Create audit or Undo
  audit changes the court parts of an unsent primary report
  ([cases](cases.md#create-audit)), and an undone Audit's own generation does;
  notes, no-op saves and recipient edits do not. A signatory change that lands while the press or
  the Worker is confirming the report waits for that confirmation to
  commit and then stales the generation; a confirmation never writes over a
  stale generation. A stale generation cannot be sent or given a
  separate fee note. Generation refuses a Case version the browser no
  longer holds.
- **Storage.** A generated report with a recorded copy opens once in the
  viewer straight after the press, and Open report is offered while Storing
  as well as once Stored, read from Pegasus's verified recovery copy until
  Box confirms it. A document recorded on its way to Box is, for everything
  the page offers and says after a press, the stored document (operator, 19
  December 2026: "Yes, as before"): the press reads "The report was
  generated.", the companions are offered, and the next press makes only
  what is outstanding, not what is recorded. The section reads Stored,
  Storing, Storage failed, Not confirmed or Not generated; "The report is
  still being filed to Box." is never a confirmation, and is shown only for
  a press with a document custody could not account for. The Worker's run that
  files a report to Box marks its own record stored too; a retry never
  redraws a held file;
  regenerations are Box versions ([documents](documents.md)).
- **Failures** read one sentence naming the document: "… took too long to
  generate.", "… could not be stored in Box just now.", the refusal's reason,
  or "… could not be generated.".
- **Views.** A preview stores nothing (`case_report_draft_previewed`);
  opening a stored file records `case_report_artifact_downloaded` once per
  file, staff member and London day.
- **Approval** is a separate act of the Automation Actor's report tool, not a
  send, on a generated document stored or storing; state changes are in
  [cases](cases.md). An issued file keeps its
  identity and hash; a correction is a new generation.

**Print Repair Spec** prints any saved estimate version as an unretained
Estimate document (`case_estimate_document_previewed`). It and the figure
breakdown reproduce the EVA breakdown example, whose layout
[the renderer](../../src/Pegasus.Infrastructure/Reports/EstimateDocumentLayout.cs)
owns. Glass's included operations stay in the Repair Spec grid and are left
out of both printouts; Other lines with hours or a price remain. An estimate
whose only lines are included operations is refused as having no lines. Its Labour,
Materials, Parts and Other (Specialist) boxes print amounts
before discount, each discount box the category's own discount plus its share
of the overall one, Total Disc their sum, and the Labour rate 0.00%.

**Garage figures** prints a generated report's parts and repair cost for the
garage, once the report has a file, on every outcome and in any state of the
Case. It is an unretained document
(`case_estimate_document_previewed`, "Garage figures previewed"): it is not
filed, takes no edit lease and changes nothing. Its figures, vehicle, date
and Our Ref are the ones the generation froze, so it agrees with the report it
sits beside, a stale one included; "Garage:" is the Case's Repairer when it is
printed, left out when there is none. Parts lists the New part lines at unit
price times quantity, an unpriced one blank. A parts discount, its share of an
overall one included, prints as one "Parts Discount" row, so the parts come to
the report's Parts figure. The other table is the report's Repair Cost
Calculation. A document that cannot be made reads "The garage figures could
not be generated."

### The ULA Invoice

A Principal whose "Principal's own invoice" setting is ULA Invoice gets it
with the report and its fee note, from the same generation, on a Repairable
or Contract repair outcome with a claim reference and something to bill; an
initial report has none. A failure leaves the report standing: "The ULA Invoice
could not be generated."

- It reproduces the draft invoice's layout, logo and footer banner as
  `ULA_Invoice_{claim reference}.pdf`; Invoice No and Ref print the claim
  reference, Invoice Date the report date (dd/MM/yyyy). Invoice VAT number
  and payment terms print only when set; the addressee is the Claimant's name
  and any address lines; the Subject bar prints make and model in capitals.
- Rows are the report's Total Labour, Parts, Paint / Materials and
  "Additional Operations" (its Specialist figure), taxed as the Current
  repair spec taxes them; £0.00 rows are dropped and the rest numbered; a
  rounding penny goes on the largest taxable row so totals match the report.
- A Contract repair prints one Contract Repair row for the agreed sum. Where
  VAT is not charged on every category, the row carries VAT in the report's
  share (report VAT ÷ report total) and VAT % prints that rate. Its VAT total
  carries the label of the report's VAT row, whichever costs are ticked.

### The initial report

A Garage authorisation & invoice Audit whose garage is authorised, with no
confirmed Repair invoice and no waiving Outcome generates its **initial report**:
the ordinary Audit report from the Current repair spec, frozen as any
generation is, with its fee note, included and separate, and no ULA Invoice.
Nothing on its face says initial. The report can be changed and regenerated
after its first send. The next report after a Repair invoice is confirmed is
the real report, which has its own fee note and, where due, the ULA Invoice.
If an initial and a real report have been sent and the confirmed Repair
invoice is removed, Generate waits for a confirmed Repair invoice.

- **Not counted.** Its send shows only in the Case's history and
  correspondence. It is not a report sent in any figure or list, it is not
  Report sent evidence, it creates no after-send tasks and it is not a
  Previous job. Reports sent, agreed fee, outcome, sender credit, turnaround
  and the Report sent stage come from the real report, which is named and
  counted as a first send.
- **Staleness.** Changing a file's type to or from Repair invoice stales the
  work's current generation; Undo garage authorisation stales it when it is
  initial.
- **History.** Each accepted send of it adds the line "Initial report
  sent.", in the sender's name.
- **The hold.** An accepted send of it holds the Case awaiting the repair
  invoice, in the sender's name, until a confirmed Repair invoice releases
  it ([cases](cases.md#garage-authorisation--invoice-audits)).

## Report readiness

Readiness names every fact the report prints and cannot print without, and
nothing else. Each blocker says what is missing, its source, why, what clears
it, and links its section. The page, preview and Generate check the whole
list before anything is recorded; the preview ignores images and the
switches' commentary and unrelated damage.

| Fact | Recorded in |
| --- | --- |
| Claimant name | Claim |
| Claim reference, incident date, a chosen Sign-off Engineer | Case details |
| The Sign-off Engineer's name and signature | Accounts |
| Registration, vehicle type, pre-incident condition, history check | Vehicle |
| Inspect at (a place or Image Based Assessment), Inspection date | Inspection details |
| A damage marker; an impact or Skip impacts; unrelated damage when ticked | Damage |
| The Engineer's Value with the values the report prints | Valuation |
| A Current repair spec with lines, labour rate and a wordable VAT set | Repair Spec |
| Outcome, roadworthiness and reason, salvage on a total loss, contract sum | Decisions |
| Agreed fee; PAV commentary when ticked | Report |
| An Overview image; every report image matching its source | Files |

- Empty Inspect at reads "Inspection address — No inspection address is
  recorded for the report to print. Choose Inspect at on the Inspection
  details section."
- The Engineer blocker names no section, because the Engineer's
  signature and qualifications print: Requirement "Engineer", Source "Case
  record", "Report preparation requires an assigned Engineer.", cleared by
  "Assign Engineer", linking the ribbon's action here and in the Report not
  ready card.
- The PAV commentary and unrelated damage blockers offer turning the
  tick off "under Report wording on the Report section".
- With no Sign-off Engineer chosen it reads "Choose the Sign-off Engineer on
  Case details."; with no complete account it sends an Administrator to
  Accounts.
- A Garage authorisation & invoice Audit, unless Total loss or Cash in lieu,
  also waits for "Authorise garage" ("Case record · The garage has not been
  authorised.", cleared by the Next action's Mark done). Not ready names
  "External estimate missing". They hold Generate, not the preview.
- The agreed fee starts as the Principal's default fee
  ([principals](principals.md)). No blocker names a value for who recorded
  it (a lookup, an extraction or the Automation Actor).

## VAT on the report

VAT status and categories belong to the estimate ([estimates](estimates.md)).
The report words the VAT row with the estimate's own percentage, for every
set of costs: VAT on Labour, Parts, Materials and Specialist prints
`VAT (20%)`; on Parts and Materials only, `VAT (20% — parts & paint only)`.
Any other set takes that row's form, naming its costs in the cost table's
order as labour, parts, paint and specialist: `VAT (20% — labour & parts only)`,
`VAT (20% — labour, parts & paint only)`. VAT on no cost prints `VAT (0%)`
and £0.00, whatever the percentage. Each
printed figure is computed alone: Parts are prices × quantity; Labour is
panel, paint and Specialist hours × the selected rate (fixed-price Specialist
hours shown, not priced); VAT is the selected discounted categories × VAT %;
Net sums the rounded components; Gross is Net plus VAT.

## Inspection and Audit reports

An Audit report uses the Inspection report's template, wording and layout;
its reference and provenance differ ([cases](cases.md) owns references).
The primary report of a Case with its Audit follows the Principal's
[court-parts grid](principals.md#court-parts-on-reports).

- Each report belongs to one work and is generated, staled and sent on its
  own, with its own fee note (both embedded and separate, named from its
  reference such as `AP_PCH26012_P_fee_note.pdf`) and fee; image choices are
  shared. Both print the Case's [Instruction date](cases.md#instruction-date), so
  changing it stales both.
- Once a created Audit work exists, the primary work's report (the
  Inspection report on an Inspection + Audit Case, or the first Audit on a
  paired standalone Audit Case) is generated and sent from its own view on
  its own work, without changing the Case's state, while the Case is Not
  ready, Review, Report preparation or Report sent.
- One e-mail may carry both: either view offers the other work's confirmed
  report as its own tick, each keeping its own name and send count (a
  custom name collision between the two numbers the later attachment). The
  other report's other documents cannot be ticked until that report is, and
  unticking the report unticks them; a send from the dialogue that names one of
  them without the report is refused with the "no longer available" sentence
  below ([Recheck](#sending-a-report)), never sent without it.
- On the Audit view the Send report dialog is headed with the Audit work's
  reference (`a.{Case/PO}` on Inspection + Audit, `ap.{base}` on a paired
  standalone Audit), and an "Original report" card shows the primary
  report's repair cost, salvage value on a total loss and Engineer's Value
  with its frozen guide in brackets (an older generation shows its one
  guide, or no brackets).
- Each report counts once, at its earliest send. An e-mail uses its Outlook
  Sent time; a report-sent mark uses the time it was marked. The e-mail is
  credited to its sender and a report-sent mark to the Engineer frozen on the
  mark. Each later send is a Re-send ([work-centre](work-centre.md),
  [administration](administration.md)).

## Report names

A report's name is fixed at generation and names both the filed copy and the
attachment.

- **Standard name**: `{Reference} {REG} {Outcome} report.pdf`, one dot added
  per earlier send of that work's report; an initial report's send is not
  one. The registration prints once: it is dropped whenever the reference
  already contains it, so a one-off reads `AB12CDE-p Repairable report.pdf`
  (likewise its repeats, its `a.` Audit and its `ap.` second Audit).
- **Initial report**: `{Case/PO} {REG} {Outcome} initial report.pdf`, the
  registration dropped likewise, never dotted.
- **Principal's names** (Report generation settings): six independent First
  send and Re-send pattern pairs plus one Initial pattern (`{REG}`,
  `{CASE REF}` for the report's Our Ref with `a.`, `ap.` and `-p`, and
  `{OUTCOME}` in any case):
  - **Inspection only: Inspection report name**
  - **Audit only: Audit report name** (plus **Initial** for its initial
    report before `Create audit`)
  - **Inspection + Audit: Inspection report name** (its primary work, even
    before `Create audit`)
  - **Inspection + Audit: Audit report name**
  - **Audit with second Audit: Audit report name** (a paired standalone Audit's
    first Audit once `Create audit` has added the second Audit)
  - **Audit with second Audit: Second Audit report name** (the `ap.` report)

  Each group never borrows another group's pattern: an Audit only Case uses
  the `Audit only` pattern until `Create audit` adds its second Audit, after
  which new generations and later sends of the first Audit (including an
  initial report re-sent after pairing) use `Audit with second Audit: Audit
  report name`. Already filed generations and copies stored in Box keep the
  name they were filed under, and already prepared mail keeps its name. An
  empty token leaves nothing; an empty pattern, or one whose tokens are all
  empty, gives the standard name (the standard initial name for Initial). A
  report generated after its work was sent is filed under Re-send, and the
  attachment takes Re-send whenever its work was sent before. No Principal is
  named apart: PCH's reports take PCH's names as any other's do.
- Unfileable characters become `_`; a pattern that could pass 120 characters
  or uses another token is refused on save. The hint reads "Use {REG}, {CASE
  REF} and {OUTCOME}. Empty: the standard name.", the buttons' group
  "Placeholders", and refusals prefix the exact group heading (`"{Heading}: use
  only {REG}, {CASE REF} and {OUTCOME}."` and `"{Heading}: too long to name a
  file."`).

## Sending a report

**Send report** opens only in the viewer's edit session with the report
stored or storing, and stays offered after a send. A report or companion
still storing is attached from the copy Pegasus keeps for filing it, checked
against the version's hash and length, so the e-mail carries the bytes Box
is given. A Case with active alerts shows them
before Generate report and before this dialogue opens
([Case alerts](case-workspace.md#case-alerts)). The dialogue holds From, To, Cc,
Subject, the covering message, Files and the Delete case correspondence tick.
`pegasus_report_send` runs the same command.

- **Files.** A row per document (tick, name opening a preview, Rename):
  each work's generated documents, then the filed estimates the rules
  attach, then the offered Case files, unticked; an initial report's send
  also offers each confirmed current CE estimate, ticked. Required
  companions are ticked and fixed; the send is refused while one is not
  generated.
- **Choice.** No choice (Automation only) sends every document of the
  generation, and the whole send is refused while any of them is neither
  stored nor storing; any choice, an empty one included, sends the report plus exactly
  the chosen documents and the required companions.
- **Renames** hold for that send only. Generated documents keep `.pdf`, Case
  files their own extension; Reset restores the name. Unfileable characters
  become `_`; over 120 characters is refused with "A file name cannot exceed
  120 characters." Clashing names (case ignored) gain " (2)", " (3)" and so
  on within 120, never on a file keeping its filed name.
- **Subject** starts as "Re:" the instruction's subject (a staff forward's
  "FW:" dropped), or "{REG} Report" for a new message. Sent as derived or
  blank, it keeps the derived subject; a changed one over 500 is refused
  with "A subject cannot exceed 500 characters."; line breaks become spaces.
- **Message** starts as the Case report delivery template
  ([administration](administration.md)); not blank, at most 5,000 characters.
- **Recheck.** Just before sending, readiness, the generation, every
  attachment (byte for byte, whether its document is stored or still
  storing), the sender and the mailbox are rechecked. A
  file no longer offered refuses with "One or more selected attachments
  changed or are no longer available. Review the attachments and try
  again." A report stale at this check is recorded Failed (not sent).
- The send uses the Case's edit lease and its generation's version; no other
  unfinished message on the instruction holds it up.

### Recipients

The dialogue opens on the rules' plan; the sender may change To and Cc, and
what is submitted is sent, less removals.

1. To is the applying Send to addresses (a later one replaces an earlier),
   else the instruction's original sender: for a staff forward in any
   mailbox, the external sender it forwarded; never a later reply's.
2. Cc is the instruction's own Cc when Reply all applies, then On every
   Case's, then each applying rule's.
3. Send to only leaves no Cc.
4. Never cc addresses are removed wherever they came from, typed ones
   included, and the dialogue says why.
5. Duplicates go (case ignored); an address in To is not copied.

Each address shows its source: Original sender, Instruction Cc, "On every
Case" or "Rule N: …". The rule line reads the rule's conditions: a Claim
Source or Repairer "is" condition the Case meets shows the Case's own, and
one it does not meet shows the contacts the rule names, never the Case's; an
"is not" condition always shows the contacts the rule names. A Claim Source
is copied only by a rule.

## Report sending rules

Each Principal's rules are edited on its Report sending tab
([administration](administration.md); each Principal's own rules are
[principals](principals.md)'s): an "On every Case" list of actions and
numbered rules, each "If … Then …". Send from,
"Report carries vehicle images" and report names are separate settings.

- **Conditions.** An If is groups joined by "or", each of conditions joined
  by "and"; a condition is a fact, "is" or "is not", and alternative values.
  Facts: Claim Source, Repairer, Outcome, Case type, Sender (the original
  sender), Reference prefix (letters before the report reference's dot:
  `a.PCH26118` has `a`, `ap.PCH26118` has `ap`; "A reference prefix is
  letters only.") and Previous job (another Case of the Principal with this
  registration has a sent report; read "Previous job" or "No previous job")
  and In hire (the Case's In hire fact, [case-workspace](case-workspace.md):
  Yes, No or Not told).
  A Case where staff have not set In hire is Not told, so a condition "In
  hire is Not told" holds for it and "is not Yes" does too.
- Case type Inspection or Audit reads the report being sent (on an
  Inspection + Audit Case, the view sent from); Inspection and audit holds
  for either.
- Rules read only what the Case holds; the dialogue asks nothing. An unset
  fact fails "is" and meets "is not" (In hire is never unset: it reads Not
  told). The
  instruction fills Claim Source or Repairer at Case creation
  ([intake](intake.md)).
- **Actions**: Send to, Send to only, Reply all, Cc, Never cc, Attach, Do not
  attach, Hold, Stop, Add a Case task. **Files**: Separate fee note,
  Estimate, Audatex, Vehicle images document, Figure breakdown, External
  estimates (offered, unticked), Repair invoices (offered, unticked).
- **Order.** On every Case first, then applying rules in order. Addresses and
  tasks add up, Never cc beats any addition, the later wins on a file or Send
  to, and the first Stop is shown. Nothing happens unless an action says so.
  A new Principal starts with Reply all and Attach Separate fee note.
- **Files.** Vehicle images document and Figure breakdown are required
  companions. Audatex attaches recognised filed estimates read as Audatex,
  Estimate the rest; none filed warns "No recognised estimate is filed on
  this Case." The offered files list each confirmed current External
  estimate or Repair invoice not already attached, and on an initial report
  each CE estimate, Glass's files included. A confirmed separate fee note
  and ULA Invoice are offered ticked, an initial report's separate fee note
  unticked; Attach Separate fee note with no fee note confirmed warns "This
  Principal expects the fee note as a separate document and none is
  confirmed.", except on an initial report.
- **Hold** must be ticked Done or the send is refused. **Stop** refuses it
  unless staff with casework rights give a reason. Both are recorded.
- **Add a Case task** becomes a Case task once the report is sent
  ([cases](cases.md)), unlisted in the dialogue. The box suggests "Send the
  figures to the garage." (as If Outcome is Repairable) and "Check the
  report's estimate against the Connexus Repair Rate Card.".
- **Changes.** A send carries the rules and facts its dialogue showed
  (instruction, sender, Claim Source, Repairer, outcome, and In hire where a
  rule names it); if any changed it is refused. The Automation tool plans from
  the rules as they are, ticks no Hold and overrides no Stop.

## The From mailbox

Only a send-ready Outgoing approved mailbox ([mailbox](mailbox.md)) sends,
never a person's own address. One rule,
[`CaseMailSender.cs`](../../src/Pegasus.Core/Operations/CaseMailSender.cs),
decides From:

- From is a default, not a rule: every send but Forward may leave any
  send-ready Outgoing mailbox (Automation: `fromMailbox`).
- The default is the mailbox holding the message replied to; for a Case's
  report, chaser, rejection or photo link e-mail, the mailbox its instruction
  e-mail arrived in.
- A Collision Engineers staff forward is answered from the mailbox holding
  it, like any message.
- With none of these able to send, or no instruction e-mail, the default is
  the Principal's Send from ([principals](principals.md)); else staff must
  choose ("A From mailbox is required.").
- A reply leaving another mailbox than the one holding the message goes as a
  new "Re:" message to the same recipients, still recorded as that reply.
- Forward leaves the holding mailbox and shows only while it can send; Reply
  and Reply all show while any Outgoing mailbox can.
- Every Outgoing mailbox sends at most 36,700,160 encoded bytes.

## Other sends

All sends share one dialogue (From, To and Cc as editable boxes, each after
the first To removable, Subject, Message, attachments), each with its own
rules. Nothing
starts that is not a reply, forward, chaser, report, photo link e-mail or
rejection e-mail.

A send that answers an e-mail shows its whole conversation beside the form, so
staff can read it while they write: Reply, Reply all, Forward, the rejection
reply, and the Triage's Send chaser and Reply with finding. It holds the rows
the [e-mail dialogue](mailbox.md#the-message-dialog) lists, with their files.
Only the e-mail being answered starts open; the others unfold in place, and
nothing typed is lost by opening a message or a file. In a window of 1100px or
less it is under the form. On a phone (under 600px) each address shares a line
with its label, and the fields, then the conversation, scroll as one page above
Cancel and Send; every send's dialogue has that form there. The full page at `/Inbox/{id}` keeps it under the
composer, and a send that answers no e-mail shows none.

- **Reply** starts on the Reply-To addresses, else From (an unusable
  Reply-To refuses it); **Reply all** adds the original's To and Cc less the
  sending mailbox. A staff forward is answered as itself: to the member of
  staff who forwarded it, its subject as it came.
- **Mark query done**, on a Reply or Reply all to a message holding an open
  query, marks that query done when the Sent item is seen
  ([cases](cases.md)). AI-drafted replies: [automation](automation.md).
- **Send chaser** opens over the Case: a reply to the instruction e-mail, or
  a new message. To starts on the instruction's sender, paired image-intake
  senders and the repairer's directory e-mail; Subject "Re:" the
  instruction's, or registration and claimant; Message the Case chaser
  template. Sent, it records the chase on a Not ready Case.
- **Triage reply** answers the e-mail the Triage came from (a staff forward
  anywhere to its original sender, without "FW:"): the chaser while the Triage
  is open, then, once it is `Completed`, Reply with finding on the Triage
  outcome template. Its Sent item is the Triage's response evidence, never a
  completion condition.
- **Rejection e-mail.** Close case as Collision Engineers rejected offers a
  tick that starts ticked; unticking it closes without opening the e-mail.
  When ticked, the page reopens with the dialogue: a Reply to the instruction
  e-mail, or a "New message" To the report's addresses with Subject the
  registration and claimant. Its template reads "Good {greeting}," /
  "Unfortunately we are unable to accept this instruction for
  {registration}." / "Reason: {reason}" / "Kind Regards", `{reason}` being
  the close's. Principal cancelled sends nothing ([cases](cases.md)).
- **Photo link e-mail**: see [photo-capture](photo-capture.md).

## After a send

An accepted send of Send chaser, Reply, Reply all, Forward or the rejection
e-mail leaves the dialogue closed: staff are back where it was opened from, on
the Case, the Inbox, the message's page or the record, and that page says
"E-mail sent." once. A send is accepted as soon as the mailbox takes it
(Submitted); it need not yet be seen in Sent Items (Sent). Any other outcome, and any
refusal, keeps the composer or reopens it with the send's status. A reply on
an AI draft whose send left the job as it was reopens too, to say so
([automation](automation.md)). A Triage Case's reply has its own lines:
"Chaser sent.", "Reply sent." or the send's status.

## Send operations

The transition into Sending takes the Case workflow lock and rechecks each
carried report generation is current and deliverable. Create audit and
Undo audit take the same lock: each either sees the send in progress and
leaves the first report alone, or stales the report first and the send is
refused before transport. A pending send that carries the Audit's report, as
either attachment, prevents [Undo audit](cases.md#undo-audit).

Each send is one durable operation keyed by sender, mailbox and operation
key with a server payload hash; a reused key with another payload fails. A
report send by a connector or the Automation Actor is keyed by sender and
operation key alone, whichever mailbox it leaves from
([automation](automation.md)).
Progress survives a restart without a second send.

| State | Meaning |
| --- | --- |
| Submitted | The provider accepted it; not yet sent |
| Sent | Its exact Sent item was matched |
| Failed | Refused or stopped before the send; nothing was sent |
| Unknown | Ambiguous answer to the send itself (server error, 408, 429, time-out) |

- A stop proved to be before the send is Failed, and staff can send again at
  once. The proof is the operation's stage: it had not reached the send and
  nothing was submitted. That covers a fault or the caller leaving while the
  draft was being created or an attachment added, a draft that could not be
  found among the drafts read, and a stop before the send step. The failure
  codes are `staff_mail_pre_send_failed`, `staff_mail_pre_send_cancelled` and
  `staff_mail_draft_lookup_incomplete`; staff read the existing wording ("The
  report send failed." for a report, "Nothing was sent." for every other send)
  and Automation reads the state Failed and the code. The fault is logged
  once at Error with the step.
- A refusal at any step is Failed with its own code, as before. A fault in the
  send itself, or after it was started, is Unknown.
- A report sent at once from the Case page and refused gives its reason there
  in the Mail pages' words, where they have them: for a message that could not
  be prepared, "The message could not be prepared for sending. It may be larger
  than the mailbox allows. Nothing was sent.", and likewise for a refusal by
  the mail service or lost authorisation. Any send refused for its content is logged once at Warning
  with the operation, the generation or other context, the number of
  attachments and their bytes, and the mailbox's limit.
- Each preparation step (creating the draft, an attachment, an upload
  session) is tried up to three times, waiting a quarter then half a second,
  or the wait Microsoft asks for (Retry-After on a 429, 408 or server error)
  up to 10 seconds; a longer wait stops the step at once. A scheduled send
  stops trying once it is outside its booked minute, and that is checked
  again just before a write is repeated. The send itself is never repeated.
- What a repeat is allowed to assume depends on what was lost.
  - A 429 means the request was not carried out, so it is made again from the
    same bytes.
  - A lost response to creating an upload session is repeated: no file bytes
    went to that session, so nothing can be duplicated.
  - A lost response to creating the draft is settled by looking: the draft is
    used only when exactly one item in Drafts is marked as a draft and carries
    the operation's markers.
  - A lost response to a small attachment, or to the last chunk of an upload,
    is settled by finding the attachment on the draft with its name, type,
    size and hash. A lost chunk response in the middle of an upload is settled
    by asking the live session where it stands, even at zero.
  - Where that cannot be shown the step stops and the send is Failed with
    nothing sent. A late first request could still land and a second one
    could duplicate the attachment, so staff start a fresh send instead of
    Pegasus guessing.
- Unknown stays Unknown until the Sent Items check finds it. It is never
  resent automatically; its key replays it. An outstanding scheduled send
  remains visible in Scheduled e-mails.
- Staff stay on the page they sent from and see "The send result is not yet
  known." with the send's status; Automation tools return the operation.
- An immediate Unknown send does not block a new key. An Unknown scheduled
  report booking blocks another booking or immediate send of that report
  until resolved. A send still under way also blocks a booking of that report.
  Send status lines show the newest send.

## Sent evidence

Only the exact Sent item proves a send; a draft, preview, chaser draft or
staff note never does.

- Sent needs the item to match the send's Message-ID
  (`<operation id>@pegasus.invalid`), mailbox and attachment hashes. Evidence
  keeps Outlook's `sentDateTime` and who linked it, never the body.
- The Sent item links to the Case named at send. On an Inspection + Audit
  Case it belongs to the report carried; a send of both links to both works.
  What a link does to the Case is in [cases](cases.md). An initial report's
  Sent item marks its send Sent and is not kept or linked as evidence.
- Pegasus records exact Sent evidence only for a report e-mail it detects in
  an approved sending mailbox. A report sent outside Pegasus has no detected
  Sent evidence. Staff may separately record **Mark report sent** from the
  Case after sending by E-mail or WhatsApp; without a matching retained
  e-mail this is a report-sent mark, not Sent evidence. A Pegasus report send
  whose Sent item cannot auto-link waits unlinked for staff.
- Staff link, unlink and relink with a reason. A link by hand is refused
  unless the e-mail carried a report of that Case and the selected work.
  History keeps every link, and a confirmed link survives Outlook moving the
  item. The Sent Items poll is [mailbox](mailbox.md)'s.
- Each report send observed Sent writes one `management_event` on the Case
  (sender, report kinds, distinct recipients), read only in Action logs.
  A staff report-sent mark has no observed message identity, reply identity,
  observed-mail Action log or Sent Items tidy candidate. Removing the mark
  preserves its History and after-send tasks; a later exact e-mail can
  replace it only when its original discovery time fell within the mark's
  active interval.

## Delete case correspondence

Send report, the Case rejection reply to the instruction e-mail, a Reply or
Reply all answering a query (where Mark query done is), and Reply with finding
carry an optional **Delete case correspondence** tick. It starts ticked on
Send report and the rejection reply, and unticked on the query and Triage
replies. A rejection reply refused by validation or by the mail provider
reopens with the staff member's choice; the other composers return to their
usual default. A rejection sent as a new message
because the Case has no instruction e-mail has no tick. Any other send naming
it is refused (Automation: `deleteCaseCorrespondence`, off unless the caller
sets it).

- Once the Sent item is confirmed, the Worker's every-minute run moves the
  Case's received e-mails to Deleted Items, recoverably, changing nothing in
  Pegasus. They are the Inbox-scope messages linked when the send was
  prepared (and a Triage's request e-mail), dismissed ones included, in a
  mailbox still activated with at least one use ticked; our Sent items,
  uploaded `.eml` files and later mail stay.
  For a scheduled send, Pegasus freezes the eligible correspondence when
  staff book it. Messages that arrive or are linked
  after booking stay where they are; before moving a frozen item, Pegasus
  checks that it is still eligible. Rescheduling does not change the selection.
- A staff forward is moved alone: the original it was made from stays in the
  mailbox that forwarded it, unless it is itself linked to the Case.
- If the query was resolved before Send, an ordinary Inbox query reply goes
  without either tick and the Automation tool refuses the query-only request.
  A verified rejection reply still takes its correspondence tick.
- One failed move leaves the rest moved; later runs retry, stopping after
  three failed runs. Throttling and a Graph server error are not failures
  ([mailbox](mailbox.md) says what each leaves).
- Outcomes show on the Case's Notes (the Triage Case's for Reply with
  finding) with their counts, as "Case e-mails moved to Deleted Items" or
  "Case e-mails not moved". The answered-instruction move is
  [mailbox](mailbox.md)'s, shown as "Instruction moved to Deleted Items" or
  "Instruction not moved".

## Return by the Principal API

A report can also go back to its Principal by the Principal API, as part of
the send staff make; [principal-api](principal-api.md) owns when and how.
