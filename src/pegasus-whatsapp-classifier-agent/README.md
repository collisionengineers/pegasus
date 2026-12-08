# Pegasus WhatsApp Classifier Agent (Offline Replay Harness)

Sibling package to `src/pegasus-classifier-agent` for `#2507`. This package owns:

- The shared `WhatsAppClassifierPegasus` read/write contract (`src/contract.ts`) and seven-tool MCP surface (`src/tools.ts`: `list_eligible_windows`, `read_window`, `search_cases`, `read_case`, `link_case` without follow-ons, `mark_no_case`, `leave_messages`).
- Deterministic hard guardrails (`src/guardrails.ts`): never overwrites a staff or rule decision (existing links, staff-ended links, or non-`Undecided` marks), never touches `Private`/`CE internal` chats or revoked messages, never links to unknown or archived Cases, never sends WhatsApp messages or creates/closes Cases, and always abstains on cancellation wording.
- Blind fixture double (`src/fixture.ts`): strips all adjudication labels, planner proposals and exclusion reasons from every agent-visible read, and enforces commit-time rechecks and idempotency by `operationKey`.
- Deterministic scoring (`src/scoring.ts`) and immutable replay recording (`src/replay.ts`): scores staff-adjudicated targets per action with explicit numerators, denominators and `wrongCaseCount`, keeps planner proposals and unadjudicated windows strictly separate from staff-truth denominators, tracks excluded windows (`writesApplied` must be 0), and records every run (including `nothing_to_do`, `cut_short`, and `failed` runs).

## Scripted harness check vs real model evaluation

The CLI modes in this package (`smoke-check-driver` and `--script <actions.json>`) emit `driverKind: "scripted_harness_check"`. They validate the replay runner, guardrails, scoring, and run-record pipeline offline; they are **not** a measurement of real model accuracy. Model-driven replay and test-instance execution follow in the runtime slice.

## Usage

```bash
npm ci --no-audit --no-fund
npm run typecheck
npm run build
npm test
npm run replay -- <fixture-or-blinded-input.json> [--key <key.json>] [--script actions.json] [--dry-run] [--window W-SYN-01] [--out record.json]
```
