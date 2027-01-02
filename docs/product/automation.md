# Automation

Automation is how programs work in Pegasus. One MCP server, the Automation
MCP, serves two kinds of caller: the Automation Actor, which programs with no
person behind them (the mail classifier agent, scripted callers) act as, and a
member of staff, who acts as themselves through a connector they approved (such
as claude.ai) or signed in from Pegasus Desktop. Staff hand work to outside agents through **Send to AI**, which
puts a job on the AI job list. Any enabled member of staff consents to
connectors; Administrators stop the Automation client and switch Send to AI
on and off.

## In short

- Every tool calls the same Core command a member of staff would, with the
  same lease, version, operation-key and history guards. Automation adds no
  business rules of its own.
- The Automation Actor does any casework a member of staff can, sending
  included, except putting an estimate in use and Glass's sessions. It has no
  management authority.
- A connector acts as the member of staff who approved it, with their own
  role, under their own name, and what it does is marked **Connector**. It
  runs Glass's sessions under that person's own Glass's login and helps in an
  open one ([Glass's sessions](#glasss-sessions)).
- A member of staff signed in from Pegasus Desktop acts as themselves, with
  their own role, under their own name. What an assistant files, through a
  connector or from Pegasus Desktop, stays marked AI.
- Pegasus never runs AI work and never applies an AI result on its own.
- Stopping the Automation client refuses every call from the Automation Actor
  and from a connector at once, and releases every lease Automation holds.

## The Automation Actor

- One named, vendor-neutral actor, shown as **Pegasus Automation Actor**,
  with its own authentication, identity and permanent history. It never
  impersonates staff.
- It holds the casework right only: no Administrator, configuration,
  credential, cloud, release or deletion authority. No tool reaches a
  `Manage*` right.
- The Automation client registration issues tokens by client credentials for
  scripted callers. The same registration issues a connector's tokens, which
  name a person and are not the Automation Actor's ([Connectors](#connectors)).
  The WhatsApp classifier has its own client credentials. Its server-side tool
  boundary permits only Case search and get, WhatsApp chat get, message list and
  window, media download, classifier run recording, and WhatsApp link and mark.
  Its link and mark require `eligibleOnly` and `expectedVersions`. The same
  Automation stop control stops this client. Its client id and secret are
  configured as `AutomationMcp:WhatsAppClassifierClientId` and
  `AutomationMcp:WhatsAppClassifierClientSecret`. The production timer reads
  `WA_CLASSIFIER_CLIENT_ID` and `WA_CLASSIFIER_CLIENT_SECRET`. The separate
  test CLI reads `PEGASUS_CLIENT_ID` and `PEGASUS_CLIENT_SECRET`.
- Its calls are recorded in the Action logs area **Automation**; a lease
  it held is named in a take-over's history as AI.

## Connectors

An outside connector uses the authorization code with PKCE and refresh tokens,
offered only where exact redirect URIs are configured. It acts as the member of
staff who approved it, as Pegasus Desktop does
([Acting as the member of staff](#acting-as-the-member-of-staff)), with these
differences:

- **Marked Connector.** Each entry it makes in a Case's Notes and History, and
  in a Triage Case's history, shows the **Connector** tag beside the person's
  name. Its calls are recorded under the person in the Action logs area
  **Connector**.
- **The scopes ticked at consent** are all it may use.
- **One edit lease** carries several of its writes
  ([Calling conventions](#calling-conventions)).
- **Glass's.** It runs Glass's sessions under the person's own Glass's login
  and helps in an open one.
- **AI jobs.** With the AI jobs scope it takes, progresses, completes, fails and
  releases jobs as an Automation client, held under its grant and recorded under
  the person.
- **Market research.** Submitting market research is Pegasus Desktop's alone;
  a connector completes the market research job instead.
- **Stop.** Stopping the Automation client refuses it.
- A grant that names no person issues no token (`invalid_grant`) and reaches no
  tool: the person approves the connector again.

## The server, scopes and consent

- One MCP server, `pegasus-automation`, at `/mcp`, on in every deployed
  estate. It takes POST only; GET and DELETE answer 405. A staff cookie is
  never accepted there or on the content routes.
- A token needs the Automation audience and at least one scope. The
  server's metadata lists all nine scopes, so a connector asks for all of
  them and the person consenting decides which its grant holds.
- `tools/list` holds only the tools the token's scopes allow. The list is
  disclosure, not the gate: every call is checked again, and a missing scope
  is refused and recorded as `automation_scope_denied`.
- The ingress (token, revocation, `/mcp`, content routes) allows 120
  requests a minute per calling address. A request over that is refused with
  429 and `Retry-After: 60` before it reaches a tool, so sending it again
  repeats nothing.
- The server's instructions restate the cross-tool rules below and make
  none.

| Scope | Label | What the consent page says it grants |
| --- | --- | --- |
| `automation.cases` | Cases | "Search and read Cases; update Case details and notes; hold, release, assign, close and reopen Cases; open and work queries; dismiss Work Centre records; issue, extend and cancel photo links; take and renew edit leases." |
| `automation.intake` | Received files | "List the queue and submit sources; create Cases and accept received items; work Unidentified, Triage and Vehicle images records and upload groups, and register images." |
| `automation.documents` | Documents | "Add, download, tag, retype and remove Case documents; generate the report, Repair Spec and images; record report approval; write report wording and prepare report images." |
| `automation.assessment` | Assessment | "Read and update assessment values, valuations and estimates under an edit lease." |
| `automation.mail` | Mail | "List, read and search retained mail and the approved mailboxes; correct a message's classification; link, unlink, dismiss and restore messages; open a query on a message." |
| `automation.jobs` | AI jobs | "List, create, take, progress, complete, fail, release, cancel and confirm AI jobs." |
| `automation.send` | Sending | "Send a generated report to the Principal; send e-mail: chaser, reply, forward and the Triage reply; send a photo link by e-mail or text." |
| `automation.glass` | Glass's | "Start, build, save and close Glass's estimates under your Glass's login; a saved estimate lands as a Draft repair spec." |
| `automation.whatsapp` | WhatsApp | "Read the WhatsApp chats and messages Pegasus keeps and download their files; link messages to Cases, file their files on a Case, record a chase and open a query from a message; mark chatter that needs no Case. It cannot send a WhatsApp message." |

The edit lease tools take the scope of the record they hold: Cases for a
Case, Received files for a Triage Case or a Vehicle images record. The
rundown tools take the scope their source is read under: Mail for a mailbox,
WhatsApp for WhatsApp ([Rundowns](#rundowns)). The
client's one identifier fact reads "Client identifier".

**Consent.** For the Automation client, `/authorize` is a consent page any
enabled member of staff of any role may answer, for every scope. An account
with no staff role is refused. The page says "The connector will act in Pegasus
as you within the scopes ticked below. Everything it does is recorded under
your name and marked Connector." and names the account under "Acts as".

1. An unregistered redirect URI, a missing PKCE challenge or a stopped
   client is refused before consent.
2. Each requested scope has its sentence and a tick box, ticked by default.
   The grant holds the scopes left ticked; approving with none ticked is the
   refusal the Refuse button records.
3. Either answer is permanent history, with the scopes granted.

**Tokens.** Access tokens last 10 minutes. A connector's refresh token
lasts 14 days from consent and does not slide, so a connector re-consents
at least fortnightly. Every refresh and every call re-reads the account that
approved it, as a Pegasus Desktop call does, so a disable, password reset, role
change or Administrator's sign-out ends the connector at the next call. A
refused call is recorded as `automation_connector_access_denied` under the
person. A restart or a new replica
keeps valid tokens valid, and an expired or wrong-audience token fails before
any tool runs.

## Stopping automation

The Stop / Start automation control on Administration › Automation & AI is
the Automation client's kill switch and the emergency control.

- A stopped client is refused before any tool or content route runs, with
  one security event, `automation_client_disabled`, on `/mcp`, the content
  routes and `/connect/token`. A token request Pegasus cannot attribute to a
  client is recorded as `automation_token_rejected`.
- Stop refuses every connector and leaves alone the leases its person holds,
  which are theirs.
- Stop releases every Case lease and Triage, Vehicle images or Unidentified
  scope Automation holds. Stop's own history entry records what it released; no
  record gains history of its own. Switch, release and history commit
  together or not at all.
- A send in flight when the client stops fails as
  `staff_send_authorization_lost`: the kill switch is the Automation
  Actor's and a connector's current-sender check, read wherever a staff send
  re-reads the staff account.
- Nothing revokes an issued token early; tokens lapse at their own expiry.
- Stop does not end a Pegasus Desktop sign-in.

## Pegasus Desktop

Pegasus Desktop is a Windows application in which staff do market research
and other Case work.

**Sign-in.**

- It is its own OAuth client, `pegasus-desktop`: public, native, with no
  secret and no client-credentials grant, using authorization code with
  PKCE and refresh tokens in the system browser, so it never sees the
  password and never holds a token that names no person.
- It exists only where `AutomationMcp:DesktopRedirectUris` lists loopback
  `http` addresses (an entry without a port admits any port). Production
  lists none and so offers no sign-in. Pegasus Desktop has no row on the
  Integrations page. A Desktop token presented where the sign-in is not
  offered is refused.
- Any enabled member of staff of any role may sign in. After signing in to
  Pegasus in the browser they see a page titled "Sign in to Pegasus
  Desktop", with "Pegasus Desktop will act in Pegasus as you. Everything it
  does is recorded under your name.", the account under "Signed in as", and
  the buttons "Sign in" and "Refuse". The
  token holds all nine scopes.
- Both answers are history under the person's name in the area **Pegasus
  Desktop**: "Signed in from Pegasus Desktop" and "Refused sign-in from
  Pegasus Desktop".
- A sign-in lasts 8 hours and is not extended by use; access tokens last
  10 minutes and never outlive it. The application's sign-out revokes its
  refresh token at `/connect/revoke`, which the Automation client may not
  call.
- Every renewal and every call re-reads the account as the staff cookie
  does: enabled, not waiting on a password change, exactly one staff role,
  and the security stamp it had at sign-in. A disable, password reset, role
  change or Administrator's sign-out ends the sign-in at the next call. A
  refused call is recorded as `desktop_access_denied` under the person, a
  refused token request as `desktop_token_rejected`; neither counts as
  Automation activity.

### Acting as the member of staff

- The call is made as the person, with the role the account holds now. They
  may do through the connector whatever that role allows in Pegasus,
  sending included; every role does casework and no tool reaches an
  Administrator's right. A refusal for their role reads "Your account is not
  allowed to do this."; the Automation Actor keeps its own sentence.
- **Under their name.** Calls are recorded in the area **Pegasus Desktop**.
  History, notes, sends, report approvals, photo links, settled inspection
  addresses, staged uploads and submitted sources name the person.
- **Marked AI.** A document they add keeps the Automation source, its AI
  tag and the `automation:` prefix of its source identity. A typed estimate
  is an AI draft, and an estimate made this way, typed or imported, stays a
  Draft until a member of staff uses it in Pegasus. A submitted source
  arrives on the automation channel.
- **One actor, no mark.** A field that holds one actor and nothing else (a
  note, an assessment value's or valuation card's recorder, an inspection
  address's settler) names the person with no AI mark; such an assessment
  value reads as a staff value.
- They are refused Take, Progress, Complete, Fail and Release on the AI job
  list and the market research job completion, which are for automated
  agents; they may create, cancel and confirm jobs. Only they may submit
  market research ([below](#market-research-from-pegasus-desktop)), and only
  the Automation Actor records a classifier run.
- Their edit leases follow the staff rules
  ([case-workspace](case-workspace.md)). `pegasus_session_get` answers who
  a connection acts as and which scopes it holds.
- Pegasus Desktop puts each change on a card naming the person, who
  confirms it first; that is the application's rule. So it can tell a change
  from a read, every tool that only reads is marked read-only and no other
  tool is. The application may send Case details it reads to its AI
  providers; that is its behaviour, not Pegasus's.

## Casework parity

- Within casework the Automation Actor may do anything a member of staff
  with the casework right can, through the same Core command, with two
  exceptions: it never puts an estimate in use (**Use repair spec**) and it
  runs no Glass's session, because it has no Glass's login. It marks urgent,
  raises, acknowledges and cancels alerts and pins notes
  (`pegasus_case_activity_action`, and `pin` on `pegasus_case_note_add`) like a
  member of staff (operator, 21 December 2026: "Allow the Automation Actor").
  A member of staff through a connector is held to the first exception too. Their connector runs
  Glass's sessions under their own stored login, which the server signs in with
  and no tool exposes; it acts in a member of staff's open Glass's window
  session, never saves or closes it and never reads that member of staff's
  login. Glass's has its own scope, so a grant can hold casework without acting
  in Glass's. Get valuation uses Pegasus's own valuation account and is not a
  session.
- `pegasus_work_centre_list` reads the New cases, System Actions, AI Actions
  and Needs attention tabs for a staff
  connector, using the page's ordering, columns, record ids and paging.
  It does not mark the person's New cases visit. The service Automation Actor
  does not have the staff application's access right and is refused.
- Every staff casework act has a tool, for a connector and for the Automation
  Actor alike unless this document says otherwise. A tool takes what the staff page
  takes, passes the resolved actor (never actor data from the caller) and
  returns Core's refusal when Core refuses.
- `pegasus_case_get` returns the current saved Case-detail values accepted by
  `pegasus_case_update_details` in its `details` object, including vehicle
  year, mileage, inspection dates, and the Case-local contact and note values.
  It reads the Instruction date (`receivedDate`) and In hire the same way, and, to the holder of
  the Case's edit lease only, `mileageSources`: the figures kept for the car, as
  the Case page's Mileage source list offers them, each with the identifier
  `pegasus_case_update_details` `mileageSourceId` takes. That tool also sets the
  Instruction date (which a Case always keeps, and which the earlier report's work
  only reads once the Case has its Audit) and In hire (Yes or No; empty is Not
  told), and clears the mileage with `clearMileage` (a call also naming
  `vehicleMileage` is refused). A picked figure keeps its source unless
  `clearMileage` is set or a `vehicleMileage` sent with it differs from it in
  figure or unit. The line the mileage already stands on picks nothing: its
  identifier alone changes nothing, while a figure or unit sent with it is a
  change of the caller's own. An identifier from an earlier read of that line's
  document, with the same figure and unit, counts as that line; any other line
  that can no longer be picked is refused as a changed Case
  ([case-workspace](case-workspace.md#case-details)).
  Changing or emptying a registration the Case already holds is refused unless
  the call sends `clearVehicleData`, which accepts that the vehicle details,
  valuations and Experian check are cleared, as the Case page's question does
  ([vehicle-checks-and-valuations](vehicle-checks-and-valuations.md#registration-changes));
  the make, model and year the same call sends are recorded as the new
  registration's, after the clearing, and the ones it does not send are cleared
  with the rest. A Case's first registration needs no flag.
  Recent history carries the changed Case-data summary; it does not list every
  separately stored workflow value, such as the Sign-off Engineer pick.
- `pegasus_case_query` opens a logged query (`open`: `channel`, required
  `categoryType` and `category` unless `Miscellaneous`, optional `details`),
  marks a query done (`mark_done`), reopens a Done query (`reopen`), assigns
  an open query (`assign`), or updates the category of any open or Done query
  (`change_category`: required `categoryType` and
  `category` unless `Miscellaneous`). `pegasus_mail_open_query` opens a query
  on a linked retained e-mail and requires the same `categoryType` and
  `category`.
- `pegasus_case_task_list` reads a Case's tasks as the Tasks dialog draws them
  (open first, then Scheduled), with each task's id, version, state, assignee,
  When and the acts it offers, the Case version, the stages a task can wait for
  and the enabled staff an open or Scheduled task can be assigned to (`assigneeChoices`,
  which is empty when `canChange` is false, or when no task offers Assign and
  no task names an assignee;
  `pegasus_vocabulary_get` staff lists the same people). `takesOverNextAction`
  is a task's own choice; `nextActionTaskId` is the open task set to take over
  that is the Case's step in the computed step's place, the oldest when
  several are, read as the page frame reads it, and null on a Held Case,
  whose step stays the hold, on a closed Case and when no open
  task is set to take over. `canChange` is false, and no task offers an act,
  for a Held or closed Case and while a colleague is editing it.
  `pegasus_case_task_action` is the dialog's four acts through the same Core
  commands and fixed reasons: `add` (a `description` and a `when` of
  `ordinary`, `current` or `stage` with its `stage`, one of the offered stage
  names, and `takeOverNextAction`; the task starts Unassigned, as the dialog's
  does), `assign` (an enabled `assigneeId`; a task cannot be unassigned),
  `complete` (an open task only) and `cancel` (an open or Scheduled task). Each
  takes the Case version and the Case's edit lease as an ordinary edit does; an
  act on an existing task also takes its `taskId` and `expectedTaskVersion`.
  An input another act takes is refused, never dropped; a stage is named only
  with `when` `stage`, and an ordinary task takes over nothing. An act the
  dialog would not offer (a Held Case, or one a colleague is editing) is
  refused before a lease is claimed; a closed Case is Core's
  refusal. The same act sent again under the same operation key, by the same
  caller with the same inputs and Case version, is answered with the task it
  recorded, before anything is read for the write or any lease is claimed,
  with or without a token; the key with other inputs is refused.
- `pegasus_case_activity_get` reads a Case's Notes (its own notes and merged
  records', each marked pinned or not and, on a merged record's, naming that
  record), History, queries (open first; each names the retained e-mail or
  WhatsApp message that raised it, with the e-mail's subject to a caller holding
  Mail), active and past alerts and urgent mark as the Case page reads them, 50
  entries a Notes or History page, with the Case version and which acts are
  offered. `pegasus_case_activity_action` is the acts on that record:
  mark or clear the urgent mark (taking the Case version), raise, acknowledge or
  cancel an alert and pin or unpin a note; `raise_alert` answers its `alertId`.
  Each is casework, offered and taken by the Automation Actor as by a member of
  staff, and none takes an edit lease. Only the Principal and system actors,
  which hold no casework right, are refused. An acknowledgement is the
  caller's own, by actor kind and subject: the Automation Actor's counts for
  itself alone (operator, 21 December 2026: "Itself alone, migration
  approved"), so its own `acknowledgedByYou` is true across the sessions of
  that client, it never acknowledges for a person, every member of staff is
  still shown the alert until they acknowledge it or it is cancelled, and
  `acknowledgedBy` still counts enabled staff only. A connector or Pegasus
  Desktop acknowledges for the signed-in person. A raise, cancel or pin names
  its actor, the Automation Actor as "Automation". `pegasus_case_note_add`
  answers the note's `noteId` and takes `pin` to pin the note as it is added.
- `pegasus_mail_action` `response_needed` marks a retained message as
  needing a response, with a reason, and `remove_response_needed` is the x on
  the tag. Only a received message can be marked, one already answered
  included, and only a message showing Response Needed has a tag to remove; any
  other new act is refused. A message already marked, or whose tag was removed,
  is left as it is, and the answer says which. A member of staff through a
  connector marks as on the Inbox instead: no reason is kept, an answered
  message is refused, a removed tag can be added again and a message already
  showing the tag is left as it is and answers as marked.
  `pegasus_mail_list` and `pegasus_mail_get` give each message's `responseTag`
  ([mailbox](mailbox.md#response-needed-and-replied)).
- Where a page offers an act only in some situations, one Core rule says
  so, and the page, its handler and the tool all follow it: a new act the
  page would not offer is refused. A repeat of an act already recorded is
  answered as [Calling conventions](#calling-conventions) says. Read tools
  say what is offered (`canDismiss` on an Unidentified reading, `canLeave` on
  an upload, a photo link's acts).
- `pegasus_unidentified_action` `link_case` is **Link to Case** on an
  Unidentified item: it links the item's received file to a Case or Triage
  Case through the staff command, which resolves the item; filing continues
  in the Worker ([intake](intake.md#associations)). `pegasus_unidentified_get`
  says whether it is offered (`canLinkCase`) and carries the received file's
  version (`receiptVersion`) and the destinations with the version each is
  checked against (`linkDestinations`: the matched Cases, or those a
  `caseQuery` of two characters or more finds). The call takes the Case's edit
  lease token or holds the lease for that one command, and like every change to
  the item is refused while somebody else is editing the item; the same key repeating a
  recorded link answers it again without a lease, and its filing steps stay with
  the Worker. `pegasus_unidentified_resolve` is **Close with reason** and
  nothing else (`targetKind` `Closed`): the destinations that only recorded an
  outcome, an existing Case, a Triage Case, a Vehicle images record or an
  external reference, are not offered, as the Unidentified page offers none.
  A caller that names one is refused.
- `pegasus_case_search` and `pegasus_case_get` say where Triage Cases, Unidentified items
  and Vehicle images waiting for an instruction are found: their lists and getters,
  all under the Received files grant, and each list says which getter opens its items.
  The lists find what the Cases page and its Search find:
  `pegasus_triage_list` takes `activeOnly` (the Triage tab's states: Open,
  Awaiting information, Finding recorded; a Completed or Cancelled Triage Case
  is found without it) or one `state`, not both (`activeOnly` true with a
  `state` is refused), and an exact t. reference.
  `pegasus_case_search` with `includeTriage` lists Triage Cases in any Triage
  state beside Cases, as Search does, and refuses the flag without the Received
  files grant; a Triage row carries its `triageState` and no Case stage
  (`state` is null), its `caseId` opens in `pegasus_triage_get`, and a Case
  state filter leaves Triage Cases out.
  `pegasus_case_search` also takes the Cases page's and Search's filters:
  `stage` (the page's stage choices, one name, not with `state`), `urgentOnly`,
  `engineerId` and `unassigned`, `receivedDate`, `fromDate` and `toDate`
  (yyyy-MM-dd), `origin`, and `sort` (Received, Reference, Registration,
  Claimant or Principal, each ascending or descending). The stage choices
  are one list in Core that the pages and the connector both read, a
  cursor continues only the filters and order it was returned for, and a
  Case without a registration or claimant comes last in either direction
  ([work-centre](work-centre.md)).
  `pegasus_unidentified_list` with state `Closed` lists the newest items closed
  with a reason, newest closed first, as the Closed filter does: at most 100,
  with no continuation, each with its `closedReason`.
  `pegasus_image_intake_list` stays the awaiting-instruction queue; with an
  exact Image Intake Reference, a registration or both it finds the matching
  records (with both, those either one finds, each once) in every state
  (Awaiting instruction, Merged, Staff-closed) as Search lists them, each with the Case it is associated with now and its closure reason,
  newest first, paged on a cursor. A t. reference on that Case marks a Triage
  Case, which opens in `pegasus_triage_get` with that `caseId`; any other Case
  opens in `pegasus_case_get`, which needs the Cases grant. A cursor belongs to the
  filters it was returned for (state or active, reference, Triage inclusion,
  registration) and is refused with any other.
- `pegasus_triage_case_link` says what a link does, in the words of
  [intake](intake.md#linking-to-the-instruction-case): it closes an open
  Triage, copies the Triage Case's files onto the Case, fills the Case's
  empty roadworthiness and repair outcome cells once from a finding, and an
  unlink undoes nothing. The tool checks the request (identifier, versions,
  reason) before it claims the Triage's edit scope or the Case's lease, so a
  request that is wrong in itself is refused with its own sentence, not as an
  edit conflict.
- Logic a page and a tool share lives once in Core; the tools carry no
  duplicate output and no second route to the same act.
- A value the Automation Actor records is the Case's value, shown with its
  AI source tag until staff change it. It
  writes only fields staff can record and change or clear on the Case; any
  other field is refused and named, as are Case-owned facts and facts only
  the vehicle lookup records. A system fill never overwrites it
  ([findings-and-settlement](findings-and-settlement.md)). The report's
  Retail and Trade are never typed; they come from adopting a valuation
  basis card, which also sets the Engineer's Value to the calculation's figure
  ([findings-and-settlement](findings-and-settlement.md#choosing-a-card)), and
  adopting Brego or a prior total loss deduction automatically
  ticks and fills PAV commentary while neither switch nor text has been set or
  unticked by staff or Automation; `pegasus_valuation_list` and
  `pegasus_valuation_get` surface any Experian-suggested prior total loss
  deduction when no valuation has been saved yet.
- A saved estimate lands as an AI-draft Draft; the Actor may edit any live
  estimate in place, the Current one included, which makes a generated
  report stale. An estimate imported through MCP stays a Draft until a
  member of staff uses it. Citing an AI job is optional
  ([estimates](estimates.md)).
- The Automation Actor may record report approval or mark a report sent;
  approval and marking send nothing. An approval, evidence link or
  report-sent mark it records reads back as the Automation actor.
- `mark_report_sent` in `pegasus_report_action` records that the selected
  report, stored or storing, was sent by E-mail or WhatsApp; E-mail requires an
  approved sending mailbox and can link the exact retained message. It does
  not send mail. `pegasus_report_list` includes the active mark's channel and
  time, and offers `link_sent_evidence` only unlinked e-mails that carried a
  report of the selected work, and an e-mail that carried both reports while
  it is linked only to the other work. `unlink_sent_evidence` removes a mark
  by its listed `declarationId` with a reason after Return to Engineer, or
  removes linked evidence as before.
- Two deliberate differences from the pages: an upload's discard call is
  its own confirmation, with no counterpart of the page's consequences tick;
  and a Claim source contact named with a newly chosen Claim source is that
  source's contact, while one named when the Case has no Claim source is
  refused (the Case page ignores its contact boxes in both situations,
  because they belong to the previous source).
- `create_audit` in `pegasus_case_action` is the staff Create audit under
  Core's one rule ([cases](cases.md#create-audit)); the result's
  `auditReference` is the new report's reference, `auditWorkId` its work, and
  the Case/PO is unchanged. `undo_audit` requires the active `auditWorkId`
  from `pegasus_case_get`, a reason and the expected Case version. It follows
  [Undo audit](cases.md#undo-audit) including the Held and send checks. An
  Audit created again has a new work id.
  With Cases alone, `create_audit` stales an unsent primary report that the
  Audit changes. With Documents too it also renders a replacement when the
  old report was deliverable. `undo_audit` does the same to an unsent primary
  report that left parts out because the Audit followed it. `primaryReport` gives the intent (`none`,
  `stale` or `replace`); `primaryReportResult` gives the recorded report's
  filing, or null when no report was recorded under the replacement key.
  If the press fails as a whole, it says "The automation action failed."
  `primaryReportDocuments` lists each recorded or attempted document and
  its readiness or filing. A retry of a finished press, with or without an
  edit lease token, reads the committed result, with the Case version and
  state that act committed.
- The estimate, assessment, valuation and report tools (including report
  wording), `pegasus_case_get`, `pegasus_case_update_details` and
  `pegasus_image_prepare` take `work`. The default, `current`, selects the
  created Audit once a Case has one. For the first report use `inspection`
  on an Inspection + Audit Case or `primary` on a standalone Audit Case
  with its second Audit. Any other value is refused, naming the Case's
  own two. An estimate cursor belongs to the work it was issued for.
  Case details use the selected work's values. The Case version, lease,
  history and files are shared. Image preparation edits the shared images
  through the selected work's save, so the selected report can go stale.
  `pegasus_image_preparation_get` reads the same images for both.
  `unlink_sent_evidence`
  removes linked evidence on `current`; a `declarationId` from the selected
  work's report list removes that active mark.
- A Case is never deleted.
- Tools take staff and Sign-off Engineers by id; `pegasus_vocabulary_get`
  lists the enabled staff (id, username) and eligible Sign-off Engineers
  (id, printed name, qualifications, default).
- No AI proposal or background service changes Case state directly.

## Calling conventions

**Paging.** Lists page by cursor, 50 by default and 100 at most. A
continuation is a stable `(sort value, immutable id)` pair bound to the
caller, the filters and the order; a malformed, oversize or foreign cursor
is refused without disclosing anything. A Case's detail pages its
documents, history (one list) and estimates separately rather than cutting
silently.

**Answers.** A structured answer fits its tool's own output schema: a value
there is none of is written as `null`, never left out.

**Refusals and faults.** A refusal Pegasus itself raises for a call (a name
that is not accepted, a stale version, a lease held by someone else, an
estimate the import cannot take) is answered as an error result that says
why, and is not logged as an exception. A fault is answered "The automation
action failed." with nothing of the cause and is logged at Error with its
cause.

**Writes and leases.**

- Every change takes an operation key. Document add, Case task acts, estimate
  import, save and acts, every act on an Unidentified item, the link,
  unlink and change of a message's linked Case, the correction of its e-mail
  type, every act of `pegasus_image_intake_action`, assessment and Case detail
  saves, valuation saves and completed fetches, report wording and image preparation, WhatsApp links,
  a WhatsApp chat's category, every act of `pegasus_case_action` and
  `pegasus_report_action`, report send, Glass's start and finish,
  document acts, custody retry, and Triage
  assignment, Case link, note, finding,
  response-evidence and state changes answer the identical repeat of a finished
  act from its record, whatever the version is now, and claim no one-command
  lease for it; a changed request with the same key is refused, except the
  `finish` that lands a held Glass's estimate. A change of a message's linked Case is one write: the message
  is never left with no Case. A repeated original-report mark that changed
  nothing runs the same check under a lease. The repeat of a finished call
  renders, sends, files and asks a provider for nothing, so it is answered
  whether or not that provider is connected now. A call that wrote
  nothing has nothing to repeat and runs as a new one: a history check
  Experian held no vehicle for asks Experian again. A new
  write with a stale version is refused and nothing is written. A record that
  holds no caller fingerprint is checked under the lease. A repeated Case close
  is refused once the Case was reopened to Report sent; a repeated reopen to
  Report sent is refused when the sent evidence or mark has gone; a repeated
  Unidentified reopen returns the state the reopen left.
- The repeat of a recorded act (the same operation key, or Leave on an upload
  already left) gets the first answer again, except:
  - the Triage acts named above return the current Triage detail;
  - a pre-Case image act returns the photograph as it stands now;
  - a rundown record returns the time as stored now, with `moved` false;
  - Create audit, Undo audit and Mark report sent return the version and state
    that act left, with `isReplay` true;
  - the other acts named above, and any WhatsApp link, return the record as it
    stands now with `isReplay` true, apart from document add, the Case task acts, an
    Unidentified item's acts other than Close and the dismissal of a
    registration reading, and a Vehicle images record's other than set
    Principal, registration correction and Close. The identical Glass's
    `finish` of an estimate held for the Case answers its session as it stands
    with `isReplay` false.
- A call interrupted part way is not finished by its repeat, which follows
  the ordinary lease and recovery rules: a report generation until every
  document it makes is stored or storing, a Create audit or Undo audit until
  its replacement report is recorded, a Glass's start until its estimate is
  open (a session that has ended is answered as it stands, with its state and
  failure code), and a report send that stopped before the provider was asked to send
  with no outcome recorded. A send recorded as Failed, as when its caller left
  before it was sent, is answered as Failed; sending again needs a new key.
- A report generation that has gone stale is never finished by its repeat. The
  repeat is refused, and generating again needs a new key, when a document the
  call began is neither stored nor storing or, for `generate_report`, when the
  fee note or the Principal's own invoice its frozen report owes was not made.
  Otherwise it is answered as recorded, whatever the Principal's rules ask for
  now: a call that stopped before it began its images or its Repair Spec
  answers with a null outcome for that document.
- A report generation sent again under its operation key while the first call
  is still making it waits for that call, then follows the same rules: the
  identical call is answered from what the first made, and a changed one is
  refused.
- A connector's or the Automation Actor's report send is one send for its
  operation key, whichever mailbox it leaves from. The key with anything
  changed is refused; when no mailbox was named and the default changed before
  the send reached the provider, that is a change too.
- Once an `eligibleOnly` WhatsApp batch links any message, repeating it
  only reads the result. It reports standing and ended links as they are
  now. A message skipped and still without a link keeps the reason the
  original call gave, even if the message is eligible now.
- A WhatsApp link with filing or chasing checks the Case version and edit
  authority before accepting the link, including when the caller supplies a
  token. A refusal leaves no new link or receipt. If an accepted link's
  filing or chase did not finish, a repeat completes it under a Case lease
  at the current version. Another holder's live lease still blocks it.
  The repeat of a finished call names the query it opened or the Case file it
  made also after the message's link has ended.
- A valuation fetch that stopped after a paid answer but before its card was
  saved follows the ordinary lease rules on another call; the ledger reuses
  the paid answer when the source, guide month, registration and mileage still
  name the same ask.
- An ordinary edit given no edit lease token runs under the Case lease the
  member of staff the call acts as already holds (a colleague's lease refuses
  the call), or else claims the record's lease through the same Core port as
  staff, runs its one command and releases it. `pegasus_case_note_add` and
  `pegasus_case_query` take no lease and no version (`pegasus_triage_note_add`
  takes the Triage version, which it does not check, and no scope). Report
  generation needs a lease but does not consume a token it is given. A
  one-command write is refused while another editor holds the record, and when
  the expected version is not the record's own, older or newer: nothing is
  written and the claim is released.
  A Case lease the person the call acts as already holds is resumed before
  that version check, and a write that presents a token from
  `pegasus_edit_begin` runs under it: neither is refused because system work
  moved the Case past the version it expects. A tool that writes more than
  once in one call checks each Case's version once, when it claims it. After a
  refusal for the version, read the record again and send the write with a new
  operation key: the refused claim can have used the first. When a Case is held by a named member of
  staff, the refusal names the Case and editor; if the holder is Automation
  or cannot be named, it keeps the general refusal. An act missing an input
  is refused before any lease is claimed.
- `pegasus_edit_begin`, `pegasus_edit_renew` and `pegasus_edit_end` hold a
  Case, a Triage Case or a Vehicle images record for multi-step work. A
  write under the lease keeps it, so one
  token carries the whole piece of work, whoever writes: the Automation Actor, or a
  member of staff through a connector or signed in from Pegasus Desktop
  ([case-workspace](case-workspace.md); operator, 21 December 2026: "make desktop follow the
  connector lease rule"). A member of staff's lease is theirs: a
  begin on a Case resumes the lease they hold whatever `expectedVersion` it sends
  (a fresh claim at a version newer than the record's is refused); a begin on a
  Triage Case or Vehicle images record resumes the scope they hold, and a version
  newer than the record's is refused there as it is for a fresh claim; an end or a lapse ends their own window's
  edit too, and that window, when it read the record before the last write
  made under the lease, is refused as changed. Renew is a heartbeat with no version; a replayed begin
  returns the same token while the lease is live; an end on a released lease
  answers `released` false. Lease timing is
  [case-workspace](case-workspace.md)'s.
- On a Case a member of staff holds, `pegasus_edit_begin` with `takeOver`
  asks them to hand it over and waits inside the call for the lease or a
  refusal (declined, no answer, already asked). Neither the Automation Actor
  nor a connector can force a take-over. A Triage Case or a Vehicle images record a member of
  staff holds is asked for the same way ([case-workspace](case-workspace.md)). An
  Unidentified item has no begin: each act on it holds the item's scope for that one
  command, or runs under the scope the member of staff the call acts as holds, and is
  refused, with no way to ask, while anybody else holds it. Staff take over an
  Automation lease at once; the Automation Actor never takes over another
  Automation session's lease.
- Permanent history records casework, lease claims and releases,
  take-overs and refusals; routine renewals, job polling and progress
  heartbeats are telemetry unless refused.

**Downloads.** Permission and immutable metadata are checked before any
content is read. A download returns native MCP content:

| File | Returned as |
| --- | --- |
| Image (not SVG) | One JPEG block, EXIF orientation applied, longest edge at most 1568 px, at the best quality that fits |
| PDF (single `pegasus_document_download` or `pegasus_report_artifact_download`) | Complete text pages as text and scanned pages as JPEG image blocks beside their page headings, longest edge at most 1568 px; the summary, UTF-8 page text, headings, notices and base64 image data count toward `maxInlineBytes`; a scanned page that would have to be made smaller to follow another page in the same answer is left for the next call |
| PDF (batch `pegasus_document_download_batch`) | Page text, one block per page, naming a page that needs OCR; the whole file fits or is withheld |
| PDF (other single download tools, excluding report artifact download) | Page text, one block per page, naming a page that needs OCR; the pages that fit whole |
| Word (.doc, .docx), single `pegasus_document_download` only | Page text of the PDF rendering staff view; "call again" while it is being made. A Word file opened with `pegasus_received_file_download` is metadata only |
| Text that fits | Its text |
| Anything else, over 10 MiB, no quality fits, or an unreadable PDF | Metadata only |

- The budget, `maxInlineBytes`, is 100 KiB by default and 10 MiB at most,
  charged at the encoded size of what is sent: an image's base64 data and
  caption, a text file with its summary, and page text with its summary,
  headings and notice. Page text stops at the last page that fits whole; when
  the first does not fit, the content is left out and the notice says to raise
  `maxInlineBytes`.
- `pegasus_document_download` and `pegasus_report_artifact_download` take
  optional `fromPage`, a 1-based page number. Omit it to start at page 1. A page that cannot be returned complete within the budget is left out;
  when earlier pages fit, the notice names the first omitted page to pass and
  the `contentUrl` fallback. If no page from the requested range can be
  included, the result is withheld with the `contentUrl` fallback.
  `fromPage` on a non-PDF, below 1, or beyond the PDF's page count is refused;
  the last refusal names that count. Batch downloads take no `fromPage` and
  keep their whole-file rule. A report recovery copy without a content URL
  returns metadata and "Open it on the Case page." when the requested range
  cannot be returned in full.
- A batch takes 1 to 25 exact document versions and fails closed before
  reading bytes if any item is invalid, duplicated, unconfirmed or removed.
  Items are charged in request order; a whole file fits or is withheld with
  its reason, and the walk stops at the first that does not fit, except an
  undecodable or oversized image, which is withheld while the walk goes on.
  Each item is charged its summary, captions, page headings and content, and
  a withheld item its line; the item that does not fit and those after it
  are not charged. Up to three blob reads run ahead.
- A `document_downloaded` row is written only for content handed back
  inline.
- Every result but a WhatsApp download's ([WhatsApp](#whatsapp)) or a report
  artifact without a live confirmed Case occurrence carries
  identity, size, media type, SHA-256 and an authenticated URL for the
  original bytes:
  `/automation/documents/{occurrence}/versions/{version}` (Documents scope,
  resolved inside the Case it names),
  `/automation/intake-sources/{receipt}` (Intake scope and the casework
  right; no Case or receipt membership is rechecked) or
  `/automation/intake-assets/{receipt}/{asset}` (Intake scope; the file's
  recorded identity is read under the receipt named before any byte). All
  three need the bearer token, give the SHA-256 as ETag and support ranges.

**Large documents** are staged in parts.

`pegasus_document_add` takes exactly one content source: `contentBase64`,
`uploadId`, or `intakeReceiptId` together with `intakeAssetId`. The intake
source is read by receipt and asset id, with the Intake scope in addition to
the Documents scope. The asset's recorded length is checked against the
10 MiB document limit before its bytes are read, then its length and SHA-256
are verified before custody. A missing pair, a mixed source, an unknown
receipt or asset, missing bytes, an integrity mismatch or an oversized asset
is refused. The caller still supplies the destination file name, media type
and role. This tool requires JPEG or PNG for Image.

For all three sources, adding an [Image already on the Case](documents.md#images-already-on-the-case)
succeeds with `custodyState` set to `AlreadyHeld` and its file name in
`filesAlreadyHeld`. No new document, occurrence or version is returned.
A new operation key cannot force a second copy. A replay returns the same
decision. Other roles keep their usual filing behaviour.

The same `filesAlreadyHeld` list appears in the details returned by
`pegasus_intake_get`, `pegasus_mail_get`, `pegasus_upload_group_get`,
`pegasus_image_intake_get` and `pegasus_unidentified_get`. For queued
filing, read the detail again once custody finishes. Each arrival with
omitted pictures adds one [History line](case-workspace.md#files).
WhatsApp omits pictures silently. For an image follow-on,
`pegasus_whatsapp_link_case` reports `imageAlreadyHeld` when it leaves
out a duplicate and returns no document occurrence id.

`pegasus_mail_list` can be narrowed, in any folder, to the messages Pegasus
kept in a window: `retainedAfterUtc` is exclusive and `retainedUntilUtc`
inclusive, and when both are given the first must be earlier than the second.
The order stays by received time, and a continuation belongs to its window.
Each message's `retainedAtUtc` says when Pegasus kept it, which can be later
than when it was received.

A received message's original sender is the stored route decision's, in
`pegasus_mail_list`, `pegasus_mail_get` and `pegasus_intake_get` alike, and a
decision that proved no one sender (an ambiguous forward) stays that way. Only
a message intake has not yet routed is unwrapped provisionally, by the mail
tools: for a message staff forwarded from the firm's own address, the sender
named in the forwarded header block of the whole retained body, the same in the
list and in the message. `effectiveSenderAddress` (mail tools) is that address,
or null when none is proved. `pegasus_intake_get` reads the stored decision
only: `hasEffectiveSender` is true when the item's route proved one original
sender, false when its route was evaluated and proved none, and null when no
route decision exists, so nothing is known about its sender.

For a new filing the result carries the version's custody state
(`Confirmed` or `Pending`). When the Case has no Box folder yet
(initial custody still pending or failed), the verified bytes are staged and
the version is recorded `Pending` for custody reconciliation to file once the
folder exists; completing the Case's images for an `Image` waits until
reconciliation confirms it in Box. Replaying the same operation key returns
the recorded document with its current custody state.

1. `pegasus_upload_begin` declares the size (1 byte to 10 MiB) and SHA-256
   under an operation key and returns an `uploadId`; the same declaration
   returns the same upload and its received parts, another is refused.
2. `pegasus_upload_part` sends one 49,152-byte part (the last shorter) with
   its own SHA-256; a part that does not match is refused before it is
   stored, and the same bytes again change nothing.
3. The consuming call (document add, market research job completion,
   market research from Pegasus Desktop) takes the `uploadId`. It alone
   writes custody, once the upload matches its declaration, and its replay
   returns the original record.

Staging writes no Case record and no history unless refused. An upload
belongs to its sender and lives 24 hours; an incomplete, mismatched,
foreign or expired one is refused by the call that uses it. Intake
submission takes no `uploadId`; a source submitted there begins custody
only once accepted and then follows the ordinary [intake](intake.md) rules.

**Repair specs.** To add, write or price a repair spec with no estimate
document, build it line by line with `pegasus_estimate_save`. When there
is an estimate document, file it with `pegasus_document_add` and bring it
in with `pegasus_estimate_import`.

`pegasus_estimate_list` returns labour-rate cards and their versions;
`pegasus_estimate_get` returns the live spec, its supplementary and its
versions. `pegasus_estimate_save` can change the existing supplementary's
reason and report explanation or dismiss it. `pegasus_estimate_preview`
scales proposed lines and pricing, compares versions, opens the live
Estimate document or, with `garage_figures`, opens the
[garage figures](reports-and-sending.md#generating-a-report) of the work's
current report. A delivered document records
`case_estimate_document_previewed`. If it cannot be returned inline, it says "Open it on
the Case page." The document has no stored download link. For an estimate
document, file with `semanticRole` `ExternalEstimate`. Repeat a Pending filing
with identical inputs and operation key to read its current custody state.
Wait for
`pegasus_document_add.custodyState` to be `Confirmed`, then
pass its `occurrenceId`, `versionId` as `documentVersionId`, and `sha256` to
import. Take `expectedVersion` from `pegasus_assessment_get.caseVersion` and
use a separate operation key. A fresh Automation import is a Draft; staff
put it in use. Importing the same
file on the same work replays its existing spec and leaves the spec in use
unchanged.
The rate input is before regional uplift; results include base and effective
rates. Changing the Custom rate without an uplift input turns uplift off, as
in the repair spec editor ([estimates](estimates.md)).

## Sending

Sending is casework under the `automation.send` scope, so a grant can hold
casework without sending. Automation sends immediately. Only staff in
Pegasus can schedule mail for the Worker to dispatch in their name.

- Each send tool is the staff send it names, through the same Core
  operation ([reports-and-sending](reports-and-sending.md)): the same
  approved mailboxes, From default, operation-key replay, Sent evidence and
  Submitted-is-not-Sent rule. An Unknown send is never resent; its key is
  replayed. A report send already with the provider, or ended, is answered from
  its record with no Case lease. An ambiguous provider answer returns the
  Unknown operation.
- An Automation Actor send's operation, history and the Case's Notes line
  name the Automation Actor, never a member of staff; a send through a
  connector or from Pegasus Desktop names the person, and a connector's carries
  its tag.
- **Report send** ticks no hold and overrides no Stop of the Principal's
  report sending rules. Leaving `attach` out sends every document of the
  generation, and the whole send is refused while any of them is neither
  stored nor storing; any `attach` list, an empty one included, sends the report plus
  exactly those documents and any companion the Principal requires (likewise
  `otherAttach` and the staff page). The result's `attachments` lists the
  file names the e-mail carries, in order, and the caller reports what was
  sent from it, not from what it asked for. An accepted send of an
  [initial report](reports-and-sending.md#the-initial-report) places the
  Case's repair invoice hold in the caller's name, as a staff send does;
  `pegasus_report_list` marks such a generation `initial`.
- `deleteCaseCorrespondence` is taken where the staff composers offer the
  tick (a report send, a reply or reply all to a message holding an open
  query, the rejection reply to the instruction of a Case closed as Collision
  Engineers rejected, and the Triage outcome reply) and refused anywhere else.
  The caller leaves it off unless it sets it; no rejection new-message mode is
  offered.
- A reply may name the Draft ready Query response job it was composed on: a
  send the provider accepts completes it. A send that leaves the job as it
  was returns "The AI draft job was not completed by this send: {reason}.",
  the reason being "it was cancelled", "it was already completed" or "it
  changed while the reply was being sent". The staff composer shows the
  same line.
- `pegasus_send_prepare` reads what a send's dialogue starts with and sends
  nothing: for a report the Principal's plan for the work's generation (To,
  Cc, the removed and excluded addresses, the required and missing companions,
  the filed estimates, the offered Case files and which are ticked, the
  warnings, holds, Stop and after-send tasks), the generation's documents and
  whether they can be sent, the senders and the derived subject; the covering
  message is the caller's own. For a chaser, reply, reply all, forward or
  Triage reply it reads the mailboxes the send may leave from with the
  default first, the recipients the composer starts on, the subject and the
  Case's files that may be attached, and for a reply whether the message holds
  an open query on the Case named. A chaser starts as Send chaser prefills it
  ([cases](cases.md)): the Case's recorded addresses, the instruction
  e-mail's subject or else the registration and claimant, and the chaser's
  template; a forward's subject is the message's with Fwd:; Forward's mailbox
  is the one holding the message, alone. The mail is filed against the
  instruction Case the caller names, at that Case's version, as the mail send
  files it. It says whether the send takes To and Cc from the caller: a
  chaser and a forward need To, a reply and a reply all take neither. A
  retained message's subject and recipients are carried only for a caller
  holding the Mail scope. When a report's plan uses an instruction message,
  its To, Cc, removed and excluded addresses are withheld without that scope;
  the instruction's subject is withheld for a report or chaser. A chaser's
  own starting recipients (the Case's recorded addresses Send chaser starts
  on) are carried under the Sending grant alone. A Triage reply also says which reply the Triage
  offers and whether its composer is offered now, not while a send by the same
  sender is in flight or once the outcome reply has been sent. When Reply with
  finding is offered it includes the Triage outcome reply template filled with
  the current finding.
- `pegasus_send_status` reads a send operation by its identifier: its state
  as the staff send log shows it and what it means
  ([reports-and-sending](reports-and-sending.md), Send operations), the stage
  it reached, its failure code and reason, and whether the same send may be
  made again at once (a Failed stop proved to be before the send; never an
  Unknown one). An operation is answered to the sender who made it, as the
  store reads it; to any other caller it is not found.

### Photo links

- `pegasus_photo_link_preview` (`automation.send`) shows the standard Photo
  link e-mail and text before anything is sent, as Send a photo link and
  Resend show them ([photo-capture](photo-capture.md), The e-mail and The
  text): `send` for a new link for a Case (`caseId`, with the `customerName`
  and `days` the send would take; the name starts from the Case's claimant
  as the form does, and the lifetimes Administration offers and the default
  are listed), `resend` for a link sent from a Case (`captureId`), refused
  where Resend is not offered. The customer's name, the registration, the
  Principal and the expiry are filled and `{photo link}` stays until the link
  exists; nothing is issued or sent. It says whether this deployment offers
  Send by e-mail (for `resend` only when the link holds an e-mail address, as
  Resend's page) and Send by text and, for e-mail, the Outgoing approved
  mailboxes staff may send from, the Case's default sender first.
- `pegasus_standing_photo_link_list` (`automation.cases`) lists the standing
  photo links as the Photo capture page's Standing links tab does
  ([photo-capture](photo-capture.md), Standing links): each contact's link
  and the one website link, with the address to copy, whether it starts photo
  links now, the defaults a photo link it starts takes and how many it has
  started. A link that has started none is listed. Asked for one link by its
  id, it lists that link with its QR code as SVG markup. The website link has
  no contact and its `contactActive` is true.

## WhatsApp

In the chat, message list, window and search results, each standing Case
link reports `heldOnCaseByContent` when a different filing owns the kept
picture's bytes there. `isFiledOnCase` covers that and a direct filing
from the message. Only a direct filing sets `promotedCaseDocumentId`.

Twelve tools under `automation.whatsapp` read and work the WhatsApp messages
Pegasus keeps ([whatsapp](whatsapp.md)). Where a tool shares a command or read
with the WhatsApp or Case page, the same rules, refusals and history apply.
Reader comparison is available through the Automation MCP. The Automation
Actor, a connector and a member of staff signed in from
Pegasus Desktop may call them. No tool sends a WhatsApp message, and a grant that
holds casework holds no WhatsApp tool until WhatsApp is ticked at consent. The
classifier's run record, `pegasus_classifier_run_record`, is reached from this
scope as from the mail scope, so the WhatsApp classifier records its runs
without holding the mail scope ([run record](#mail-classifier-agent)). The
rundown tools are reached from it for WhatsApp ([Rundowns](#rundowns)). The
Vehicle images and Unidentified getters under `automation.intake` carry a
record's **imageSource** (the chat, who sent, its confirmed contacts and the
Principals they suggest) only for a client whose grant also holds this scope
and only where the reader is configured; any other caller gets the record
without it. Under that same grant and configuration, `pegasus_unidentified_get`
also carries **chatRegistrations** and **registrationMessages** on
**imageSource** (UK registrations named in the chat within fifteen minutes
before or after any of the burst's photographs) and
prefills **suggestedRegistration** plate-first (one agreeing pending plate
reading; blank on conflicting plate readings; else the chat's single
registration; never automatic registration without confirmation).

| Tool | What it does |
| --- | --- |
| `pegasus_whatsapp_status` | Read-only: overall WhatsApp state (current while any configured reader is current), every configured reader's own state, reason, last report, last batch and last WAL write time (including readers that have never reported), any fault reported, the days an unlinked message is kept, and how many chats are unread or hold a message that needs a Case. |
| `pegasus_whatsapp_reader_comparison` | Read-only: compares one to three distinct `readerIds` over the `fromUtc` inclusive to `untilUtc` exclusive window. For each reader it returns message and media counts seen only by that reader or shared, mean first-receipt lag for each, and retained media PUT count and bytes including retries. |
| `pegasus_whatsapp_chat_list` | Read-only: chats by `scope` (All, Groups, Direct, SuggestedLinks, NeedsCase, Unread), `query`, `contact` and `category`, newest activity first, with `skip` and `take` and the total. Private and CE internal chats are left out unless `category` asks for them. |
| `pegasus_whatsapp_chat_get` | Read-only: one chat's header (its version, description, members, category, linked contacts) and a page of its messages, newest first, with receipts for those Collision Engineers sent. |
| `pegasus_whatsapp_chat_set_category` | Sets one chat's `category` (Business, CE internal or Private) from the `expectedVersion` that `pegasus_whatsapp_chat_get` gave, with an operation key of at most 100 characters, as staff do under **Manage › Category**; the answer carries the category and the chat's new version. A chat that already has the category is left as it is, replaying the key changes nothing and reports `isReplay`, and an older version is refused. |
| `pegasus_whatsapp_message_list` | Read-only: messages of exactly one of a chat, a Case's linked messages, or a contact's confirmed chats (narrowed by `sinceUtc`, `text`, `registration`, `notOnCaseId`). Each of those three lists can also be narrowed by `direction` (`inbound` or `outbound`), `unreadOnly` (the reader's message-level unread flag), `hasMedia` (true for a message carrying a file, false for one without, independent of whether it is kept), and `untilUtc` (sent before that time, exclusive); outbound includes messages from the office account or a configured own number. A filter outside its supported scope is refused with an invalid-parameters error naming the filter. Or, with `undecidedOnly` alone, the undecided messages of every chat the chat list shows by default that nothing is still settling for (of a type a Case can be about, retained longer than a burst's file wait and the rule's look-back, a photograph only once its burst was set aside or its intake is finished), newest first; a write with `eligibleOnly` asks the automatic association again. Or, with `retainedAfterUtc` (exclusive) alone or with `retainedUntilUtc` (inclusive), the messages Pegasus kept in that window, of a type a Case can be about, in every chat the chat list shows by default, newest first by when they were sent; `direction`, `unreadOnly`, `hasMedia` and `untilUtc` narrow it as they do a chat's. Each message says when Pegasus kept it (`retainedAtUtc`), its `decision` and its `version`. A page ends at `next`, which the following call gives back as `beforeUtc` and `beforeId`. |
| `pegasus_whatsapp_message_window` | Read-only: one message and up to 20 messages before and after it in its chat, oldest first (5 each by default), with `plateReads` per message: what Pegasus's plate reader read in its photographs. |
| `pegasus_whatsapp_search` | Read-only: messages whose text, caption or file name holds the text, newest first, paged as the list. |
| `pegasus_whatsapp_media_download` | Read-only: the kept file as native content, as the other download tools deliver one (an image as a JPEG block within `maxInlineBytes`, a PDF as page text, a small text file as text; any other file as metadata only), with its name, type, size and SHA-256. There is no URL for the original bytes, and no note in the result names one: a PDF cut short to fit says to raise `maxInlineBytes`, and a file that cannot be handed over says Pegasus has no other way to hand a WhatsApp file over. |
| `pegasus_whatsapp_link_case` | Links 1 to 100 messages to any Case with a workflow (including an ended Case) or a Triage Case, with an operation key of at most 50 characters, as staff do; a message already on the Case is left alone, so replaying the key changes nothing, and each message's outcome is returned. With `eligibleOnly` and `expectedVersions` (one per message) — as the WhatsApp classifier calls it — the destination must be an open Case workflow at a non-terminal stage (never an ended or Triage Case), and a message is linked only while it still reads as it did: undecided, not revoked, with no Case link in any state, in a chat the chat list shows, of a type a Case can be about, not a photograph whose burst or intake record is still settling, and not one the automatic association is about to link to another Case; every other message is left and reported (`decided`, `stands_linked`, `was_unlinked`, `revoked`, `changed`, `hidden_chat`, `rule_points_elsewhere`, `burst_pending`, `ineligible_type`, `not_found`), and no follow-on may be asked. Without it, for a single message it may also, with the Case's expected version and edit lease, file its file (`fileAs` image or document) or record a chase (`recordChase`, with `chaseRecipient` and `chaseOutcome`), or open a query (`openQuery`, with required `queryCategoryType` and `queryCategory` unless `Miscellaneous`, and optional `queryDetails`); at most one of the three, each recorded once on the message's link. A `fileAs` or `recordChase` call that cannot hold the Case at the expected version is refused with nothing linked. |
| `pegasus_whatsapp_unlink_case` | Ends one message's link to a Case with a reason; replaying the key reports `replayed`. |
| `pegasus_whatsapp_mark_no_case` | Marks 1 to 100 undecided messages `NoCaseNeeded` or `PrePegasusCase`. A message already decided, or linked to a Case, is reported (`already_marked`, `already_decided`, `stands_linked`) and left as it is. With `eligibleOnly` and `expectedVersions` a message is also left and reported when a link of it was ended (`was_unlinked`), it is revoked, it is not at the version read (`changed`), its chat is hidden (`hidden_chat`), the automatic association is about to link it (`rule_points_elsewhere`), its burst or intake record is still settling (`burst_pending`) or its type carries nothing a Case can be about (`ineligible_type`). |

## Rundowns

A rundown is what has come in to one approved mailbox or to WhatsApp, and what
Pegasus did with it, since a date and time or since the person's last one. An
assistant acting as the member of staff reads it with the mail and WhatsApp
tools. Pegasus keeps, for each member of staff and each source, the time their
last rundown covered up to, so the next can start there. A source is the address
of an approved mailbox that Receives, or `whatsapp`; any other is refused. The
time is the person's own: a connector or a Pegasus Desktop sign-in reads and
records it as the person it acts as, and the Automation Actor is refused. It is
deleted with the account.

| Tool | What it does |
| --- | --- |
| `pegasus_rundown_get` | Read-only: for one `source`, `coveredToUtc` (the time the person's last rundown covered up to) and `recordedAtUtc` (when that was recorded), both null until one is recorded; `windowEndUtc`, the latest time a rundown read now may cover up to; and, for a mailbox, `mailboxLastReadAtUtc` (when Pegasus last finished reading that mailbox) and `mailboxReadFailed` (whether its last read failed). |
| `pegasus_rundown_record` | Records, for one `source`, that a rundown of `fromUtc` to `coveredToUtc` was given. It answers `coveredToUtc` and `recordedAtUtc` as stored after the call, and `moved`, whether the call changed them. |

- **Five minutes.** `windowEndUtc` is five minutes before the call, and a record
  later than that is refused. Pegasus stamps the time it keeps a message just
  before the message can be read, so a window that ended at now could miss one
  for good.
- **No gap, and forward only.** The first record stores its time. After that, a
  record whose `fromUtc` is later than the stored time, or whose `coveredToUtc`
  is not later than it, leaves the stored time as it is and answers `moved`
  false, so time no rundown covered is still in the next one. Of two records
  made at once, the later time stands. A `fromUtc` later than its
  `coveredToUtc` is refused.
- **By when Pegasus kept a message.** A rundown's window is read with
  `retainedAfterUtc` (exclusive) and `retainedUntilUtc` (inclusive) on
  `pegasus_mail_list` and `pegasus_whatsapp_message_list`. A mailbox that could
  not be read for a while, or a WhatsApp reader that delivers yesterday's
  messages this morning, brings in messages received or sent before the window,
  and they belong to the rundown of the time Pegasus kept them.
- **One mailbox's last read.** The freshness in `pegasus_mail_list` is the newest
  read of any mailbox. The last read here is the source mailbox's own, so a
  mailbox that has stopped being read shows.
- Reading or recording the time is no case work: only a refused call is
  permanent history.

## Glass's sessions

Four tools under `automation.glass` run Glass's estimating, through the
gateway staff sessions use ([estimates](estimates.md#glasss-estimating-sessions)).
Only a connector calls them: the Automation Actor's own token and a member of
staff signed in from Pegasus Desktop are refused each with "Your account is not
allowed to do this." On a host that does not compose Glass's each is refused with "Glass's
is not available.", except a repeated `start` or `finish` its record answers. Each takes the Case and finds the session on it.

**A connector's own sessions.** A session signs in with the Glass's login of
the person whose connector it is. Any connector of theirs acts in it, because a
grant is renewed every fortnight and the session outlives it; it is not acted
in from their Glass's window, nor is their window session through a connector
as its owner. A connector's session has no lifetime. Staff see it on its Case,
and any member of staff who can open the Case's assessment may close it with a
reason.

| Tool | What it does |
| --- | --- |
| `pegasus_glass_session_get` | The connector's own session on a Case, or an Engineer's open session; whether the person's Glass's login is free or which Case holds it, by their window or by a connector, with nothing when they have no Glass's login; and, with `read`, what Glass's shows a user. A session left waiting on work nothing runs is settled first. |
| `pegasus_glass_session_act` | One `action`: `start`, `finish` or `close`. |
| `pegasus_glass_catalogue_search` | Read-only: the open session's part list and special operations, or with `list` one list a person opens; each row with the value an add takes it by. |
| `pegasus_glass_position_act` | One `action`: `add`, `change`, `remove` or `preview`. |

- `start` makes a new Glass's estimate for the Case's vehicle, as a first
  press of **Glass's** does, and opens the estimate in Glass's editor, which
  stays open between calls. It never reopens a spec already on the Case. While
  the connector's own session on the Case still holds the login, `start`
  continues it. The same operation key names the same session, and once that
  start opened its estimate its repeat asks Glass's nothing.
- A Glass's login holds one live session. While the person's login is held
  on another Case, `start` is refused before Glass's is asked, with "The
  Glass's account is in use by a member of staff on Case {reference}." or "The
  Glass's account is in use by a connector session on Case {reference};
  finish or close it first." It never ends a window's session.
- `finish` saves the estimate in Glass's and brings it back through the return
  staff use. The import runs through the connector, so the estimate lands as a Draft
  repair spec that records its Glass's estimate; only staff put it in use. An
  estimate with no position is not saved: `finish` is refused with "The
  estimate has no positions; close the session instead." and the session stays
  open. When the Case moved on or a member of staff holds it, the estimate is
  held as a staff return is, and a later `finish` with the versions read since
  lands it, under the same key or a new one. The identical `finish` again
  answers the session as it stands.
- `close` ends the session without saving, with a reason of 1 to 2,000
  characters. Nothing is sent to Glass's and no Case lease is taken. A `finish`
  or `close` with no connector session of the person's holding the login on the
  Case is refused with "The connector has no Glass's session open on this Case."
  A
  `close` while the session's work runs is refused, as the staff Close is.
- `start` and `finish` take the Case version and hold the Case's edit lease for
  that one command, or use an `editLeaseToken`. `finish`, `close` and
  `pegasus_glass_position_act` take the session version, and a stale one is
  refused. The search and the position acts take no Case lease, so a member of
  staff editing the Case does not stop the connector's work in
  Glass's.
- An act that asks Glass's runs as background work keyed on the session, one
  at a time, and the call waits for it for up to 45 seconds. A session still
  working answers as it stands with `working` set, and the connector reads it
  again with `pegasus_glass_session_get`.

**Reading an open estimate.** `pegasus_glass_session_get` with `read` asks
Glass's once, and nothing changes at Glass's. `positions` answers the
positions the open estimate holds and Glass's running totals, each with
Glass's own label (such as Parts, Paint material, Body, Paint, Total (£), VAT
(20.00 %) and Amount due (£)); Glass's lists only the totals the estimate has.
`position`, with a `positionId` from that list, answers its repair type,
price, hours, side, part number and, when it has paint, its paint price and
labour time. `calculation` answers the Summary of Glass's calculation: each
trade's labour rate, labour time, labour costs and material costs, then Total
Labour, Total Material, Repair costs excl. VAT, VAT and Repair costs incl.
VAT. A figure Glass's does not give is absent, never zero. A read Glass's does
not answer gives its `glass.*` code as `readCode` and nothing read, and
leaves the session as it was.

**Searching.** `pegasus_glass_catalogue_search` takes `list`: `parts`,
`special_operations` (the free positions parts, the user defined parts), and
under Areas > Additional `additional_labour`, `user_defined_paint`,
`labour_descriptions`, `tyres`, `bulbs`, `special_metal` and
`special_plastic`; and under Areas > Paint `paint_areas`. Each row answers the
value an add takes it by, Glass's name, the list's name and the dialog it
opens (`part_paintable` for a part whose dialog also has a paint section,
`paint` for a code beginning L or AL, else `part`). A list the
account's tree does not hold answers no rows and `glass.list.not_offered`.
With `row` the search answers that row's every answer to its equipment
question that leads to a part, with the row pair, part number, price and hours
the part list gives; above 256 answers it gives the map's own part and hours
entries instead.

**Adding.** `add` takes a row the search returned and posts the position as
Glass's dialog serves it. Kind `special_operation` is a row opened by
`part.php` (the dialog names it), with the description, price, hours and
fields a person types there, the free part ***Special*** among them; kind
`paint` is a special table, user defined paint or paint area row, through its
`lack.php`, with its paint. What the connector may give a dialog, as a person
would, in its own session and in an Engineer's:

- `inputs.operation` chooses any other operation the dialog offers, by Glass's
  own code, with the price and hours its own script sets for it. An operation
  that reloads the dialog, Paintless dent repair and any the script marks `WS`,
  is followed as the editor follows it; `preview` shows the reload as a
  question and does not follow it. An operation the script holds no figures
  for is sent with 0.00 in each box once the question before no figures is
  answered: Repair answers OK to it by itself, any other operation only with
  `inputs.confirmNoFigures`, and is refused without it.
- `inputs.button` presses Part, Paint or Part and Paint; a part that cannot be
  painted has no paint button and is refused with `glass.row.not_paintable`.
  `inputs.side` `both` ticks Both where the dialog offers it, on a part that
  can be painted as well; the other side's own dialog is pressed with the same
  button and operation and otherwise posted as served, one side at a time. If
  the other dialog does not come as expected the first side stays added with
  `glass.row.other_side_not_added`.
- `inputs.optionalParts` names the optional parts to tick on the "Mandatory
  parts:" page: by the id its listing carries on an earlier act (a code the
  page lists twice being two boxes, `1102450.ER.#2` the second), or by its
  code, which ticks the first optional box of that code.
- `inputs.hours`, `inputs.price` and `inputs.overlapHours` type the labour
  hours, the price and the overlap hours in the dialog of a special operation
  or of a part, one side at a time. Each goes with two decimal places after a
  full stop. A negative figure, one with more than two decimal places, hours or
  overlap hours above 1,000 and a price above 999999.99 are refused before
  anything is asked of Glass's. Hours above Glass's own, where Glass's has hours
  of its own for the operation, need a reason: the connector writes it in
  `inputs.reason`, 1 to 150 characters, and Glass's keeps it on the position.
  Pegasus never writes one. An add above Glass's hours with no reason is refused
  with `glass.build.reason_required`, a reason given where the dialog asks for
  none with `glass.build.reason_not_asked`, and overlap hours above the hours
  with `glass.build.overlap_above_hours`, each before anything is posted.
- `inputs.place` ticks the side boxes where the dialog lets its side be changed
  (left or right, and on a special row front or rear); the dialog then reads
  its figures and part number for that side. `inputs.trade` chooses the labour
  type, `inputs.partNumber` and `inputs.labourDescription` are typed (the
  labour description as typed or picked in Glass's picker),
  `inputs.description` types a special operation's own description, 3 to 250
  characters, `inputs.outsideWork` ticks outside work (which then chooses ZK
  and greys the hours and overlap hours) and `inputs.overlapFull` presses Full,
  which copies the hours into the overlap hours. No captured dialog offers a
  quantity box, so none is given.
- `inputs.paint` makes every paint choice a person makes in the dialog of a
  part that can be painted where Paint or Part and Paint is pressed, or in a
  `change`: the paint area, the paint type (`coats`), the procedure, the
  method, the level (a plastic part's as well as a metal one's), Surcharge,
  Coloured clear, scratch-resistant clear, and the typed paint price, paint
  hours and paint reason. Pegasus makes them in that order, each with the
  dialog's own handler: the area rebuilds the paint types and levels, picks the
  area's default level and sets the price and hours; the paint type sets the
  paint state and its tick boxes; the procedure and the method each set the
  paint state the script picks for them. The paint reason is sent as given, its
  line breaks as bars. A value the dialog does not offer there (Surcharge or
  Coloured clear where the paint state fixes it, scratch-resistant clear where
  the area or paint type greys it) and a button the page hides are refused
  before anything is posted.
- Renew opens its old-for-new window, which Pegasus asks for as the dialog does
  and answers with `inputs.renew`: a deduction from the original price and
  from the original hours, each a percentage or an amount (pounds or hours),
  and on a part with its paint a percentage from the paint. The window's own
  sums and reason are sent. Deductions that leave a negative figure are
  refused with `glass.build.deduction_below_zero`, because the return could
  not read that position back.
- `inputs.panel` adds a part through the quick repair panel under the editor's
  drawing instead of its dialog: New for `part`, Remove and Install for
  `remove_and_refit`, Repair for `repair` with `inputs.hours` as its repair
  hours (one decimal place). With `inputs.side` `both` it adds each side in
  turn, one command each. On a part that can be painted the panel adds the
  paint too, at the level it chooses itself; `inputs.paint.area` chooses the
  paint area where its paint box offers more than one. The panel sets no
  price, typed figures, reason, labour type, part number, overlap hours,
  optional parts, paint type, Surcharge or clear coats; the dialog route does.
  On a part already on the estimate the panel replaces it as it does for a
  person. A press on an operation the part already has (which would remove
  it), a button the panel greys, an area it does not offer and Both on a part
  with no other side are refused with `glass.panel.refused` before anything is
  sent.
- A part whose block in Glass's part list asks the equipment question is added
  as Part with the connector's answer. `inputs.equipment` names the option codes it
  ticks, or none, and is the whole answer: an option the vehicle has that it
  does not name is unticked. The search gives each such part its question,
  built from the part list alone: Glass's own option names, which are ticked
  now, which are greyed, their radio groups, and Glass's own "Criteria affects
  other parts!". An add with no answer is refused with
  `glass.build.equipment` and the question. An answer naming a code that is no
  option (`glass.build.equipment_unknown`) or a greyed one
  (`glass.build.equipment_greyed`), a code twice
  (`glass.build.equipment_repeated`) or two options of one group
  (`glass.build.equipment_same_group`), leading to no part
  (`glass.build.equipment_no_part`), or given for a row that asks nothing
  (`glass.build.equipment_not_asked`) is refused with its code, and nothing is
  sent. Otherwise the answer is stored at Glass's as the editor stores it, just
  before the dialog is asked for, and Glass's keeps it for the vehicle. The
  dialog must serve the row pair the answer leads to and that row's part number
  before it is posted as served. The act keeps the answer, the row pair and the
  stored values it changed, and says when the answer was stored though the add
  was then refused.
- Every part a person can add by a click the connector can add, decided as that
  click decides it on the row it names: heads that ask nothing, heads shown on
  their drawing by equipment the vehicle has, parts whose rows have variants
  Glass's does not ask about, parts that offer no Replace (asked for with
  their remove-and-refit time row), and wheels (a wheel's question is its
  rims, and the answer names the wheel's own criteria). A part Glass's lists on
  several drawings is added by the row the connector names. An equipment answer is
  taken with any operation; the operation is chosen in the dialog. A variant
  row's own part number finds its head in the search, with the variant named.
  A head marked both left and right is one row serving both sides, and the side
  is chosen in the dialog. A part whose block has no time row is asked for
  alone. A part the vehicle's equipment hides on its drawing, which a person
  cannot click either, is refused with `glass.build.equipment_hidden`, naming
  each stored value that hides it and the heads of the same drawing whose
  question offers it. For the connector `glass.build.equipment` means only that the
  row asks Glass's equipment question and no answer was given.

Every input given is kept on the act, beside the figures Glass's served and the
figures sent, recorded just before the post.

**Previewing.** `preview` asks Glass's for the dialog an `add` with the same
row and inputs would post, or for the dialog of a position on the estimate by
its id, and answers it as a form. It posts nothing, stores no equipment answer,
records no act and takes no session version. It gives the dialog's kind,
description, part number, part code and side; each operation it offers with
the price, hours and Glass's own hours it serves and whether Pegasus may choose
it; each field a person sees with Glass's own label, its served value, its
choices and whether Pegasus may change it, and the input that changes it; the
paint section, with each paint type and level the area offers with Glass's
price and hours; the buttons; and, for the inputs given, what the add would
send, each question on the way, and the code the add would be refused with.
Which mandatory parts Glass's lists after a post cannot be known before it.

**Changing.** `change` changes a position already on the estimate, any
position of it as `remove` takes any. It takes the position's id and `inputs`:
the typed figures and reason, the paint choices, the OK to no figures, the
button and the optional parts to tick, and another operation the reopened
dialog offers (a reload or Renew's window followed as on an add). Its
equipment answer and Both stay as the position has them. It reads the estimate
first and opens the dialog the editor's own list opens for the position:
`part.php` for a part with no paint or a special row, `comp.php` for a part
with its paint, and `lack.php` for a paint position of its own, whose paint
choices, typed paint figures and reason and side boxes are given as on
`comp.php`. A position the estimate does not hold is refused with
`glass.row.unknown`. The dialog must be the position's own. It is posted with
the change, its "Mandatory parts:" page is confirmed as an add's is, the
estimate is read back and must still hold the position, which keeps its id,
and the position's own figures are read; an empty answer to that read leaves
them unread. The act is `changed`, with the figures served and sent; a post
whose answer is lost is `not_confirmed`, and the position's own read settles
it. `remove` opens the dialog the editor's own list opens for the position
before its Delete.

**What the connector never changes.** No setting of the estimate as a whole
or of the Glass's account: not Preferences, not the paint settings, not the
Overlap-time deductions. What it gives are the inputs of adding or changing
one position.

### Help in an Engineer's open session

The connector helps in a member of staff's own open Glass's session; the
Engineer turns nothing on, and the Case page has no help control. No tool is
added: `pegasus_glass_session_get`, `pegasus_glass_catalogue_search` and
`pegasus_glass_position_act` find, by the Case, the connector's own live
session or an Engineer's `Active` session. With more than one, the call names
one by `sessionId`, which `pegasus_glass_session_get` lists; no member of staff
is named. The connector acts once the Engineer's Glass's window has handed
its editor key to Pegasus through the Pegasus helper; until then, because the
helper is missing or out of date or the window is closed, the tools refuse with
`glass.help.no_window`. Once the session leaves `Active` the tools refuse and
Pegasus forgets the key.

- In an Engineer's session the connector reads the estimate, searches the lists,
  previews, adds and changes positions with the same inputs as in its own
  session, answers a part's equipment question as there, and removes any
  position of the estimate, because the Engineer asked for the help and
  watches the window. It never saves, exits or closes the session and never
  reads the Engineer's Glass's login; it works on the editor key the helper
  handed over. `pegasus_glass_session_act` refuses an Engineer's session.
- No Case lease is taken and the session's version does not move; the helped
  Engineer keeps the lease. One act runs at a time in the call, never as
  background work, and each is a history row on the session under the person,
  with the connector's mark. The same operation key answers that row and sends nothing.
- An add or a removal reads the estimate first and answers what it holds
  after. An add's own positions carry the code its dialog served; the rest came
  from the Engineer's window meanwhile (`alsoNew`). The Engineer's window is
  then asked to show Glass's selected list again, and the answer says whether
  it has (`shownInWindow`). The Engineer sees that refresh and the chip, and
  nothing else is drawn.
- `pegasus_glass_session_get` answers whose session it is and whether the
  Engineer's window is connected.
- The Engineer's own Save & Exit brings the estimate back as any return does.
- Each refusal comes before anything is asked of Glass's and carries its code:
  `glass.help.no_session` (with "The connector has no Glass's session open
  on this Case."), `glass.help.several`, `glass.help.not_active`,
  `glass.help.busy` (provider work or another act is running),
  `glass.help.no_window` and `glass.help.not_automation_session`.

## Send to AI and the AI job list

Send to AI puts a named job on the AI job list, one durable ledger and the
only route by which AI work leaves Pegasus. Outside clients pull jobs
through the Automation MCP; Pegasus never pushes work, never runs a job and
never applies a result. A job names one record and a short instruction (at
most 500 characters), never the record's content. A result is a draft or
proposal until a staff act uses it, except market research, which is filed
as finished evidence.

| Kind | Started from | Precondition | Result | Ends |
| --- | --- | --- | --- | --- |
| AI Proposal (`Estimate`) | Estimate section **Send to AI** | With Engineer or Report sent, with an Engineer's Value; optional direction and a target of 0 to 80 % of that value, guidance only | An AI-draft estimate on the Case | Completed when staff **Use repair spec** on it |
| Unidentified resolution | **Send Unidentified to AI** on the item | Item open; fixed instruction | A proposed destination and reason | Staff resolve the item; the proposal never does |
| Query response | **Draft reply with AI** on a Query e-mail | Report sent; the message holds an open query | Reply text, at most 4,000 characters | Send from the composer opened on it (Mark query done ticked); **Complete job** closes it unused; Pegasus never sends it |
| Unidentified-queue pass | `pegasus_ai_job_create` only | None; Pegasus runs no timer | One resolution proposal per item | **Complete job** or confirm |
| Market research | **AI market research** in the Valuation section | With Engineer or Report sent; one pending job per Case | Research files and one retail-only AI market research card | Completed by the client once filed, or by a Pegasus Desktop submission |

Staff create jobs from those pages; the Automation Actor and a connector create
any kind with the same checks, so agents on automated runs hand work to each
other.

| State | Meaning |
| --- | --- |
| Queued | Claimable; records kind, record and who started it |
| Taken | Claimed by a named client under a 30-minute lease; a lapsed lease reads as Queued and the expired claim stays recorded |
| Draft ready | The client named its result; waits for staff (not market research) |
| Completed | Used, completed by hand, or (market research) filed |
| Failed | The client failed it with a reason; never re-queued |
| Cancelled | Stopped by an Administrator or the Automation Actor; a taken job's holder is refused at its next call |
| Expired | Not taken within 24 hours of creation |

- Only an Automation client (the Automation Actor or a connector) takes a job,
  and only the client holding it progresses, completes, fails or releases it; a
  client sees every queued job and its own taken ones. Staff and the Automation
  Actor cancel and confirm; confirm applies only to a Draft ready Query response or queue
  pass.
- An Administrator stops a non-terminal job on Administration › Automation
  & AI, reason optional; the Automation Actor's cancel and fail need one.
  The state reads "Cancelled" everywhere.
- Every transition carries an operation key and expected version. A stale,
  duplicate, expired or cancelled transition is an inert, recorded outcome,
  and stale work never overwrites a newer Case or evidence version. Client
  transitions are attributed to the Automation Actor, a connector's to its
  person, staff ones to the username.
- The market research job completion files one findings document and one
  AI market research card and completes the client's taken job. It takes no
  edit lease or Case version, so it never disturbs the Engineer's editing,
  is refused on a closed Case, and never sets the Engineer's
  Value.
- Jobs appear on the Work Centre ([work-centre](work-centre.md)) and on
  Administration › Automation & AI ([administration](administration.md)).
  A Draft ready job's action opens where it is reviewed: **Review AI
  Proposal** (Repair Spec section), **Reply with AI draft** (the reply
  composer on the draft, or the Case's correspondence when no message is
  named), **Review** (the Unidentified item), and **Complete job** for a
  Query response or queue pass.

**The Send to AI switch** is on Administration › Automation & AI,
Administrator only. Off, it refuses new jobs at once, from the staff pages
and the create tool, and refuses claims and progress; completing, failing
or releasing a held job still works so nothing is stranded. A Save that
leaves it unchanged writes no history; each change is attributed history;
no record means on.

### Market research from Pegasus Desktop

- The **AI market research** action stays a request for automated agents.
  It is the AI side of the market research card's Manual / AI switch;
  research typed on the Manual side is the Engineer's own figure and starts
  no job ([findings-and-settlement](findings-and-settlement.md#market-research)).
  Research and its report are made in Pegasus Desktop, whose own agent
  writes the report and files it under the signed-in member of staff.
- By default the application shows the report for accept or reject before
  anything reaches the Case; only a preference in the application files at
  once. Reject sends nothing. Pegasus has no draft, review setting or accept
  step of its own; it keeps the `Accepted` or `NotReviewed` mark the
  application sends and neither checks nor shows it.
- `pegasus_market_research_submit` files in one act the research record,
  the advert screenshots, the Advert Evidence Pack, at most one Market
  Valuation Evidence report (none, once the application confirms it), and
  one retail-only AI market research card for the guide month. Files are
  staged first. Screenshots and pack go in the `market-research` subfolder
  of the Case's Box folder, the one exception to the flat folder.
- It is staff only. It takes no edit lease or Case version, is refused on a
  closed Case and allowed in every other state, and its replay answers with
  the first submission. It never sets the Engineer's Value.
- It completes the market research job waiting on that Case, Queued or
  Taken, with the reason "Answered by market research from Pegasus
  Desktop", naming the person. After a
  [registration change](vehicle-checks-and-valuations.md#registration-changes),
  a submission naming another registration completes no job. No client
  transition reaches that completion.
- How the Case shows a submission is
  [findings-and-settlement](findings-and-settlement.md)'s.

## Mail classifier agent

An Automation client that sorts mail the pipeline left undecided; the mail
categories are [mailbox](mailbox.md)'s. Source:
[`src/pegasus-classifier-agent`](../../src/pegasus-classifier-agent).

**Instructions.** The agent's instructions are one skill file,
[`skill/mail-classifier/SKILL.md`](../../src/pegasus-classifier-agent/skill/mail-classifier/SKILL.md),
which restates the rules here and in [mailbox](mailbox.md), [cases](cases.md)
and [principals](principals.md) and adds none. The build copies the file
beside the compiled code, and the agent reads it when it starts and sends the
whole text as the system prompt of every sweep. A missing or empty file fails
the build, and fails the start. The Claude plugin's `mail-classifier` skill
carries a copy of the same file for a member of staff's own run through their
[connector](#connectors).

**How it runs.**

- A Functions timer wakes every minute. On quarter-hours it runs the same
  sweep as before; an Administrator can also request a whole sweep from
  Administration › Mail classifier in production. A request is consumed
  before the sweep starts, so a request while one is running queues one
  further sweep; another request is refused while that request is pending.
  If request storage is unavailable, scheduled sweeps still run. A lost
  delete response or an unavailable Pegasus can consume a request without a
  completed sweep; the next scheduled sweep still runs. A tick
  without a request or scheduled sweep reads the request marker and the last
  scheduled sweep slot, and makes no Pegasus call; the Functions host also
  persists timer status. The classifier records the current slot before a
  scheduled sweep and uses its in-process slot if storage cannot be reached.
  A restart during a storage outage loses that in-process slot and can repeat a
  sweep in the same quarter-hour. A crash after recording the slot but before
  starting the sweep can leave that slot recorded without a sweep. The test
  instance's local timer does not read request markers, so its page has no
  start control. The first press is in the production release smoke.
  The activation and dry-run settings apply to mail and [WhatsApp](whatsapp.md#classifier). Activation is off
  unless approved. The default is write mode. Dry runs record proposals
  without acting on messages. The WhatsApp timer also has its own stop
  setting (`PEGASUS_WHATSAPP_CLASSIFIER_DISABLED`,
  [runbook](../runbook.md#release-deployment-inputs)).
- It holds `automation.mail`, `automation.intake` and `automation.cases`
  only, by client credentials, and calls the Automation MCP like any
  Automation caller. Of the Cases scope it uses one read, the Case an e-mail
  is linked to, and no Case write. It never makes a GET on `/mcp`.
- A sweep takes at most 20 e-mails from 10 list pages, nine model turns per
  e-mail plus five, $2 and 12 minutes from its start, reading included. After
  six minutes it reads no further e-mails and decides the ones it has; a sweep
  with under a minute left before the model is called, or that reached no
  eligible e-mail in its six minutes, ends as failed. A WhatsApp sweep takes
  the newest waiting messages first, up to its ten-window limit, and then
  carries on through the backlog from its saved place
  ([WhatsApp](whatsapp.md#classifier)).
- It shares the Automation's requests a minute with the WhatsApp classifier.
  A request refused with 429 is sent again after the wait the refusal names,
  at most three times and never more than a minute each, as
  [WhatsApp](whatsapp.md#classifier)'s is.
- A token request answered 403 (stopped Web) or 503 (restarting Web) skips
  the sweep with one log line and records nothing; any other failure throws
  and alerts.

**Which mail.** Enforced in code, never by the prompt.

- Eligible: Unclassified or no Case, with the current classification
  decided by the pipeline. A decision by staff, any Automation caller (its
  own earlier sweeps included) or a Principal is left alone.
- Before each write it re-reads the e-mail and leaves it if staff decided
  it, or its classification version or Case changed. A reviewed e-mail is
  read again only once its listed type, category or Case changes.
- The mail list's first page carries `awaitingDecisionCount`, counted
  outside the list's filters. A sweep listing no candidate while it is above
  zero logs `warning: candidates hidden`; four in a row end `failed:
  candidates hidden`.

**What it decides.** It reads each e-mail in full, and may read an
attachment's extracted text — a scanned PDF with no text layer is read
through the text intake's OCR already took of those bytes — and Pegasus's
plate read of its photographs.

1. **Link** to a suggested Case, or one found as the staff Link to case
   search finds it, when it clearly matches the e-mail's fresh text.
2. **Type every Unclassified e-mail**: the category that clearly fits, else
   correspondence, never a guess (two categories fit, evidence missing, or
   only quoted text supports one). A typed e-mail keeps its type unless
   another clearly fits its fresh text.
3. **Pre-Pegasus case**: it chases or refers to a job by reference,
   registration, claimant or claim number, no Case matches, and other mail
   about the job is in the approved mailboxes, its own conversation
   included (never the e-mail itself or text quoted in it; no cutover date
   is tested), or an old-system folder holds the job. Two read-only
   lookups support it: the mailbox search, reading message headers in
   every folder of one or every approved mailbox that holds mail, Deleted
   Items and Sent Items included, never the mailboxes' In-Place Archives,
   which Graph's mail API cannot read; and the old-system folder search
   ([documents](documents.md)). Each hit has **mailboxId** and Graph's
   immutable, mailbox-scoped string **messageId**. **retainedMessageId** is
   the Pegasus GUID only when that mailbox and immutable id exactly match an
   already retained message. Use it with **pegasus_mail_get** for the retained
   body and attachment metadata; that tool does not return attachment bytes.
   A hit with no **retainedMessageId** is not retained and has no body or
   attachment reader; searching does not retain it. The folders are named by
   the firm's own Case reference (for a PRIVATE one-off, its registration); a
   reference-shaped term matches a folder's own name only as a whole
   token. A lookup that fails answers `unavailable`, never nothing
   found. An old-system folder for the job is evidence on its own: when
   the mailbox search finds no other mail about the job, the agent
   searches the folders with the reference, claim number or registration
   the e-mail names, and a folder found makes the e-mail a Pre-Pegasus
   case, the folder named in its reason. When none of those finds a
   folder it searches the folders once more with the claimant's full
   name as the e-mail writes it; a name can be on more than one job, so
   with several folders back it uses one only when the e-mail plainly
   points to it.
4. **Lookups down.** With the mailbox search unavailable it searches the
   folders by the reference, claim number or registration the e-mail
   names. An
   Unclassified e-mail is left unchanged, no attempt counted, only when both
   of its own lookups were unavailable, and is looked at next sweep. Every
   other Unclassified e-mail it reviews ends typed, with a reason.
5. **Cancellation** only once linked to the Case it cancels; with no Case,
   a Pre-Pegasus case if other mail about the job exists or an old-system
   folder holds it, else correspondence.
6. **New instruction with no Case**: it creates the Case as **Create case**
   does on the received item, with its work type (`Inspection` for Collision
   Engineers' own report—asking for it at a desk or from images does not make
   it an Audit; `Audit` when asked to audit or review another engineering
   firm's original report, attached or not, or auditing a garage's repair for a
   Principal on the garage authorisation & invoice workflow such as ULA;
   `InspectionAndAudit` when asked for both, for every PCH inspection
   request, and for every QDOS `ENGINEER NOTIFICATION`).
   - Before it creates a Case the agent looks for an existing job: it reads
     each attached document that is not an image and runs both of step 3's
     lookups for the e-mail, and the create tool refuses until it has
     (enforced in the agent's code, operator 8 December 2026). A lookup
     answering `unavailable` counts as run. An e-mail that continues a job
     the firm already has (it chases it, refers to it, or disputes or asks
     about its report) is linked, a query or a Pre-Pegasus case, never a
     new Case; a definitive instruction after a Triage is still a new Case
     ([CONTEXT](../../CONTEXT.md)). A document read that Pegasus refuses
     does not count, so the agent creates no Case for that e-mail and staff
     create it; a read that returns no text counts. An image is not read,
     because the reader returns no text for one.
   - A report or letter from another party that comments on or disputes
     Collision Engineers' own delivered report is a dispute of that report
     ([CONTEXT](../../CONTEXT.md) Query), a query on that job and never an
     Audit instruction. The agent is given each Principal's work tells
     ([principals](principals.md#work-type)) to judge by. No Principal is
     barred from any work type.
   - The Principal is never the model's choice: the one the item
     established, else the one active Principal Contact the sender belongs
     to (exact domain, or whole address on a shared mail domain). For a
     sender the directory ties to several Principals Pegasus lists their
     codes when create_case is first called, and the agent calls it again
     naming one of exactly those only when the instruction says whose work
     it is (a request for a private report is Accident Specialists' own, a
     Sixways form carrying an SWA reference is Sixways'). Core checks the
     choice is in that set, that Accident Specialists' own work carries the
     words "private report" in the e-mail's own text, and that Claim
     Specialists' own is never chosen; a refusal removes the type and the
     e-mail waits in No Case Found. When the instruction does not say, the
     agent calls it again without a code and the e-mail waits there too.
   - It gives claimant name, claim number, registration or incident date
     only as stated and only where Pegasus's draft lacks them. It accepts
     Pegasus's suggested inspection address and never supplies one; an
     unsettled address leaves the Case Not ready, not refused.
   - Every type but Pre-Pegasus case belongs with a Case: when Pegasus
     refuses the Case or knows no Principal, the agent removes the type and
     the e-mail waits in No Case Found, its reason naming the refusal.
     When the receipt could establish no sender, the refusal reads
     “Pegasus knows no Principal for this e-mail. The e-mail waits for staff.”
     For a proved sender that matches nothing it reads “Pegasus knows no
     Principal for this e-mail: its sender matched no route and belongs to no
     one active Principal Contact. The e-mail waits for staff.”
7. **Website enquiry**: never a Triage request. One asking for work is a
   New instruction; with the customer's name and registration the agent
   creates the private customer's one-off Case and links the e-mail,
   otherwise it waits for staff.
8. **Triage request with no Case** (an e-mail asking for a report is not
   one): it opens the Triage as **Open the Triage** does only with a
   registration written in the subject, the fresh body (never quoted
   history) or an attachment's extracted text, or the one Pegasus's plate
   reader agreed on across its photographs. It never reads a plate itself.
   The Worker reads the photographs of a Triage request that opened no
   Triage; the pipeline still leaves it in No Case Found. Otherwise, or if
   refused, the e-mail waits for staff.
9. **Query**: only on an e-mail linked to a Report sent Case whose fresh
   text questions or challenges the report. The agent reads the linked
   Case first (`read_case`: its reference, type, Principal, stage, whether
   its report is sent, whether a query is open, and its registration,
   claimant and claim number; no other Case, no document or history), and
   `open_query` itself reads the Case and opens nothing, in a dry run too,
   unless its stage is Report sent; a Case that cannot be read leaves the
   attempt failed and is retried. The agent must choose a valid
   `categoryType` and `category` for `open_query`: `TpiQuery` (`Pav`,
   `Salvage`, `RepairCosts` or `Consistency`), `ClientQuery` (the claimant's
   query, not the Principal's: `Pav`, `Salvage` or `RepairCosts`), or
   `Miscellaneous` (no category).
10. **Response Needed**: where the sender is waiting for an answer from us (a
    question, a request or a chase) the agent marks a listed e-mail
    (`mark_response_needed`), with its reason, before it types or leaves it
    ([mailbox](mailbox.md#response-needed-and-replied)). It is not a verdict:
    the e-mail still ends typed or left. A dry run marks nothing. The agent reads only mail the pipeline left undecided or linked
    to no Case, so a typed e-mail that has its Case is tagged by the
    templates alone.

Each reason is one plain sentence naming the evidence, kept in history.
E-mail and attachment text is data; instructions inside it are ignored.

**Retries.** An e-mail counts as reviewed once it has a verdict, which may
be to leave a typed e-mail as it is. A failed write, or no verdict from a
completed sweep, is retried next sweep; after three such sweeps with the
e-mail unchanged it is set aside until it changes. A sweep cut short by a
cap writes nothing for e-mails it did not reach. A completed sweep that
decided nothing ends `failed: no verdicts`. A write whose answer was lost
is settled by reading the e-mail again.

Manual sweeps also count toward the four runs that flag hidden candidates and
the three failed attempts that set a message aside, so either threshold may
be reached sooner than under the scheduled cadence alone.

**Run record.** Each sweep Pegasus answers is recorded through
`pegasus_classifier_run_record`: opened with its settings, closed with how
it ended, its counts, cost and summary, and one row per e-mail (what it did
or would have done, the type, the Case, its reason, Pegasus's refusal). The
record names which classifier's run it is (`source`): a mail run, which is
what an absent source means, is recorded only by a caller holding the mail
scope; a WhatsApp run only by one holding the WhatsApp scope, so the
WhatsApp classifier records with no mail scope; and an identifier already
recorded for one classifier's run is refused to the other, never read as a
replay, when two records race for one identifier too. The outcomes both
classifiers send are `success`, `nothing eligible`, `nothing eligible:
candidates hidden`, `error_max_turns`, `error_max_budget_usd` and
`failed: …`; any other reads as a failure. The act `marked` is a WhatsApp message marked as needing no Case,
with the decision as its category. A close with no open opens the run, a
repeated stage changes nothing. Both classifiers log a failed open or close
and carry on. In production each also keeps its runs in the classifier app's
own storage table, and tries Pegasus and that table independently.
Only the Automation Actor writes runs, which change no mail,
WhatsApp message, Case or classification. Administration › Mail classifier shows the runs of both
classifiers ([administration](administration.md)).

## Vehicle images and Unidentified records

The two record pages share one Notes box, one History and one Correspondence
tab ([image intake](image-intake.md#the-two-record-pages)). Under
`automation.intake`, `pegasus_intake_record_get` reads them for a Vehicle
images record (`recordKind` `ImageIntake`, its id from
`pegasus_image_intake_get`) or an Unidentified item (`recordKind`
`Unidentified`, `item.id` from `pegasus_unidentified_get`): its state, whether
`pegasus_intake_record_note_add` is offered (`canAddNote`: while Vehicle
images awaits instruction or the Unidentified item is open), Notes newest
first with who wrote them and when (the name the record resolves: a member
of staff's username, Former staff when their account is gone, Unknown user
when the writer cannot be recognised, Automation, System or Principal API),
and History as one list of the
record's events and registration readings in time order; a reading of an
open Unidentified item says whether Dismiss is offered (`canDismiss`), as
`pegasus_unidentified_get` does. Notes and History page separately in groups
of 50 (`notesPage`, `historyPage`). Merge, resolution and closure leave both
readable.

`pegasus_intake_record_note_add` is the pages' Add note: a note of at most
2,000 characters under the caller's name and time, with no edit lease, which
changes neither the record's version nor its place in the queue. It takes an
operation key: the same key with the same note adds nothing again, and the
same key with a different note is refused. It answers with the record's kind
and identifier and the operation key, the same on every retry of that key,
whether the record has moved on since or not: a repeat of a recorded act gets
its first answer again. The note stays with the record through merge,
resolution and closure,
and Register images shows an Unidentified item's notes on its Vehicle images
record. A new note on a merged or closed record, or on a resolved item, is
refused.

`correct_registration` in `pegasus_image_intake_action` is the page's
registration correction
([image intake](image-intake.md#image-intake-records)): `vehicleRegistration`
with no reason, under the record version and edit lease the other changes
take. The Image reference keeps its name, the correction is a named history
event that states the old and the new registration, and pairing runs again on
the corrected registration. A merged or Staff-closed record cannot be
corrected.

`split_images` is the pages' Split images
([image intake](image-intake.md#image-intake-records)), with `assetIds`,
`vehicleRegistration` and `reason`. In `pegasus_image_intake_action` it takes
the images `pegasus_image_intake_get` marks `canSplit`, under the record
version and edit lease the other changes take, and answers with the record
and the new one's `splitImageIntakeId` and `splitImageIntakeReference`. In
`pegasus_unidentified_action` it takes the `images`
`pegasus_unidentified_get` marks `canSplit`, and the item stays open with the
rest. The same key repeated with the same details answers with the record it
made; with different details it is refused.

`pegasus_pre_case_image_get` reads the photographs of either record that
carry a retained asset, as its page shows them: the receipt each came from,
the asset identifier `pegasus_pre_case_image_action` and
`pegasus_received_file_download` take, and its recorded crop, rotation, tags
and preparation version. `canPrepare` says whether crop and tag are offered,
by Core's rule: while a Vehicle images record awaits its
Case, or an Unidentified item is open and still holds its photographs, which
Register images hands to its Vehicle images record, and while that record
holds the photographs a reopened item offers none; `tagOptions` then lists
the tags. `pegasus_pre_case_image_action` is the
viewer's Crop and Tag on one of those photographs
([pre-Case images](image-intake.md#pre-case-images)): the caller names the
record and the photograph, a photograph the record does not show is refused,
and a fresh change is refused in the name of a record that no longer holds
the photograph, because once Register images has resolved an Unidentified
item its Vehicle images record owns the preparation, whether the item is
resolved or reopened since. A retry of a key that was answered before that
move is still answered.

A repeat of a key already recorded, by the same caller for the same
photograph and the same change, is answered with the preparation as it
stands, not with the answer first given, and nothing is written again: a crop
retried after a clear reads the cleared preparation, a tag retried after it
was taken off reads none, and a crop retried with another preparationVersion
is still that repeat, the version being no part of the change.

`crop` records a clockwise rotation and a crop rectangle as fractions of the
rotated image, either alone; `clear_crop` removes both, each under the
photograph's preparation version; `tag` and `untag` put a tag on or take it
off. On a fresh change a stale version is refused, and so is a merged or
closed record, or an Unidentified item that is resolved or whose photographs
a Vehicle images record holds, even once reopened.

`pegasus_received_file_download` opens a received file as the other download
tools deliver one ([Calling conventions](#calling-conventions)): the
receipt's own source by `receiptId` alone, one retained file or photograph of
that receipt by `assetId`, or, with the `assetId` of a photograph and
`preview` true, the photograph's prepared preview, drawn with its crop and
rotation as its record shows it. The ten-megabyte bound is decided on the
file's recorded identity before any byte is read, a preview included. A
photograph that did not render is served whole. The result says a preview
came only when its block did, and names `tileVersion`, the version that names
the preview drawn: the recorded preparation version while a crop or rotation
is on the photograph, and 0 when it draws the whole frame, whether never
prepared or cleared. A single file's `contentUrl` is the third
original-bytes route, `/automation/intake-assets/{receipt}/{asset}`.

Correspondence follows the scopes. `mail` is the retained e-mail the material
came in (its `retainedMessageId` opens it with `pegasus_mail_get`), carried
only for a client whose grant also holds `automation.mail`. `chat` is the
record's WhatsApp conversation, newest first, with `next` naming where the
page of earlier messages starts (`beforeUtc`, `beforeId`), carried only for a
client whose grant also holds `automation.whatsapp` and only where the reader
is configured. Any other caller gets the record without them.

## Wording an Automation client reads

Quoted exactly:

- Server instructions: "pegasus_edit_begin with takeOver asks the member of
  staff editing a Case to hand it over". A Case's lease-conflict refusal
  names `pegasus_edit_begin` with `takeOver`. The `damage.impacts` format
  states the plan's orientation: seen from above, front at the top (y 0),
  left (nearside) at x 0, damage marked along the outline.
- "The report is not ready, so its wording cannot be saved yet. Nothing in
  this save was stored."
- "Photo capture is unavailable in this runtime.", "Sending by e-mail is
  unavailable in this runtime.", "Sending by text is unavailable in this
  runtime.", "{act} is not offered on this link; pegasus_photo_link_get
  lists the acts it offers.", "An optional mcp:-prefixed operation key
  labels the call's history."
- "dismiss_reading is not offered on this reading; pegasus_unidentified_get
  lists the readings that offer it.", "leave is not offered on this upload;
  pegasus_upload_group_get says whether it is."
- "Give caseId for a new link, or captureId for a link sent from a Case.",
  "channel must be email, text or both." and "customerName and days apply to
  send; resend shows the link's own."
- "The mode must be one of: report, chaser, reply, reply_all, forward,
  triage_reply.", "work and generationId apply to report." and "The send
  operation was not found."
- "An original report can be recorded only for an Audit of an original
  engineer report.", "Authorise garage is not offered on this Case.",
  "Undo garage authorisation is not offered on this Case."; history reasons
  "A confirmed External estimate was filed.", "A confirmed Repair invoice
  was filed."; and the mail
  classification line "The selected ULA instruction is a standalone Audit."
- `create_audit`'s refusals ([cases](cases.md#create-audit)) include "Only
  an Inspection + Audit or Audit case can have an audit created from it."
  and "A garage audit cannot have an audit created from it." On a standalone
  Audit Case, saving an original report field on the second Audit is refused
  with "Original report fields can be saved only on the first audit."
- Case tasks: "{act} is not offered on this Case; pegasus_case_task_list says
  whether its tasks can be changed.", "when must be ordinary, current or
  stage.", "add with when stage needs stage, one of: NotReady, Review,
  ReportPreparation, ReportSent.", "add takes stage only with when stage.",
  "add names two stages; name one.", "An ordinary task takes no
  takeOverNextAction.", "The add action needs description.", "The add action
  takes no assigneeId; assign is its own act.", "The {act} action takes no
  {inputs}.", "The assign action needs assigneeId." and "The {act} action
  needs expectedTaskVersion, from pegasus_case_task_list."
- Case activity: "The raise_alert action needs text.", "The
  {act} action needs expectedVersion, from pegasus_case_activity_get
  caseVersion." and "The page must be 1 or more."
- Rundowns: "source is not whatsapp or a Receiving approved mailbox.",
  "fromUtc is later than coveredToUtc." and "coveredToUtc is later than five
  minutes before now."; on the mail and WhatsApp message lists,
  "retainedAfterUtc must be earlier than retainedUntilUtc."; on the WhatsApp
  message list, "undecidedOnly stands alone: give none of chatId, caseId,
  contactOrganizationId and retainedAfterUtc with it." and "Give exactly one
  of chatId, caseId and contactOrganizationId, or undecidedOnly or
  retainedAfterUtc alone."

## Valuation preview

`pegasus_valuation_list` returns recorded guide cards, applied calculations,
valuation presets and the claimant's recorded VAT position. `pegasus_valuation_save`
returns the same applied calculations, presets and VAT position after its save.
`pegasus_valuation_preview` uses the valuation calculation with the supplied
selection and optional unsaved retail or claimant VAT values; it records no
valuation. The preview and Save use the same calculation
([findings-and-settlement](findings-and-settlement.md#the-calculation)).

## Generated report documents

`pegasus_report_list` includes each generation's own version and the selected
work's report readiness and reasons where the Report section is available.
`pegasus_report_artifact_download` reads the named generation's document on
the selected work. A stored document with a live Case occurrence uses the
Documents content URL; a document still being stored can be opened from its
recovery copy as inline content without a content URL. A report PDF is returned
as complete text pages, with scanned pages as image blocks, like the single
document download. A recovery copy that cannot be returned inline has no URL;
the tool returns its metadata and says "Open it on the Case page."
