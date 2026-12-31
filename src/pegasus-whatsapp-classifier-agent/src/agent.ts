// Single shared model driver used identically by:
// - offline model replay (replay.ts --mode model),
// - dry runs and write sweeps through the CLI and Functions timer.
//
// Tool access is strictly bounded to ServerName's seven allowed tools; the
// subprocess receives only ANTHROPIC_API_KEY and standard OS paths (never
// Pegasus credentials).

import { tmpdir } from "node:os";
import { join } from "node:path";
import { query } from "@anthropic-ai/claude-agent-sdk";
import { WhatsAppSystemPrompt } from "./prompt.js";
import {
  createWhatsAppClassifierServer,
  ServerName,
  ToolNames,
  type Logger,
} from "./tools.js";

/** A sweep's time from its start, collecting included: inside the Functions host's 14 minutes (host.json). */
export const RunTimeLimitMs = 12 * 60 * 1000;

/** Calls per window: read_window, up to 2 case searches/reads, and 1 decision/leave call. */
export const TurnsPerWindow = 5;

/** Bounded turn cap for one sweep: window turns plus extra turns for multi-target windows, list_eligible_windows, and closing summary. */
export function turnBudget(windowCount: number, targetCount = 0): number {
  const extraTargetTurns = Math.ceil(Math.max(0, targetCount - windowCount) / 4);
  return windowCount * TurnsPerWindow + extraTargetTurns + 5;
}

const PassedThroughEnv = [
  "PATH",
  "LANG",
  "PATHEXT",
  "SystemRoot",
  "ComSpec",
  "USERPROFILE",
  "APPDATA",
  "LOCALAPPDATA",
  "TEMP",
  "TMP",
];

export interface ModelAgentOptions {
  anthropicApiKey: string;
  model: string;
  maxBudgetUsd: number;
  server: ReturnType<typeof createWhatsAppClassifierServer>;
  windowCount: number;
  targetCount?: number;
  log: Logger;
  timeLimitMs?: number;
}

export interface ModelAgentResult {
  outcome: string;
  completed: boolean;
  costUsd: number;
  turns: number;
  summary: string | undefined;
}

export async function runModelAgent(options: ModelAgentOptions): Promise<ModelAgentResult> {
  const environment: Record<string, string | undefined> = {
    ...Object.fromEntries(PassedThroughEnv.map((name) => [name, process.env[name]])),
    HOME: process.env.HOME ?? tmpdir(),
    TMPDIR: tmpdir(),
    ANTHROPIC_API_KEY: options.anthropicApiKey,
    CLAUDE_CONFIG_DIR: join(tmpdir(), "pegasus-whatsapp-classifier-agent"),
    CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC: "1",
  };

  const abortController = new AbortController();
  const timer = setTimeout(() => abortController.abort(), options.timeLimitMs ?? RunTimeLimitMs);
  const result: ModelAgentResult = {
    outcome: "no result",
    completed: false,
    costUsd: 0,
    turns: 0,
    summary: undefined,
  };

  try {
    for await (const message of query({
      prompt: "Review and decide this run's eligible WhatsApp windows.",
      options: {
        model: options.model,
        systemPrompt: WhatsAppSystemPrompt,
        tools: [],
        mcpServers: { [ServerName]: options.server },
        allowedTools: ToolNames.map((name) => `mcp__${ServerName}__${name}`),
        permissionMode: "dontAsk",
        settingSources: [],
        persistSession: false,
        maxTurns: turnBudget(options.windowCount, options.targetCount),
        maxBudgetUsd: options.maxBudgetUsd,
        abortController,
        cwd: tmpdir(),
        env: environment,
      },
    })) {
      if (message.type === "result") {
        result.outcome = message.is_error && message.subtype === "success" ? "error" : message.subtype;
        result.completed = message.subtype === "success" && !message.is_error;
        result.costUsd = message.total_cost_usd;
        result.turns = message.num_turns;
        result.summary = message.subtype === "success" ? message.result : undefined;
        options.log("result", {
          subtype: message.subtype,
          isError: message.is_error,
          turns: message.num_turns,
          costUsd: result.costUsd,
          summary: result.summary,
          errors: message.subtype === "success" ? undefined : message.errors,
        });
      }
    }
  } catch (error) {
    if (result.outcome === "no result") {
      throw error;
    }
  } finally {
    clearTimeout(timer);
  }

  return result;
}
