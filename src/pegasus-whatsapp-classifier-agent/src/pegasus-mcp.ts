import { cachedToken, RateLimitedRequestTimeoutMs, sendWaitingOutRateLimit } from "@pegasus/classifier-common";
// Live Pegasus Automation MCP client for the WhatsApp classifier runtime (PR 06),
// aligned byte-for-byte with Pegasus's C# MCP serializers (WhatsAppMcpTools.cs,
// CaseMcpTools.cs, AutomationFileContent.cs, ClassifierRunMcpTools.cs) and
// PR 04 (#2520 / #2523).
//
// Scopes requested: "automation.whatsapp automation.cases" only.
// Permitted write calls: pegasus_whatsapp_link_case (with eligibleOnly=true,
// expectedVersions, and NO follow-ons) and pegasus_whatsapp_mark_no_case
// (with eligibleOnly=true, expectedVersions), plus pegasus_classifier_run_record
// with facts.source = "whatsapp".

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import { assertSameOrigin, type WhatsAppClassifierConfig } from "./config.js";
import type {
  RunRecord,
  RunRecorded,
  WhatsAppCandidateCase,
  WhatsAppClassifierPegasus,
  WhatsAppConfirmedContact,
  WhatsAppContactRole,
  WhatsAppEligibleWindowPage,
  WhatsAppLinkCaseArgs,
  WhatsAppLinkCaseResult,
  WhatsAppLinkMessageOutcome,
  WhatsAppMarkNoCaseArgs,
  WhatsAppMarkNoCaseResult,
  WhatsAppMarkOutcome,
  WhatsAppPlateReadDetail,
  WhatsAppTriageDisposition,
  WhatsAppWindowDetail,
  WhatsAppWindowMessage,
  WhatsAppWindowSummary,
} from "./contract.js";
import {
  isExcludedAuditCategory,
  isIneligibleMessageType,
  isUsablePlateRead,
  normalizeUniqueMessageIds,
} from "./guardrails.js";
import { messageFingerprint } from "./reviewed.js";

export const RequiredWhatsAppScopes = "automation.whatsapp automation.cases";

const WindowHalfSpan = 5;
const MaxPdfDownloadsPerWindow = 4;
const MaxCandidateSearchTerms = 4;

export class PegasusUnavailableError extends Error {
  constructor(readonly status: number) {
    super(`The Pegasus token request failed with ${status}.`);
    this.name = "PegasusUnavailableError";
  }
}

export class EvidenceUnavailableError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "EvidenceUnavailableError";
  }
}

export class PegasusRefusalError extends Error {
  constructor(message: string) {
    super(message);
    this.name = "PegasusRefusalError";
  }
}

const ServerFaultSentence = "the automation action failed.";
const FileNotHeldRefusal = "the message has no file pegasus holds";
const McpErrorPrefix = /^An error occurred invoking '[^']*'(?::\s*([\s\S]*))?$/;

/**
 * Safe default is a fault (plain Error, counted only when another window was
 * read in the same sweep): an answer is a refusal only when the server's
 * prefix is followed by a colon and a non-empty sentence other than the
 * generic fault sentence.
 */
function isPegasusRefusalText(text: string): boolean {
  const match = McpErrorPrefix.exec(text.trim());
  if (!match) {
    return false;
  }
  const sentence = (match[1] ?? "").trim();
  return sentence.length > 0 && sentence.toLowerCase() !== ServerFaultSentence;
}

export interface McpToolCallResponse {
  structuredContent?: unknown;
  content?: readonly { type?: string; text?: string }[];
  isError?: boolean;
}

/** Injectable low-level MCP tool invoker so unit tests exercise the full wire adapter without network. */
export interface McpToolInvoker {
  connect(): Promise<void>;
  close(): Promise<void>;
  callTool(name: string, args: Record<string, unknown>): Promise<McpToolCallResponse>;
}

export type HttpFetch = (input: string | URL, init?: RequestInit) => Promise<Response>;

function isRedirectResponse(response: Response): boolean {
  return response.type === "opaqueredirect" || (response.status >= 300 && response.status < 400);
}

function urlOfFetchInput(input: string | URL): URL {
  return input instanceof URL ? input : new URL(input);
}

export class StreamableHttpMcpInvoker implements McpToolInvoker {
  private readonly allowedOrigin: string;
  private readonly fetchImpl: HttpFetch;
  private token: { value: string; expiresAt: number } | undefined;
  private client: Client | undefined;

  constructor(
    private readonly config: Pick<WhatsAppClassifierConfig, "mcpUrl" | "tokenUrl" | "clientId" | "clientSecret" | "provisionedOrigin">,
    fetchImpl: HttpFetch = (input, init) => fetch(input, init),
    private readonly wait?: (milliseconds: number) => Promise<void>,
  ) {
    const { mcp } = assertSameOrigin(config.mcpUrl, config.tokenUrl, config.provisionedOrigin);
    this.allowedOrigin = mcp.origin.toLowerCase();
    this.fetchImpl = fetchImpl;
  }

  /**
   * Creates the authorized, redirect-blocking fetch wrapper used by MCP transport requests.
   * It waits out a rate refusal (sendWaitingOutRateLimit).
   */
  createAuthorizedFetch(): HttpFetch {
    return async (url, init) => {
      if (init?.method === "GET") {
        return new Response(null, { status: 405 });
      }
      const target = urlOfFetchInput(url);
      if (target.origin.toLowerCase() !== this.allowedOrigin) {
        throw new Error(
          `Refused Pegasus MCP request to unauthorized origin '${target.origin}' (expected '${this.allowedOrigin}').`,
        );
      }
      return await sendWaitingOutRateLimit(async () => {
        const headers = new Headers(init?.headers);
        headers.set("Authorization", `Bearer ${await this.accessToken()}`);
        const response = await this.fetchImpl(url, { ...init, headers, redirect: "manual" });
        if (isRedirectResponse(response)) {
          throw new Error(
            `Refused HTTP ${response.status} redirect on Pegasus MCP request to prevent credential leakage.`,
          );
        }
        return response;
      }, init?.body, this.wait);
    };
  }

  async connect(): Promise<void> {
    const transport = new StreamableHTTPClientTransport(new URL(this.config.mcpUrl), {
      fetch: this.createAuthorizedFetch(),
    });
    this.client = new Client({ name: "pegasus-whatsapp-classifier-agent", version: "1.0.0" });
    await this.client.connect(transport, { timeout: RateLimitedRequestTimeoutMs });
  }

  async close(): Promise<void> {
    await this.client?.close();
  }

  async callTool(name: string, args: Record<string, unknown>): Promise<McpToolCallResponse> {
    if (!this.client) {
      throw new Error("Pegasus MCP client is not connected.");
    }
    const result = await this.client.callTool(
      { name, arguments: args },
      undefined,
      { timeout: RateLimitedRequestTimeoutMs },
    );
    return {
      structuredContent: result.structuredContent,
      content: Array.isArray(result.content)
        ? (result.content as { type?: string; text?: string }[])
        : undefined,
      isError: result.isError === true,
    };
  }

  async accessToken(): Promise<string> {
    const cached = cachedToken(this.token, Date.now());
    if (cached !== undefined) {
      return cached;
    }
    const target = new URL(this.config.tokenUrl);
    if (target.origin.toLowerCase() !== this.allowedOrigin) {
      throw new Error(
        `Refused Pegasus token request to unauthorized origin '${target.origin}' (expected '${this.allowedOrigin}').`,
      );
    }
    const form = new URLSearchParams({
      grant_type: "client_credentials",
      client_id: this.config.clientId,
      client_secret: this.config.clientSecret,
      scope: RequiredWhatsAppScopes,
    });
    const response = await sendWaitingOutRateLimit(() => this.fetchImpl(this.config.tokenUrl, {
      method: "POST",
      redirect: "manual",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: form,
    }), form, this.wait);
    if (isRedirectResponse(response)) {
      throw new Error(
        `Refused HTTP ${response.status} redirect on Pegasus token request to prevent credential leakage.`,
      );
    }
    if (response.status === 403 || response.status === 503) {
      throw new PegasusUnavailableError(response.status);
    }
    if (!response.ok) {
      throw new Error(`The Pegasus token request failed with ${response.status}.`);
    }
    const body = (await response.json()) as { access_token?: unknown; expires_in?: unknown };
    if (
      typeof body.access_token !== "string"
      || body.access_token.length === 0
      || typeof body.expires_in !== "number"
      || !Number.isFinite(body.expires_in)
      || body.expires_in <= 0
    ) {
      throw new Error("Pegasus token response did not contain a valid access_token and expires_in.");
    }
    this.token = { value: body.access_token, expiresAt: Date.now() + body.expires_in * 1000 };
    return this.token.value;
  }
}

// Exact C# MCP wire shapes (camelCase via AutomationMcpExtensions.ToolJson).

interface WireCursor {
  beforeUtc: string;
  beforeId: string;
}

interface WireMessageRow {
  messageId: string;
  providerMessageId?: string | null;
  chatId: string;
  chatName?: string;
  chatIsGroup?: boolean;
  fromMe?: boolean;
  isCollisionEngineersSender?: boolean;
  senderName?: string | null;
  senderPhone?: string | null;
  timestampUtc: string;
  messageType: string;
  body?: string | null;
  caption?: string | null;
  fileName?: string | null;
  mimeType?: string | null;
  fileSize?: number | null;
  hasFile?: boolean;
  fileKept?: boolean;
  revoked?: boolean;
  quotedBody?: string | null;
  quotedStanzaId?: string | null;
  registrations?: string[];
  quotedRegistrations?: string[];
  cases?: { caseId: string; caseReference?: string }[];
  endedLinks?: { caseId: string }[];
  decision?: string;
  version?: number;
}

interface WireThreadMessage {
  message: WireMessageRow;
  receipts?: readonly unknown[];
}

interface WireMessageListToolResult {
  messages: WireMessageRow[];
  next?: WireCursor | null;
}

interface WireContactChip {
  linkId?: string;
  organizationId: string;
  contactName: string;
  contactRole: string;
  state: string;
}

interface WireChatRow {
  chatId: string;
  name: string;
  isGroup: boolean;
  contacts?: WireContactChip[];
}

interface WireChatHeader {
  chat: WireChatRow;
  version?: number;
  groupDescription?: string | null;
  auditSeedCategory?: string | null;
  autoIngestImagesOverride?: boolean | null;
  members?: readonly unknown[];
}

interface WireChatToolResult {
  chat: WireChatHeader;
  messages?: WireThreadMessage[];
  next?: WireCursor | null;
}

interface WireMessageWindow {
  chatId: string;
  chatName?: string;
  targetMessageId?: string;
  messages: WireThreadMessage[];
  plateReads?: Record<string, WhatsAppPlateReadDetail[]>;
}

interface WireMediaToolResult {
  messageId: string;
  fileName: string;
  mediaType: string;
  contentLength: number;
  sha256: string;
  contentIncluded: boolean;
  notice?: string | null;
  correlationId?: string;
}

interface WireCaseSearchToolItem {
  caseId: string;
  reference: string;
  auditReference?: string | null;
  caseType: string;
  principal: string;
  state: string;
  engineerId?: string | null;
  registration?: string | null;
  claimant?: string | null;
  claimNumber?: string | null;
  receivedAtUtc?: string | null;
  origin?: string;
  hasOpenQuery?: boolean;
  isTriage?: boolean;
}

interface WireCaseSearchToolResult {
  items: WireCaseSearchToolItem[];
  nextCursor?: string | null;
  limit?: number;
  correlationId?: string;
}

interface WireCaseGetToolResult {
  summary: WireCaseSearchToolItem;
}

interface WireLinkedMessageToolItem {
  messageId: string;
  outcome: string;
}

interface WireLinkToolResult {
  caseId: string;
  linked: number;
  alreadyLinked: number;
  followOn?: string | null;
  documentOccurrenceId?: string | null;
  alreadyDone?: boolean | null;
  queryId?: string | null;
  operationKey: string;
  left?: number;
  messages?: WireLinkedMessageToolItem[] | null;
}

interface WireMarkedToolItem {
  messageId: string;
  outcome: string;
}

interface WireMarkToolResult {
  messages: WireMarkedToolItem[];
  marked: number;
  operationKey: string;
}

interface AnchorMembership {
  windowId: string;
  chatId: string;
  anchorMessageId: string;
  targetMessageIds: string[];
  headerError?: string;
}

export class PegasusWhatsAppClient implements WhatsAppClassifierPegasus {
  private readonly invoker: McpToolInvoker;
  private readonly chatCache = new Map<string, WireChatHeader>();
  private readonly anchorsByWindowId = new Map<string, AnchorMembership>();

  constructor(
    configOrInvoker:
      | Pick<WhatsAppClassifierConfig, "mcpUrl" | "tokenUrl" | "clientId" | "clientSecret" | "provisionedOrigin">
      | McpToolInvoker,
  ) {
    this.invoker = "callTool" in configOrInvoker
      ? configOrInvoker
      : new StreamableHttpMcpInvoker(configOrInvoker);
  }

  connect(): Promise<void> {
    return this.invoker.connect();
  }

  close(): Promise<void> {
    return this.invoker.close();
  }

  /**
   * Lists eligible undecided target anchors in strict server keyset order
   * (timestampUtc DESC, messageId DESC). Never drops eligible rows past limit
   * while advancing past them: when capped by limit, nextCursor points at the
   * exact last emitted row so the next page resumes at the immediately following row.
   */
  async listEligibleWindows(
    limit = 100,
    cursor?: { beforeUtc: string; beforeId: string } | null,
  ): Promise<WhatsAppEligibleWindowPage> {
    const raw = await this.call<WireMessageListToolResult>("pegasus_whatsapp_message_list", {
      undecidedOnly: true,
      take: 100,
      ...(cursor ? { beforeUtc: cursor.beforeUtc, beforeId: cursor.beforeId } : {}),
    });

    if (!Array.isArray(raw.messages)) {
      throw new Error("pegasus_whatsapp_message_list returned an invalid payload (missing messages array).");
    }
    const serverNext = parseOptionalCursor(raw.next, "pegasus_whatsapp_message_list.next");

    const effectiveLimit = Math.max(1, limit);
    const summaries: WhatsAppWindowSummary[] = [];

    for (let index = 0; index < raw.messages.length; index++) {
      const row = assertValidMessageRow(raw.messages[index], `pegasus_whatsapp_message_list.messages[${index}]`);
      if (row.revoked === true) {
        continue;
      }
      if (isIneligibleMessageType(row.messageType)) {
        continue;
      }
      const disposition = parseDisposition(row.decision, `message ${row.messageId}`);
      if (disposition !== "Undecided") {
        continue;
      }
      if ((row.cases?.length ?? 0) > 0 || (row.endedLinks?.length ?? 0) > 0) {
        continue;
      }

      let header: WireChatHeader | null = null;
      let headerError: string | undefined;
      try {
        header = await this.loadChatHeader(row.chatId);
      } catch (error) {
        // A failed read is left for getWindow, which reads the header again.
        if (error instanceof EvidenceUnavailableError) {
          headerError = error.message;
        }
      }

      if (header && isExcludedAuditCategory(header.auditSeedCategory)) {
        continue;
      }

      const windowId = `wa:${row.messageId}`;
      const anchorCursor = { beforeUtc: row.timestampUtc, beforeId: row.messageId };
      const anchorFingerprint = messageFingerprint({
        messageId: row.messageId,
        version: row.version,
        triageDisposition: disposition,
        linkedCaseIds: (row.cases ?? []).map((c) => c.caseId),
        endedCaseIds: (row.endedLinks ?? []).map((c) => c.caseId),
        revoked: false,
      });

      this.anchorsByWindowId.set(windowId, {
        windowId,
        chatId: row.chatId,
        anchorMessageId: row.messageId,
        targetMessageIds: [row.messageId],
        ...(headerError !== undefined ? { headerError } : {}),
      });

      summaries.push({
        windowId,
        chatId: row.chatId,
        chatName: header?.chat.name ?? row.chatName ?? row.chatId,
        chatIsGroup: header?.chat.isGroup ?? row.chatIsGroup ?? false,
        auditCategory: header?.auditSeedCategory ?? null,
        confirmedContacts: header ? confirmedContactsOf(header) : [],
        targetMessageIds: [row.messageId],
        messageCount: 1,
        latestTargetUtc: row.timestampUtc,
        anchorCursor,
        anchorFingerprint,
      });

      if (summaries.length >= effectiveLimit && index < raw.messages.length - 1) {
        return {
          items: summaries,
          // Pegasus WhatsApp list does not report a backlog total; #2523 specifies 0 for WhatsApp.
          awaitingDecisionCount: 0,
          nextCursor: anchorCursor,
        };
      }
    }

    return {
      items: summaries,
      awaitingDecisionCount: 0,
      nextCursor: serverNext,
    };
  }

  async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
    const known = this.anchorsByWindowId.get(windowId);
    if (known?.headerError) {
      throw new EvidenceUnavailableError(
        `Chat header unavailable for window ${windowId}: ${known.headerError}`,
      );
    }

    const anchorMessageId = known?.anchorMessageId
      ?? (windowId.startsWith("wa:") ? windowId.slice(3) : windowId);

    const win = await this.call<WireMessageWindow>("pegasus_whatsapp_message_window", {
      messageId: anchorMessageId,
      before: WindowHalfSpan,
      after: WindowHalfSpan,
    });

    if (typeof win.chatId !== "string" || win.chatId.trim().length === 0 || !Array.isArray(win.messages)) {
      throw new EvidenceUnavailableError(
        `pegasus_whatsapp_message_window returned an invalid shape for ${anchorMessageId}.`,
      );
    }
    if (win.messages.length === 0) {
      return null;
    }

    // Real C# WhatsAppMessageWindow.Messages entries are WhatsAppThreadMessage: { message, receipts }.
    const rows: WireMessageRow[] = win.messages.map((entry, idx) =>
      unwrapThreadMessage(entry, `pegasus_whatsapp_message_window.messages[${idx}]`),
    );

    const firstRow = rows[0]!;
    const chatId = win.chatId;

    // Fail closed if chat header cannot be read: never act without auditSeedCategory.
    const header = await this.loadChatHeader(chatId);
    const auditCategory = header.auditSeedCategory ?? null;
    if (isExcludedAuditCategory(auditCategory)) {
      throw new EvidenceUnavailableError(
        `Chat ${chatId} has excluded audit category '${auditCategory ?? ""}' and cannot be read for classification.`,
      );
    }

    const plateReadsMap = new Map<string, WhatsAppPlateReadDetail[]>();
    if (win.plateReads !== undefined && win.plateReads !== null) {
      if (typeof win.plateReads !== "object" || Array.isArray(win.plateReads)) {
        throw new EvidenceUnavailableError(
          `pegasus_whatsapp_message_window returned an invalid plateReads map for ${anchorMessageId}.`,
        );
      }
      for (const [mid, reads] of Object.entries(win.plateReads)) {
        if (!Array.isArray(reads)) {
          throw new EvidenceUnavailableError(
            `pegasus_whatsapp_message_window returned non-array plateReads for message ${mid}.`,
          );
        }
        const validated = reads.map((entry, idx) =>
          assertValidPlateRead(entry, `pegasus_whatsapp_message_window.plateReads[${mid}][${idx}]`),
        );
        plateReadsMap.set(mid.toLowerCase(), validated);
      }
    }

    // Fail closed on ANY unreadable or over-cap kept PDF in the ±5 window (PDF1):
    // an unreadable context PDF could hide cancellation wording, so that window
    // abstains (left_for_staff) and is recorded while other windows continue.
    const keptPdfs = rows.filter((row) => isKeptPdfRow(row));
    if (keptPdfs.length > MaxPdfDownloadsPerWindow) {
      throw new EvidenceUnavailableError(
        `Window ${windowId} has ${keptPdfs.length} kept PDFs (exceeds cap ${MaxPdfDownloadsPerWindow}); abstaining for staff to avoid missing PDF evidence.`,
      );
    }
    const pdfTexts = new Map<string, string>();
    for (const pdfRow of keptPdfs) {
      pdfTexts.set(pdfRow.messageId.toLowerCase(), await this.downloadPdfText(pdfRow.messageId));
    }

    // Restrict targetMessageIds strictly to the intersection of the ORIGINAL
    // server-listed summary target IDs and refreshed eligible rows so fresh or
    // rule-held undecided neighbors in ±5 context can NEVER be widened into targets.
    const listedTargetSet = new Set(
      (known?.targetMessageIds ?? [anchorMessageId]).map((id) => id.toLowerCase()),
    );

    const messages: WhatsAppWindowMessage[] = rows.map((row) => {
      const lower = row.messageId.toLowerCase();
      const revoked = row.revoked === true;
      const disposition = parseDisposition(row.decision, `message ${row.messageId}`);
      const linkedCaseIds = (row.cases ?? []).map((c) => c.caseId);
      const endedCaseIds = (row.endedLinks ?? []).map((c) => c.caseId);

      // Never synthesize or use OCR for revoked messages, and never treat
      // Dismissed or non-Suggested OCR readings as usable registration evidence.
      const rawReads = revoked ? undefined : plateReadsMap.get(lower);
      const usablePlateRegs = usablePlateRegistrations(rawReads);

      const isEligibleTarget = listedTargetSet.has(lower)
        && !revoked
        && !isIneligibleMessageType(row.messageType)
        && disposition === "Undecided"
        && linkedCaseIds.length === 0
        && endedCaseIds.length === 0;

      return {
        messageId: row.messageId,
        ...(row.providerMessageId !== undefined ? { providerMessageId: row.providerMessageId } : {}),
        ...(row.version !== undefined ? { version: row.version } : {}),
        timestampUtc: row.timestampUtc,
        fromMe: row.fromMe === true,
        isCollisionEngineersSender: row.isCollisionEngineersSender === true,
        senderName: row.senderName ?? null,
        senderPhone: row.senderPhone ?? null,
        messageType: row.messageType,
        body: row.body ?? null,
        caption: row.caption ?? null,
        fileName: row.fileName ?? null,
        mimeType: row.mimeType ?? null,
        revoked,
        triageDisposition: disposition,
        linkedCaseIds,
        endedCaseIds,
        registrations: [...(row.registrations ?? [])],
        quotedRegistrations: [...(row.quotedRegistrations ?? [])],
        quotedStanzaId: row.quotedStanzaId ?? null,
        quotedBody: row.quotedBody ?? null,
        ...(rawReads && rawReads.length > 0
          ? {
              plateReads: rawReads.map((r) => ({ ...r })),
              photoPlateRead: {
                registrations: usablePlateRegs,
                unreadable: usablePlateRegs.length === 0,
              },
            }
          : {}),
        ...(pdfTexts.has(lower) ? { pdfText: pdfTexts.get(lower)! } : {}),
        isTarget: isEligibleTarget,
      };
    });

    // Discover candidate Cases by searching unique registrations found on
    // non-revoked messages in the window (excluding dismissed/inapplicable OCR).
    const candidateById = new Map<string, WhatsAppCandidateCase>();
    const searchTerms = collectWindowSearchTerms(messages).slice(0, MaxCandidateSearchTerms);
    for (const term of searchTerms) {
      const hits = await this.searchCases(term, 10);
      for (const hit of hits) {
        candidateById.set(hit.caseId.toLowerCase(), hit);
      }
    }

    const eligibleTargets = messages
      .filter((m) => m.isTarget)
      .map((m) => m.messageId);
    const latestTarget = messages.filter((m) => m.isTarget).at(-1);

    return {
      summary: {
        windowId,
        chatId,
        chatName: header.chat.name || win.chatName || firstRow.chatName || chatId,
        chatIsGroup: header.chat.isGroup,
        auditCategory,
        confirmedContacts: confirmedContactsOf(header),
        targetMessageIds: eligibleTargets,
        messageCount: messages.length,
        latestTargetUtc: latestTarget?.timestampUtc ?? null,
      },
      messages,
      candidateCases: [...candidateById.values()],
    };
  }

  async searchCases(query: string, limit = 10): Promise<WhatsAppCandidateCase[]> {
    const trimmed = query.trim();
    if (trimmed.length === 0) {
      return [];
    }
    const raw = await this.call<WireCaseSearchToolResult>("pegasus_case_search", {
      query: trimmed,
      limit,
    });
    if (!Array.isArray(raw.items)) {
      throw new Error("pegasus_case_search returned an invalid payload (missing items array).");
    }

    const mapped: WhatsAppCandidateCase[] = [];
    for (const item of raw.items) {
      if (typeof item !== "object" || item === null || typeof item.caseId !== "string" || typeof item.reference !== "string") {
        throw new Error("pegasus_case_search returned a malformed case item.");
      }
      mapped.push(mapCaseSearchItem(item));
    }
    return mapped;
  }

  async getCase(caseId: string): Promise<WhatsAppCandidateCase | null> {
    const result = await this.invoker.callTool("pegasus_case_get", { caseId, limit: 1 });
    if (result.isError) {
      const text = errorTextOf(result, "pegasus_case_get");
      if (text.toLowerCase().includes("not found")) {
        return null;
      }
      throw new Error(text);
    }
    const raw = assertStructuredObject<WireCaseGetToolResult>(result, "pegasus_case_get");
    const s = raw.summary;
    if (typeof s !== "object" || s === null || typeof s.caseId !== "string" || typeof s.reference !== "string") {
      throw new Error("pegasus_case_get returned an invalid payload (missing summary).");
    }
    return mapCaseSearchItem(s);
  }

  async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
    // Strictly NO follow-ons (fileAs, recordChase, openQuery never passed).
    const requestedIds = normalizeUniqueMessageIds(args.messageIds);
    const wireArgs: Record<string, unknown> = {
      caseId: args.caseId,
      messageIds: requestedIds,
      reason: args.reason,
      operationKey: args.operationKey,
      eligibleOnly: args.eligibleOnly ?? true,
      ...(args.expectedVersions !== undefined ? { expectedVersions: args.expectedVersions } : {}),
    };
    const raw = await this.call<WireLinkToolResult>("pegasus_whatsapp_link_case", wireArgs);

    if (typeof raw.caseId !== "string" || raw.caseId.toLowerCase() !== args.caseId.toLowerCase()) {
      throw new Error(
        `pegasus_whatsapp_link_case returned mismatched caseId '${String(raw.caseId)}' (expected '${args.caseId}').`,
      );
    }
    if (!Array.isArray(raw.messages)) {
      throw new Error(
        "pegasus_whatsapp_link_case returned no per-message outcomes (messages array missing); refusing to assume success.",
      );
    }

    const requestedByLower = new Map(requestedIds.map((id) => [id.toLowerCase(), id]));
    const seenLower = new Set<string>();
    const linkedMessageIds: string[] = [];
    const alreadyLinkedMessageIds: string[] = [];
    const refusedMessageIds: string[] = [];
    const messageOutcomes: { messageId: string; outcome: WhatsAppLinkMessageOutcome }[] = [];

    for (const item of raw.messages) {
      if (typeof item !== "object" || item === null || typeof item.messageId !== "string" || typeof item.outcome !== "string") {
        throw new Error("pegasus_whatsapp_link_case returned a malformed message outcome entry.");
      }
      const lower = item.messageId.toLowerCase();
      if (!requestedByLower.has(lower)) {
        throw new Error(`pegasus_whatsapp_link_case returned unexpected messageId '${item.messageId}'.`);
      }
      if (seenLower.has(lower)) {
        throw new Error(`pegasus_whatsapp_link_case returned duplicate outcome for messageId '${item.messageId}'.`);
      }
      seenLower.add(lower);

      const outcome = parseStrictLinkOutcome(item.outcome);
      const canonicalId = requestedByLower.get(lower)!;
      messageOutcomes.push({ messageId: canonicalId, outcome });
      if (outcome === "linked") {
        linkedMessageIds.push(canonicalId);
      } else if (outcome === "already_linked") {
        alreadyLinkedMessageIds.push(canonicalId);
      } else {
        refusedMessageIds.push(canonicalId);
      }
    }

    for (const [lower, id] of requestedByLower.entries()) {
      if (!seenLower.has(lower)) {
        throw new Error(`pegasus_whatsapp_link_case omitted outcome for requested messageId '${id}'.`);
      }
    }

    return {
      caseId: raw.caseId,
      caseReference: raw.caseId,
      linkedMessageIds,
      alreadyLinkedMessageIds,
      refusedMessageIds,
      messageOutcomes,
      replayed: false,
      operationKey: typeof raw.operationKey === "string" ? raw.operationKey : args.operationKey,
    };
  }

  async markNoCase(args: WhatsAppMarkNoCaseArgs): Promise<WhatsAppMarkNoCaseResult> {
    const requestedIds = normalizeUniqueMessageIds(args.messageIds);
    const wireArgs: Record<string, unknown> = {
      messageIds: requestedIds,
      decision: args.decision,
      reason: args.reason,
      operationKey: args.operationKey,
      eligibleOnly: args.eligibleOnly ?? true,
      ...(args.expectedVersions !== undefined ? { expectedVersions: args.expectedVersions } : {}),
    };
    const raw = await this.call<WireMarkToolResult>("pegasus_whatsapp_mark_no_case", wireArgs);

    // Real C# WhatsAppMarkToolResult serializes `messages` (NOT `items`).
    if (!Array.isArray(raw.messages)) {
      throw new Error(
        "pegasus_whatsapp_mark_no_case returned no per-message outcomes (messages array missing); refusing to assume success.",
      );
    }

    const requestedByLower = new Map(requestedIds.map((id) => [id.toLowerCase(), id]));
    const seenLower = new Set<string>();
    const items: { messageId: string; outcome: WhatsAppMarkOutcome }[] = [];

    for (const item of raw.messages) {
      if (typeof item !== "object" || item === null || typeof item.messageId !== "string" || typeof item.outcome !== "string") {
        throw new Error("pegasus_whatsapp_mark_no_case returned a malformed message outcome entry.");
      }
      const lower = item.messageId.toLowerCase();
      if (!requestedByLower.has(lower)) {
        throw new Error(`pegasus_whatsapp_mark_no_case returned unexpected messageId '${item.messageId}'.`);
      }
      if (seenLower.has(lower)) {
        throw new Error(`pegasus_whatsapp_mark_no_case returned duplicate outcome for messageId '${item.messageId}'.`);
      }
      seenLower.add(lower);

      const outcome = parseStrictMarkOutcome(item.outcome);
      items.push({ messageId: requestedByLower.get(lower)!, outcome });
    }

    for (const [lower, id] of requestedByLower.entries()) {
      if (!seenLower.has(lower)) {
        throw new Error(`pegasus_whatsapp_mark_no_case omitted outcome for requested messageId '${id}'.`);
      }
    }

    const markedCount = items.filter((i) => i.outcome === "Marked").length;
    return {
      items,
      markedCount,
      replayed: false,
      operationKey: typeof raw.operationKey === "string" ? raw.operationKey : args.operationKey,
    };
  }

  async recordRun(record: RunRecord): Promise<RunRecorded> {
    const wireRecord: Record<string, unknown> = {
      ...record,
      facts: {
        ...record.facts,
        source: "whatsapp",
      },
    };
    const raw = await this.call<RunRecorded>("pegasus_classifier_run_record", wireRecord);
    if (
      typeof raw.runId !== "string"
      || typeof raw.stage !== "string"
      || typeof raw.isReplay !== "boolean"
      || typeof raw.startedAtUtc !== "string"
      || typeof raw.correlationId !== "string"
    ) {
      throw new Error("pegasus_classifier_run_record returned a malformed response.");
    }
    return raw;
  }

  /**
   * Loads the chat header via pegasus_whatsapp_chat_get (`result.chat`, a
   * WhatsAppChatHeader). A header that arrived malformed is unreadable evidence
   * (EvidenceUnavailableError). A read that failed is a plain error, so its
   * message is tried again: a request that threw, and an error answer too, which
   * is how Pegasus reports its own faults and a stopped Automation client.
   */
  private async loadChatHeader(chatId: string): Promise<WireChatHeader> {
    const cached = this.chatCache.get(chatId.toLowerCase());
    if (cached) {
      return cached;
    }
    const result = await this.invoker.callTool("pegasus_whatsapp_chat_get", { chatId, take: 1 });
    if (result.isError) {
      const text = errorTextOf(result, "pegasus_whatsapp_chat_get");
      const message = `pegasus_whatsapp_chat_get failed for chat ${chatId}: ${text}`;
      throw isPegasusRefusalText(text) ? new PegasusRefusalError(message) : new Error(message);
    }

    const header = (result.structuredContent as WireChatToolResult | null | undefined)?.chat;
    if (
      typeof header !== "object"
      || header === null
      || typeof header.chat !== "object"
      || header.chat === null
      || typeof header.chat.chatId !== "string"
      || typeof header.chat.name !== "string"
      || typeof header.chat.isGroup !== "boolean"
      || (header.chat.contacts !== undefined && header.chat.contacts !== null && !Array.isArray(header.chat.contacts))
    ) {
      throw new EvidenceUnavailableError(
        `pegasus_whatsapp_chat_get returned an invalid chat header for chat ${chatId}.`,
      );
    }
    for (const [idx, contact] of (header.chat.contacts ?? []).entries()) {
      if (
        typeof contact !== "object"
        || contact === null
        || typeof contact.organizationId !== "string"
        || typeof contact.contactName !== "string"
        || typeof contact.contactRole !== "string"
        || typeof contact.state !== "string"
      ) {
        throw new EvidenceUnavailableError(
          `pegasus_whatsapp_chat_get returned malformed contact[${idx}] for chat ${chatId}.`,
        );
      }
    }

    this.chatCache.set(chatId.toLowerCase(), header);
    return header;
  }

  /**
   * Downloads inline PDF page text from pegasus_whatsapp_media_download.
   * Real C# CallToolResult returns:
   * - structuredContent: WhatsAppMediaToolResult ({ contentIncluded, notice, ... })
   * - content[0]: metadata header summary block
   * - content[1..N]: "Page i of N:\n<text>" blocks
   * - optional trailing block equal to structuredContent.notice if truncated
   * A PDF Pegasus could not read for text (contentIncluded=false), invalid
   * metadata, missing page text, or a refusal that Pegasus does not hold the
   * file is unreadable evidence (EvidenceUnavailableError), leaving the
   * message for staff. Any other specific refusal throws PegasusRefusalError
   * (counts an attempt); a generic server fault ("The automation action
   * failed.") throws a plain Error (counts an attempt only when other windows
   * were read in the same sweep).
   */
  private async downloadPdfText(messageId: string): Promise<string> {
    const res = await this.invoker.callTool("pegasus_whatsapp_media_download", { messageId });
    if (res.isError) {
      const text = errorTextOf(res, "pegasus_whatsapp_media_download");
      if (text.toLowerCase().includes(FileNotHeldRefusal)) {
        throw new EvidenceUnavailableError(`PDF unavailable for message ${messageId}: ${text}`);
      }
      const message = `PDF download failed for message ${messageId}: ${text}`;
      throw isPegasusRefusalText(text) ? new PegasusRefusalError(message) : new Error(message);
    }

    const meta = assertStructuredObject<WireMediaToolResult>(res, "pegasus_whatsapp_media_download");
    if (typeof meta.contentIncluded !== "boolean") {
      throw new EvidenceUnavailableError(
        `pegasus_whatsapp_media_download returned invalid metadata for message ${messageId} (missing contentIncluded).`,
      );
    }
    if (!meta.contentIncluded) {
      throw new EvidenceUnavailableError(
        `PDF text unavailable for message ${messageId}: ${meta.notice ?? "content not included inline"}.`,
      );
    }

    const textBlocks = (res.content ?? [])
      .filter((b): b is { type: "text"; text: string } => b.type === "text" && typeof b.text === "string")
      .map((b) => b.text);

    // Block 0 is AutomationFileContent's metadata summary line; page text follows in blocks 1..k.
    const pageBlocks = textBlocks.slice(1);
    const trimmedNotice = meta.notice?.trim();
    if (trimmedNotice && pageBlocks.length > 0 && pageBlocks[pageBlocks.length - 1]?.trim() === trimmedNotice) {
      pageBlocks.pop();
    }

    const extracted = pageBlocks.join("\n").trim();
    if (extracted.length === 0) {
      throw new EvidenceUnavailableError(
        `pegasus_whatsapp_media_download reported contentIncluded=true for message ${messageId} but returned no PDF page text blocks.`,
      );
    }
    return extracted;
  }

  private async call<T>(name: string, args: Record<string, unknown>): Promise<T> {
    const result = await this.invoker.callTool(name, args);
    if (result.isError) {
      const text = errorTextOf(result, name);
      throw isPegasusRefusalText(text) ? new PegasusRefusalError(text) : new Error(text);
    }
    return assertStructuredObject<T>(result, name);
  }
}

function errorTextOf(result: McpToolCallResponse, name: string): string {
  const text = (result.content ?? [])
    .map((block) => (block.type === "text" ? block.text ?? "" : ""))
    .join(" ")
    .trim();
  return text || `${name} failed.`;
}

function assertStructuredObject<T>(result: McpToolCallResponse, name: string): T {
  if (
    result.structuredContent === undefined
    || result.structuredContent === null
    || typeof result.structuredContent !== "object"
    || Array.isArray(result.structuredContent)
  ) {
    throw new Error(`${name} returned no structuredContent object.`);
  }
  return result.structuredContent as T;
}

function assertValidMessageRow(raw: unknown, label: string): WireMessageRow {
  if (typeof raw !== "object" || raw === null) {
    throw new EvidenceUnavailableError(`${label} is not an object.`);
  }
  const row = raw as Record<string, unknown>;
  if (
    typeof row.messageId !== "string"
    || row.messageId.trim().length === 0
    || typeof row.chatId !== "string"
    || row.chatId.trim().length === 0
    || typeof row.timestampUtc !== "string"
    || row.timestampUtc.trim().length === 0
    || typeof row.messageType !== "string"
  ) {
    throw new EvidenceUnavailableError(`${label} is missing required WhatsAppMessageRow fields.`);
  }
  for (const arrayField of ["registrations", "quotedRegistrations", "cases", "endedLinks"] as const) {
    const val = row[arrayField];
    if (val !== undefined && val !== null && !Array.isArray(val)) {
      throw new EvidenceUnavailableError(`${label}.${arrayField} must be an array when present.`);
    }
  }
  for (const field of ["cases", "endedLinks"] as const) {
    const entries = row[field];
    if (Array.isArray(entries)) {
      for (const [idx, entry] of entries.entries()) {
        if (typeof entry !== "object" || entry === null || typeof (entry as Record<string, unknown>).caseId !== "string") {
          throw new EvidenceUnavailableError(`${label}.${field}[${idx}] must carry a string caseId.`);
        }
      }
    }
  }
  return raw as WireMessageRow;
}

function assertValidPlateRead(raw: unknown, label: string): WhatsAppPlateReadDetail {
  if (typeof raw !== "object" || raw === null) {
    throw new EvidenceUnavailableError(`${label} is not an object.`);
  }
  const entry = raw as Record<string, unknown>;
  if (
    (entry.registration !== null && entry.registration !== undefined && typeof entry.registration !== "string")
    || (entry.confidence !== null && entry.confidence !== undefined && typeof entry.confidence !== "number")
    || typeof entry.outcome !== "string"
    || typeof entry.disposition !== "string"
  ) {
    throw new EvidenceUnavailableError(`${label} is missing valid WhatsAppPlateRead fields.`);
  }
  return {
    registration: (entry.registration as string | null | undefined) ?? null,
    confidence: (entry.confidence as number | null | undefined) ?? null,
    outcome: entry.outcome,
    disposition: entry.disposition,
  };
}

function unwrapThreadMessage(raw: unknown, label: string): WireMessageRow {
  if (typeof raw !== "object" || raw === null || !("message" in raw)) {
    throw new EvidenceUnavailableError(
      `${label} is not a WhatsAppThreadMessage ({ message, receipts }).`,
    );
  }
  return assertValidMessageRow((raw as WireThreadMessage).message, `${label}.message`);
}

function parseOptionalCursor(raw: unknown, label: string): WireCursor | null {
  if (raw === null || raw === undefined) {
    return null;
  }
  if (typeof raw !== "object" || Array.isArray(raw)) {
    throw new Error(`${label} must be null or { beforeUtc, beforeId }.`);
  }
  const obj = raw as Record<string, unknown>;
  if (
    typeof obj.beforeUtc !== "string"
    || obj.beforeUtc.length === 0
    || typeof obj.beforeId !== "string"
    || obj.beforeId.length === 0
  ) {
    throw new Error(`${label} is missing beforeUtc or beforeId.`);
  }
  return { beforeUtc: obj.beforeUtc, beforeId: obj.beforeId };
}

function parseDisposition(raw: string | undefined, label: string): WhatsAppTriageDisposition {
  if (raw === undefined || raw === "Undecided") {
    return "Undecided";
  }
  if (raw === "NoCaseNeeded" || raw === "PrePegasusCase") {
    return raw;
  }
  throw new EvidenceUnavailableError(`Unrecognized triage decision '${raw}' on ${label}.`);
}

function mapCaseSearchItem(item: WireCaseSearchToolItem): WhatsAppCandidateCase {
  const state = typeof item.state === "string" && item.state.trim().length > 0 ? item.state : "Unknown";
  return {
    caseId: item.caseId,
    caseReference: item.reference,
    registration: item.registration ?? null,
    claimant: item.claimant ?? null,
    claimNumber: item.claimNumber ?? null,
    principalCode: item.principal ?? null,
    caseType: item.caseType ?? null,
    state,
    isTriage: item.isTriage === true || item.caseType?.trim().toLowerCase() === "triage",
    ...(item.receivedAtUtc !== undefined ? { receivedAtUtc: item.receivedAtUtc } : {}),
  };
}

function isKeptPdfRow(row: WireMessageRow): boolean {
  if (row.revoked === true || row.fileKept !== true) {
    return false;
  }
  return row.mimeType?.toLowerCase() === "application/pdf"
    || row.fileName?.toLowerCase().endsWith(".pdf") === true;
}

function usablePlateRegistrations(reads: readonly WhatsAppPlateReadDetail[] | undefined): string[] {
  if (!reads || reads.length === 0) {
    return [];
  }
  const regs: string[] = [];
  for (const read of reads) {
    if (!isUsablePlateRead(read)) {
      continue;
    }
    regs.push(read.registration!.trim());
  }
  return [...new Set(regs)];
}

function confirmedContactsOf(header: WireChatHeader): WhatsAppConfirmedContact[] {
  const contacts: WhatsAppConfirmedContact[] = [];
  for (const item of header.chat.contacts ?? []) {
    if (item.state !== "Confirmed") {
      continue;
    }
    const role = normalizeContactRole(item.contactRole);
    if (role) {
      contacts.push({
        organizationId: item.organizationId,
        name: item.contactName,
        role,
      });
    }
  }
  return contacts;
}

function normalizeContactRole(raw: string): WhatsAppContactRole | null {
  const lower = raw.trim().toLowerCase();
  if (lower === "principal") {
    return "principal";
  }
  if (lower === "claim_source" || lower === "claimsource") {
    return "claim_source";
  }
  if (lower === "repairer") {
    return "repairer";
  }
  return null;
}

function collectWindowSearchTerms(messages: readonly WhatsAppWindowMessage[]): string[] {
  const seen = new Set<string>();
  const terms: string[] = [];
  const add = (value: string | null | undefined) => {
    if (!value) {
      return;
    }
    const clean = value.trim();
    const key = clean.replace(/[\s-]+/g, "").toLowerCase();
    if (key.length >= 4 && !seen.has(key)) {
      seen.add(key);
      terms.push(clean);
    }
  };
  for (const msg of messages) {
    // Exclude revoked rows completely from candidate term collection.
    if (msg.revoked) {
      continue;
    }
    for (const r of msg.registrations) {
      add(r);
    }
    for (const r of msg.quotedRegistrations) {
      add(r);
    }
    for (const r of msg.photoPlateRead?.registrations ?? []) {
      add(r);
    }
  }
  return terms;
}

function parseStrictLinkOutcome(raw: string): WhatsAppLinkMessageOutcome {
  switch (raw.trim().toLowerCase()) {
    case "linked":
      return "linked";
    case "already_linked":
      return "already_linked";
    case "stands_linked":
      return "stands_linked";
    case "was_unlinked":
      return "was_unlinked";
    case "decided":
      return "decided";
    case "revoked":
      return "revoked";
    case "changed":
      return "changed";
    case "hidden_chat":
      return "hidden_chat";
    case "rule_points_elsewhere":
      return "rule_points_elsewhere";
    case "burst_pending":
      return "burst_pending";
    case "ineligible_type":
      return "ineligible_type";
    case "not_found":
      return "not_found";
    default:
      throw new Error(`Unrecognized pegasus_whatsapp_link_case outcome '${raw}'; refusing unknown server result.`);
  }
}

function parseStrictMarkOutcome(raw: string): WhatsAppMarkOutcome {
  switch (raw.trim().toLowerCase()) {
    case "marked":
      return "Marked";
    case "already_marked":
      return "AlreadyMarked";
    case "already_decided":
      return "AlreadyDecided";
    case "stands_linked":
      return "StandsLinked";
    case "was_unlinked":
      return "WasUnlinked";
    case "revoked":
      return "Revoked";
    case "changed":
      return "Changed";
    case "hidden_chat":
      return "HiddenChat";
    case "rule_points_elsewhere":
      return "RulePointsElsewhere";
    case "burst_pending":
      return "BurstPending";
    case "ineligible_type":
      return "IneligibleType";
    case "not_found":
      return "NotFound";
    default:
      throw new Error(`Unrecognized pegasus_whatsapp_mark_no_case outcome '${raw}'; refusing unknown server result.`);
  }
}
