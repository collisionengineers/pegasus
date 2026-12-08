// Live Pegasus Automation MCP client for the WhatsApp classifier runtime (PR 06),
// aligned with PR 04's wire contract (plans/04-classifier-mcp.md).
//
// Scopes requested: "automation.whatsapp automation.cases" only.
// Permitted write calls: pegasus_whatsapp_link_case (with eligibleOnly=true,
// expectedVersions, and NO follow-ons) and pegasus_whatsapp_mark_no_case
// (with eligibleOnly=true, expectedVersions), plus pegasus_classifier_run_record
// with facts.source = "whatsapp".

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import type { WhatsAppClassifierConfig } from "./config.js";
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
import { isExcludedAuditCategory, isIneligibleMessageType } from "./guardrails.js";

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

export class StreamableHttpMcpInvoker implements McpToolInvoker {
  private token: { value: string; expiresAt: number } | undefined;
  private client: Client | undefined;

  constructor(
    private readonly config: Pick<WhatsAppClassifierConfig, "mcpUrl" | "tokenUrl" | "clientId" | "clientSecret">,
  ) {}

  async connect(): Promise<void> {
    const transport = new StreamableHTTPClientTransport(new URL(this.config.mcpUrl), {
      fetch: async (url, init) => {
        if (init?.method === "GET") {
          return new Response(null, { status: 405 });
        }
        const headers = new Headers(init?.headers);
        headers.set("Authorization", `Bearer ${await this.accessToken()}`);
        return fetch(url, { ...init, headers });
      },
    });
    this.client = new Client({ name: "pegasus-whatsapp-classifier-agent", version: "1.0.0" });
    await this.client.connect(transport);
  }

  async close(): Promise<void> {
    await this.client?.close();
  }

  async callTool(name: string, args: Record<string, unknown>): Promise<McpToolCallResponse> {
    if (!this.client) {
      throw new Error("Pegasus MCP client is not connected.");
    }
    const result = await this.client.callTool({ name, arguments: args });
    return {
      structuredContent: result.structuredContent,
      content: Array.isArray(result.content)
        ? (result.content as { type?: string; text?: string }[])
        : undefined,
      isError: result.isError === true,
    };
  }

  private async accessToken(): Promise<string> {
    if (this.token && this.token.expiresAt > Date.now() + 60_000) {
      return this.token.value;
    }
    const response = await fetch(this.config.tokenUrl, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: new URLSearchParams({
        grant_type: "client_credentials",
        client_id: this.config.clientId,
        client_secret: this.config.clientSecret,
        scope: RequiredWhatsAppScopes,
      }),
    });
    if (response.status === 403 || response.status === 503) {
      throw new PegasusUnavailableError(response.status);
    }
    if (!response.ok) {
      throw new Error(`The Pegasus token request failed with ${response.status}.`);
    }
    const body = (await response.json()) as { access_token: string; expires_in: number };
    this.token = { value: body.access_token, expiresAt: Date.now() + body.expires_in * 1000 };
    return this.token.value;
  }
}

// Wire shapes returned by Pegasus /mcp tools (camelCase, matching PR 04 plans/04-classifier-mcp.md).

interface WireMessageRow {
  messageId: string;
  providerMessageId?: string | null;
  version?: number;
  chatId: string;
  chatName?: string;
  chatIsGroup?: boolean;
  fromMe?: boolean;
  isCollisionEngineersSender?: boolean;
  senderName?: string | null;
  senderPhone?: string | null;
  timestampUtc: string;
  messageType: string;
  subtype?: string | null;
  body?: string | null;
  caption?: string | null;
  fileName?: string | null;
  mimeType?: string | null;
  fileKept?: boolean;
  revoked?: boolean;
  decision?: string;
  triageDisposition?: string;
  quotedBody?: string | null;
  quotedStanzaId?: string | null;
  registrations?: string[];
  quotedRegistrations?: string[];
  cases?: { caseId: string; caseReference?: string }[];
  endedLinks?: { caseId: string }[];
}

interface WireMessageListResult {
  messages?: WireMessageRow[];
  items?: WireMessageRow[];
  next?: { beforeUtc: string; beforeId: string } | null;
}

interface WireChatHeader {
  chat: {
    chatId: string;
    name: string;
    isGroup: boolean;
    contacts?: { organizationId: string; contactName: string; contactRole: string; state: string }[];
  };
  auditSeedCategory?: string | null;
}

interface WireChatGetResult {
  header: WireChatHeader;
}

interface WireMessageWindowResult {
  chatId?: string;
  messages: WireMessageRow[];
  plateReads?: Record<string, WhatsAppPlateReadDetail[]>;
}

interface WireCaseSearchResult {
  items?: {
    caseId?: string;
    id?: string;
    reference: string;
    registration?: string | null;
    claimant?: string | null;
    claimNumber?: string | null;
    principalCode?: string | null;
    principal?: string | null;
    caseType?: string | null;
    state?: string;
    archived?: boolean;
    isTriage?: boolean;
    receivedAtUtc?: string | null;
  }[];
}

interface WireCaseGetResult {
  summary: {
    caseId?: string;
    id?: string;
    reference: string;
    registration?: string | null;
    claimant?: string | null;
    claimNumber?: string | null;
    principal?: string | null;
    principalCode?: string | null;
    caseType?: string | null;
    state?: string;
    archived?: boolean;
    isTriage?: boolean;
  };
}

interface WireLinkCaseResult {
  caseId: string;
  caseReference?: string;
  linked?: number;
  left?: number;
  replayed?: boolean;
  operationKey: string;
  messages?: { messageId: string; outcome: string }[];
}

interface WireMarkNoCaseResult {
  items?: { messageId: string; outcome: string }[];
  marked?: number;
  markedCount?: number;
  replayed?: boolean;
  operationKey: string;
}

interface WindowMembership {
  windowId: string;
  chatId: string;
  anchorMessageId: string;
  targetMessageIds: string[];
}

export class PegasusWhatsAppClient implements WhatsAppClassifierPegasus {
  private readonly invoker: McpToolInvoker;
  private readonly chatCache = new Map<string, WireChatHeader>();
  private readonly windowsById = new Map<string, WindowMembership>();

  constructor(configOrInvoker: Pick<WhatsAppClassifierConfig, "mcpUrl" | "tokenUrl" | "clientId" | "clientSecret"> | McpToolInvoker) {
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

  async listEligibleWindows(
    limit = 50,
    cursor?: { beforeUtc: string; beforeId: string } | null,
  ): Promise<WhatsAppEligibleWindowPage> {
    const raw = await this.call<WireMessageListResult>("pegasus_whatsapp_message_list", {
      undecidedOnly: true,
      take: 100,
      ...(cursor ? { beforeUtc: cursor.beforeUtc, beforeId: cursor.beforeId } : {}),
    });

    const rows = (raw.messages ?? raw.items ?? []).filter((row) => {
      if (row.revoked) {
        return false;
      }
      if (isIneligibleMessageType(row.messageType)) {
        return false;
      }
      const disp = normalizeDisposition(row.decision ?? row.triageDisposition);
      if (disp !== "Undecided") {
        return false;
      }
      if ((row.cases?.length ?? 0) > 0 || (row.endedLinks?.length ?? 0) > 0) {
        return false;
      }
      return true;
    });

    // Group undecided messages from this page by chatId into windows anchored on
    // each chat's newest undecided target message (chronologically ordered inside).
    const byChat = new Map<string, WireMessageRow[]>();
    for (const row of rows) {
      let list = byChat.get(row.chatId);
      if (!list) {
        list = [];
        byChat.set(row.chatId, list);
      }
      list.push(row);
    }

    const summaries: WhatsAppWindowSummary[] = [];
    for (const [chatId, chatRows] of byChat.entries()) {
      if (summaries.length >= limit) {
        break;
      }
      const header = await this.loadChatHeader(chatId);
      const auditCategory = header?.auditSeedCategory ?? null;
      if (isExcludedAuditCategory(auditCategory)) {
        continue;
      }

      const ordered = [...chatRows].sort((a, b) => a.timestampUtc.localeCompare(b.timestampUtc));
      const anchor = ordered[ordered.length - 1];
      if (!anchor) {
        continue;
      }
      const windowId = `wa:${anchor.messageId}`;
      const targetIds = ordered.map((r) => r.messageId);

      this.windowsById.set(windowId, {
        windowId,
        chatId,
        anchorMessageId: anchor.messageId,
        targetMessageIds: targetIds,
      });

      summaries.push({
        windowId,
        chatId,
        chatName: header?.chat.name ?? anchor.chatName ?? chatId,
        chatIsGroup: header?.chat.isGroup ?? anchor.chatIsGroup ?? false,
        auditCategory,
        confirmedContacts: confirmedContactsOf(header),
        targetMessageIds: targetIds,
        messageCount: targetIds.length,
        latestTargetUtc: anchor.timestampUtc,
      });
    }

    return {
      items: summaries,
      awaitingDecisionCount: rows.length,
      nextCursor: raw.next ?? null,
    };
  }

  async getWindow(windowId: string): Promise<WhatsAppWindowDetail | null> {
    const known = this.windowsById.get(windowId);
    const anchorMessageId = known?.anchorMessageId
      ?? (windowId.startsWith("wa:") ? windowId.slice(3) : windowId);

    const win = await this.call<WireMessageWindowResult>("pegasus_whatsapp_message_window", {
      messageId: anchorMessageId,
      before: WindowHalfSpan,
      after: WindowHalfSpan,
    });
    if (!win || !Array.isArray(win.messages) || win.messages.length === 0) {
      return null;
    }

    const firstMsg = win.messages[0];
    const chatId = known?.chatId ?? win.chatId ?? firstMsg?.chatId ?? "";
    const header = chatId ? await this.loadChatHeader(chatId) : null;
    const auditCategory = header?.auditSeedCategory ?? null;

    const targetSet = new Set(
      (known?.targetMessageIds ?? [anchorMessageId]).map((id) => id.toLowerCase()),
    );
    const plateReadsMap = new Map<string, WhatsAppPlateReadDetail[]>();
    for (const [mid, reads] of Object.entries(win.plateReads ?? {})) {
      plateReadsMap.set(mid.toLowerCase(), reads);
    }

    // Download extracted PDF text for kept PDF documents in the window (bounded).
    const pdfTexts = new Map<string, string | null>();
    let pdfDownloads = 0;
    for (const row of win.messages) {
      if (pdfDownloads >= MaxPdfDownloadsPerWindow) {
        break;
      }
      const isPdf = row.mimeType?.toLowerCase() === "application/pdf"
        || row.fileName?.toLowerCase().endsWith(".pdf") === true;
      if (isPdf && row.fileKept && !row.revoked) {
        pdfDownloads++;
        pdfTexts.set(row.messageId.toLowerCase(), await this.tryDownloadPdfText(row.messageId));
      }
    }

    const messages: WhatsAppWindowMessage[] = win.messages.map((row) => {
      const lower = row.messageId.toLowerCase();
      const reads = plateReadsMap.get(lower);
      const photoRegs = (reads ?? [])
        .map((r) => r.registration)
        .filter((r): r is string => r !== null && r.trim().length > 0);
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
        ...(row.subtype !== undefined ? { subtype: row.subtype } : {}),
        body: row.body ?? null,
        caption: row.caption ?? null,
        fileName: row.fileName ?? null,
        mimeType: row.mimeType ?? null,
        revoked: row.revoked === true,
        triageDisposition: normalizeDisposition(row.decision ?? row.triageDisposition),
        linkedCaseIds: (row.cases ?? []).map((c) => c.caseId),
        endedCaseIds: (row.endedLinks ?? []).map((c) => c.caseId),
        registrations: [...(row.registrations ?? [])],
        quotedRegistrations: [...(row.quotedRegistrations ?? [])],
        quotedStanzaId: row.quotedStanzaId ?? null,
        quotedBody: row.quotedBody ?? null,
        ...(reads && reads.length > 0
          ? {
              plateReads: reads.map((r) => ({ ...r })),
              photoPlateRead: {
                registrations: [...new Set(photoRegs)],
                unreadable: photoRegs.length === 0,
              },
            }
          : {}),
        ...(pdfTexts.has(lower) ? { pdfText: pdfTexts.get(lower) ?? null } : {}),
        isTarget: targetSet.has(lower),
      };
    });

    // Discover candidate open Cases by searching unique registrations found in the window.
    const candidateById = new Map<string, WhatsAppCandidateCase>();
    const searchTerms = collectWindowSearchTerms(messages).slice(0, MaxCandidateSearchTerms);
    for (const term of searchTerms) {
      const hits = await this.searchCases(term, 10);
      for (const hit of hits) {
        candidateById.set(hit.caseId.toLowerCase(), hit);
      }
    }

    const eligibleTargets = messages
      .filter((m) => m.isTarget && !m.revoked && m.triageDisposition === "Undecided"
        && m.linkedCaseIds.length === 0 && m.endedCaseIds.length === 0
        && !isIneligibleMessageType(m.messageType))
      .map((m) => m.messageId);
    const latestTarget = messages.filter((m) => m.isTarget).at(-1);

    return {
      summary: {
        windowId,
        chatId,
        chatName: header?.chat.name ?? firstMsg?.chatName ?? chatId,
        chatIsGroup: header?.chat.isGroup ?? firstMsg?.chatIsGroup ?? false,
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
    const raw = await this.call<WireCaseSearchResult>("pegasus_case_search", {
      query: trimmed,
      pageSize: limit,
    });
    return (raw.items ?? []).map((item) => ({
      caseId: item.caseId ?? item.id ?? "",
      caseReference: item.reference,
      registration: item.registration ?? null,
      claimant: item.claimant ?? null,
      claimNumber: item.claimNumber ?? null,
      principalCode: item.principalCode ?? item.principal ?? null,
      caseType: item.caseType ?? null,
      state: item.state ?? "Unknown",
      archived: item.archived === true,
      isTriage: item.isTriage === true || item.caseType?.toLowerCase() === "triage",
      ...(item.receivedAtUtc !== undefined ? { receivedAtUtc: item.receivedAtUtc } : {}),
    })).filter((c) => c.caseId.length > 0);
  }

  async getCase(caseId: string): Promise<WhatsAppCandidateCase | null> {
    try {
      const raw = await this.call<WireCaseGetResult>("pegasus_case_get", { caseId, limit: 1 });
      const s = raw.summary;
      return {
        caseId: s.caseId ?? s.id ?? caseId,
        caseReference: s.reference,
        registration: s.registration ?? null,
        claimant: s.claimant ?? null,
        claimNumber: s.claimNumber ?? null,
        principalCode: s.principalCode ?? s.principal ?? null,
        caseType: s.caseType ?? null,
        state: s.state ?? "Unknown",
        archived: s.archived === true,
        isTriage: s.isTriage === true || s.caseType?.toLowerCase() === "triage",
      };
    } catch {
      return null;
    }
  }

  async linkCase(args: WhatsAppLinkCaseArgs): Promise<WhatsAppLinkCaseResult> {
    // Strictly NO follow-ons (fileAs, recordChase, openQuery never passed).
    const wireArgs: Record<string, unknown> = {
      caseId: args.caseId,
      messageIds: args.messageIds,
      reason: args.reason,
      operationKey: args.operationKey,
      eligibleOnly: args.eligibleOnly ?? true,
      ...(args.expectedVersions !== undefined ? { expectedVersions: args.expectedVersions } : {}),
    };
    const raw = await this.call<WireLinkCaseResult>("pegasus_whatsapp_link_case", wireArgs);

    const linkedMessageIds: string[] = [];
    const alreadyLinkedMessageIds: string[] = [];
    const refusedMessageIds: string[] = [];
    const messageOutcomes: { messageId: string; outcome: WhatsAppLinkMessageOutcome }[] = [];

    if (Array.isArray(raw.messages)) {
      for (const item of raw.messages) {
        const outcome = normalizeLinkOutcome(item.outcome);
        messageOutcomes.push({ messageId: item.messageId, outcome });
        if (outcome === "linked") {
          linkedMessageIds.push(item.messageId);
        } else if (outcome === "already_linked") {
          alreadyLinkedMessageIds.push(item.messageId);
        } else {
          refusedMessageIds.push(item.messageId);
        }
      }
    } else if ((raw.left ?? 0) === 0) {
      linkedMessageIds.push(...args.messageIds);
    }

    return {
      caseId: raw.caseId ?? args.caseId,
      caseReference: raw.caseReference ?? args.caseId,
      linkedMessageIds,
      alreadyLinkedMessageIds,
      refusedMessageIds,
      ...(messageOutcomes.length > 0 ? { messageOutcomes } : {}),
      replayed: raw.replayed === true,
      operationKey: raw.operationKey ?? args.operationKey,
    };
  }

  async markNoCase(args: WhatsAppMarkNoCaseArgs): Promise<WhatsAppMarkNoCaseResult> {
    const wireArgs: Record<string, unknown> = {
      messageIds: args.messageIds,
      decision: args.decision,
      reason: args.reason,
      operationKey: args.operationKey,
      eligibleOnly: args.eligibleOnly ?? true,
      ...(args.expectedVersions !== undefined ? { expectedVersions: args.expectedVersions } : {}),
    };
    const raw = await this.call<WireMarkNoCaseResult>("pegasus_whatsapp_mark_no_case", wireArgs);
    const items = (raw.items ?? []).map((item) => ({
      messageId: item.messageId,
      outcome: normalizeMarkOutcome(item.outcome),
    }));
    const markedCount = raw.markedCount ?? raw.marked ?? items.filter((i) => i.outcome === "Marked").length;
    return {
      items,
      markedCount,
      replayed: raw.replayed === true,
      operationKey: raw.operationKey ?? args.operationKey,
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
    return this.call<RunRecorded>("pegasus_classifier_run_record", wireRecord);
  }

  private async loadChatHeader(chatId: string): Promise<WireChatHeader | null> {
    const cached = this.chatCache.get(chatId);
    if (cached) {
      return cached;
    }
    try {
      const result = await this.call<WireChatGetResult>("pegasus_whatsapp_chat_get", { chatId, take: 1 });
      if (result.header) {
        this.chatCache.set(chatId, result.header);
        return result.header;
      }
      return null;
    } catch {
      return null;
    }
  }

  private async tryDownloadPdfText(messageId: string): Promise<string | null> {
    try {
      const res = await this.invoker.callTool("pegasus_whatsapp_media_download", { messageId });
      if (res.isError) {
        return null;
      }
      const sc = res.structuredContent as { text?: string; pages?: string[] } | undefined;
      if (typeof sc?.text === "string" && sc.text.trim().length > 0) {
        return sc.text;
      }
      if (Array.isArray(sc?.pages) && sc.pages.length > 0) {
        return sc.pages.join("\n");
      }
      const textBlocks = (res.content ?? [])
        .filter((b) => b.type === "text" && typeof b.text === "string")
        .map((b) => b.text ?? "")
        .join("\n")
        .trim();
      return textBlocks.length > 0 ? textBlocks : null;
    } catch {
      return null;
    }
  }

  private async call<T>(name: string, args: Record<string, unknown>): Promise<T> {
    const result = await this.invoker.callTool(name, args);
    if (result.isError) {
      const text = (result.content ?? [])
        .map((block) => (block.type === "text" ? block.text ?? "" : ""))
        .join(" ")
        .trim();
      throw new Error(text || `${name} failed.`);
    }
    return result.structuredContent as T;
  }
}

function normalizeDisposition(raw: string | undefined): WhatsAppTriageDisposition {
  if (raw === "NoCaseNeeded" || raw === "PrePegasusCase") {
    return raw;
  }
  return "Undecided";
}

function confirmedContactsOf(header: WireChatHeader | null): WhatsAppConfirmedContact[] {
  if (!header) {
    return [];
  }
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
    for (const r of msg.registrations) {
      add(r);
    }
    for (const r of msg.quotedRegistrations) {
      add(r);
    }
    for (const r of msg.photoPlateRead?.registrations ?? []) {
      add(r);
    }
    for (const r of msg.plateReads ?? []) {
      add(r.registration);
    }
  }
  return terms;
}

function normalizeLinkOutcome(raw: string): WhatsAppLinkMessageOutcome {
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
    default:
      return "not_found";
  }
}

function normalizeMarkOutcome(raw: string): WhatsAppMarkOutcome {
  switch (raw.trim().toLowerCase()) {
    case "marked":
      return "Marked";
    case "alreadymarked":
    case "already_marked":
      return "AlreadyMarked";
    case "alreadydecided":
    case "already_decided":
      return "AlreadyDecided";
    case "alreadylinked":
    case "already_linked":
      return "AlreadyLinked";
    case "standslinked":
    case "stands_linked":
      return "StandsLinked";
    case "wasunlinked":
    case "was_unlinked":
      return "WasUnlinked";
    case "revoked":
      return "Revoked";
    case "changed":
      return "Changed";
    case "hiddenchat":
    case "hidden_chat":
      return "HiddenChat";
    case "rulepointselsewhere":
    case "rule_points_elsewhere":
      return "RulePointsElsewhere";
    default:
      return "NotFound";
  }
}
