# Vehicle checks and valuations

This area is the evidence Pegasus gathers about the vehicle itself: what
DVLA and DVSA hold for its registration, a mileage from its MOT history, the
Experian history check, the registration read from its photographs, and the
guide valuations from Glass's, Brego, Cazana and CAP. Staff see it on the
Case's Vehicle and Valuation sections; the Automation Actor uses the same
acts. What the Engineer then decides from it (the Engineer's Value, the
outcome, the settlement) is in
[findings-and-settlement](findings-and-settlement.md).

## Dashboard reading

The dashboard reader is switched off unless the operator switches it on
(`Features:DashboardReader`, [configuration](../engineering/configuration.md)).
When it is on, it reads the photographs that arrive on a Case or are linked to
it ([documents](documents.md)), every photo on the Case and not only those
labelled as the dashboard, and records each reading; an explicit dashboard
label is kept with it. A machine-read figure is not itself a Case mileage: it
fills only through the [mileage ladder](#what-fills-the-case-mileage), and only
when it passes the MOT check.

## In short

- Every Case carries vehicle identity and specification from the instruction
  and the DVLA/DVSA lookup. Where the lookup answers with a make or a model, it
  replaces an extracted value read from the instruction (operator, 14 December
  2026: "extraction shouldn't superseded DVLA/DVSA on this matter"); a value a
  person recorded is never replaced, and where the lookup gives no make or
  model the instruction's value stands. Year fills only where empty; Engine,
  Fuel, Colour, Tax expiry and MOT expiry follow each lookup answer, and
  mileage follows the [mileage ladder](#what-fills-the-case-mileage).
- The MOT answer can provide an exact or estimated mileage. A qualified
  range or an abstention does not fill a mileage.
- Run Experian check writes approved wording into the Vehicle history text,
  which the report prints verbatim.
- Get valuation asks a guide source once for each registration and mileage,
  and again at an earlier mileage once the card has moved on to a later
  answer. Cazana and CAP lookups are paid; Glass's and Brego lookups are free.
  Glass's, Brego and Cazana also file their own PDF report and fill an empty
  VIN, CAP files neither.
- A photograph's largest readable plate supplies its suggestion. A person
  can confirm it. An unambiguous read counts automatically at or above
  0.80 or with confirmation from a WhatsApp chat's linked Case.

## Vehicle lookup (DVLA and DVSA)

One lookup asks DVLA's vehicle enquiry service and DVSA's MOT history for the
Case's accepted registration (confirmed, else the instruction's fact; never a
suggestion).

**When it runs.**

- At Case creation, by hand or by intake acceptance, inside the creation
  transaction, wherever lookups are available on the host.
- By a Worker sweep, for every Case that is not closed whose current
  registration has never been looked up. This is the recovery path for a
  lost creation-time request and the trigger for a corrected registration:
  each Case and registration pair is looked up once automatically.
- When staff press **Look up DVLA & MOT** while editing the Case. This needs
  casework rights and the Case's edit lease. The press asks DVLA and DVSA at
  once, for the registration typed in the box, records the answer and opens
  [the lookup dialog](#the-lookup-dialog). It puts none of the answer on the
  Case, and checks the Case's mileage again as any answer does. A provider
  that does not answer is recorded as a failed lookup and is not retried. Once
  the press is recorded the sweep skips that Case and registration; while it is still in flight the sweep runs as it would.
- When the Automation Actor asks for a lookup, which is queued and answered as
  an automatic one.
- A retryable failure or throttling is retried up to five attempts in all,
  at growing intervals (30 seconds up to 2 hours, or longer when the
  provider asks), then recorded as failed.

**What an answer fills.** This is what an automatic answer does: the one at
Case creation, the Worker sweep's and the Automation Actor's. The answer to
the button fills nothing; a person takes what they tick
([the lookup dialog](#the-lookup-dialog)). Every answer, the button's included,
checks the figures already kept for the mileage again
([what fills the Case mileage](#what-fills-the-case-mileage)).

- Make and Model fill where empty and also replace an extracted value read from
  the instruction; a value a person recorded or cleared, a value filled from a
  separately paired vehicle-capture PDF, an earlier lookup's value, or any
  other non-extraction provenance is never replaced, and where the lookup gives
  no make or model the instruction's value stands. Year fills only where the
  Case holds neither an extracted fact nor a confirmed value, including an
  earlier lookup's. Mileage follows the ladder below. Filled values carry
  Lookup provenance.
- Model comes from DVSA's MOT history record (DVLA supplies none). Every
  other described member is DVLA's, else DVSA's.
- Vehicle type follows [Vehicle type](#vehicle-type) and fills only where
  neither staff nor the Automation Actor recorded a type. A value a system
  fill recorded may be replaced when the classification changes; an
  unchanged value is not re-stamped.
- Engine, Fuel, Colour, Tax expiry and MOT expiry are the lookup's alone.
  The Case shows them read-only and no staff or Automation save may write
  them. Engine and fuel are DVLA's, else DVSA's; colour is DVLA's, else
  DVSA's primary colour; tax expiry is DVLA's tax due date; MOT expiry is the
  latest expiry date in the DVSA history (DVSA writes one only on a pass).
  Each answer replaces a changed value and leaves an unchanged one alone.
- An answer in which each provider either described the vehicle or said it
  has no such vehicle also clears a lookup-only fact it no longer carries, so
  a DVSA not-found clears MOT expiry and a DVLA not-found clears tax expiry.
  An answer with a failed provider leaves what it did not carry.
- A changed Engine, Fuel or Vehicle type marks a generated report stale: the
  report prints Engine and Fuel, and the Vehicle type picks the drawing the
  damage is marked on. Colour, Tax expiry and MOT expiry print nowhere, so a
  change to them leaves the report current.
- A fill that supplies the last missing instruction item, or the mileage a
  Not ready Case waits for, moves the Case on as any completion does
  ([cases](cases.md)).

### The lookup dialog

Every press of **Look up DVLA & MOT** opens a dialog titled "DVLA and DVSA
lookup" with the registration, even when nothing differs and when the lookup
failed or found no vehicle. The line under the title says what the lookup did,
as on the Case. The press records its answer, its request and its action
history, and the automatic lookup then treats that registration as asked, so it
does not fill what the person left unticked.

The press also checks the figures already kept for the Case's mileage against
the MOT history it brought, under the
[mileage ladder](#what-fills-the-case-mileage): one that fails leaves the box,
and a kept one that now passes can fill it. Only when that changes the mileage
does the Case's version advance, a report that printed it go stale and the
history record the lookup. The edit session goes on either way, and the page and
the dialog show the mileage as it then stands. Pressing the button is one check:
a repeated submit of the same press checks nothing again.

- **What is looked up.** The registration typed in the box. The press waits for
  the box's own save, which asks first when the registration changed
  ([Registration changes](#registration-changes)); when that is cancelled the
  press does not run. The dialog never changes the registration.
- **Rows.** Make, Model, Year, Vehicle type, Engine, Fuel, Colour, Tax expiry,
  MOT expiry and Mileage: the Case's value with its source tag under **On the
  Case** and DVLA and DVSA's value under **DVLA and DVSA**. A row that differs
  has a tick box. A row the lookup gave no value for has no tick box and shows "—", or for
  Mileage the reason ("No MOT history", "No recent MOT" or "MOT readings
  disagree"). The lookup's MOT figure is an estimate and says so unless it is an
  exact reading.
- **What matches.** A row reads **Matches** and has no tick box when the Case
  holds the value a tick would write: the same text, letter case included,
  after surrounding spaces are trimmed; the mileage by number and unit, so the
  same figure in kilometres is a difference. A Case filled by an ordinary lookup
  and untouched since therefore reads as matching on every row. When nothing is
  pickable and every value DVLA and DVSA gave equals the Case's, the dialog says
  "Every value is an exact DVLA and DVSA match." A row they gave no value for
  does not stop it.
- **Select all and Use selected.** **Select all** ticks every row that differs.
  **Use selected** writes only the ticked rows and nothing else, in one save of
  the edit session, which keeps its lease. With nothing ticked it changes
  nothing. **Cancel** closes the dialog: the answer stays recorded, with the
  mileage as the press's check left it, and nothing else is written. When
  nothing is pickable, and when the lookup failed or found no vehicle, the foot
  is Cancel alone.
- **What a tick writes.** A picked Make, Model or Year replaces what the Case
  held, a typed value included, and is the person's value under Lookup
  provenance; the history names them. A picked Vehicle type is the person's
  value. Engine, Fuel, Colour, Tax expiry and MOT expiry stay the lookup's own
  record. A picked Mileage records the MOT figure as a candidate and picks it, so
  the Mileage source names the source picked and the report's sentence follows
  it. The button offers no MOT figure of its own to the mileage ladder: nothing
  is offered until the row is ticked. A generated report goes stale only when the
  tick changed something it prints.
- It is the dialog of the answer just recorded: a registration the Case no
  longer holds, or another Case's answer, is refused.

### Registration changes

An answer changes the Case only when it is for the registration the Case's
current work names. An answer for a registration staff have since changed is
kept as an observation and fills nothing.

**The question.** Changing the registration of a Case that has one, or emptying
it, asks "Change the registration?" first: "Changing the registration will clear
the vehicle details, valuations and Experian check. Do you want to proceed?",
with **Change registration** and **Cancel**. Entering a Case's first
registration is not a change and asks nothing. Cancel puts the saved
registration back in the box and sends nothing. The Automation Actor says it
accepts the clearing with `clearVehicleData` ([automation](automation.md)).

**What a confirmed change clears,** in the save's own transaction, whoever
recorded it (typed values included):

- Make, Model and Year; Vehicle type, VIN, Body, Transmission, Engine, Fuel,
  Colour, Tax expiry and MOT expiry.
- The Valuation section: every guide card (Glass's, Brego, Super CAP, CAP and
  Cazana) is blanked, its row staying; the chosen card; Retail, Trade and the
  Engineer's Value; the previous-total-loss percentage, additions and condition
  deduction; the PAV commentary. Market research and Engineer's Value cards are
  not blanked, since a research card always carries its value. Every card and
  saved calculation stays as the previous vehicle's history and no reader takes them
  as the new vehicle's: not the cards, the connector's valuation list, the
  report's guide sources nor Glass's use. A card recorded afterwards is a new
  one. AI research is of the vehicle the Case named when the request was taken.
  A request still waiting at the change and taken after it researches the new
  vehicle and counts as its own. One taken before the change is the previous
  vehicle's: it is no longer the Case's pending request, so asking again makes a
  new one, and its result is not current whenever it arrives, filed beside the
  current card and never over it. A Pegasus Desktop submission naming the
  work's registration, spaces and punctuation aside, counts from when it
  arrives; one naming another is not current then or later and is not written
  over the current card. One naming none counts from when the newest request it answered
  was taken, or asked if nobody took it, and with no request from when it
  arrived. Each work keeps its own boundary; an Audit starts from the
  Inspection's as it stood when the Audit was created. Research taken while an
  Audit stands is of the Audit's vehicle. After [Undo audit](cases.md#undo-audit)
  it counts as the Inspection's only where the two held the same registration
  at the Undo and the Audit's was not changed after the request was taken.
- The Experian check: the Vehicle history text and the previous-total-loss
  pre-selection. A fresh check brings it back, and Experian's pre-selection
  after a change is as on a new Case.
- What the cleared fields held stays in the save's permanent before-and-after
  record; the History line does not repeat it.

Kept: the pre-incident condition, the outcome, the salvage category and a
salvage value a person recorded (a Principal's matrix figure follows the
matrix's rule: it goes with no band holding and returns when the new
Engineer's Value lands in one). Mileage follows [A corrected
registration](#what-fills-the-case-mileage). The Glass's repair estimate, lookup
observations and paid answers are not touched. The Engine to MOT expiry facts
return from the new registration's automatic lookup or from the dialog.

**History.** One line: "Registration changed from {old} to {new}; vehicle
details, valuations and Experian check cleared." with — for an emptied one, and below it the ordinary line for whatever else the same save
changed. A generated report is marked stale.

**Every answer is kept.** Each lookup records an observation with its
providers and versions, retrieval time, effective time, response identity,
the raw MOT tests and a typed outcome: current, stale, partial, not found,
throttled, unavailable or failed. A refresh is a new observation; it never
overwrites an earlier observation, a person's value or a higher-ranked
mileage.

**404s are classified.** Only a 404 whose body is that provider's own
vehicle-not-found error counts as not found. Any other 404 (a gateway, route
or withdrawn subscription) is a failed lookup. A provider that does not answer
in time is unavailable, and the lookup is tried again.

**What the Case shows.** One line under the vehicle facts says what the
latest lookup did: "Not yet looked up", "Looked up {time} · {freshness}",
"Not found for {registration} ({time})", or "Lookup failed · {reason}
({time})".

## Vehicle type

The lookup classifies the vehicle from its type approval, then its
wheelplan:

| Signal | Vehicle type |
| --- | --- |
| M1 | car |
| N1 | van |
| L1, L2 (with or without E) | scooter |
| L3 to L7 (with or without E) | motorcycle |
| O1 to O4 | trailer |
| M2, M3, N2, N3, or any T, C, R or S approval | other |
| No type approval, two- or three-wheel wheelplan | motorcycle |
| No type approval, articulated or multi-axle wheelplan | other |
| Anything else (a rigid body included) | not classified: staff pick |

A revenue weight is never used: DVLA records one for cars as well as vans.
A later complete answer that no longer classifies the vehicle withdraws a
type the lookup itself recorded; a type anyone else recorded stays.

## Mileage

### What fills the Case mileage

Each work keeps its mileage candidates, with their source, date, unit and
check outcome, and fills its mileage from one ladder, “Full ladder, higher
replaces”:

1. A figure staff typed. The system never replaces it.
2. Documents: the instruction, the Principal API, the original engineer's
   report, an estimate filed from a repairer or another outside firm, and a
   capture PDF. An exact MOT reading for the lookup's own day shares this
   rung (“With documents”).
3. A dashboard photo reading, when the dashboard reader is on. It is off
   unless the operator switches it on.
4. The customer's typed figure on a photo link.
5. The MOT estimate.
6. Our own estimate: a filed estimate whose type is CE estimate, once the
   estimate read has typed it from its header. It fills only an empty
   mileage; it never changes a mileage, unit or source the Case already
   has, and any other figure that arrives later replaces it (operator,
   17 December 2026: “no, our own estimate should never replace the
   mileage”).

A file typed CE estimate by staff or the Automation Actor after its figure
was read as an outside estimate's moves to rung 6: the figure that stood
before it comes back, even when that was our own estimate too. A file typed External estimate is an outside firm's
estimate, whatever it was typed before, so a figure read from it as ours moves
to rung 2 and the mileage is decided again, as for any outside estimate. A
change to any other type leaves the figure where it is. Either way a report
the change puts out of date is marked so, and a work whose report was sent
keeps its mileage and sentence. A figure read from our own estimate before
this rule stays as it was recorded, on rung 2, and a later recalculation
keeps it where it stands.

Before the work's report is sent, a higher-ranked eligible candidate replaces
a lower one whenever it arrives. Once the work has report-sent evidence, later
system candidates are kept without changing its mileage. An initial report
does not close that boundary. Inspection and Audit each have their own ladder
and evidence.

**Staff.** A figure staff type is always saved. It is checked like any other,
and a figure below the last MOT reading or outside the range keeps its check
result and is never refused; Pegasus shows no wording for that result yet.
Changing only the unit while a mileage is present makes that figure, in the
chosen unit, the staff figure. An explicit staff clear stays empty: the system
does not refill it, and the candidates stay recorded.

At intake review (“Unchanged = the document's”), a figure the reviewer left
alone on the Create Case screen stays the document's figure, checked and
replaceable; one the reviewer changes becomes the staff figure. The comparison
is on the number, not the text, so a printed unit is kept. A figure deleted
there is not a staff clear (“As today: the next source fills”): the lookup's
MOT estimate or a later document can fill, checked as usual.
A figure staff enter into a blank Create Case mileage field is the staff
figure, even if it matches one of the readings (“Always the staff figure”),
whatever left the field blank: conflicting readings, an earlier correction of
the draft, or a reading that is not a number (“Yes: typed into a blank is
staff's”).

**A corrected registration.** (A confirmed [registration
change](#registration-changes) starts it.)

- After a staff clear, every candidate already on the work stays set aside;
  only figures that arrive afterwards can fill, the new registration's lookup
  first.
- Otherwise every system figure recorded for the old registration is
  withdrawn: its MOT figures and any document that prints it. A document that
  prints the new registration or none stays, and is checked again against the
  new registration's history.
- A staff-typed figure stays, and a work with no candidate records keeps its
  existing mileage and unit.
- The customer's typed figure on a photo link prints no registration, so it
  stays and is checked again against the new registration's history (“It
  stays and is re-checked”).
- After the work's report is sent (“Remove the old plate's figure”), the
  correction still removes a standing figure known to belong to the old
  registration and marks the report stale; the box then stays empty until
  staff enter a mileage. A figure from a document that prints the new
  registration or none, a staff figure and a figure from before the candidate
  records stay.

**A document's registration.** A document that prints a different
registration from the Case's is kept as evidence and never fills; one without
a printed registration can fill (“Yes, unless it names another car”). Where
the car cannot be told, because a document prints more than one registration
or its reader supplies none, “It can fill, subject to the MOT check”. The
filed Audatex estimate reader and the Principal API declaration supply no
printed registration. A candidate
identified as estimated, extrapolated, researched, zero or blank is not a
document reading.

**The MOT check.** The shared MOT package checks each document and photo-link
figure, and each dashboard reading when the reader is on, against the history
for its registration at the figure's own date, in its own unit:

- Floor: “last trusted MOT reading less 60 days of the car's own driving
  (minimum 1,000 miles)”.
- Ceiling: “reading + 1,000 + days x the larger of 3 x its usual daily mileage
  or 60. Cap 300 a day.”
- Between two MOT readings (“Estimate plus the usual allowance”): the
  interpolated estimate plus the floor's allowance, never above the later
  reading.

The work keeps the verdict, reason and bounds. When the latest lookup failed or
was throttled, the figure is checked against the last successful MOT history
for its registration. With none, the check records “lookup unavailable”, never
“no MOT history”, and the figure is one the check cannot answer.

**When a check fails or cannot answer.**

- A figure that fails leaves the box empty, and every figure and where it came
  from is kept (“Leave empty, show both”).
- With the dashboard reader on, a dashboard reading that passes the check and
  agrees with one of the figures settles it, and that one fills. A reading
  that fails settles nothing: when a document and a dashboard reading agree
  with each other but both fail, “nothing fills, all kept”.
- When two documents (an exact same-day MOT reading counting as one) give
  different figures and both pass, the later-dated one fills; if they cannot
  both be right, nothing fills and both are kept.
- When the check cannot answer (“Documents yes, dashboard no”), or before the
  lookup has answered, a document or photo-link figure can fill unchecked by
  its rung; a dashboard reading stays alongside the box until its check
  passes.

The work is checked again when an MOT answer arrives, whether an automatic
lookup or **Look up DVLA & MOT** brought it, and when the registration
changes or is cleared; a staff value, an active staff clear and the
report-sent boundary stay protected. A mileage already in the box before the
work kept candidate records stays even when it fails the check: “the result is
recorded, and only staff or a later higher-ranked source replaces it.”

An MOT answer for the lookup's day is an exact reading where that day has a
usable reading, else the estimate below. A qualified range or abstention
fills nothing. Its miles and unit are stored together. The observation keeps
the evidence and the estimate's retrieval date.

A figure on a report's mileage line (a recognised engineer report, or a
  report sent with a QDOS instruction) counts as a reading only when nothing,
  "Viewed", or "Provided by" (such as by the repairing garage) follows it;
  those words are kept with it. Any other words after it ("Not Viewed",
  "Extrapolated", "ESTIMATED", "Based On MOT", "approx", "est.") make it not a
  reading, and so does a sentence in the document saying the mileage was
  estimated from the vehicle's MOT, calculated from online MOT data,
  researched on the MOT website or not accessible, or, in our own report's
  words, calculated from online data or based on average mileage for the
  vehicle's age and type. A zero is not a reading. A figure that is not a
  reading stays on the report's recorded reading as evidence and fills
  nothing. A number takes a comma or a space between thousands and a trailing
  `.0`; "approx", "c." and "k" are not read as a number. A printed `km`,
  `kms` or kilometres is kept as kilometres
  ([principals](principals.md#mileage-where-it-is-and-how-it-is-identified)).
  An FW or QC Law instruction's Mileage line applies the rule in part: a
  figure immediately followed (after spaces, tabs, pipes, colons or an opening
  bracket) by "estimated", "extrapolated", "researched" or "Not Viewed" is
  stored with that word and the words after it up to the end of the line or the
  next column (a tab, a pipe or two spaces), fills nothing and, for the first
  three, is listed with its word; if a colon comes before that end it is a
  label ("Estimated Repair Cost: 1,200"), and any other text after the figure
  (nothing, "Viewed", "Provided by", another column, a date, other wording)
  leaves it stored and filled as the plain figure it always was.
Our own reports are never read back as a source: no report signature
  recognises them, and a QDOS instruction that carries one takes no mileage
  from it.

When the latest lookup for the current registration finds no MOT test at
all (a vehicle before its first MOT), the Mileage box reads "No MOT history"
with the Lookup tag until a mileage is entered. When it gives no estimate
because the newest usable MOT reading is more than 18 months old, the empty
box reads "No recent MOT" the same way. When the MOT readings disagree (the
latest reading rose faster than any vehicle can be driven, or a later reading
dropped below an earlier one that nothing after it confirms) and the lookup
gave a range, the empty box reads "MOT readings disagree: between {low} and
{high} miles", or "MOT readings disagree: up to {high} miles" when the lower
bound is 0, with the Lookup tag, as in "MOT readings disagree: between 50,550
and 263,115 miles". Figures carry thousands separators and a range with a
missing bound reads "Not recorded". The three lines show inside the read-mode
box only and the box is blank while it is edited. With no mileage on the Case
they take precedence in that order: "No MOT history", "No recent MOT", then
the range. The lookup fills no figure, the Case stays Not ready until a
mileage is typed, and a mileage already on the Case is never replaced. Every
other reason the history gives no estimate (a range before the first reading or
between two odometers, an abstention, a withheld estimate, a range stored with
no reason) leaves the box reading "Not recorded".

### The MOT estimate

The estimator keeps every raw test and:

- accepts only readings with a recognised mile or kilometre unit and a
  non-negative value, setting the rest aside without deleting them; a test
  DVSA marks as anything but read keeps its result and has no reading;
- reads a failed test and its retests within 30 days as one episode;
- sets aside an interval shorter than 90 days or faster than 300 miles a
  day;
- starts a new segment only at a corroborated odometer drop;
- takes the rate from a recency- and quality-weighted median of the
  segment's clean intervals (one clean interval is enough), and uses no
  cohort prior;
- interpolates between two readings of one segment, and after the latest
  reading projects it forward at that rate.

With no clean interval (one MOT on record, tests under 90 days apart, or an
earlier day whose readings disagree), the latest reading of the first
odometer is projected at the vehicle's lifetime rate: that reading over the
days from first registration to that test. First registration is DVSA's
`firstUsedDate`, else its `registrationDate`. The lifetime interval answers
to the same 90-day and 300-miles-a-day limits. The latest reading stands
unchanged where no date comes back, the date is not before the reading, the
interval is set aside, or the reading follows a corroborated odometer drop.

The shared MOT mileage package compares an interior reading with the line
between its neighbours when their rise is non-negative and at most 300 miles a
day. A reading above the later neighbour is set aside for a rise over 300 a
day, at least five times the line, or 1.55–1.67 times it. A reading below the
earlier neighbour is set aside at at most 0.15 times the line or at
0.59–0.65 times it. The ratios apply only when the line is at least 1,000
miles. Neighbouring suspects are retained. A reading set aside is never the
exact answer on its date. A failed test and retest that cannot both be right are compared with
neighbouring episodes. Same-day readings are settled by the latest completion
instant when all usable readings have one and those at that instant agree;
otherwise differing readings on the latest usable day conflict. An impossible
latest rise can produce a qualified range.

A qualified range or abstention fills nothing. No MOT history fills nothing:
"Empty, with the reason". An estimate fills nothing when its last reading is
more than 18 calendar months old, when it projects a single reading using the
lifetime rate, or when its own range is wider than 100,000 miles. The rule is
"Wider than 100,000 miles"; exactly 100,000 is allowed. A reading carried
forward unchanged remains eligible inside the 18-month limit even when its
range is wider: "A reading carried forward unchanged still fills while it is
under 18 months old." The observation stores the package's no-fill reason.
Existing Case mileage is not rewritten when this method changes. The empty
Mileage box states a range only for the two disagreement reasons above.

**Setting an estimate aside.** A save that replaces or clears a mileage the
estimate filled records the set-aside estimate, the figure entered (none
when cleared), who and when as its own disposition on the observation, with
one Case history event. The entered figure reads Custom like any typed
figure; a figure picked from the Mileage source list reads its source.

### Mileage source and the report sentence

The report's mileage sentence follows from where the Case mileage came from,
including a figure staff picked from the Mileage source list.

| Case mileage came from | Case page Mileage source | Report sentence code |
| --- | --- | --- |
| The instruction, a document supplied with it, or a recognised original report | its source tag | `principal` |
| Our own estimate (a file typed CE estimate) | its source tag | `online_data` |
| An exact MOT reading from the lookup | Lookup | `online_data` |
| The MOT estimate | "Estimated" | `online_data` |
| Typed by a person | "Custom" | `online_data` |
| Picked from the Mileage source list | the picked figure's source, as above | the picked figure's source, as above |
| Nothing | — | `tbc` |

`online_data` prints "The mileage has been calculated from online data."
The other sentences are in [reports-and-sending](reports-and-sending.md).

**The Mileage source list.** While the Case record edits, the Mileage source
is a list of the figures kept for this car, and picking one is staff's
choice and keeps its source: the figure and its
unit go into the box and stay there like a typed figure, and nothing replaces
it automatically afterwards. The Mileage source still names the source
picked, and the report sentence follows that source (a document's figure
still prints as advised by the Principal). Typing in the box makes it Custom.
A pick saves as any mileage edit does and its history line is the same.

- **What is listed:** "All, failed ones marked". Every figure kept for this
  car is listed; one that failed the MOT check carries the mark "failed MOT
  check", and staff may still pick it, as they may type it. Figures recorded
  for a different registration are left out.
- **How a line reads:** "Source, file name, figure". The existing source
  words, the document's file name where there is one, then the figure and
  unit: "Extracted · Instruction.pdf · 50,921 miles", "Lookup · 51,870 miles",
  "Photo link · 51,000 miles", "Estimated · 52,300 miles". Custom stays the
  first line. With the box empty the list stands on no line and the cell
  shows its absent value.
- **Figures a document estimated:** "Listed, marked, pickable". A document's
  figure marked estimated, extrapolated or researched is listed with the
  document's own word after the figure ("Extracted · Report.pdf · 48,000 miles
  · estimated") and staff may pick one. They still never fill by themselves.
  A printed zero is left out.
- **Repeats:** "Current figures only". One line per document and figure (its
  latest read), only the latest MOT estimate, and no lines for figures staff
  typed earlier (Custom stands for typing). History keeps everything.
- **The registration corrected after a pick:** "Old plate's figure goes". If
  the picked figure came from the old registration (its MOT estimate or
  reading, or a document that prints the old plate), the correction removes
  it and the box is left empty for staff, as for any old-plate figure. A
  picked figure from a document printing the new plate or no plate, or the
  customer's typed figure, stays.
- **A stale list:** a pick of a figure that has been withdrawn or is no
  longer current since the page opened is refused with the Case's existing
  "the case changed" message, never saved as a typed figure.

**Create Case** offers the list too: "Yes, both screens". It offers each
reading found in the e-mail and its attachments, plus Custom. When the
readings disagree the field still opens blank, and staff pick one or type
their own. Leaving the list on the reading the field opened with keeps that
figure the document's; choosing another reading is a pick. Readings not used:
"Stored and listed, pick only". Every reading found at creation is kept on
the Case and appears in the list with its file name; they never fill the box
by themselves.

## Experian vehicle history check

The Vehicle history text is Case data the report prints verbatim; staff may
type it. **Run Experian check** fills it from Experian.

**Where it is offered.** On the Vehicle history sub-panel, only while the
text is editable and the Case has a registration; otherwise it is absent.
On a host where Experian is not connected the panel says "Experian is not
connected". Staff with casework rights and the Automation Actor may run it.

**What it asks.** The current work's accepted registration only, and only
Experian's condition (write-off) records: no AutoCheck template, no salvage
block and no plate-change block. A registration other than the accepted one
is refused.

**What it writes.** The answer replaces whatever the text held, through the
same save, lease, history and report staleness as a staff edit; staff may
edit it afterwards. When Experian records at least one current write-off of
any category, Pegasus also records that the latest check found a previous total
loss so Valuation opens with Previous total loss pre-selected at −20 % while
no valuation has been saved yet (applied only when staff or Automation save a
valuation; a saved valuation is never changed behind staff's back, and a confirmed change of
the registration clears that pre-selection).

- Nothing to report: "We confirm having checked this vehicle on the Experian
  database and there is no record of any adverse history."
- Otherwise "According to the Experian database:" and then, each on its own
  line:
  - one MIAFTR entry: "An entry exists on the MIAFTR register: {entry}";
  - several: "There are {n} entries on the MIAFTR register, the most recent
    with a loss dated {dd/MM/yyyy}:" then one line per entry, newest first;
  - each entry: "{Category} - {Theft status} - loss dated {dd/MM/yyyy}.",
    in title case ("Cat S Structural Damage - Not Stolen - …"), an absent
    value left out;
  - a plate change on record (Experian's message 13): "There is a plate
    change on record.";
  - an import from outside the EU (message 20, or import status "NonEU"):
    "The vehicle was imported from outside the EU. It was first registered in
    the UK in {year}; its year of manufacture is {year}.", a year Experian
    does not give left out with its clause;
  - no DVLA registration (message 29): "There is no DVLA registration for
    this vehicle."
- A record's category is its loss type, else its status. Cause, insurer and
  claim number are not used. Experian's guidance text pointing at other
  parts of its answer is never written.
- Only current write-off records count. A record an insurer removed is left
  out, so a vehicle whose only records were removed, with none of the other
  facts, reads as clean.
- Mileage out of sequence, scrapped and exported markers are not reported.

**When it cannot answer.**

- Experian holds no vehicle for the registration (its own 404): the text
  stays and the page shows, as information, "Experian cannot check this
  vehicle: it holds no data for its registration."
- Anything else, including an error, a non-200 answer, an answer with no
  vehicle, or message 100 refusing ConditionRecords: the text stays and the
  page says "The Experian check is unavailable. Contact an administrator or
  report a problem." A refusal of condition records is never read as clean.
- Experian leaves the condition block out for a vehicle with none, so an
  answer without it and without that refusal has no write-off records. Any
  other Experian message, including a refusal of another block, does not
  change the answer.

An Experian answer changes the Case only when it is for the registration the
work names at the write.

**Automatic Experian check.** While its Automatic switch on Integrations is
on ([administration](administration.md)), each new Case gets one request at
creation, beside the automatic lookup. It is Run Experian check run by the
system:

- it waits while the registration is not accepted, while anyone holds the
  Case's edit lease, and while the Vehicle history text is not editable
  (a Held Case, for example);
- it is not asked when the text already holds words, so it never replaces
  any, nor for a closed Case;
- it records under an edit lease claimed for that one command and given back
  after it, and the text carries the source tag Automatic;
- a vehicle Experian cannot check, or a check that cannot answer, writes
  nothing and shows no notice;
- Experian is asked once; whatever it answers settles the request. A Case
  created while the switch is off never gets one, and turning the switch off
  settles the requests still waiting. Any later check is Run Experian check.

The history check and CAP each sign in with their own Experian account, and
neither reads the other's. The logins are kept on Integrations
([administration](administration.md)).

## VIN from a valuation or estimate

DVLA and DVSA supply no VIN. Glass's (from the vehicle a valuation saves to
its stock list, and from every Glass's estimate export or calculation sheet
imported, see [estimates](estimates.md)), an Audatex report, Cazana and Brego
name one; CAP does not.

- A named VIN fills the work's VIN only where it holds none, whoever would
  have recorded one, and never replaces a VIN on the Case.
- A value that is not a valid 17-character VIN fills nothing.
- The fill is system work: it keeps a person's edit session, and a Save
  prepared before the fill keeps the filled VIN.
- A filled VIN marks a generated report stale, because the report prints
  it.
- A VIN that cannot be read never holds back the valuation's figures.

## Guide valuations

### Sources and Get valuation

The Valuation section has one card per guide source: Glass's, Brego, Super
CAP, CAP and Cazana. Each card holds a guide month, a retail figure and a
trade figure, any of which may be typed by hand or left blank; the Case's
single workspace Save records each changed card. A card with every box empty
records nothing, from the page or the Automation Actor alike; CAP's month is
not staff's to enter, so a CAP card holding no figure is empty. A guide card
carries no mileage: a valuation uses the Case's own accepted mileage. AI
market research is not a guide source and is never typed; market research
typed on the Manual side of its card is a source of its own, never fetched
([findings-and-settlement](findings-and-settlement.md#market-research)).

Glass's, Brego, Cazana and CAP are connected. Super CAP is not. **Get
valuation** at a connected card's foot asks that source's provider for the
Case's accepted registration and accepted mileage (in whole miles) for the
card's month, and fills the card's boxes for the Save to record. A card that
holds no month is asked in the month of the work's accepted accident date,
which its month box shows before Get valuation is pressed and which a Save
records only once staff choose or change it or Get valuation fills it
(never a month after the current one); CAP is always asked in the current
London month, because it values only as of today. A Case with no accepted
accident date keeps the current London month (its behaviour before the accident
month default; whether that stays is not yet decided). A month entered on the
card is asked as entered. The Automation Actor's omitted month follows the same
rule. It is pressed while editing the
Case and needs casework rights, an accepted registration and an accepted
mileage. The Automation Actor has the same act, which records the card
directly.

- A source with no connected provider on the host says so on its card before
  anything is pressed, "{Source} valuation is unavailable. Contact an
  administrator or report a problem.", and offers no Get valuation. Its
  figures may still be typed.
- A Get valuation that answers with a retail figure also chooses its card as
  the basis of the Engineer's Value, as a click on the card would, with no
  prompt. With several presses in flight, the card last pressed or last
  clicked is the one an answer chooses; any other answer only fills its card,
  and an answer with no retail chooses nothing.
- Glass's valuation and Glass's repair estimating are separate systems; the
  valuation source and the estimate import source are never merged.

### Asking once, and asking again

A source is not asked again for a registration and mileage it has answered,
whoever presses, so a repeated press costs nothing. When no card of the work
holds the paid answer (nobody saved it, other figures were saved over it by
hand, or the card moved on to another answer), Get valuation fills the card
from the stored answer with no call to the provider, also over figures saved
by hand. The answer the card holds is not asked again. The mileage may change
in any order: a new mileage is asked, and asking at an earlier mileage again
(A, then B, then A) is allowed and gives that mileage's stored answer back.
"We need to make sure this is allowed on valuations as well when the mileage
changes" (operator, 6 December 2026).

A [registration change](#registration-changes) blanks the work's cards but
keeps the paid answers. When the registration is changed back, Get valuation
for a month, registration and mileage already answered fills the card from the
stored answer, with no second call to the provider.

- The ledger keeps one row for each Case, source, guide month, registration and
  mileage (as it always has), with its unit and the retail and trade figures
  that came back. The same mileage is one definition for the ask and for a
  card's pricing: whole miles, an empty unit being miles, so 50,000 miles with
  no unit, "Miles" and its 80,467 kilometres are one ask. New rows are kept in
  whole miles; a row written before keeps its own unit and is still found by
  its whole miles. An answered row is never removed.
- A card is tied to the answer its figures were fetched by: Get valuation
  returns the ask's id with the figures, the card carries it into the Case
  save, and the save stores it on the card while the card still holds exactly
  that ask's figures. Nothing is matched by figures. An answer is given back
  to the work whose cards do not hold it, whatever the other work's card holds.
  Every route that records a fetched figure carries the ask: the Case page, the
  automatic request and the connector's Get valuation. An answer from before
  the ledger kept the figures is never asked again.
- A month after the current one counts as the current month's ask, and every
  CAP ask is the current month's; a card of such a month is tied to that ask.
  The month the provider is asked for is as it always was.
- A guide answer changes the Case only when it is for the registration the
  work names at the write. An answer for a registration since changed stays in
  the ledger and its report is filed as usual; it fills no VIN or guide card.
- Only an answer with figures uses the ask. A source that cannot answer, or
  cannot value the vehicle, may be asked again.
- Two presses at once ask once: a Case, source, guide month, registration and
  mileage holds one claim at a time, taken before the provider is called and
  lapsing after ten minutes if its host stops.
- Get valuation stays on the card; a press for an ask already answered asks
  nothing: it fills the card from the stored answer or, when the card holds
  that answer or the ledger kept no figures for it, the card says "{Source} has
  already been asked for this Case."
- Experian's history check keeps its paid answer for the Case and registration
  until a save records it. When that save is refused, the next check at the
  same registration records the kept answer and does not ask Experian again.
  A check made while another is running for the same Case and registration
  waits for it, one made before an answer was recorded uses that answer, and a
  repeat of a recorded check under its operation key asks nothing.
  An answer kept for one registration is never put on the Case under another.
  Once an answer is recorded, a later check asks Experian again.

### What a card was priced at

A card is tied to the ask that priced it by a link stored on the card when a
fetched valuation is saved (or recorded by the automatic request): the ask
Get valuation returned with the figures now on the card. Its mileage and unit are what the card was
priced at. A card nothing ties is unknown, never assumed current or out of
date: a card typed by hand or changed after its fetch (changing the figures
unties it), and a card from before the ledger kept the figures. A work that
copies its cards (an Audit) copies the link.

A latest card of a source is priced at another mileage when its priced mileage
and the work's accepted mileage, both in whole miles, differ. This is carried
on the Case's Next action as the sources to ask again
(`CaseNextActionStep.ValuationsToAskAgain`); the step offers nothing and says
nothing yet. "If the mileage changes the next action on the case should be
advising it and offering a re-lookup" (operator, 6 December 2026): the words,
and where the entry stands among the other steps, are the operator's to give.
No second paid ask is ever made automatically.

### Notices on the card

| When | The card says (information unless marked) |
| --- | --- |
| Any failure not listed below (sign-in, refusal, network, unreadable answer, configuration) | "{Source} valuation is unavailable. Contact an administrator or report a problem." (with Report a problem) |
| The source holds no data for the registration (Glass's unknown plate, a Cazana, Brego or Experian not-found) | "{Source} cannot value this vehicle: it holds no data for its registration." |
| Glass's will not value a vehicle of that age | "Glass's cannot value this vehicle because of its age: Glass's values cars and motorcycles up to 20 years old and light commercial vehicles up to 15." |
| CAP message 108 | "CAP cannot value this vehicle because its mileage is too high." |
| CAP message 109 | "CAP cannot value this vehicle because its mileage is too low." |
| CAP message 107, a void plate, or any answer naming the vehicle without CAP's figures | "CAP cannot value this vehicle." |
| The card holds the ask's answer, the ask is still running, or its answer is from before the ledger kept the figures | "{Source} has already been asked for this Case." |

The information notices carry no Report a problem: nothing is broken. The
host log names each failure by its code and stage.

The Glass's card also shows the notice its automatic valuation earned, before
anything is pressed: the sentence above for the reason Glass's gave for not
valuing, or the unavailable sentence with Report a problem when Glass's could
not answer twice or was not connected. "The card shows exactly what a press
of Get valuation would have shown for that reason. The notice goes once a
Glass's valuation is recorded. No new wording" (operator, 8 December 2026).
It shows only for a settled request made for the work on show, not while the
request still waits, and not once that work holds a Glass's valuation. It is
the card's one notice, the one Get valuation answers in: a press replaces it
with its own answer, and a valuation fetched puts it away. While editing a
card whose source is not connected, the standing notice is that notice: it
already says the source is unavailable, and a reason Glass's gave for not
valuing takes that sentence's place.

### Glass's

- Signs in with the Glass's valuation account (one account for the business,
  separate from each Engineer's estimating login).
- Values the registration and mileage for the card's month and answers
  Retail Transacted as retail and Glass's Trade as trade.
- Then saves the vehicle to the account's stock list for that month, as the
  portal does. The figures stand even if the stock save fails; that
  valuation then has no report.
- A plate Glass's cannot find (no vehicle type number) is the "holds no
  data" notice, after one search and no retry.

### Cazana

- Signs in to Cazana Companion with the business's Companion account and
  makes one metered lookup per ask, from which the figures, the VIN and the
  report all come.
- Retail is Cazana's retail; trade is its remarket value.
- Cazana values on a day: a card in the current month is valued today, an
  earlier month on its last day, and a later month today, filling the card
  with the current month.
- A 404 at lookup or read is the "holds no data" notice.

### Brego

- Answers Brego's `retail.high` as retail and `trade.high` as trade, from a
  point-in-time valuation at the accepted mileage.
- Values on a day by the same month rule as Cazana.
- A 404 at lookup or valuation is the "holds no data" notice.
- **Sign-in.** A host reuses its Brego session while it is valid and renews
  it from the stored refresh token. With a password saved for the account,
  Pegasus signs in with it whenever it holds no usable sign-in. An
  Administrator signs the account in on Integrations
  ([administration](administration.md)).
- **Self-repair.** Where the host can read the Brego account's own mailbox,
  a Get valuation that finds the sign-in gone, or meets Brego asking to
  approve the device, signs in again from Brego's e-mail at most once per
  press (concurrent presses wait for one repair), then values. A failed
  repair keeps nothing and is the unavailable notice. Where the mailbox
  cannot be read, nothing is asked of Brego.

### CAP through Experian

- Asked through Experian's vehicle API with the Experian account that holds
  CAP valuations, sending the registration and the accepted mileage in whole
  miles.
- CAP's retail is the card's retail; CAP's clean value is its trade.
- Experian takes no valuation date, so CAP is valued as it stands today. The
  CAP card's Guide month is read-only, with the tooltip "CAP can only do
  valuations for the current day." It holds the current month, or a recorded
  card's own month until a figure is typed or fetched. A changed CAP card is
  recorded for the current month; a CAP card with no figures records
  nothing.
- When the Case holds an accepted incident date whose month differs from the
  CAP card's effective month (its recorded guide month when present, otherwise
  the current London month), the CAP card carries an amber warning note in
  both read and edit modes, reading "CAP values as of today, not the incident
  month." With no accepted incident date, or when the effective CAP month
  matches the incident month, no note is shown.
- CAP records figures only: no document is filed and the VIN is not touched.
- A permission refusal (message 100 without 107), an answer naming no
  vehicle, and every other failure are the unavailable notice, logged with
  Experian's message ids.

### Valuation reports

Glass's, Cazana and Brego each file the provider's own PDF report after the
figures have answered, in the Web host's background work, so the press never
waits for it and the Engineer's unsaved edit and version are untouched.

| Source | Report | File name |
| --- | --- | --- |
| Glass's | the stocked vehicle's "Vehicle Valuation Report – Glass's Values Only" | `Glass's valuation {registration} {yyyy-MM}.pdf` |
| Cazana | the Companion Report: Cazana's own report template, filled with the lookup's data and posted as shipped to Cazana's PDF service (no script runs in Pegasus), without private value | `Cazana valuation {registration} {yyyy-MM}.pdf` |
| Brego | the Brego Valuation Report, with broken listing images on its first two pages replaced by Brego's studio images (the unrepaired PDF if those cannot be fetched) | `Brego valuation {registration} {yyyy-MM}.pdf` |

- Each is filed on the Case's Documents as Valuation Evidence, and only when
  it is a PDF whose own text names the Case registration; a report naming
  another registration, or none, is not filed.
- A later report from the same source for the same registration is the next
  version of the same file.
- Filing it marks the Case's current report stale, as any filed document
  does ([documents](documents.md)).
- A report that cannot be fetched or filed leaves the figures standing; the
  Case simply has no report for that valuation.

### Automatic valuations

Each of Glass's, Brego, Cazana and CAP has its own Automatic switch on
Integrations ([administration](administration.md)). While a source's switch
is on, each new Case gets one automatic request of that source at creation,
beside the automatic lookup: one per source per Case, ever.

- The request is Get valuation run by the system for the current work,
  recorded by that source's own system recorder. Glass's, Brego and Cazana
  are asked in the month of the work's accepted accident date, the month Get
  valuation asks a card with no month in; CAP is asked in the current month.
- A work that holds no accepted accident date gets no automatic Glass's,
  Brego or Cazana valuation: its request is settled unasked once the wait
  below is over, and a valuation is then staff's to ask.
- It waits until the Case's registration and mileage are both accepted, so a
  mileage the lookup fills is the one valued, and while anyone holds the
  Case's edit lease. Waiting requests are read again each minute.
- It also waits for the files that arrived with the Case to be read. While the
  custody work of the receipt that created the Case has not finished (completed
  or failed) the request holds, because that work is what files the receipt's
  attachments as case documents. Once it has, a current version, still filing
  or filed, of a file of that receipt (found by the hash of its bytes) whose
  reading outcome is still empty holds it. While the dashboard reader is off, a
  picture counts as read: nothing waits on it, even for a photograph queued
  while it was on. With the reader on, a photograph of that receipt whose
  dashboard reading has not completed or failed holds the request too, and
  counts toward the same ten checks; a later receipt's picture on the same Case
  does not. The outcome is the Worker's estimate recognition
  (`IsRecognisedEstimate`, recorded for every such version whatever the
  file), and a version is recognised only after what its estimate states (the
  mileage among it) has been recorded on the Case, so the wait never opens
  before the mileage is there. "Wait until the documents and pictures that arrived with the Case
  have been read (minutes, not days), then ask on whatever figure stands"
  (operator, 6 December 2026). The wait is bounded: "10 minutes": ten one-minute
  checks, counted in the request's attempt count, then the valuation is asked
  (operator, 6 December 2026). If a document read later changes the mileage,
  the valuation is marked as priced at a different mileage. A file that cannot be read never
  gets an outcome, and a file filed later, such as a late photo link or
  report, never holds the request.
- Beginning the request fixes the work it is for. If that work holds no
  accepted registration and mileage, the request ends as waiting and is not
  asked. Glass's ask again is for the same work, whichever work is current by
  then: its facts, whether it already holds a Glass's card, the ask, the card
  and the settled request are all that work's.
- Its card is recorded as system work: the Case version advances and the
  edit lease is left standing. The report and an empty VIN follow as they do
  for staff.
- It is settled unasked for a closed Case, a work that already holds a card
  of that source, a source being asked for that month already, a source not
  connected on the host, or, but for CAP, a work with no accepted accident
  date. A paid answer that no card of the work holds is
  recorded as the request's card, with no call to the provider.
- The provider is asked once; whatever it answers settles the request. The
  one exception on a normal provider refusal is Glass's could not answer: that
  request is asked once more 2 minutes later, and whatever the second ask
  answers settles it ("Retry 'unavailable' once", "2 minutes", operator, 8
  December 2026). A vehicle the provider cannot value is not asked again, and
  Brego, Cazana, CAP and Experian are asked once on a normal unavailable
  answer. On an unexpected failure after an automatic valuation has begun, or
  when a host restart leaves a leased one in processing past its ten-minute
  lease, the request is asked once more and then settled as unavailable ("Ask
  once more, then end", operator, 11 December 2026): if the first ask already
  committed its paid answer to the fetch ledger, the retry records that stored
  answer on the card under the facts it was asked with and makes no second call
  when the vehicle registration still matches (even if the month or mileage
  changed in between); if the Case's registration changed since the first ask,
  that stored answer is not put on the card, nobody is asked again, and the
  request settles as unavailable so staff can ask for the corrected vehicle as
  today; otherwise an
  in-process unexpected failure waits the ten-minute claim duration before
  asking again so any live asking claim has lapsed, and a second failure or
  restart settles it as unavailable with no third ask. Any legacy processing
  row with no lease, and any automatic Experian history check that fails
  unexpectedly or expires in processing after ten minutes, settles directly as
  unavailable with no second ask. The ask again waits on the request as any wait
  does, is marked on it so it is made only once, and spends none of the ten
  checks for the Case's files. A vehicle it cannot value, or a provider that
  cannot answer, records no card. The provider's typed reason for not valuing
  (no data for the registration, a vehicle too old, a mileage too high or too
  low, or declined) is stored on the settled request with the work it was
  made for; any other outcome stores none.
- When the Glass's request settled empty, as not valued or unavailable, the
  Glass's card of the work it was made for says why, in both modes, as set
  out in [Notices on the card](#notices-on-the-card). The other sources' cards
  say nothing of their automatic requests.
- It never chooses its card as the basis. Any later valuation is Get
  valuation.
- A Case created while a switch is off never gets that source's request, and
  turning a switch off settles that source's requests still waiting.

### Where sources are connected

Production connects all four sources and Experian. The hosted test instance
connects Glass's, Brego and Cazana under its live guide valuation switch and
Experian (history and CAP) under its live Experian switch. Any other host
connects none, so every card shows the unavailable notice and the Vehicle
history panel says Experian is not connected. Each login is read from the
database on every call ([administration](administration.md)).

## Tools page

`/Tools` asks about a registration without opening a Case. Every staff role
uses it. Nothing it asks is recorded (no Case, work item, valuation card,
record of the ask or filed report) and nothing is carried into a Case, so
asking again asks again, and a paid source (Cazana, CAP) charges again.

- **Look up.** Look up DVLA & MOT runs those two services only. The Web holds
  their settings for this page and asks them in the request; a Case's creation
  and sweep lookups stay with the Worker, while its button asks in the request
  as well and records what it asked. It shows make, model, year, vehicle type, engine,
  fuel, colour, tax expiry, MOT expiry and the MOT mileage estimate. Spaces
  and punctuation in the registration are ignored. The lookup line, "No MOT
  history", "No recent MOT" and "MOT readings disagree" read as on a Case. The
  rest of the page is offered only when a service describes the vehicle. A
  lookup is the only act a page load performs: the Experian check and each
  valuation run only from their own button, one call per press. After a paid
  POST, its answer remains visible even if the refreshed lookup has no evidence.
- **Vehicle history.** Run Experian check shows the wording a Case would
  record. Under it, whether or not Experian is connected, is the Case
  calculator's previous total loss: a tick box, then −10 % or −20 %, with the
  amount taken off the chosen retail. Until staff set it, a check that finds a
  write-off ticks −20 % and one that finds none leaves it unticked.
- **Valuation.** Glass's, Brego, Cazana and CAP each have their own Get
  valuation. It asks at the Mileage box's figure (whole miles, filled from the
  MOT estimate when there is one) for the row's guide month, the current
  London month unless changed; CAP is valued only as of today. Glass's saves
  the vehicle to its stock list as it does for a Case. Super CAP is not
  connected and is not listed. Each row says whether its lookup is free
  (Glass's, Brego) or paid (Cazana, CAP).
- **Percentage calculator.** It works out a repair cost to aim at. An answer
  with a retail figure chooses its row as the basis, as a Case card is chosen,
  and staff may choose any row with a retail figure. The Engineer's Value is
  that retail after any previous total loss, worked out as on a Case. A typed
  Target % of value, 1 to 100 with no default, gives that share of the
  Engineer's Value, to the penny, as Repair cost inc VAT, and the same sum
  without VAT at the estimate VAT percentage as Repair cost ex VAT.

The sources a host connects are those in
[where sources are connected](#where-sources-are-connected).

## Number plate reading (VRM recognition)

Pegasus reads registrations from ordinary vehicle photographs inside its own
process, with vendored, hash-pinned plate detection and reading models. No
image leaves Pegasus and no external service is called.
[Image intake](image-intake.md) describes how Pegasus uses a read when
filing photographs.

**Outcomes.** Each read is one of: a suggestion with its candidates and
confidence; no readable result (no plate found, or a plate found but
unreadable, told apart only by a code-level diagnostic); a technical failure;
or the engine unavailable. An empty value is never shown as success.

**Recorded once.** Each outcome is stored against its one retained source
image (engine, version, model hashes, outcome, registration offered and
confidence), separately from confirmed Case data, with any later staff
decision. Re-evaluating the same image (a sibling arriving, a replay) reuses
the stored outcome, so an image is read at most once. Diagnostics never log
image content or raw candidate text.

**Rules for a read.**

- A read that is digits alone (a taxi licence plate, for example) is never a
  registration.
- The largest plate with a usable read speaks for each photograph. A plate
  without bounds has zero area. Confidence breaks an area tie.
- Apply the **0.80** bar to that read alone. Below it the read remains a
  suggestion unless a [WhatsApp burst](image-intake.md#whatsapp-bursts)
  has exactly one matching registration among the unarchived Cases linked
  to messages in its chat. In that burst the confirmed registration counts.
- A confident read contained in a longer confident read of the same receipt
  or group (`AK24` beside `AK24UYD`) is not a distinct registration.
- Automatic action needs exactly one distinct registration across every
  accepted read of the receipt or group.

**Matching a read to a confirmed registration.**

- An exact read matches.
- A read missing exactly one character matches; the confirmed registration
  completes it and is the identity recorded.
- A read one character longer than a standard seven-character registration,
  whose fifth character is a `1`, is retried without it (plate furniture is
  often read as an inserted `1`); a match this way assumes the confirmed
  registration is right.
- A substituted character never matches.
- When choosing a Case, exactly one exact match wins. Otherwise only
  a lone candidate may complete a near-miss read, and any other ambiguity
  matches nothing. A registration printed on a capture document matches only
  exactly.

**A suggestion decides nothing.** Until confirmed, a suggestion never
creates or identifies a Case, allocates a Case/PO, overwrites a confirmed
registration, selects an export or report image, satisfies a readiness gate
or changes Case workflow. An automated read may suggest a photograph shows
another vehicle, but only staff exclude it, by the Third party tag
([documents](documents.md)).
