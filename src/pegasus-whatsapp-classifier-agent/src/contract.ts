// Shared contract between the offline WhatsApp replay harness (PR 03),
// Pegasus's Automation MCP WhatsApp classifier endpoints (PR 04), and the
// test-instance WhatsApp classifier runtime (PR 06).
//
// Read DTOs carry only live Pegasus facts; adjudication labels, planner
// proposals and exclusion reasons belong solely to fixture.ts and never cross
// this boundary.

export type WhatsAppContactRole = "principal" | "claim_source" | "repairer";

export type WhatsAppTriageDecision = "NoCaseNeeded" | "PrePegasusCase";

export type WhatsAppTriageDisposition = "Undecided" | WhatsAppTriageDecision;

export interface WhatsAppConfirmedContact {
  organizationId: string;
  name: string;
  role: WhatsAppContactRole;
  principalCodes?: string[];
}

export interface WhatsAppPhotoPlateRead {
  registrations: string[];
  unreadable?: boolean;
  imageIntakeState?: string | null;
  imageIntakeMergedCaseRef?: string | null;
  imageIntakeMergedCaseId?: string | null;
}

export interface WhatsAppWindowMessage {
  messageId: string;
  providerMessageId?: string | null;
  timestampUtc: string;
  fromMe: boolean;
  isCollisionEngineersSender: boolean;
  senderName: string | null;
  senderPhone: string | null;
  messageType: string;
  subtype?: string | null;
  body: string | null;
  caption: string | null;
  fileName: string | null;
  mimeType: string | null;
  revoked: boolean;
  triageDisposition: WhatsAppTriageDisposition;
  linkedCaseIds: string[];
  endedCaseIds: string[];
  registrations: string[];
  quotedRegistrations: string[];
  quotedStanzaId: string | null;
  quotedBody: string | null;
  photoPlateRead?: WhatsAppPhotoPlateRead | null;
  pdfText?: string | null;
  isTarget: boolean;
}

export interface WhatsAppCandidateCase {
  caseId: string;
  caseReference: string;
  registration: string | null;
  claimant: string | null;
  claimNumber: string | null;
  principalCode: string | null;
  caseType: string | null;
  state: string;
  archived: boolean;
  isTriage: boolean;
  receivedAtUtc?: string | null;
}

/** Header for one eligible undecided chat window; carries no adjudication data. */
export interface WhatsAppWindowSummary {
  windowId: string;
  chatId: string;
  chatName: string;
  chatIsGroup: boolean;
  auditCategory: string | null;
  confirmedContacts: WhatsAppConfirmedContact[];
  targetMessageIds: string[];
  messageCount: number;
  latestTargetUtc: string | null;
}

/** Full context for one chat window (±5 surrounding messages, plate reads, PDF text, candidate open Cases). */
export interface WhatsAppWindowDetail {
  summary: WhatsAppWindowSummary;
  messages: WhatsAppWindowMessage[];
  candidateCases: WhatsAppCandidateCase[];
}

export interface WhatsAppEligibleWindowPage {
  items: WhatsAppWindowSummary[];
  awaitingDecisionCount: number;
}

/**
 * Link arguments for pegasus_whatsapp_link_case.
 * Follow-on options (fileAs, recordChase, openQuery) are deliberately absent:
 * the classifier links messages only.
 */
export interface WhatsAppLinkCaseArgs {
  caseId: string;
  messageIds: string[];
  reason: string;
  operationKey: string;
}

export interface WhatsAppLinkCaseResult {
  caseId: string;
  caseReference: string;
  linkedMessageIds: string[];
  alreadyLinkedMessageIds: string[];
  refusedMessageIds: string[];
  replayed: boolean;
  operationKey: string;
}

export interface WhatsAppMarkNoCaseArgs {
  messageIds: string[];
  decision: WhatsAppTriageDecision;
  reason: string;
  operationKey: string;
}

export type WhatsAppMarkOutcome =
  | "Marked"
  | "AlreadyMarked"
  | "AlreadyLinked"
  | "NotFound"
  | "Revoked";

export interface WhatsAppMarkedItem {
  messageId: string;
  outcome: WhatsAppMarkOutcome;
}

export interface WhatsAppMarkNoCaseResult {
  items: WhatsAppMarkedItem[];
  markedCount: number;
  replayed: boolean;
  operationKey: string;
}

// Run recording shapes aligned with Pegasus.Core.Operations.ClassifierRuns
// and pegasus_classifier_run_record so PR 04 and PR 06 reuse the same recorder.

export type RunAction =
  | "classified"
  | "linked"
  | "left"
  | "left_for_staff"
  | "deferred"
  | "failed"
  | "set_aside"
  | "not_reached";

export interface RunItem {
  messageId: string;
  action: RunAction;
  category?: string;
  caseId?: string;
  caseReference?: string;
  reason?: string;
  refusal?: string;
  at?: string;
}

export interface RunFacts {
  dryRun: boolean;
  model: string;
  batch: number;
  scanPages: number;
  maxBudgetUsd: number;
  agentVersion: string;
}

export interface RunResult {
  outcome: string;
  eligible: number;
  awaitingDecision: number;
  candidatesHidden: boolean;
  hiddenRuns: number;
  verdicts: number;
  failed: number;
  deferred: number;
  turns: number;
  costUsd: number;
  durationMs: number;
  error?: string;
  summary?: string;
  items: RunItem[];
}

export type RunRecord = {
  runId: string;
  stage: "open" | "close";
  operationKey: string;
  facts: RunFacts;
  result?: RunResult;
};

export interface RunRecorded {
  runId: string;
  stage: string;
  isReplay: boolean;
  startedAtUtc: string;
  finishedAtUtc: string | null;
  correlationId: string;
}

/** Port implemented by FixtureWhatsAppPegasus (PR 03) and the live MCP client (PR 06). */
export interface WhatsAppClassifierPegasus {
  listEligibleWindows(limit?: number): Promise<WhatsAppEligibleWindowPage>;
  getWindow(windowId: string): Promise<WhatsAppWindowDetail | null>;
  searchCases(query: string, limit?: number): Promise<WhatsAppCandidateCase[]>;
  getCase(caseId: string): Promise<WhatsAppCandidateCase | null>;
  linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult>;
  markNoCase(args: WhatsAppMarkNoCaseArgs): Promise<WhatsAppMarkNoCaseResult>;
  recordRun(record: RunRecord): Promise<RunRecorded>;
}
