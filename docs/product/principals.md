# Principals

A Principal is the organisation that instructs Collision Engineers and pays
for the work. This doc covers what a Principal is in Pegasus, the settings it
carries, how its e-mail is proved to be its own and read, intermediaries, and
the facts that apply to one Principal only (QDOS and the rest). Staff read it
to understand why a message did or did not become a Case; Administrators set
the Principal settings; engineers change the route and profile code.

## In short

- A Principal lives on its Principal contact. It must be active for any Case
  to be made for it.
- Which senders are a Principal's is released code: an exact domain or
  mailbox per Principal, never widened. A Principal with no route is normal.
- An intermediary is an active Claim Source linked to the Principal; its mail
  needs an instruction document of that Principal's to be accepted.
- A message's work type comes only from its instruction document's evidenced
  tells. Anything ambiguous fails closed for staff; there is no score.
- Changing a Principal setting never rewrites a Case already made; most
  settings are taken when a Case is created.

## A Principal and its contact

- Every Principal is a contact of type Principal. Its code is created with
  the contact and stays with it; contacts, links and editing are
  [contacts-and-access](contacts-and-access.md)'s, and the Contacts page is
  [administration](administration.md)'s.
- A Principal code is 1 to 20 ASCII letters and digits, stored in capitals.
  It is unique among every code ever held, a replaced one included, so a code
  is never reused. Replacing a code with a successor is
  [cases](cases.md)'s; the successor takes over every stored setting below
  and the Principal's inspection locations.
- The contact's Active tick is the Principal's. Every route that makes a Case
  (automatic e-mail, the Principal API, staff Create case, the Automation
  Actor) needs the Principal active and refuses without it.
- A Principal with no accepted mail route is a normal state: its instructions
  arrive by upload, Triage or the Principal API, or staff create its Cases by
  hand.
- The standing Private customer contact, code `PRIVATE`, is the Principal of
  one-off private work. Its Cases and references are [cases](cases.md)'s.
- A Principal never links to another Principal. Claim Sources and Repairers
  link to Principals ([contacts-and-access](contacts-and-access.md)).

## Principal settings

Each stored setting is edited on the Principal's contact by an
Administrator, is permanent history when changed, and passes to a successor
code. When a change takes effect is stated with each setting.

| Setting | Owner of what it does |
| --- | --- |
| Inspection mode and default inspection location | this doc |
| Default fee (£) | this doc |
| Notes on every Case | this doc |
| Fee note VAT number | this doc |
| Show bank details on fee note | this doc |
| Salvage matrix | [findings-and-settlement](findings-and-settlement.md#settlement) |
| Audit workflow | this doc |
| Accepted e-mail identities (shown read only; released code, not stored) | this doc, [Mail routes](#mail-routes) |
| Send from, report addressee and sending rules, report names, "Report carries vehicle images", Principal's own invoice | [reports-and-sending](reports-and-sending.md) |
| Principal API credential | [principal-api](principal-api.md) |

How a Principal's reports and Close case rejections go back (e-mail, the
Principal API or both) is set per Principal; [principal-api](principal-api.md)
owns the rule.

### Inspection mode

- Each Principal has one Inspection mode: Physical address (the default for a
  new Principal) or Image Based Assessment. QDOS is Image Based Assessment;
  Parkhouse (PHOUSE) is Physical address.
- It is set with Default fee in the contact's Cases section and saved by
  Save contact. A change applies to Cases made afterwards. An ordinary save
  keeps the current mode; there is no separate Image Based Assessment tick.
- A new Case of an Image Based Assessment Principal gets Inspect at "Image
  Based Assessment" with the Principal's provenance, even when the instruction
  named a place (that place stays a suggestion). Staff may change it on the
  Case. What Inspect at does after that is
  [vehicle-checks-and-valuations](vehicle-checks-and-valuations.md)'s.
- A new Case of a Physical address Principal starts with the report's
  Desktop Assessment tick off
  ([reports-and-sending](reports-and-sending.md#report-outcomes-and-content)).
- A mode change between a draft and its acceptance makes the acceptance a
  version conflict rather than a Case with the wrong mode.
- For Physical address only, the Principal may hold one default inspection
  location (label, address, postcode). A label or postcode needs an address;
  choosing Image Based Assessment clears it. The standing photo link's address
  list reads it ([photo-capture](photo-capture.md)).
- Staff-facing wording is always "Image Based Assessment", never "IBA".

### Default fee

- Every Principal has a default fee: more than £0, at most two decimal places.
  A new Principal starts at £150.00, before VAT. An existing Principal's save
  must carry one.
- A new Case starts with its Principal's default fee as its agreed fee
  ([findings-and-settlement](findings-and-settlement.md)); a change applies
  to Cases made afterwards.

### Notes on every Case

- A Principal (and a Claim Source) holds free text, at most 2,000 characters,
  stored once on the contact.
- It is read live: it shows read-only on every Case of that Principal,
  Triage Cases included, and nothing shows when it is empty. Where it shows is
  [case-workspace](case-workspace.md)'s.
- For the Principals in the Report Sending Quick Reference, the Report
  sending tab is the only statement of how a report goes: their notes hold no
  "Sending Report:" passage.

### Report addressee

- Report sending sets the Principal's report addressee to its name and
  address or typed lines. The report's FAO The Court tick starts on; the fee
  note's separate tick starts off. Typed lines can consist solely of
  `FAO The Court` and print as typed on the report, fee note and image pack.
- A generation freezes the addressee it was issued with. A Private customer
  Case uses its Claimant instead, with the Private customer Principal's FAO
  ticks.
- When the Principal's court-parts grid omits FAO The Court for the primary
  report of a Case with an Audit, the matching typed line is also omitted.
  PCH and FRZ have only that line, so their printed addressee is blank.

### Court parts on reports

- Report generation's **Court parts omitted** grid has four outcomes and
  three parts: **FAO The Court**, **Statement of truth page** and
  **Addendum fee paragraph**. Each
  box can be set independently. Every Principal starts with the three
  Total loss boxes selected. A successor keeps its predecessor's grid.
- The setting is read when a report is frozen. It applies to the primary
  report only when the Case has Audit work; the Audit report and a Case
  without Audit work follow the normal content switches.

### Fee note VAT number

- The VAT number this Principal's fee notes print after "VAT No: ", in both
  the fee note's company block and its footer. Any text of at most 20
  characters, printed exactly as typed; nothing checks it is a real VAT
  number.
- Empty means the standard number, 262 0937 10, which every Principal starts
  with. Each report generation freezes the number it was issued with.
- On the contact it is "Fee note VAT number" on the Report generation panel,
  saved by "Save report settings", with the hint "Empty: the standard
  number." and the standard number shown greyed in the empty box.

### Show bank details on fee note

- Whether this Principal's fee notes print Collision Engineers' bank details
  in their Payment Details grid: Account Name, Bank, Sort Code, Account
  Number, Payment Reference and Remittance Email. Off takes the whole grid
  off, Payment Reference and Remittance Email included; the totals and the
  terms stay (operator, 15 December 2026).
- On for every Principal, existing and new, which is what every fee note has
  printed. It passes to a successor code with the other settings, and each
  report generation freezes it: a fee note already generated keeps the grid
  it was issued with or without.
- On the contact it is "Show bank details on fee note", a tick box after
  "Fee note VAT number" on the Report generation panel, saved by "Save
  report settings".

### Audit workflow

- Original engineer report (every Principal's starting value) or Garage
  authorisation & invoice, saved with the report settings.
- A standalone Audit takes its Principal's workflow when it is created and
  keeps it; every other Case type works from the original engineer's report.
  What each workflow asks of the Case is [cases](cases.md)'s and
  [findings-and-settlement](findings-and-settlement.md)'s.
- ULA uses Garage authorisation & invoice with the ULA Invoice as its own
  invoice.

## Mail routes

A route proves, from the sender alone, which Principal an e-mail is from. It
is one fact; what kind of message it is and which Case it belongs to are
separate decisions made after it.

### Direct routes

The one list is
[`PrincipalMailRoutePolicy.AcceptedIdentities`](../../src/Pegasus.Core/Intake/PrincipalMailRoutePolicy.cs);
the Principal's contact shows its entries read-only, or, with none, "No
accepted e-mail route. Instructions arrive by upload, Triage or the Principal
API."

| Code | Accepted sender | Code | Accepted sender |
| --- | --- | --- | --- |
| ABRAHAMS | abrahamssolicitors.co.uk | PARKERS | parkers-solicitors.co.uk |
| ALISON | alison-law.co.uk | PCH | pch-ltd.com |
| ALL | ac-solicitors.co.uk | PHOUSE | parkhouseassist.com, parkhousebodyshop.com |
| ALS | autologistic.co.uk | PW | porterwoodlaw.co.uk |
| AMS | amssolicitors.co.uk | QCL | qc-law.co.uk |
| AX | ax-uk.com, accidentexchange.com | QDOS | qdosassist.co.uk, qdoslaw.co.uk, qdosassists.co.uk |
| BC | bakercoleman.co.uk | RC | reesclayton.co.uk |
| BLACK | blackstone-legal.co.uk | RJS | robertjameslaw.co.uk |
| CW | countrywidevehicles.com | RL | regentlaw.co.uk |
| DFD | dfd-solicitors.co.uk | SBL | smartbusinesslink.com |
| FW | fairwaylegal.co.uk | SS | savasandsavage.co.uk |
| KBS | knightsbridgesolicitors.co.uk | SWAN | swansolicitors.co.uk |
| KERR | kerrbrown.co.uk | TEN | tenlegal.co.uk |
| KMR | kmrlaw.co.uk | TP | taylorprice.co.uk |
| MATT | mattrowlandsolicitors.co.uk | ULA | united-legal.co.uk |
| MP | montrealprestige.co.uk | WIL | williamsinjurylaw.co.uk |
| NORTHONE | northonesolicitors.co.uk | WLS | woodlands-solicitors.com |
| OAK | oakwoodscotland.co.uk, oakwoodsolicitors.co.uk | YML | networkhduk@gmail.com (that mailbox only) |

- A domain matches only by exact, whole-domain equality, ignoring capitals.
  An identity containing `@` is one mailbox, never its domain. No suffix or
  subdomain widening, ever.
- The sender is the effective sender: the one transport sender, or for a
  Collision Engineers staff forward its proved external original sender
  ([intake](intake.md)). A forwarded thread with several outside senders
  routes when exactly one sender matches a direct Principal route; two matching
  senders, even on the same Principal, remain for staff to sort. A thread
  with several senders and any other sender matching an intermediary route
  remains for staff to sort. An intermediary-only match also remains for
  staff to sort. A malformed
  sender or an unproved forward also fails closed.
- An accepted sender on its own classifies and allocates nothing.
- Branding never makes a Principal: HD UK Network letters on the YML mailbox
  are YML's, with HD UK Network recorded as the document issuer.
- A new direct route needs genuine evidence of the sender and an agreeing
  supported instruction profile, never a guessed company domain. A Principal
  whose sender is not yet known gets no route until the operator supplies one.

### Intermediaries

- An intermediary is an active Claim Source with an e-mail, linked to an
  active Principal; it is an intermediary for each such Principal. The
  directory is read on every evaluation, so an edit applies from the next
  message and never re-decides a recorded one.
- On a shared mail domain (gmail.com, outlook.com and the other public
  providers in
  [`IntermediaryDomains`](../../src/Pegasus.Core/Intake/IntermediaryDomains.cs))
  only the Claim Source's full address matches; otherwise its exact domain
  does.
- Intermediary mail is accepted only when exactly one instruction profile is
  selected from its document and that profile is a Principal the sender is
  linked to. Where that document is the e-mail's one scan, the e-mail waits
  for OCR and is then decided. When OCR ends without reading the scan, or the
  scan is one OCR does not read, the e-mail is left for sorting with the
  route's reason. A Retry OCR that then reads the scan decides the e-mail,
  unless staff have settled or changed it since. An intermediary is never a
  direct identity.
- A sender that matches both a direct identity and an intermediary fails
  closed for staff.
- A Case made from intermediary mail takes that Claim Source, unless the
  instruction itself names an active one
  ([contacts-and-access](contacts-and-access.md#filled-when-a-case-is-made)).

### Senders tied to several Principals

- Mail from accidentspecialist.co.uk (ACSP), claimsspecialists.co.uk (CS) and
  sixwaysclaims.co.uk (SIX) has no route: the same sender brings RJS or FW
  work and, except Claim Specialists, its own, so whose work it is is decided
  from the instruction, by the mail classifier or staff. From the classifier,
  Accident Specialists' own Principal is accepted only when the e-mail's own
  text (not the history quoted beneath) asks for a "private report", and Claim
  Specialists' own Principal is never accepted from an e-mail, because its
  work does not arrive by e-mail.
- For a sender the Contacts directory ties to more than one Principal (its
  own, and those it is a Claim Source for), the classifier may name one of
  exactly those when the instruction says whose work it is; Core checks the
  choice is in that set, and otherwise the e-mail waits for staff. Core names
  the one active Principal contact the sender belongs to, unless the sender
  is also a Claim Source linked to another Principal
  ([intake](intake.md)). The classifier itself is
  [automation](automation.md)'s.

### Principals without a route

- FRZ (Fraz) is active with no route: staff create Fraz Cases by hand and its
  sending rules apply. `ontrack789@gmail.com` is its contact e-mail, which
  names FRZ for his mail.
- SWADE is an inactive Principal and also a Claim Source linked to FRZ;
  existing SWADE Cases keep SWADE as their Principal.
- CAN and HVL instruct andrew@, HALO and NORTHONE ben@ (NORTHONE also has a
  [direct route](#direct-routes)), and WATERMANS andrew@,
  engineers@ or desk@. Staff forward these instructions to engineers@, which
  stays an accepted practice. The report on a staff-forwarded instruction goes
  To its original sender, so none of them has a Send to rule.

## Reading an instruction

Each direct Principal has its own code-versioned extraction policy under
[`DirectPrincipals/`](../../src/Pegasus.Core/Intake/DirectPrincipals/). A
policy only proposes field values; the draft, its gates and Case creation are
[intake](intake.md)'s. The route kind, policy key and version are recorded at
the first evaluation and reused on every replay.

### Choosing a profile

- A profile is chosen from required signals within one physical current
  document, never assembled across attachments. Each profile also rejects a
  document that names another assessor's report (Connexus Vehicle Assessors,
  Exclusive Vehicle Assessors), so a separate report never disqualifies or
  impersonates an instruction.
- A proved forwarded original stays current; nested messages and quoted
  history do not.
- No profile, a conflicting one or two profiles fail closed. There is no
  score, priority or tie-break.
- Automatic extraction for any Principal but QDOS needs exactly one profile
  that agrees with the sender's route. QDOS's route-bound body and Triage
  shapes stay accepted when no competing profile matches.

### Work type

- QDOS has its own tells ([QDOS](#qdos)). Every other Principal's selected
  instruction must carry an explicit request to inspect or examine (including
  "arrange an inspection", "inspection request" and "urgent desktop
  inspection") or its own evidenced tell:

| Principal | Tell | Work |
| --- | --- | --- |
| DFD | Attached form titled "Engineer instruction request" (subject plays no part) | Inspection |
| FW | "New INSTRUCTIONS:" heading in the document | Inspection |
| BC | Letter saying "prepare a desktop report" (any case) | Inspection |
| CW | E-mail saying "arrange a physical inspection", "arrange a desktop inspection" or "prepare a desktop report" (any case) | Inspection |
| PHOUSE | Letter saying the engineers "will be doing a DESKTOP INSPECTION"; without it the letter waits for staff | Inspection |
| PARKERS | Letter instructing to prepare a Desktop Report ("we write to instruct you to prepare a Desktop Report…") (any case) | Inspection |
| PCH | "NEW INSTRUCTION (Connexus Audit Report)" beats the generic inspection footer of the same document | standalone Audit |
| PCH | Every other inspection request: an explicit request to inspect or examine, or "CREDIT REPAIR" with "Inspection Request". An Audit request beside "CREDIT REPAIR", or beside a separate document's inspection request, competes with it and nothing is chosen | Inspection + Audit |
| ULA | Every selected letter, by its signature alone; it has no original report | standalone Audit |
| BLACK | "Please accept this correspondence as formal instructions to inspect our clients vehicle…" | Inspection |
| OAK | "Please arrange an inspection of my client's vehicle as soon as possible" | Inspection |

- Every PCH inspection request is an Inspection + Audit Case. PCH's Connexus
  Audit Report request is a standalone Audit, whether or not the original
  report is attached.
- An automated route never creates a PCH e-mail as a plain Inspection
  (operator, 7 December 2026: "Automated routes only"). Automatic allocation
  and the Automation Actor's accept make it Inspection + Audit, even where the
  item is classified Inspection or the caller names Inspection, and so does
  every retry of an item one of them first attempted, however many retries
  have failed. A member of staff's own choice on Create case is respected, as
  are its retries. The [Principal API](principal-api.md) keeps the type PCH
  declares ("Keep PCH's declared type"). Existing Cases are never retyped.
- An automatic reply, a message that proves no work, and a RE: subject on a
  message carrying In-Reply-To or References are not new instructions. A RE:
  subject alone does not stop a letter that proves its work. Reply context
  itself is [mailbox](mailbox.md)'s.
- Missing ordinary fields never withhold an otherwise definitive Case's
  reference.

### What each profile reads

Only rules a Principal's own letters need are listed; the label grammar is
in each policy. Profiles that read accident circumstances (including QDOS and
PCH) extract them when supplied and record no missing-field finding when they
are absent.

- **Abrahams Solicitors (ABRAHAMS).** The attached letter headed "URGENT
  VEHICLE INSPECTION REQUIRED" gives the firm's reference, the client and
  sometimes the accident date, never a registration. It still gets a Case
  automatically, which stays Not ready naming Vehicle registration until
  staff enter one ([cases](cases.md)).
- **Alliance & Cooper Solicitors (ALL).** The e-mail body itself is the
  instruction: an "Our Ref:" line, then "Our client:", the client's home
  address and telephone, "Vehicle Registration:" and "Accident Date:" lines,
  ending at "We act on behalf". It asks the engineers to "examine" the
  vehicle, so it is an Inspection. The address and telephone are the
  claimant's; no inspection address is read.
- **Blackstone Legal (BLACK).** Either subject shape; "Our ref" is read after
  the signature as well as above the salutation; an undashed terminal
  registration of a dated shape is accepted.
- **Countrywide (CW).** The instruction is the e-mail's own body, known by
  its "Clients Name:", "Vehicle Reg:", "Make/Model:", "Area of impact /
  related damage:" and "Our reference number:" rows; no document is attached.
  "Vehicle location:" is the inspection address, and "N/A" or a blank row
  names none. "Clients Number:" is read only as a telephone number.
- **Davison Flynn Duke (DFD).** The form is read by its field names: the
  incident date is Text16 (Text7 on the earlier template); Additional
  information is Text15 alone; Text17 is the date instructed and only ends
  the field before it (the Case's Instruction date is the day it was received);
  "(Below is optional)" is a boundary, not a value. Its "Claim source" field
  names the Claim Source. Its "Vehicle location" is the inspection address;
  a location that is only a contact's name takes that contact's address
  ([contacts-and-access](contacts-and-access.md#an-inspection-address-from-a-named-contact)).
- **Fairway (FW).** The profile needs "New INSTRUCTIONS:" with the
  registration and make and model labels, not the firm's name in a footer.
  Its match keys keep the full reference, `-01` suffix included.
- **Matt Rowland Solicitors (MATT).** The attached Word letter. "The vehicle is
  located at" names the inspection address; where it says the client's home
  address, that is the letter's client address.
- **Montreal Prestige (MP).** The claim reference is the document's "Our Ref"
  even where the subject or file name disagree; staff correct a wrong one by
  hand. From "Vehicle Reg:" the registration is taken out and the vehicle
  description is MP's words either side of it joined with a comma ("Toyota
  Prius Plus, Private Hire"). The letter's "Report:" date is the Case's
  Report date, read at intake and tagged Extracted until staff change it.
- **Northone Solicitors (NORTHONE).** The instruction is the e-mail's own body,
  known by the firm's name with its "Our Client:", "Accident Date:" and "Client
  Reg:" rows. The reference stands only in the subject. The address it asks for
  the inspection at is the inspection address, without a telephone number line.
- **Oakwood (OAK).** Signature: "Oakwood" with "Client reg:" and "Client
  model:". Its "Introducer" names the Claim Source, and the Repairer when it
  is a garage held as one. The Introducer runs to the full stop that ends the
  sentence (one followed by whitespace or the end of the text); a full stop
  followed by another character ("M.a Bodyshop Ltd.") stays in the name.
- **Parkers Solicitors (PARKERS).** The attached letter of instruction is
  known by "Parkers Solicitors" with its "Our Car Reg" and "Accident Dated"
  labels, which print a space before the colon. The client follows "Re:",
  the model is "Our Model", and the claim reference is the "Our Ref" line
  printed below the signature. Its instructing sentence ("we write to
  instruct you to prepare a Desktop Report…") proves an Inspection. The
  location line is not read.
- **Parkhouse (PHOUSE).** Its own Principal, not an alias of PCH. The Word
  letter `Instructing_Repairer.docx`, addressed to the repairer and copied to
  Collision Engineers, is known by its "Instructing repairer:" heading, its
  "Our Ref:", "Our Client:", "Vehicle:" and "Accident Date:" rows and the
  Parkhouse Assist signature. It gives no inspection address. The instructing
  repairer's name fills the Case's Repairer when it is an active Repairer's;
  the Repairer "Parkhouse Bodyshop", linked to PHOUSE with the letter's
  address and postcode, exists for that.
- **Performance Car Hire (PCH).** The Word form with "Registration No:" and
  "Vehicle Make:". "Performance Car Hire" or "Lawshield" beside them names
  the template. Where the firm's name is only in the footer, which is read
  apart from the body, the body is known by its heading: "URGENT NEW
  INSTRUCTION (Connexus Audit Report)" or "URGENT NEW INSTRUCTION (Total
  Claims Solutions)" on any channel, or, on mail whose accepted sender route
  is PCH (direct or an active PCH intermediary), any standalone
  "URGENT NEW INSTRUCTION (…)" heading line with non-empty company text inside
  the brackets and neither assessor exclusion (no template variant inferred).
  Each heading counts only on a line of its own. A body with neither a firm
  name nor a matching heading matches no profile. On the Total Claims form,
  a blank Insurer Claim No stays blank when Excess waived follows it.
- **Porter Wood Law (PW).** The attached letter, Word or PDF, is known by the
  firm's name with its "Our Client:", "Vehicle Details" and "Reg. No" rows. Its
  rows are read with or without their colon. It gives no inspection address.
- **Rees Clayton Solicitors (RC).** The Word letter headed "URGENT VEHICLE
  INSPECTION REQUIRED", known by the firm's name in it with "Our Client:",
  gives the reference ("Our Ref:") above the address block, the client and
  the accident date, never a registration. "Your Ref:" is never read. It
  asks to "arrange an inspection", so it is an Inspection, and the Case
  stays Not ready naming Vehicle registration until staff enter one
  ([cases](cases.md)).
- **Regent Law (RL).** The attached letter headed "URGENT VEHICLE INSPECTION
  REQUIRED" that prints the firm's name. The address the client is available
  at is the claimant's address; the profile reads no inspection address. A
  letter about a bicycle prints no registration, so its Case stays Not ready
  naming Vehicle registration.
- **Robert James Solicitors (RJS).** The address the client "is available
  at" is the inspection address, unless the letter names an inspection or
  vehicle location itself. A "Re:" subject on a fresh instruction means
  "regarding". Its instructions never name the claim source.
- **Savas & Savage (SS).** Two Word templates, both known by the firm's
  domain in the document plus their own labels. The "Initial Instructions"
  letter prints its file reference alone on its first line, then "Our
  Client", "Accident on", the client's address, make, model and "Vehicle
  Registration"; it says "inspect" and so is an Inspection. The "Inspection
  Request Sheet" is a table read cell by cell ("File Ref No.", "Client or
  Third Party", "Registration No.", "Accident Date", make and model); it
  names no work, so the e-mail waits for staff.
- **Smart Business Link (SBL).** Its "Introducer" names the Claim Source.
- **Taylor Price Solicitors (TP).** The Word letter "To Engineer with
  instructions", known by "Taylor Price Solicitors" with its "Our Client:",
  "Client VRN:" and "Date of Accident:" lines. The claim reference is the
  whole "Our Reference:" line (file number, initials and fee earner); the
  "Your Reference:" line is never read. Its subjects start "Re:" on fresh
  instructions, which does not stop them. The vehicle make is read; the
  vehicle location, contact and circumstances are not.
- **United Legal Assistance (ULA).** The Word letter attached to mail from
  its route, known by its domain in the contact block and its "Our
  Reference:", "Our Client", "Vehicle:" and "Accident:" rows, whoever it is
  addressed to. It gives the claim reference, client, registration and
  vehicle, accident date, VAT status, circumstances and the repairer ULA
  instructed. Its reference is the standard `a.ULA26001` shape. Pegasus has
  no functionality around ULA's Funding Matrix.
- **Williams and Co (WIL).** The attached letter headed "URGENT VEHICLE
  INSPECTION REQUIRED" that prints "Williams & Co". Its "Vehicle:" row is the
  make and registration, or the registration alone. It gives no inspection
  address.
- **Woodlands Solicitors (WLS).** The attached PDF letter, known by "Woodlands
  Solicitors" with its "Our Client:", "Vehicle Registration:" and "Date of
  Accident:" lines. The reference is the "Our Ref:" printed above the client
  block, never one below it; the client's address is read from "Client
  Address:". The letter asks for a desktop inspection ("arrange an
  inspection") and gives no inspection address.

### Mileage: where it is and how it is identified

The counts are from the production and test-instance Cases surveyed and are
evidence, not rules. Which figures count as a reading is
[vehicle checks](vehicle-checks-and-valuations.md)'s.

| Principal | Where the documents print it | What is read |
| --- | --- | --- |
| ABRAHAMS | Not found in 6 Cases. | No mileage field. |
| ALS | Not found in 6 Cases. | No mileage field. |
| AMS | Not found in 7 Cases. | No mileage field. |
| AX | Never in the instruction (0 of 87 Cases with text). | No mileage field. |
| BC | Never in the instruction (0 of 27). | No mileage field. |
| BLACK | Never in the instruction (0 of 35). | Instruction "Mileage:". |
| DFD | Never in the instruction (0 of 27). | Instruction "Mileage" line or form field. |
| FW | Never in the instruction (0 of 53). | Instruction "Insured mileage", "Milage" or "Mileage", with its printed unit; a figure immediately followed by "estimated", "extrapolated", "researched" or "Not Viewed" is kept with the words that follow it up to the end of the line or the next column and fills nothing ([vehicle checks](vehicle-checks-and-valuations.md)). |
| KBS | Never in the instruction (0 of 43). | Instruction "Mileage:". |
| KERR | No reading in 5 Cases; one text asks the garage to obtain it, which is not a reading. | No mileage field. |
| KMR | Not found in 3 Cases. | No mileage field. |
| MP | Never in the instruction (0 of 25). | Instruction "Mileage:". |
| OAK | Never in the instruction (0 of 51). Two Cases carry a report figure: our own report's "Odometer N" with "calculated from online MOT data", and a consistency report's "Mileage N"; one Laird report prints "Odometer N Miles Provided by the repairing garage". | Instruction "Mileage:" (never populated in those Cases). A standalone Audit reads its recognised original report's figure where it is a reading. Our own report is not recognised and gives none. |
| PARKERS | Not found in the 2 Cases with text. | No mileage field. |
| PCH | Instruction form "Mileage:" (9 of 248 Cases). Recognised engineer reports: Connexus and Exclusive "Speedo: N Miles", also "Speedo N miles" without the colon in Exclusive label rows; Audaglass GtEstimate reports "Miles N" (6 Cases). Our own reports "Odometer N" (5 Cases), and "VIN Mileage Colour" in Authority Notes. | The form row; a recognised report's figure where it is a reading. Our own reports are not recognised and are not read. The Authority Note matches no report signature and is not read. |
| PHOUSE | Not found in 3 Cases. | No mileage field. |
| PRIVATE | No document text to read (5 Cases). | No profile reading established. |
| QCL | Never in the instruction (0 of 48). | Instruction "Mileage", with its printed unit; a figure immediately followed by "estimated", "extrapolated", "researched" or "Not Viewed" is kept with the words that follow it up to the end of the line or the next column and fills nothing ([vehicle checks](vehicle-checks-and-valuations.md)). |
| QDOS | Never in the instruction letter (0 of 527 letter Cases). Companion engineer and bodyshop reports: "Speedo: N Miles", "Odometer N Miles Viewed", "Odometer N Miles Provided by", "Odometer N", "Odometer: N miles", "Mileage : N Miles", "Current Mileage N" (after the claimant form's other column's "Yes" or "No"), "Actual Mileage: N". Not readings: a blank, a zero, any other words after the figure ("Extrapolated", "ESTIMATED", "Based On MOT"), an MOT-estimate sentence, "Average Mileage Of", the valuation text's assumed figure, and our own report (1 Case). | Those report rows where they are a reading, from every document sent with the instruction except our own report; a standalone Audit also reads its recognised original report. |
| RJS | Never in the instruction (0 of 38). | Instruction "Mileage". |
| SBL | Never in the instruction (0 of 33). | Instruction "Mileage". |
| SWADE | No document text to read (1 Case). | No profile reading established. |
| TEN | Not found in 8 Cases. | No mileage field. |
| TEST | No document text to read (1 Case). | No profile reading established. |
| TP | Not found in 2 Cases. | No mileage field. |
| ULA | Never in the instruction (0 of 21 Cases with text). The repairer's Audatex estimate: "Odometer: N miles"; "Not Known" and "0 miles" are not readings. | The filed-estimate reading of "Odometer:". |
| WLS | Not found in 1 Case. | No mileage field. |
| YML | Never in the instruction (0 of 13). | The letter body's "Mileage:" line. |

### Matching to an existing Case

The match keys are Principal-specific; the shared eliminator, association
and No Case Found are [intake](intake.md)'s.

- Every Principal but QDOS keys on the profile's typed, role-labelled fields
  and keeps its full reference.
- A field with conflicting values withdraws its key. Reads and the Case index
  share one normalisation.

## QDOS

QDOS (Qdos Assist and Qdos Law) is routed by its three domains and read by its
own grammar in
[`QdosInstructionExtractionPolicy`](../../src/Pegasus.Core/Intake/DirectPrincipals/Qdos/QdosInstructionExtractionPolicy.cs)
and tells in
[`PrincipalMailClassificationPolicy`](../../src/Pegasus.Core/Intake/Classification/PrincipalMailClassificationPolicy.cs).
[principal-profiles/qdos.md](../principal-profiles/qdos.md) is evidence only.

### Tells

Each tell is generated text matched with its exact casing; a person writing
the same words is not the tell. Nested messages are excluded.

| Tell | Where | Result |
| --- | --- | --- |
| "Triage Only Request" | the current body | Triage request |
| Subject opening "Engineer Triage" past any forward or reply prefix | subject | Triage request |
| Attached letter with "Triage Only Request", "Our Ref", "Our Client", "Registration", the line asking for an initial assessment of whether the vehicle is roadworthy and repairable, and "official inspection instruction will follow" | attachment | Triage request |
| "AUDIT REPORT NOTIFICATION" | attached document | New instruction, standalone Audit |
| "ENGINEER NOTIFICATION", with or without "REPORT + AUDIT REPORT" | attached document | New instruction, Inspection and Audit |
| "The client has confirmed that they do not agree with the figure for the pre-accident value of their vehicle." | current body only | opens a Query (Client Query, PAV); not a mail category |

- Every QDOS "ENGINEER NOTIFICATION" instruction is an Inspection and Audit Case.
- An automated route never creates a QDOS e-mail as a plain Inspection. Automatic allocation and the Automation Actor's accept make it Inspection and Audit, including retries of an item they first attempted. A member of staff's own choice and its retries stand; the Principal API keeps its declared type. Existing Cases are never retyped.
- A mail carrying both a plain and a combined engineer letter remains Unclassified.
- The body, subject and first attached Triage rendering are one Triage
  candidate; a further distinct Triage letter is a second candidate.
- More than one candidate is Unclassified with the candidates named, never a
  chosen winner; none is Unclassified. An "Automatic reply:" subject is never
  classified, whatever else it carries.
- Garage allocation, repairs authorised, report chase and automatic replies
  are plain correspondence, not categories.
- The classification decision is itself the Triage-match evidence, stamped
  with its policy key and version; there is no separate Triage matcher. What
  a Triage request then does is [intake](intake.md)'s.
- The Triage subject template's registration is read from its "Vehicle
  Registration" label, which it states nowhere else.

### Audit assessment from mail

For a QDOS Audit notification, and a PCH Connexus Audit Report request, the
assessment is read from the one other attachment that is the original report:
exactly one unnegated "repairable" or "total loss". When that report prints
both, the third-party report extraction's printed outcome decides. With no
single outcome no assessment is recorded from the mail. The assessment is a
Case fact separate from the `a.` reference. An Authority Note is not the
original report and its terms do not state the Audit's report outcome.

### Match keys

Extracted only from labelled fields with a required separator, never from free
text:

- the claim reference, as its durable `NNNNN/N` tail for qdosassist
  references (full or bare), and its own letters grammar for qdoslaw ones;
- the client vehicle's registration, compacted to letters and digits; labels
  starting "TP" are never read;
- the claimant as title-stripped surname plus first initial.

The incident date never matches; two different incident dates mean it is not
the same Case.

### Field extraction

- Letter labels include "Our Ref:", "Our Client:", "Our Client's Vehicle:" or
  "Claimant's Vehicle:", "Registration:", "Date of Accident:" or "Accident
  Date:" and the mileage labels. Typographic apostrophes count as `'`.
- Rows prefixed "TP" (third party) never feed the claimant's fields.
- The instruction's documents and those sent with it, whatever their names,
  contribute a "Vehicle:" line as the client vehicle and, where it is a
  [reading](vehicle-checks-and-valuations.md), a mileage from a "Speedo:"
  column or an "Odometer", "Mileage:", "Current Mileage" or "Actual Mileage:"
  line; the instruction letter always outranks them. Our own report among
  them contributes no mileage. Where the mileage comes from a document other
  than the one that gave the Case its registration, and that document prints
  one registration, the mileage carries that registration; a mileage carrying
  another registration than the Case's never fills ([mileage ladder](vehicle-checks-and-valuations.md#what-fills-the-case-mileage)).
- Accident circumstances are the paragraph after the letter's consistency
  prompt, up to the next block; Audit letters carry none, and no missing-field
  finding is recorded when they are absent.
- Subject facts rank below every document: "Our Ref", "RTA on DD_MM_YYYY" or
  "PL on DD_MM_YYYY", the client name, the vehicle and the "Vehicle
  Registration" label in any of its recorded spacings, validated as a UK
  registration. A "Vehicle:" value shaped like a registration is the
  registration; anything else is the description.
- Claimant contact is Mobile, then Home.
- With no inspection date in the letter, the draft takes the London date the
  instruction was received, which sets Due by. The Case's Inspection date is
  [Cases](cases.md#inspection-date)'s for every Principal.
- The letter's own date rows only end the value before them; they never
  become a field.

## Per-Principal sending and contact facts

How sending rules work is [reports-and-sending](reports-and-sending.md)'s;
each Principal's rules are data on its contact. Pegasus's sending rules are
the operative report-sending SOP; the supplied SOP files are evidence. These
facts are fixed for particular Principals:

- **AX.** Send to engineersreports@ax-uk.com and
  engineersinspections@ax-uk.com. If the Repairer is Easdons Bodyshop, or the
  Claim Source is Guardian Accident Claims or James Claims, Paul Mandy is taken
  off the Cc.
- **OAK, ALS and AX.** Paul Mandy (p.mandy@oakwoodscotland.co.uk) is copied on
  every report; a Box note not to copy him on a job is a per-Case exception.
- **OAK.** The placeholder Claim Source "Paul Mandy / instructed garages" is
  inactive. Each Introducer OAK instructions have named is a Claim Source
  linked to OAK, spelt as Oakwood spells it.
- **PCH.** The contact is "PCH / Connexus". Its repairable rule reads the
  Repairer iRevolution Repair Network, a Repairer linked to PCH: it copies
  repairs@irevolutionrepairnetwork.co.uk, holds the send until the estimate
  has been checked against the Connexus Repair Rate Card ("Check the
  report's estimate against the Connexus Repair Rate Card.") and adds the
  Case task to authorise the garage. Its second rule withholds
  repairs@irevolutionrepairnetwork.co.uk from Cc whenever the report
  reference starts with prefix `a` or `ap` (covering both a standalone
  Audit's `a.` primary report and its `ap.` second Audit report, as well as
  an Inspection + Audit Case's `a.` Audit report) or a previous report has
  been sent for another PCH Case of the same registration.
- **QCL.** Notes on every Case carry the Quick Reference's Hackney note word
  for word (73% when Hackney is not involved; Hackney must say on every job
  whether the vehicle is in hire and where it is; 74% in hire, 79% not, noted
  as a contract repair). A rule holds a job whose Claim Source is Hackney
  Solutions until staff have confirmed whether the vehicle is in hire; the
  hold does not read the Case's In hire fact, and no threshold is applied
  from it.
- **QDOS.** Right Choice Insurance Brokers, a Claim Source linked to QDOS,
  produces no Audit report on a Total loss. Hastings, read from QDOS
  instructions into the read-only Third party insurer, produces no Audit
  report on any Inspection + Audit Case ([cases](cases.md#create-audit)).
- **RJS.** Two Cc rules: "Claim Source is Claim Specialists", which copies
  accounts@claimsspecialists.co.uk, and "Claim Source is Accident
  Specialists", where that Claim Source exists; "Luton" is not a condition. Staff set
  an RJS Case's Claim Source once they know it; while it is unset no source Cc
  applies. Easy Claim is a Claim Source linked to RJS that RJS's reports do not
  copy.
- **SBL.** SBL@connexus.co.uk is in its Never cc, so it is removed even when
  the instruction copied it.
- **YML.** When the Case's Claim Source is Swinton, sending adds the task to
  send Swinton a copy of the report on WhatsApp.
- **AA.** The code is AA Motor Claims only; AA Taxis Ltd's work goes under
  PRIVATE. AA has no Cc rule.
- **KBS.** The Quick Reference's Harry's Auto Replacement Cc rule is not
  followed; there is no such rule. Rapidlongton@gmail.com is copied when the
  Claim Source is Rapid Claims Bureau, a Claim Source linked to KBS with no
  e-mail, so its mail is not routed as an intermediary's. Rapid Rental
  Solutions is linked to BC.
- **PARKERS.** No Cc rule for Six Ways or Onecall.
- **ALS and AX.** A total loss is held until staff have confirmed with Paul
  Mandy whether it moves to Oakwood (hire only).
- **FRZ.** The after-send task is to WhatsApp On Track to say the report has
  been sent. On Track is also a Claim Source with no e-mail, linked to AMS
  and GG, each of which copies ontrack789@gmail.com when it is the Claim
  Source.
- **CHAUS, MCADE and MIDAS.** Each holds every report until Midas has been
  asked on WhatsApp to check it, and attaches the separate fee note as well
  as the fee note in the report. CHAUS and MCADE are Principals of their own,
  separate from MIDAS.

## What Pegasus does not do

- No rule engine, rule table, admin editor or parallel matcher for routes or
  profiles. Route rules must not overlap for their intended input; an overlap
  fails closed with its evidence and is a defect to fix, never a tie-break
  staff are asked to settle.
- No per-Principal report route and no integration with an external
  engineering system.
- No numeric confidence score, threshold or display anywhere in routing,
  classification or matching.
