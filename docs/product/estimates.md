# Estimates

The repair estimate on a Case: its repair specs (lines, labour rate, VAT and
totals) and their versions, estimate imports, the Worker's reading of filed
Audatex estimates, and estimating in Glass's from the Case page. Staff and
Engineers work in the Case page's Repair Spec section; the Pegasus Desktop
assistant only proposes drafts, and a connector's own Glass's sessions land as
Drafts.

## In short

- Each work of a Case has at most one Current repair spec. A spec a member of
  staff types in, imports or brings back from Glass's is Current at once;
  **Use repair spec** switches to another live spec.
- Figures come only from typed lines, the deterministic Audatex and Glass's
  readers, or AI drafts. An estimate is never OCR'd, and an unreadable or
  ambiguous source refuses the whole import.
- An import is keyed by Case work and source hash. The same file on that
  work replays the same spec.
- A Glass's estimate belongs to the spec its return landed: **Glass's** on
  that spec reopens it, and its return updates the same spec.
- A spec with lines made outside Pegasus can be rebuilt in Glass's: **Glass's**
  first asks whether to import it, and the import lands as a new Glass's spec
  beside it.
- A Glass's answer that was lost stays Unknown and holds the account until
  the owning staff member closes the session with a reason; for a connector's
  session, any member of staff who can open the Case's assessment.
- A connector runs Glass's sessions of its own, under the Glass's login of the
  person it acts as, and helps in an Engineer's open session. A session it
  finishes lands as a Draft.

## Repair specs

### Current spec and drafts

- A Case holds any number of live specs and at most one Current spec, shared
  by every report projection of its work.
- A spec created by **New repair spec**, a staff import or a Glass's return
  is Current when it is created. The spec it replaces stays in the list.
- An AI draft only proposes. It stays a Draft until a member of staff presses
  **Use repair spec**, whoever it is recorded under: what a connector or the
  Pegasus Desktop assistant types in or imports for a member of staff is
  recorded as theirs; what it types in is typed as an AI draft, and an import
  keeps its document's route. Any import through MCP stays a Draft.
- The Automation Actor and a connector may edit any live spec in place, the
  Current one included, but never put a spec in use.
- The Current spec stays editable while the Case is writable. Each change to
  it, including a scaling, restore or removal of scaling, marks a generated
  report stale.
- **Duplicate** copies a spec as "<name> copy", which is not Current and
  belongs to no Glass's estimate.
- **Discard** deletes a spec that is not Current, with its lines and
  versions; the Case history keeps who discarded it, when and why. The
  Current spec cannot be discarded. A report already generated or sent keeps
  its own copy.
- A Case with no Current spec, or a Current spec with no lines or no labour
  rate, cannot generate a report.

### Audits

Create audit copies every live spec, with its lines, into the Audit;
numbered versions and supplements are not copied. After a Repairable, Cash
in lieu or Contract repair outcome no copy is Current and staff press **Use
repair spec** on the Audit; otherwise the Current choice is copied too
([cases](cases.md)). From then on the primary work and the created Audit
work each have their own Current spec, feeding their own report. The Case
page's Audit view and the [connector](automation.md) with `work` omitted
or set to `current` read and write the created Audit's specs. To read or
write the first report's specs, use `work` set to `inspection` on an
Inspection + Audit Case or `primary` on a paired standalone Audit, as in
the [primary view](case-workspace.md#inspection-and-audit-views).
That view offers no Glass's. The connector's Glass's tools stay on the
current work.

A Glass's session made while an Audit stood belongs to that Audit. Once the
Audit is undone ([cases](cases.md#undo-audit)) the session imports nothing and
its return is not reopened: a resume, a vehicle choice or the connector's
finish is refused with "The Glass's session was not resumed. Retry the
operation." Pegasus stops retrying a return that was waiting for Glass's, and
its wait ends at the usual two hours. The session stays with its owner to
close.

### What a spec holds

- A stable identity, ordered lines, its source route (manual, AI draft,
  Glass's, Audatex PDF, JSON), the source document's
  identity, version and hash, the labour-rate card and version if one was
  chosen, its VAT status, and who created it and when. These routes are
  provenance, never authorities.
- Totals are calculated from the lines and header whenever they are read.
- A spec holds at most 500 lines on every path that records one (Case save,
  MCP, AI draft, every import). This is a technical ceiling of the Case form
  and the printout, not a business rule. Anything over it is refused whole.
- One line vocabulary and one calculation basis. An imported line keeps the
  values its source printed beside any amendment.
- Hours are stored at full precision. The editor shows them to two decimals;
  the rollup, gross, scaling and Versions draft use the stored figure, and the
  statement and Compare sheet show two decimals like the report.
- What the report's new parts, repairs and additional operations lists take
  from the lines is [reports-and-sending](reports-and-sending.md)'s.

### VAT status

The repairer's VAT status is recorded on each spec and nowhere else on the
Case. The report reads the ticked costs from the Current spec. The default is
Registered and does not block **Use repair spec**; Not registered is a choice.
Core refuses Unknown for every caller. An MCP save that omits the status over
a stored Unknown records Registered, and a version frozen as Unknown restores
as Registered. How VAT reads on the report is
[reports-and-sending](reports-and-sending.md)'s.

### Labour rate

- **New repair spec** starts on the Standard card.
- A spec an import creates (a dropped or filed estimate, or a Glass's return
  that starts a spec) starts on the rate its document prints: the panel or
  labour rate per hour, never the paint rate when the two differ. An Audatex
  report that prints no labour rate gives its paint rate; a Glass's sheet
  gives its Body rate.
  - A card's rate takes that card, Standard before Prestige/Aluminium.
  - A card's rate plus the 15% regional uplift, to the penny, takes that card
    with the uplift ticked.
  - Any other rate is Custom at the printed rate.
  - A document that prints no usable rate starts on Standard.
- A return or import that updates an existing spec keeps that spec's rate.
- Staff can change the rate: Standard, Prestige/Aluminium or a typed Custom
  rate, and a 15% regional uplift on a card (suggested when a repairer,
  claimant or storage postcode is in London and the Home Counties). A typed
  rate is Custom and turns the uplift off. The spec records the card and its
  base rate, or the typed rate alone. Card rates are set in
  [administration](administration.md).

### Saving and replay

- The editor has no save of its own: the Case's one Save carries the spec
  with the rest of the Case, and a spec it leaves unchanged is not rewritten.
- The Save keeps the Case version and line identities submitted. A retry of
  the same operation returns the same spec in its current state and never
  reapplies an older edit. Changed intent under the same operation key is
  refused, as is a new operation against a stale Case version.

### Versions, scaling and compare

Every import, scaling, removal of scaling, restore and sent report freezes a
numbered version recording how it came about; the version a sent report used
is marked.

- An import onto a spec freezes the grid it replaces first, then the import.
- **Restore** freezes the outgoing content, then makes a frozen version the
  spec's content.
- An import's two freezes reuse the latest version when its content is
  unchanged; a scaling, restore, removal of scaling or sent report always
  adds a number.
- **Target % of value** lowers a spec. Staff with the casework right and the
  Automation Actor may scale. One factor lowers every part price, every
  materials figure and the labour rate, each to its floor (£50 an hour and
  65% of price unless other floors are set); hours never move. The scaled
  rate lands on a whole pound or 50p, never below its floor or above the
  starting rate, as a typed rate with no card or uplift. The range runs from
  the lowest share the floors allow, rounded up to a whole percent, to the
  spec's own share, so scaling only lowers prices. A contract repair's agreed
  sum below that share is the starting target.
- Moving the slider previews: nothing is recorded until **Apply**, which
  saves any pending change, freezes the saved spec, saves the scaled spec and
  freezes it as the scaled version. **Remove scaling** returns the spec to
  the version frozen before, and is refused once a later import has changed
  the spec. The readout says "as estimated" or "scaled from estimate", and
  ends `labour at floor` when the rate stops at its floor.
- Recording a contract repair's agreed sum sets the outcome to Contract
  repair and previews scaling to that sum; see
  [findings-and-settlement](findings-and-settlement.md).
- **Compare** sets any two specs or frozen versions side by side, line by
  line, each valued at its side's rate, starting from More at the last sent
  version against the working draft. It prints on its own sheet.
- A spec that an import changed supplements the version the last sent report
  used (else the grid it replaced), with the reason "Supplementary estimate
  received"; no statement is composed against a version with no lines. The
  newly composed supplementary statement leaves added and removed included
  operations out of the rows it names, and leaves out changes included on both
  sides. It names changes between included and chargeable work. A stored
  statement keeps its text even in a new report. The
  statement prints on the report only when the Engineer says so; **Dismiss** clears what the spec supplements, recorded by
  the next Case Save.
- Send to AI proposes only.

## Importing an estimate

The estimate import reads Audatex full-report PDFs, Glass's calculation sheet
PDFs, Glass's XML exports and Pegasus's own JSON estimate format through
their own deterministic readers. The reader is found from the registered
types; an ambiguous file is refused, never guessed.

### Where it lands

- A file imported from the Repair Spec section lands on the spec the section
  shows; one imported from its Files row lands on the spec in use; with no
  spec, the import creates one.
- Landing on a spec replaces its lines and source and keeps its name,
  labour-rate card and VAT. Its discounts are kept unless the document
  carries one: an Audatex parts deduction replaces the discount set (parts at
  the deduction, the others at zero). The updated spec is Current.
- An import through MCP always creates a new spec, which stays a Draft.
- A Files row offers the import only for a confirmed file Pegasus did not
  generate that the Worker has recognised as an estimate.

### Source and replay

- A staff upload stores the source as a Case document first (type External
  estimate; see [documents](documents.md)), then parses it in the same
  Import action. The stored source stays in Case Files even when the parse
  refuses it.
- The reader can accept a file whose contents Core then refuses: a line
  value longer than a spec line holds, or a spec name longer than a name
  holds. Nothing is imported, the stored source stays in Case Files, and the
  page shows Core's own sentence for the refusal, for example "An estimate
  line description cannot exceed 300 characters." The refusal is logged with
  its Case and its sentence.
- An import is keyed by Case work and source hash. The same file on that
  work replays the same spec. A replay leaves the spec in use as it was.
  When the returned spec is not Current the page says "This file was
  already imported. Its repair spec is shown; the repair spec in use is
  unchanged." An import onto the spec in view replays only to that spec's
  own source; another spec holding the same hash does not stop it. A retry
  after an interrupted or refused parse reuses the stored document without
  uploading it again. A discarded spec is gone with its source, so importing
  that file again creates a new spec.
- Before reading a replay or parsing, the import proves the actor, the Case
  version and the edit lease (holder, token, expiry), and the Case must be in
  an assessment-writable state: Not ready, Review, With Engineer or Report
  sent. The save transaction checks again. A file occurrence must name the
  exact confirmed, non-removed version.
- A replay of the original operation does not revive its old lease or assume
  another Case version increment.

### Readable text only

Estimate PDFs need readable embedded text. A scan-like page, an unusable font
map, an unsupported or ambiguous file, missing required evidence or any
reconciliation mismatch refuses the whole import with an explicit reason.

### VIN

The VIN a Glass's export or calculation sheet, or an Audatex report, names
fills the Case's VIN in the import's own transaction, only where the Case has
none. Its history line is "Glass's VIN filled the Case's empty VIN." for
Glass's and "The estimate's VIN filled the Case's empty VIN." for any other
estimate.

### Audatex full reports

- Each LABOUR and PAINT WORK section prints its own `Time Basis N WU = 1 HR`,
  which can differ between the two. The section's work units reconcile to its
  printed total and are then divided by its basis, so every line carries
  hours. A section with no readable basis refuses the import.
- A line value printed with its `*` joined (`3.0*`) reads as the value.
- A line's description takes the rows of text printed under it, such as an
  operation's `INCLUDES:` list. A description longer than 300 characters is
  cut at 300 for the line, without splitting a surrogate pair; its full text
  remains in the kept PDF.
- The printed Total Paint And Material Cost lands on the first paint line,
  or on an added "Paint materials" line when there is none. Extras are fixed
  Specialist sums at their printed price.
- On a full report whose assessor set a fixed paint and material cost (no
  MATERIAL COST section), the Calculation block's `Paint Material Costs` row
  gives the paint and material total, placed as Total Paint And Material Cost
  is; a report printing both refuses the import.
- A LABOUR line whose description starts with "Specialist" is a Specialist
  line by hours, costed at the labour rate.
- The parts footer is read past Sub Total: `Deduction from RRP`,
  `Sundry Parts` and `Total Parts`. A Sundry Parts amount above zero becomes
  one New part line named "Sundry Parts" at the printed amount. A deduction
  above zero becomes the estimate's parts discount. The footer must reproduce
  `Sub Total × (1 − deduction) + Sundry = Total Parts`, or the import is
  refused. A report that prints no footer imports without it.
- A footer row printed more than once refuses the import and names the row:
  "The estimate prints more than one Deduction from RRP row, so nothing was
  imported." A print that carries two calculations prints the footer twice
  and is refused this way.
- Audatex works the sundry out after the deduction while Pegasus discounts
  every part line, so an estimate with a deduction totals a few pence below
  the document's parts total.
- A LABOUR, PAINT WORK, PARTS or Extras section that prints a total above
  zero and reads no lines refuses the import.
- The invoice form is the Audatex print with a `Claim Reference:` row and no
  assessment number or version. Its claim reference and created date name
  the document, and each page's header ends at that row. Everything else is
  read and reconciled as on a full report: its time basis prints as
  `10 WU=1 HR.`, its PAINT WORK column heading prints the paint type where
  Description stands, and an amount printed alone just above its label
  (`Total Extras`) is that total.
- The invoice form's Calculation block gives the paint and material total,
  `Total Paint/Materials Costs`, placed as Total Paint And Material Cost is.
  It prints no rate: the labour rate is `Total Panel/Mechanical` over the
  labour hours (Total Work Units over the time basis), to the penny, and the
  paint rate is `Total Paintwork` over the paint hours. A rate is kept only
  when it gives the printed money back to the penny; otherwise there is
  none, as for a report that prints no rate.
- The Calculation block's Additional Costs list is the rows printed indented
  under its `Additional Costs` heading, above `Total Additional Costs`. Its
  `Cost of Specialist` row is the Extras total, already imported as the
  Extras lines, and must equal `Total Extras`. Every other row above zero
  becomes one fixed Specialist line named as printed, at its printed amount,
  so the spec's Specialist figure equals `Total Additional Costs`; a row at
  zero adds no line. A row whose amount cannot be read, an item or total
  printed twice, or a VAT row whose "@ N %" cannot be read, refuses the
  import. When an indented amount wraps its final pence digit to the next
  line in the same money column, the reader joins the digit before checking
  the printed totals.
- When the Calculation block prints `Grand Total Excl VAT`, the document must
  add up to it from what the lines carry: the Additional Costs rows to their
  total (a block that prints no rows has `Total Additional Costs` equal to
  `Total Extras`); `Total Labour` to `Total Panel/Mechanical` plus
  `Total Paintwork`; its `Total Parts` to the parts total; a standard
  report's `Total Paint/Material` to the MATERIAL COST total; Total Labour,
  the paint and material total, Total Parts and Total Additional Costs, less
  an `Overall Discount` that must be zero, to `Grand Total Excl VAT`; VAT at
  its printed percentage to the VAT row; and a printed `Grand Total Incl VAT`
  to Excl VAT plus a printed VAT. Four of these pass when they are within
  1p: `Total Labour`, `Grand Total Excl VAT`, VAT and `Grand Total Incl VAT`;
  anything more is still refused, and every other check is exact. Otherwise
  the import is refused with "The document's printed totals do not
  reconcile; nothing was imported." A
  report that prints no Grand Total imports as before: its Additional Costs
  list adds no line, and none of these rows refuses it. On the
  invoice form, the amounts of Overall Discount, the Grand Total rows and
  VAT print just above their labels, as the Total rows' do.
- An imported Audatex line is tagged "imported · Auda".

### Glass's calculation sheets and XML exports

Both routes land the same spec.

- A sheet with priced rows uses its operation sections (Body, Mechanical,
  Electrical, Auxiliary work, Upholstery, Dent repair, Mechatronics, Special
  work; at least one), Paint when present, and Additional costs, with included
  operations, guide codes, unambiguous part numbers, notes and printed
  amounts. Paint may be absent only when no Paint section, rows, Summary row or
  paint amounts print; any Paint section that prints must be complete and
  reconcile. When Paint is absent, there is no Paint rate to compare. An
  unknown summary row refuses the import. An empty sheet with no
  section rows and zero totals, ending its Summary with `Total repair costs`
  at zero, is read as empty and refused by the session as carrying no estimate
  (`glass.export.empty`). Glass's `Selected criteria` heading may follow that
  zero total. Until `Additional Fields`, its rows may contain text only in the
  label column, not a Total, VAT, repair-cost, `Sundry items`, section or
  `Part index` label; no criteria rows is also valid. A non-zero
  `Total repair costs`, or that row beside section rows, is still refused.
  `Additional Fields` and `Part index` are
  accepted only in the empty layout.
- Sheet labour hours are already net of overlap and are not reduced again by
  the XML's gross-time rule. The sheet's time unit (`1 Hour` or N work units
  to the hour) converts every printed time to hours; the XML's `TimeUnit`
  does the same, 60 being the hour.
- Parts and position appendices are evidence for existing rows, never extra
  charges. When no operation-section row is classified as Replace, Glass's
  prints no parts table and the sheet is read without one. If any such row is
  present and the parts table is absent, the sheet is refused. The Position
  appendix stays required and complete. When the parts table is printed, its
  existing joins and Total Parts reconciliation are required.
  Repeated charges and clipped text stay as printed.
- A `Sundry items (N %)` Summary row contributes its printed amount to the
  material-total reconciliation. An amount above zero becomes one parts line
  named `Sundry items`; zero adds no line. A repeated row, unreadable amount or
  material total that does not reconcile refuses the sheet.
- Whole-row, section and document reconciliation is required. Section labour
  must equal the printed rate × section hours. When an Additional costs
  section is present and both the Body and Paint rates are printed, the two
  must agree: Additional costs prints no rate, so its labour is checked at
  the Body rate (else Paint's), and without either rate its section cannot
  reconcile. Its hours stay out of the Total Labour hours while its cost is
  in. The document's Total Labour must equal either the sum of the section
  labours or the one rate × total hours, rounded once, plus Additional costs.
- An additional operation (the XML's Extra costs, Glass's own set-up time
  included; the sheet's Auxiliary work or Additional costs `EC` row) is a
  Specialist line: priced by hours at the spec's rate, or a fixed sum when it
  has no hours.
- An included operation is a no-charge Other line, with no hours or price,
  noted as included in its row. It is never a new part. It stays in the
  Repair Spec grid, indented with its note, and is left out of the Case
  page's and report's Additional Operations lists, the figure breakdown and
  Print Repair Spec.
- A part's side prints after its description, `(L)` or `(R)`.
- A guide time or price the engineer changed in Glass's, Glass's reason for
  it (XML only), and a row's annotations and selected criteria are the line's
  note. Each distinct selected criterion appears once in the XML note, in
  first-seen order. A line note from XML or the calculation sheet longer than
  500 characters is cut at 500 for the line, without splitting a surrogate
  pair; its full text remains in the kept XML or sheet PDF.
- Every operation lands from one table both routes share. An Old for New
  position (the sheet's `RN`, Renew) is a new part at the price and hours
  Glass's exports, which are already net of the deduction; its note is the
  changed guide price and time and Glass's own reason. Partial renew is a new
  part. Partial repair (`PR`), Paintless dent repair (`DP`) and both
  Synthetics repairs (the serious one prints `PS`) are a repair. Dismantle and assemble (`DM`) is a
  remove and refit. Adjustments (`A`), Sealing (`S`), Control and adjustment
  (`CA`), Remove air (`RA`), Cavity wax protection (`HO`), Diagnostic (`D`),
  Underbody coating (`UN`) and Wheel balancing (`WB`) are Other labour.
  Surcharge (`EC`) is the additional operation above. The XML is matched by the
  names exports have shown and by the labels Glass's dialog shows, without
  regard to case. The sheet prints `PN` for both Partial renew and Synthetics
  repair normal, so a printed `PN` is Other.
- A free paint row (the XML's `Free_Paint`: special table metal and plastic,
  user defined paint) is a paint line by its level, as a painted part is.
- A repair kind or printed code Pegasus has not seen is an Other line with its
  price and hours, noted "Printed operation:" and the kind. An XML position
  type not seen yet is read by its prefix: `Paint_` is paint preparation,
  `Part_` or `Free_` a part row by its repair kind. A position with no repair
  kind, and a position type with none of those prefixes, refuse the import, and
  the log names the type.
- On the calculation sheet, a row the parts appendix does not list keeps no
  part number, and a user-defined part listed with no number is read. A flag
  printed run together with its amount (`1,234.00*F`) is read as if printed
  apart.
- A paint row's level is its line type, from one table both routes share. A
  level the table does not name refuses the import.

| Line type | Sheet level | XML material and level |
| --- | --- | --- |
| New paint | `I`, `K1R`, `K1N`, `K1G` | B 3, K 2, K 3, K 4 |
| Blend | `B` | B 4, K 5 |
| Paint repair | `II` (inner surface), `III`, `IV`, `SP`, `K2`, `K3`, plastic `SP` | B 0, B 1, B 2, B 6, K 0, K 1, K 6 |
| Preparation | no level, for the listed preparation rows only (preparation, spot-repair preparation, colour mixing, sample, clear-coat surcharge, first colour); any other paint row with no level refuses the import | no level |

- Glass's marked-up paint material (the sheet's `Z`, the XML's
  `PaintMatExtraAppl`) is the note "Markup material".
- A non-zero discount, surcharge, small-material, sourcing, disposal or
  environmental fee the XML prints is noted on the first line with room,
  beside Glass's net. It changes no line and no total.
- An XML export's PDF attachment with a missing or blank `Document` is treated
  as absent: its estimate lines import and no calculation sheet is filed for
  that estimate. Other attachment types and unreadable attachments still
  refuse the export.
- The source's rates select the labour-rate card only for a new spec
  ([Labour rate](#labour-rate)); its VAT never sets the repairer's VAT
  status.

## Filed Audatex estimates

The Worker reads each newly filed Case file once to record whether it is an
estimate and in which format. Files Pegasus generated are not read. When a
file is newly recognised as an Audatex estimate, the Worker records what it
states on its Case, on a Case of any type:

- the document type its header gives ([documents](documents.md));
- its odometer reading, with its unit (miles when none is printed), which the
  [mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage)
  places: a document mileage, or our own estimate where the file is typed CE
  estimate;
- its VIN in the Case's empty VIN.

Rules:

- Page one prints the producing company above the assessment number, and
  the vehicle details print `VIN Number:` and `Odometer:` (a reading with its
  unit, or `Not Known`; zero is no reading). A value is read only from the details' own column,
  never from the Model Specs beside it, and a value printed twice differently
  is not read.
- The VIN never replaces one the Case holds, a lookup's included. A filled
  mileage moves a Not ready Case waiting only for mileage on to Review, as an
  original report's does ([cases](cases.md)).
- The type and mileage are one history line, "Estimate read: <file>", with
  what it set in the row's before and after; the VIN has its own line.
- The reading is system work. It waits while a member of staff is editing
  the Case, records nothing on a closed Case, and records once
  per version. A version already recorded as an estimate is never read again
  for these values.
- A Garage authorisation and invoice Audit waits for a confirmed External
  estimate before Review ([cases](cases.md)).

## Glass's estimating sessions

A Glass's session is one member of staff's one visit to Glass's from a Case,
under their own Glass's login; a connector's own sessions are
[below](#connector-sessions). An estimate's lasting identity is its Glass's
stock vehicle, recorded on the spec its return landed with the estimate id
and the vehicle facts it was proved against.

### The Glass's button

The Repair Spec section offers one **Glass's** button and no Resume. It is
shown only in edit mode, with an enabled Glass's login, on a host with
Glass's configured; elsewhere a press is answered "Glass's is not available."
What it does depends on where it is pressed:

- While the staff member's own session on the Case still holds the account,
  it continues that session: an interrupted preparation carries on, an open
  estimate reopens, and a held return lands.
- On a spec that belongs to a Glass's estimate, it reopens that estimate in a
  new session under the pressing staff member's own login. No vehicle is
  made.
- On a spec with lines that belongs to no Glass's estimate, it first asks
  "Import into Glass's?": "This estimate was made outside Pegasus. Import it
  into Glass's and open it there?" **Import and open** rebuilds the spec in
  Glass's ([Rebuilding an estimate made outside Pegasus](#rebuilding-an-estimate-made-outside-pegasus));
  **Open an empty estimate** starts a new estimate on a new stock vehicle, and
  **Cancel** closes the question. Every such spec is asked, whatever route it
  came by, and the outside estimate's vehicle is not checked against the Case.
- On any other spec or with no spec, if the Case's latest confirmed return
  from Glass's was not imported because Pegasus could not fetch or read it,
  because it was for another vehicle (registration, mileage or type), or
  because it was empty, it reopens that saved estimate in a new session under
  the pressing staff member's own login. No vehicle is made. Otherwise, and
  always on **New repair spec**, it starts a new estimate on a new stock vehicle.
  This is how a Case holds a second Glass's spec. When the plate is unknown
  or its sole candidate has a different type number, the window can ask
  which vehicle to use
  ([A plate Glass's does not know](#a-plate-glasss-does-not-know)).

A launch is refused when the Case records no registration, no mileage or an
unrecognised mileage unit. A press against a Case that changed after the page
was drawn, or whose edit lease ended, is refused with "The Case changed.
Reload it and retry."

### Reopening a spec's estimate

- Any member of staff holding the Case edit may reopen a spec's estimate.
  The reopen ends a colleague's live session on the same vehicle and frees
  its account. While that session is landing a return, the reopen is refused
  and can be retried. Work the colleague saves in Glass's later arrives with
  the next return.
- On a real stock vehicle the Case must still record the registration the
  estimate was started for. A changed registration is refused before Glass's
  is contacted and before a session is recorded, and holds nothing. A
  corrected mileage, or any change on a placeholder, reopens.
- A reopen proves the vehicle, then starts with estimate id 0 as the portal
  does, and accepts only an answer naming one of the session's recorded
  estimate ids or the spec's. Any other answer leaves the session Unknown
  without opening the estimator.
- Whatever else stops a reopen of a spec's estimate is a plain Failed that
  frees the account, and the next press reopens again.
- A fresh estimate for a spec comes from clearing its lines inside the
  estimator, or from discarding the spec. The portal's own Reset Repair
  Estimate is not supported: the reopen of such a vehicle is refused.

### Rebuilding an estimate made outside Pegasus

**Import and open** starts a new estimate on a new stock vehicle, as any first
press does. Pegasus then opens Glass's editor itself, adds the spec's lines as
Glass's own dialogs serve them, saves, and brings the estimate back through
the return path, so it lands as a new Glass's repair spec beside the outside
one. The same work then reopens that spec's estimate for the staff member, as
**Glass's** on that spec reopens it, and the Glass's window opens it with no
second press. A reopen that does not open leaves the new spec on the Case,
where **Glass's** reopens it; no line is sent to Glass's again.

No figure is typed: a rebuilt line carries Glass's own figures. A line Glass's
has no row for is left off and listed. A Specialist line is added when exactly
one row of Glass's special-operation list has exactly its name; an included
operation and paint preparation are not sent, because Glass's adds them
itself; every other line is left off and listed as not built.

A new part is added too, pressed **Part** in its own dialog, when Glass's part
list gives its row without an equipment question. A Glass's export's part is
found by its part code and the side its description names, and an Audatex
sheet's by its part number. Where Glass's lists the same part (the same number,
price and hours) on more than one drawing, the first is used. It is left off
and listed:

- as waiting on an equipment answer, when the row Glass's would give depends on
  the vehicle's equipment (variants of the part, time rows by equipment, or a
  part shown only with some equipment), or the number is a variant's. The
  rebuild answers no equipment question and leaves off a part shown by
  equipment even where the vehicle's criteria show it; only a connector's
  own add answers the question or adds such a part ([automation](automation.md#glasss-sessions));
- as having no row, when Glass's part list has none with that code and side, or
  that number, or the row offers no Replace;
- as having more than one row, when the code or number finds rows that are not
  the same part;
- as having no Glass's part code or part number, when the line has neither (a
  spec typed in, drafted or imported as JSON);
- as a refused dialog, when the dialog Glass's serves is for another part or
  another side. Nothing is posted for it.

A Glass's export's repair and remove-and-refit lines are sent too, with
whatever hours Glass's serves for them. Each is found by its part code and
side as a new part is, and left off for the same reasons. Its row must also
offer the line's operation, and Glass's must have at most one time row of that
operation for the part; more than one is listed as having more than one row.
Its dialog is the one Glass's serves for the part, with the operation changed
to R (Repair) or UI (Uninstall and install) as a person changes it, and is
pressed **Part**, or **OK** for a part that cannot be painted. Glass's often
serves no price and no hours, as it does for Repair in every dialog captured;
the dialog then asks whether to go on without a price or a time, the question
is answered OK, and the line lands with no figures; the Engineer types the
hours in Glass's. A dialog that would ask for a reason (more hours than
Glass's own), reload itself or open another dialog for the operation is a
refused dialog. A repair or remove-and-refit line from any other route has no
Glass's part code and is left off as not built, as is a Glass's PDF's partial
repair (`PR`), which is not the Repair the build sends.

A Glass's calculation PDF prints a labour guide (`S0503XRX`, `NN`), not the
part code, so its parts find no row. A paint line is left off and listed as not
built even beside its part: a Glass's export's paint row carries a paint code
(`1640` for a bonnet), not its part's code, so nothing on the spec ties the
two.

- A line whose dialog Glass's refuses before anything is sent is left off and
  listed, and the build goes on.
- A line whose answer is lost is listed as not confirmed, and nothing more is
  added. What Glass's saved is brought back, and its export decides what the
  new spec holds.
- When Glass's editor cannot be opened, or nothing could be placed, nothing is
  saved, and the staff member gets the empty estimate **Open an empty
  estimate** gives. The Case's Glass's line then says "The estimate could not
  be imported into Glass's, so an empty estimate was opened." to the staff
  member who ran the build, beside the code it stopped at, while that session
  is the one the page shows them. A build a restart interrupted is continued as
  a launch and says nothing of it.
- A save whose outcome cannot be known leaves the session `Unknown`, holding
  the account, as any lost answer does; a save Glass's reports as not made
  leaves it `Failed`. Nothing is imported either way.

The staff member who ran the build sees, on the new spec, the list of the
outside estimate's lines: what was sent, or why not, and Glass's price or hours
where they differ from the outside estimate's. The reopen in the same window is
part of the build, so the list stays until the staff member's next press of
**Glass's** on the Case.

### The return

- A later return for an estimate updates its spec in place, as an import onto
  a spec does: the grid replaced is frozen first, the return after it, the
  spec supplements the version the last sent report used, and it becomes
  Current. Edits made in Pegasus after the last return are overwritten.
- If that spec was discarded, the return lands as a new spec belonging to the
  same estimate. Create audit copies the tie, so the Audit's copy belongs to
  the same estimate.
- The same export replays to its spec; another spec holding the same hash is
  not it. A replayed return reports its estimate as recorded.
- The session's XML export and calculation sheet are filed as CE estimates,
  as the next Box version on a later return ([documents](documents.md)).
- The return lands under the returning staff member's own edit authority.
  When that authority has lapsed (a Case save, a hand-off, a fresh edit
  session or an expired lease while Glass's was open), it lands under their
  live lease, or a fresh lease taken for them when nobody holds the Case,
  without ending their session. While another member of staff holds the Case
  the result waits, held, for its owner to press **Glass's**. A callback
  replay creates no second spec or change.

### Background work and the window

- A launch, reopen or continued session checks the Case authority, account
  and vehicle, records the session and answers at once. The provider work
  runs on a bounded queue in the Web host (never the Worker), one session's
  work at a time; with the queue full it runs in the staff member's own
  request and is never dropped.
- A return is checked and claimed at once: an unknown callback or a stranger
  is refused before the one-use token is spent. The same return delivered
  again while its import runs waits on the same work.
- While work runs the session cannot be closed: Close is absent and a posted
  Close is refused with a reason. A second click of the same launch waits on
  the first click's work.
- Only the owning staff member sees the window or its progress. A connector's
  session has no window. The estimator address is never in the page or
  a progress answer.
- The window, whenever it is on Pegasus, is a navless frame with one card
  titled "Glass's" that names the Case by its reference and registration. Its
  one status line reads "Preparing Glass's…", "Building the estimate in
  Glass's…" while a build runs, or "Bringing the estimate back…", with "Still"
  in front after five seconds, and under it "Keep this window open." While a
  build runs and no return has been accepted, a line beside the status counts
  the lines tried so far of those it tries, such as "12 of 34". Once the
  build's return is brought back, the window waits on the reopen of the new
  spec and opens the estimator; if that reopen did not open, it reports the
  build's outcome on the Case as after any return. It has no link and no
  control, and moves on by itself (a timed reload without script); the one
  exception is the vehicle picker
  ([A plate Glass's does not know](#a-plate-glasss-does-not-know)). The Case
  page opens the window on this card. As it hands its outcome to the Case it says
  "Returning to the Case…" without the line under it, and closes.

### A plate Glass's does not know

When Glass's returns one candidate with a different type number from the
plate lookup, staff starting a new estimate choose the vehicle in the picker
(operator, 11 December 2026, #2669). This includes **Import and open**.
The picker also opens for a plate Glass's does not know. The Case's Vehicle
type decides which search tree is available on each route.

| Case Vehicle type | Unknown plate | Sole candidate with a different type number |
| --- | --- | --- |
| Car or unrecorded | Car (`10`) | Car (`10`) |
| Van | Light commercial (`20`) | Light commercial (`20`) |
| Motorcycle or Scooter | Blank vehicle | Motorcycle (`30`) |
| Any other recorded type | Blank vehicle | Launch refused |

The picker shows only the Case's type, or Car when unrecorded. To change
trees, correct Vehicle type on the Case and start the estimate again.
A connector gets a placeholder for an unknown plate and a refusal for the
mismatch. A reopen, and a session whose vehicle is already known, do not search the plate. A launch continued before its plate search finished does search.

- The launch searches the plate once. One matching candidate, even among
  several, starts the estimate as usual. An empty or unreadable list,
  several candidates with no match or more than one matching candidate
  still refuse the launch. A different number on a sole candidate never
  selects a vehicle for the Engineer.
- When a choice is needed, Pegasus reads Glass's search tree once. The session
  waits, open and holding the account, with no vehicle and no estimate. A tree
  Glass's will not answer fails the launch (`glass.tree.request`) as any
  launch stage does, and frees the account. The same happens if a picker
  read finds the Case has changed to a type with no tree. The host log says
  when the session waits for its vehicle.
- For a different type number the picker says "Choose the vehicle." For
  an unknown plate it says "Glass's does not know <registration>. Choose
  the vehicle." Its filters are Vehicle type, Plate year (1999 to the current year,
  where Glass's tree answers), Plate month, Make, Model,
  Body type, Doors, Fuel, Transmission and Engine. The motorcycle tree
  omits the Body type and Doors filters and gives Engine in cc. Any filter
  option Glass's lists with neither a key nor words is left out of the filter,
  and those vehicles are still listed when that filter is at Any. The
  results still show all eight columns. Filters start from what the
  Case records: plate year and month from the vehicle lookup's first-use
  date, tagged Lookup, or without one the Case's Year, with the month left to
  the Engineer, and a year outside the picker's range is left unset; make
  ignoring case; model as the longest Glass's model name
  that starts the Case's model and ends at a word break ("207 CC" for
  "207 CC GT"), or Any when none does or two tie; fuel, body type and
  transmission only when the Case records them in Glass's own words. Engine is
  never preset. A filter the Case set is tagged Case.
- Each filter change asks Glass's again, and Glass's narrows by every filter.
  Glass's counts and lists only with a make and a model, and lists every row
  it has, so Pegasus asks for the count first. For 1 to 200 matches it asks
  for the rows. Above 200 it asks the Engineer to narrow the choices while
  any of Body type, Doors, Fuel, Transmission or Engine is at Any and offers
  more than one choice. Once each is set or has at most one option, Pegasus
  lists every match, even above 200.
  With no plate year the picker says "Choose the plate year to list the
  vehicles." With a year but no plate month it says "Choose the plate month
  to list the vehicles." With no match it says "No vehicle matches these
  choices." When further narrowing is needed or Make or Model is at Any,
  it says "More than 200 vehicles match. Narrow the choices." Otherwise it
  counts them ("171 vehicles") and lists Derivative, On sale, Body type, Doors,
  Engine, Power, Transmission and Fuel, one choice each. A single row is not
  chosen for the Engineer. Without script, Apply sends the filters.
- **Use this vehicle** makes a stock vehicle from the chosen row at the Case's
  mileage: Glass's type number and no registration. **Open on a blank
  vehicle** inserts a placeholder (the portal's "Add Unqualified Vehicle")
  with the Case registration as its model text, one per launch and never
  reused, and the Engineer identifies the real vehicle inside the estimator.
  A chosen row is read again from Glass's for its filters before anything is
  made, and only the first answer is taken: a second makes nothing. A pick
  stands on the Case version and edit lease the press recorded: when the Case
  has moved on, or the lease lapsed or passed to a colleague, nothing is made
  and the window goes back to the Case with "The Glass's estimate was not
  started. Retry the operation."; the next Glass's press, with current
  authority, returns to the picker. The window
  then says "Preparing Glass's…" and the launch, or Import and open's build,
  carries on as after any press.
- The vehicle chosen is kept for the Case, whoever chose it, and is already
  chosen the next time the picker opens on that Case while it records the
  same registration and uses the same tree. A different tree starts from
  the Case's facts again. The picker still shows.
- A press of Glass's while the picker waits opens it again; the Case page does
  not report a stalled estimator while it shows. Close session ends the
  session and frees the account. A return from Glass's to a waiting session
  is refused.
- Glass's publishes the export of a vehicle made from the picker as soon as
  it is made, so its single ask finds it. It publishes none for an estimate on
  a placeholder. Its export is asked for once; when there is none, Pegasus
  proves and selects the vehicle, starts the estimate as a reopen does, opens
  the estimator and takes the calculation sheet PDF it prints. Nothing is
  saved there. The sheet is read by the Glass's sheet reader, kept as the
  session's calculation sheet and imported as the export would be.
- The export or sheet of either may name no plate, or the Case's own, and no
  mileage or the Case's; any other vehicle's is refused. The type number it
  names is recorded on the session, not compared, so an Engineer who chose the
  wrong trim corrects it inside the estimator. An export with no positions is
  not imported, and the next press reopens it.
- Get valuation never opens the picker. An unknown plate gives the no-data
  notice. A candidate mismatch gives the unavailable notice
  ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)).

### Proving the vehicle

Before selecting a vehicle or reopening an estimate, Glass's detail form must
identify the expected vehicle id, registration, mileage and type number, and
show the configured repair profile. A placeholder's form must show the
recorded vehicle id, a numeric type number (the recorded one, once there is
one) and an empty registration, with the profile; it has no mileage to prove.
A vehicle made from the picker is proved the same way, by the type number of
the row chosen.
Missing or contradictory controls refuse the action.

- A launch reads the form of a real vehicle it has just created once more,
  500 ms later, when the first reading does not identify it, and settles on
  the second refusal. No other proof is read again.
- The repair profile is one deployment setting, the same for every login.
  Before a start the profile control is enabled and offers it; after a start
  the form must show exactly one disabled profile control with it selected. A
  vehicle whose first start went unanswered is proved as whichever it shows.

### Continuing a session

- A launch records its callback and account before contacting Glass's.
  Vehicle and estimate ids are kept as soon as they arrive.
- A continued session presents the current Case version and live edit lease,
  and its login's credential generation must match the launch's. On a real
  stock vehicle the Case's registration (ignoring spacing and case) must match
  the one the vehicle was made with; a mismatch refuses further provider work
  and leaves the account held until staff restore the registration or close
  the session. A corrected mileage does not stop it: the vehicle keeps its
  original mileage. A placeholder, or a session with no vehicle recorded yet,
  continues on what the Case records now.
- A start whose answer was lost is asked again on the recorded vehicle, which
  answers the estimate it holds, so no second vehicle or estimate is made. A
  vehicle whose creation went unanswered is never made again.

### When the estimator does not open

Glass's editor sometimes stalls at start-up, inside its own frames before any
pane loads; Pegasus changes none of Glass's files or requests. The Pegasus
helper extension, which an Engineer installs, defines the framing page's dialog
helper before Glass's own script asks for it, with Glass's own class, so the
stall does not happen in a browser that has it. The helper reads only the
editor frame's own address and the two cookies of Glass's load balancer in that
frame, which name the Glass's server the window's session is on; hands them to
Pegasus; and asks for the selected list again when Pegasus says a position was
added or removed. The Case page watches only how deep the estimator window's frames nest
and whether it is closed. If the frames have not grown past Glass's skeleton
within 30 seconds, the page presses **Glass's** once itself, continuing the
session. If that stalls too, or the window closes without a return while the
session is open, the page says so and the next press is the staff member's.

### Interrupted work

A session found waiting with no work running for it (after a host restart or
a work time limit) is settled when the window next asks:

- Prepared never reached Glass's. It stays Prepared and can be continued, and
  the Case says the estimate did not start.
- Launching, or an import that was claimed, may have reached Glass's. It
  becomes Unknown and keeps the account. A build is Launching until its own
  return is claimed. One stopped part-way is not taken up again: pressing
  **Glass's** continues the session as a launch, so no line is sent twice.
- A claimed import keeps Glass's return. If the relay back to Glass's had not
  begun, continuing makes it once; if it had begun, continuing looks the
  export up again and never relays again.

### A return that does not land

- When Glass's cannot yet produce the saved export or calculation sheet,
  Pegasus retries its retrieval every five minutes for two hours from the
  first failure. A busy account skips an attempt without extending that time.
  The waiting session does not occupy the account and its owner may close it.
  The Web host runs the retries as the staff member who started the session,
  using their current account and the launch credential. Retry session-transition
  history remains attributed to `SystemWorker:glass-repair-estimate-gateway`,
  as with a manual Fetch again; the Case import carries the engineer. This work
  runs on one Web instance. The return lands under the owner's existing edit
  lease, or a fresh lease when the Case is free; otherwise it stays held for the owner.
  If their staff account is disabled or has no current role, Pegasus makes no
  attempt and the wait ends at two hours. Another staff member's launch uses
  their own session and login and cancels other engineers' waits on that Case,
  including waits without a linked specification. The owner's press continues
  their own wait.
- Glass's report error without a sheet address, a missing sheet address, a
  non-success export or sheet response, transport failure during retrieval,
  and a nonempty export grid
  with no link after the wait are retried. Reader and identity refusals, an
  empty estimate, sign-in refusals, an ambiguous or off-origin export, and a
  failure before retrieval are not. The relay is never repeated.
- A known-plate vehicle whose export grid answers an empty body is read from
  its calculation sheet at once. The stock vehicle is proved; the sheet must
  name the Case's registration, its printed mileage must agree, and its type
  is recorded rather than compared.
- At two hours the session fails with the last retrieval failure's code even
  while another session holds the account. It offers **Fetch again** when the
  account is free. A Fetch again after give-up starts a fresh wait if Glass's still
  cannot produce the return. A staff press by its owner before then continues
  the waiting session instead of making an estimate.

- If Pegasus's reader refuses the export, the session is Failed
  (`glass.export.unreadable`) and the downloaded XML is kept on the Case first
  as a rejected Glass's export (a custody failure storing the rejected XML is
  logged and does not hide the refusal). The host log names the refused position or
  field without the registration, a token or a URL. An export refused for
  another vehicle's registration, mileage or type number, or for carrying no
  estimate, is kept the same way. The kept XML is a generated file and is not
  offered for import from Files.
- A session that failed only because the export could not be read, or could
  not be fetched after the relay succeeded (the export list or download
  refused, more than one export, an export off Glass's own origin, or over the
  size cap), offers **Fetch again**. It signs in, selects the recorded vehicle
  and fetches the export for the same estimate, or a placeholder's sheet. It
  makes no vehicle and no estimate, and is refused while the account holds
  another live session. An export refused for another vehicle is not offered
  Fetch again.
- A placeholder sheet the reader refuses fails under the export's own code and
  offers Fetch again. A downloaded sheet Pegasus refuses for its contents or
  for another vehicle's registration or mileage, or for carrying no estimate,
  is kept on the Case first as a rejected
  calculation sheet PDF the same way a rejected XML export is kept (a custody
  failure storing the rejected PDF is logged and does not hide the refusal).
  Whatever stops its proof or start leaves the session Unknown.
- A relay answered by a redirect (the sign-in page) may have been acted on,
  so the session is Unknown, and continuing looks the export up without
  relaying again.
- If custody throws while storing the export, the session is Unknown
  (`glass.custody.failed`), holds the account and can be continued, which
  fetches the export again without relaying Save & Exit again. If custody
  answers that a file failed, the session is Failed with the same code and
  cannot be continued.

### Unknown, the account and Close

- A Glass's write whose answer was lost stays Unknown and keeps the account.
  It never creates another vehicle or calculation and is never released
  because time passed.
- A login holds one live session. While a member of staff's own session is
  live on another Case, every Case they open names that Case instead of
  offering a launch. A second launch on a held login is refused before
  Glass's is contacted.
- The owning staff member can close any session that holds the account,
  except one in the middle of an import, with a reason. A connector's
  session may be closed by any member of staff who can open the Case's
  assessment. The small Close
  session button opens the dialog "Close Glass's session" with the prompt
  "Only close this once Glass's is closed and no estimate is open. The
  Glass's account is then free for another estimate." The
  press is the confirmation. Stale versions and closure by anyone else
  are refused.
- A session has no lifetime: a saved return lands, and a press continues the
  staff member's own session, however long ago it was launched. Replacing or
  clearing a staff member's Glass's credential cancels their unfinished
  sessions and frees the account; a return under a disabled credential is
  Expired.
- Every estimate id a session was launched under is kept. Checkpoints and
  closures are audited without credentials, callback tokens or document
  content.

### Connector sessions

A connector runs Glass's sessions of its own through its tools
([automation](automation.md#glasss-sessions)), under the stored Glass's login of
the person it acts as. It holds that login as their own session does, and
acts in none of their window's sessions as its owner. Its session starts a new estimate. A finished one lands as a Draft repair
spec that records its Glass's estimate; only staff press **Use repair spec**.

On its Case, while the session holds the login or once it has failed, the
session line reads "Glass's session · Open · alex (connector), started 10:42",
naming the person. Several people's connectors may each hold a login on one
Case: the line shows the reader's own connector's session first, then another
that holds a login, then the newest, and closing one shows the next.
Any member of staff who can open the Case's assessment may press **Close
session** on it, with a reason; the dialog says "The connector is building
this Glass's estimate. Closing ends its session without saving, and the Glass's
account is free again." Close is absent, and refused, while the session's work
runs, as for staff. The member of staff whose login the connector's session
holds sees, on every other Case, "The Glass's account is in use by your
connector session" and "Open on {reference}" instead of a launch.

### Connector help in an Engineer's open session

An Engineer's open (`Active`) session is open to a connector, which acts in
it once the Engineer's Glass's window has handed its editor key to Pegasus; the
Engineer turns nothing on, and the Case page shows nothing of the help, to the
Engineer or to other staff. While the window has not handed the key over,
because the Pegasus helper is missing or out of date or the window is closed,
the connector's tools refuse with `glass.help.no_window`. The connector adds,
changes and removes positions there as it does in its own session
([automation](automation.md#help-in-an-engineers-open-session)); each act is a
history row on the session under the person whose connector it is. After an add or a removal the
helper reloads Glass's own selected list, which the Engineer sees. The
connector never saves, exits or closes the Engineer's session and never reads
their Glass's login. The Engineer's own Save & Exit brings the estimate back as
any return does: the spec is Current at once, the Save & Exit being the staff
act that puts it in use. Once the session leaves `Active` the tools refuse and
Pegasus forgets the window's key.

### Session states

| State | Shown as | Meaning |
| --- | --- | --- |
| Prepared | Prepared | Recorded; work not yet at Glass's, or interrupted before it got there. Can be continued |
| Launching | Starting | Provider work under way; a build is held here until its own return is claimed |
| Active | Open | The estimator is open, or the vehicle picker waits for the Engineer to choose |
| Importing | Recording | The return is being brought in; cannot be closed |
| AwaitingImport | Waiting | The return is held until its owner presses Glass's |
| AwaitingGlass | Waiting for Glass's | A saved return is waiting for Glass's to answer; the account is free |
| Completed | Recorded | The return landed as a spec |
| Failed | Failed | Stopped; frees the account. Fetch again where the export alone failed |
| Unknown | Unknown | An answer was lost; holds the account until continued or closed |
| Expired | Expired | A return under a disabled credential |
| Cancelled | Cancelled | Closed by its owner (a connector's session also by any member of staff who can open the Case's assessment), ended by a colleague's reopen, or cancelled by a credential change |
