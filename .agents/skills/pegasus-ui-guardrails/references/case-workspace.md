# Case workspace guardrails

These rules are mandatory for `src/Pegasus.Web/Pages/Cases/**` unless the current operator task
explicitly instructs a Case-workspace redesign.

## Frame is fixed by default

The Case record has no generic page header.

Its stable frame is:

1. Pinned notes card first in the aside while a note is pinned, then the Views card once an Audit
   exists, then the Linked cases card while a Triage Case is linked;
2. sticky 56px Case ribbon;
3. sticky 40px section row;
4. Case sections;
5. Figures (+ Original report while a report is marked or an Audit exists) + Next action + Report not ready context aside.

The ribbon owns:

- Case reference, under "Case workspace";
- Registration, its own cell;
- Claimant;
- Principal;
- Engineer;
- state chip, including held review date when applicable;
- Case type chip;
- colleague-editing state when applicable;
- Edit Case, or Editing + its status word + Done while editing (save as you go), with the Case
  form's default Save that the script hides;
- one Actions menu.

Do not turn the ribbon into a button shelf.

The section row owns:

- section navigation;
- Refresh.

The page always scrolls; there is no Tabs layout.

There is no working-set strip above the ribbon, and no strip of view tabs replaces it.

## Inspection and Audit views

A Case with a further Audit has two views of
one record ([case-workspace](../../../../docs/product/case-workspace.md)). The primary view is the
first report's: the Inspection, or a standalone Audit Case's first Audit.

- The **Views** card renders only once the Case has its Audit; only Pinned notes sits above it.
  Its rows are "Inspection · {Case/PO}" ("Audit · {Case/PO}" on a standalone Audit Case) with a
  "Report sent" chip, dot included, only when that report was sent (none when the Audit was
  created first) and "Audit · {Audit reference}" with the Case state chip; the current view is
  plain, the other a link (server-rendered). The Audit view (`?view=audit`) is the default; the
  primary view is `?view=inspection`, or `?view=primary` on a standalone Audit Case. A read with
  the other type's key redirects without `view` and a post with it is not found
  (`CaseViewRouteFilter`). Without an Audit there is no card; a Triage Case has one view.
- Take a label or key that depends on the Case type from `PrimaryViewLabel` and
  `PrimaryViewRoute`; do not write "Inspection" or `inspection` for the primary view.
- Do not add a view switch to the ribbon or the section row, and do not put the Audit reference on
  the ribbon.
- **The primary view edits the primary report's own values**: the
  same section-head Edit, the one Case lease and the one Save form as the Audit view, in the
  same geometry. Do not reintroduce a read-only label or a per-view lease. A save there changes
  nothing of the Case's state, due date, completeness or matching.
- Carry `view` on everything the primary view renders that comes back to the Case: section
  links, Refresh, previews, lazy section loads, the Next action's links, and every POST form
  (hidden `view`), whose handler writes the view's work (`WorkOf(view)`) and returns to that view.
- The Next action is the viewed work's: the primary view states
  that report's own step and lists its blockers, nothing once a send of that report
  is accepted; the Audit view states the Audit's. Create audit stands beside Send report
  once the primary report is stored and unsent, and beside Generate report before the first
  report is made or while it is stale, each only where Core offers it: follow
  [Create audit](../../../../docs/product/cases.md#create-audit) for the prompt, insurer,
  Claim Source, garage and report settings rules. Use the Actions menu's own
  control (`data-dialog-open` or the `.menu-gated` span with its reason) in both places.
  Any other standalone Audit's step stays Send report. Send report ends at the accepted send
  (Submitted), not at the observed Sent item.
- Report in the Audit view shows the Audit report alone; the Views
  card is the route to the primary report, and the aside's Original report box after
  Figures shows the primary report's own figures as generated first. Only the Send
  report dialog names the other work's report: Files rows (`data-report-attach-other`) whose
  first tick is that report under its delivery file name, unticked, then its own documents,
  each "Inspection · {kind}" ("Audit · {kind}" on a standalone Audit Case); reading shows no
  delivery cells. The delivery form is that dialog, opened from the section head's Send report
  primary and the aside's Send report step while editing with the report stored
  (`data-dialog-open="case-send-report-dialog"`); a refused send returns with
  `?dialog=send-report`. In the primary view the card is the primary
  report with its Generate and Send report controls, before and after it is sent,
  and the Actions menu's Mark report sent takes its evidence;
  every form carries that view's key and acts on the primary work, never on the
  Case's state. Files shows the audit folder chip after the Case folder chip, mirroring its
  states and tones.
- The words "View" and "Changed from Inspection" belonged to rejected options and are not used.

## Section order and ownership

Preserve this order:

1. Case details
2. Claim
3. Inspection details
4. Vehicle, with Damage and Valuation nested inside
5. Repair Spec
6. Decisions
7. Report
8. Files
9. Notes

Each section is the owner of its domain. Do not duplicate its full content elsewhere.

Important ownership decisions:

- Case details contains the Case and Claim source cards, the Principal notes panel and the accident
  band, not a second Notes timeline.
- Claim contains claimant and claim facts. Original report is no section: the aside's box owns it.
- Inspection owns inspection and storage-location details; Storage per day and Recovery charge are
  Engineer figures recorded in Decisions. Decisions has no Costs, hire & delays or Salvage
  sub-panel, and no temporary repair rows: the facts no document printed are not recorded.
- Vehicle owns one accepted mileage field with provenance rows and a Mileage source list, not multiple competing mileage boxes.
- Damage owns the Plan damage clicker and engineering damage facts.
- Valuation owns the guide cards, the valuation calculation, the Engineer's Value box, the On the report content switches and the market research space.
- Repair Spec owns specification tabs, header/lines, Import, Send to AI and Compare.
- Decisions owns settlement decisions and settlement-only figures.
- Report owns generation/preview/finality controls, report wording, report date, commentary and the Fee pane. Its head keeps the one **Not ready** label; the blocker list is the aside's Report not ready card (below).
- Files owns Case images, documents, crop/tag/viewer tools, upload requests and correspondence/file surfaces. A document row may offer **Import as repair spec**, which runs Repair Spec's own import on that file.
- Notes owns the Case timeline as two tabs, Notes and History, and the Case note box above them.
  The box has **Pin to sidebar** beside Add Case note; each Case note row ends in its pin button (filled while
  pinned, its word **Pin** or **Unpin** shown on hover and focus), and a pinned row carries a navy bar and the
  word `Pinned`; no pin on a closed or archived Case. Do not put a Record chase button back in Notes:
  it is an Actions menu item.
- Tasks is not a section: the Case's tasks are the
  Actions menu's Tasks dialog, a dense table (task, When, assignee, state chip; an Open or
  Scheduled task set to take over carries a **Next action** chip) with Complete,
  Cancel task, Assign (a select of the enabled named staff; a task held by an account no
  longer enabled reads Unassigned) and Add task in the edit session under the lease, each with one fixed recorded reason and so no
  reason box. A Scheduled task offers Cancel task and Assign only. Add task asks When (an
  ordinary task, the current stage, or a stage the Case moves through), and a stage choice
  reveals the unticked take-over box. Its body loads when the dialog opens, like Files and Notes, and it acts through
  its own posts, which return with `?dialog=tasks`. Once Report sent is recorded the aside's Next action lists the
  open tasks, each opening the dialog; do not add task actions to Report.

Case images are not repeated under Damage. A Report image-selection/preview strip may summarize the
same evidence only where Report needs that decision.

## Read/edit geometry

Read and edit share one geometry and one look.

- Do not create a separate edit page or visually unrelated edit panel.
- Labelled fact cells stay in the same grid position, and the same cells render in both modes:
  never add a field that appears only while editing or only while reading.
- A value is a greyed box wherever it cannot be edited — every cell while reading — and a white
  control where it can. A cell rendered without a control carries `ro`. No padlock marks a field;
  the greyed box is a value, never a disabled control.
- Where a value came from is one `src-tag` word in the cell's label line, in both modes; a staff
  value carries none. Do not reintroduce a provenance icon or tooltip.
- Entering edit must not teleport the operator or substantially reflow the page.
- Edit from a section head enters the one Case-wide edit session; that section stays where it was
  on the screen.
- Every change saves as it is made: a cell as it is left, a
  composite editor when it is left or after a short pause. A landed save redraws the notices,
  the ribbon, the aside and the dialogs and never a section the operator is typing in. Done
  releases the lease. There is no Save and no Cancel; do not reintroduce either, or an
  unsaved-changes question.
- Immediate-post actions should not end the edit session unless their contract requires it.
  An action, Refresh or a link away waits for a change not yet sent to land first.
- A colleague's lease is read-only until its holder accepts a request: the ribbon offers Ask to
  edit and the holder's page shows an Accept/Deny dialog with no close control and no Escape.
  After 45 seconds unanswered the requester's ribbon offers Take over anyway
  ([case-workspace](../../../../docs/product/case-workspace.md)).

## Availability

Each section may show one concise availability condition when it cannot be edited.

Do not add multiple locks, pills and warnings for the same blocked condition.

If a control is absent until a prerequisite is met, do not add a redundant locked pill merely to
explain that same absence unless the design authority requires the explanation.

## Actions menu

Keep lifecycle/consequential progressions in the existing Actions menu according to the state
contract. The menu is offered in and out of an edit session: an
item taken outside one runs under a lease claimed for it, and nothing that needs a lease is
offered while a colleague holds it. Typical entries include:

- Assign Engineer;
- Export case, on every standard Case in every state: a direct download form, no dialog,
  no lease, no reason;
- Tasks, on every standard Case in every state: a link that opens the Tasks dialog
  (`data-dialog-open`, and `?dialog=tasks` without script);
- Mark report sent;
- Log query, on a Report sent Case (a compact dialog: channel and details, no reason).
  Mark done, Reopen and Assign live on the query's own row, not in this menu;
- Return to Review / Return to Engineer;
- Undo garage authorisation, on a Garage authorisation & invoice Audit whose garage is
  authorised and that is open and not held: the reason dialog (`_ReasonDialog`), as Return to
  Review;
- Undo audit, on a Case whose further Audit Core allows to be undone
  ([Undo audit](../../../../docs/product/cases.md#undo-audit)) while no colleague is editing: the
  reason dialog (`_ReasonDialog`), as Return to Review;
- Archive, greyed in a `.menu-gated` span whose `title` reads "Complete or cancel every open
  task first." while the Case has an open task;
- Send chaser, on any open Case where staff mail is composed in: a
  link to the chaser composer (`/Cases/{id}/Chaser`), no dialog, no lease, no reason; the
  composer pre-fills From (read-only on a reply to the instruction email, else a choice of
  Outgoing mailbox), To, Subject and Message and staff edit them there;
- Record chase, beside Send chaser, while the edit lease is held and a chase is scheduled: its dialog
  (recipient, channel, content, outcome); recording it ends the edit session;
- Case alerts, with the active count, on a Case neither closed nor archived while no colleague is
  editing: opens the Case alerts dialog (compose row, active alerts, past alerts), loaded when it
  opens and acting through its own posts, which return with `?dialog=alerts`; no lease, no reason;
- Place on Hold / Release Hold;
- Correct principal;
- Create audit, the one item always listed (on every instructed Case, in every state): when
  Core refuses it, or a colleague holds the lease, it renders disabled inside a `.menu-gated`
  span whose `title` states the reason on hover. Do not extend this
  treatment to other items, beyond Archive above, without the same explicit instruction.

Close case remains destructive, separated and styled in red.

Do not surface the same lifecycle action again inside arbitrary section bodies.

## Valuation

The sources are guide cards in a grid. In order:

1. the guide cards, three to a row (two at 1180px and below, one at 760px and below): Glass's,
   Brego, Super CAP, CAP, Cazana, then market research (its Manual or AI side) and each earlier
   AI research;
2. Value increases: every active preset with its figure, then Add 20 % VAT with its amount, then
   two Other… rows, in two columns;
3. the deductions: Condition deduction, then a Previous total loss tick box with a −10 % / −20 %
   switch (the field's radios on the `case-layout-switch` look);
4. the Engineer's Value: the one box, with "from {source} retail", "None yet" or Core's reason
   beside it;
5. On the report, as one line;
6. the market research space: one sub-panel
   headed Market research, only when research has been submitted from Pegasus Desktop. Each
   submission is "Submitted by {name}, {date}", its Proposed value, one dense table of its adverts
   (No., Site, Vehicle, Year, Mileage, Price, Seller, Comment) and the links Market Valuation
   Evidence, Advert Evidence Pack and Screenshot, which open in the Case viewer. It is read-only
   and the same in both modes and both views.

One route per guide source. Glass's, Brego, Super CAP, CAP and Cazana each own one card, the same in
read and edit, containing:

- retail value;
- trade value;
- guide month;
- Get valuation as a small button centred at the card's foot (while editing, only when the source
  has a connected provider).

The figures are text while reading and inputs of the Case form in the same place while editing. A
card has no mileage box: the Case's own accepted mileage is used by
the lookup and recorded with a calculated Engineer's Value when the Case has one. Get valuation
fills the same card in place, without redrawing the page, and chooses the card when a retail
answers (the last card pressed or clicked wins when several
lookups run; a press never shows the no-retail sentence), or shows the card's notice when the
source has no working provider. A source with no connected provider shows the approved sentence
from the start and has no Get valuation button (an unavailable action is omitted, not disabled).
The Case's save is the writer (saved as you go): it
records every changed card with whatever was entered — any box may be left blank — and an
untouched or blank card records nothing. A card opens holding only what is recorded, in both modes.
CAP's guide month is the one exception: CAP is valued only as it
stands today, so while editing its month box is greyed and read-only, says "CAP can only do
valuations for the current day." on hover, and holds the current month (a recorded card's own month
until a figure is typed or fetched). Do not make it editable or hide it. When the Case holds an
accepted incident date whose month differs from the CAP card's effective month (its recorded guide
month when present, else the current London month), the CAP card carries the sentence "CAP
values as of today, not the incident month." as a warning note (`notice notice--warning
valuation-card-note`, with `icon-alert-triangle`) under its figures in both read and edit modes.
Do not reduce it to an icon or a tooltip: the operator found the icon alone too small to notice.

A click anywhere on a card is the decision to use it: its name, labels,
figures, boxes and padding; only its own buttons and links do something else. The card takes the
red border and the word **Selected**, its Basis radio (or, for a card typed in this edit, its
source) and `selection.Use` join the Case form, and the next save records the calculation against
it and writes the report's Retail and Trade from it. Choosing a card updates the cards in place,
so a box clicked to choose its card keeps its caret. A card with no retail answers a click with
"Enter the retail value on this card to use it."; a click into one of its boxes only focuses it.
There are no Retail value or Trade value boxes: those report values are the chosen card's.

AI market research is a card of its own: its latest figures, the Valuation month and its own Get
valuation, present before any research has run and not offered in the primary view. While a
job runs the card reads Researching for its month; a recorded research card states the month,
mileage and date it was asked with. Do not put a research row or button above the sources.

The market research card has a Manual / AI switch in its head's corner, where a guide card's Get
valuation sits: the previous total loss switch's `case-layout-switch` pair, with the words Manual
and AI and nothing else. Each side is a card of its own in the same grid cell; the script hides
the side not shown, so the flip does not move the grid, and without script both cards stand and
the switch is not shown. Manual is one Retail box of the Case form (no Trade, month or Get
valuation); typing a figure there chooses the card, and a click chooses it like a guide card. The
switch records nothing; it shows in both modes and opens on Manual while the typed card is the
chosen basis, otherwise on AI. A click on the switch never chooses the card. The AI card that
carries the switch has no AI tag of its own; earlier research cards keep theirs.

The calculator has no Apply: its result fills the Engineer's Value
box, and a save records a calculation that changed since the last save, or one the Engineer chose
by clicking its card, against its basis card. Any other save records no calculation. The preview
uses the retail as typed and the claimant's VAT as the form holds it; its amounts for commercial
VAT and previous total loss stand beside those controls, are dimmed while pending, and a failure
or Core's own reason is shown, never "None yet" unless no card is chosen while editing.
Where a surface points the operator to the value, it says **Set in Valuation**.

The Engineer's Value stands in one place, its box. While it holds a
recorded calculation's figure its label carries that calculation's source as one `src-tag` word,
the calculator opens on that calculation, and that source's card is the one Selected while
reading. A different figure saved over it is the Engineer's own: no word, the calculator opens
blank, and the earlier calculation stays in the Case's history only. The section head's figure and
the word follow each save without a reload.

Do not reintroduce:

- a Save on a source;
- an Apply button on the calculator;
- a "Proposed Engineer's Value" total or lines box;
- an "Applied Engineer's Value" block, or "None yet" beside a figure;
- Add valuation;
- a second generic valuation dialog;
- a second source-button row;
- a separate writer path for fetched vs typed values.
- a Use this value button, or Retail value and Trade value boxes;
- the calculation moving under the chosen source.

Do not add to the market research space a word of acceptance or review, a control or form, or
cards in place of its adverts table; the report's own actions stay on its Documents row.

## Repair Spec

Preserve the Estimate workbench and its existing Expand/full-screen presentation toggle.

Do not move its main controls into the Case ribbon.

The spec has no Save of its own: its controls belong to the Case form
and each save records it with everything else. Do not reintroduce a Save repair spec button.
Apply and Remove scaling wait for a change not yet sent to land and then act on the saved spec.

Do not restore the redundant locked "A confirmed Engineer's Value is required" pill. The Send to
AI control is simply unavailable/absent until its requirement is met, according to the current
contract.

Toolbar and header controls must remain compact and on one line where the existing design expects
that. Scope width fixes locally; do not make every select full width.

Read and edit are one layout: a spec that cannot be changed renders
the editor's header cells, grid columns and rate, contract, discount and VAT bars, each value greyed in its
control's place (`EstimateBody` in `_CaseEstimate.cshtml`). Do not reintroduce a read-mode summary
line or a separate read table; only tools (add/delete lines, the Target % of value controls, Reset
to repairer status, Dismiss) are edit-only, and a scaled spec's Target % bar reads with its Scaled state.

The v38 reference's bars stand and are not to be redrawn: the
labour rate bar under the grid (rate-card segments and Custom · typed, the uplift tick and chip,
the figure at the right); the Target % of value bar (its first row holds only the label, the Scaled
state, the slider from the floor-scaled minimum and the % box, so the slider keeps one length while
previewing; the readout, the Preview chip, Remove scaling, the floors and Apply are on the second
row, with Apply and Remove scaling only while previewing); the contract bar's own agreed-sum
box and its rescale chip; the Supplementary panel above the grid an import opens; the dash cells a
line type does not price; Compare side by side with Compare with current and the print sheet. Keep
the rate control in the bar, not the head.

## Damage

Use the approved Plan clicker, not a newly invented Elevations/Dial/alternative presentation.

The damage markers are the report's picture only: a drawn disc is saved as drawn
and names no area, severity or note; nothing is derived from it. Do not snap or regrow a disc, keep
every disc capped at half the vehicle's width, and keep Clear markers (no Reset, no removal by
dragging). Each disc is drawn as the one yellow comic burst, unnumbered and unclipped, on the
recorded Vehicle type's drawing (car, van or motorbike), alike on the page and the report. The
impacts are entered by hand beside the plan, one row each (Impact · Severity · Location · Note · ×),
read and edit sharing one geometry; do not reintroduce derived Impact location or severity cells,
area chips, an area readout or a per-marker list. With no row, Skip impacts
stands beside Add impact on the facts' own left edge and greys out Add impact while ticked; a row
hides it, and while reading it is the static tick (`span.choice.is-static`). The Incident
narrative is one `fv-line` block per sentence with a line's space (`1lh`) between them. The
plan carries `data-field="damage.impacts"` and the impact rows `data-field="assessment.impacts"`,
the cells their report blockers outline.

Do not re-add the Files image strip to Damage.

## Files / viewer

Files is the Case evidence home.

Preserve:

- image tiles and full-screen viewer;
- Pop out: the Files head's and the viewer's buttons open the
  Case's images in their own window, `/Cases/{id}/Images`, which is the read-mode tiles under
  the same viewer and holds no lease: no Crop, Tag or In report there, and no Pop out of its own;
- Retry storage in the Files head, beside the Case or Audit folder chip whose storage failed: it
  posts at once, with no dialog and no reason, and is absent on an archived Case and while a
  colleague is editing;
- tag picker using the shared menu convention;
- crop on the viewer stage;
- original Download semantics;
- crop affecting tiles/report presentation rather than mutating the original source.

Viewer controls must not overlap the image stage. Keep the crop toolbar coherent at supported widths.

## Aside

The context aside contains the Pinned notes card (first, only while a note is pinned: navy edge and pale
navy heading, each note's writer and written time beside the filled pin that unpins it, then its text; never
amber or a warning triangle), the Views card (only once an Audit exists), the Linked cases card (only
while a Triage Case is linked), then Figures, the Original report box
(`_CaseOriginalReportBox.cshtml`; only while a report is marked or an Audit exists, the same on
both views), Next action and Report not ready.

The Original report box lists its reports as rows at the top: the shown one plain, the others
links that name it in the address (`original`). Its figures are Figures rows; what else the report
printed is behind Show more, which is open and has no control while the report is edited. Staff
edit a marked report's value in its own row, in the Case form. Our own report is never edited
there. Never add a tab, a section or a second card for a report.

Next action is one step: an open task that takes over Next action (never on a Held Case;
its description with Complete, when tasks may change, and a Tasks link), else
the first outstanding Case requirement, else
the state's step, else the report's first blocker, drawn in full with one full-width control. Do not
list anything else in it, except that while the Case is Unassigned Take sits beside Assign Engineer,
that Create audit stands beside Send report or Generate report where Core offers it,
and that once Report sent is recorded the Case's open
tasks are the step or follow it, in the blocker style, each opening the Tasks dialog. On a Garage authorisation & invoice Audit the **Authorise garage** blocker is the step ahead of the other report blockers, drawn in the blocker style with one full-width **Mark done** button that posts at once (`data-authorise-garage`; no dialog, no reason); it links no section, and while a colleague holds the lease it is its words alone. A Held Case's step is Release Hold; the repair invoice hold of a garage Audit also draws Upload after it (`data-next-upload`, opening Upload for this Case as Add evidence does). When no step remains, as on a closed or archived Case, the Next action is not drawn. Everything outstanding is the **Report not ready** card below, folded
until opened and remembered per browser (`data-collapse-folded`): everything the Case is missing (in any state), each
a link to the field or tab that clears it with its section's name under it, then every
report blocker under its section's name. A stale generation's warning notice sits at the top of Next action;
there is no page-wide stale bar and no second stale notice in Report.
Beside the sections the sticky aside is capped at the viewport and scrolls on its own; folded above
them, the card's list scrolls inside it. Do not let a long list push the sections down or hide below
a sticky aside.

Do not recreate a separate "Current position" card that repeats the ribbon.

Below the established wide-screen threshold the aside folds into the approved strip pattern; do not
invent a second breakpoint just for one Case feature.

## Tests / review

Any Case UI change should be checked against:

- the v26 Case frame contract;
- `CaseActionsMenuWebTests` and the most local affected Web tests;
- 1580px and smaller-desktop rendered views;
- read and edit modes when the feature is editable;
- colleague-editing / blocked state when the change touches edit authority;
- both views, each editing its own work, when the Case has an Audit.

A feature addition does not authorize moving existing fields/actions to make room. Fit the feature
inside its owning section unless the task explicitly requests a layout redesign.
