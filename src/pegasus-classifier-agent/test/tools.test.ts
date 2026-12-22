import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, it } from "node:test";
import { FixturePegasus, type Fixture } from "../src/fixture-pegasus.js";
import type { IntakeDetail, MailClassification } from "../src/pegasus.js";
import { SystemPrompt, WorkTypes } from "../src/prompt.js";
import { appearsIn, AttachmentTextLimit, BodyLimit, createClassifierTools, newOutcomes, ToolNames } from "../src/tools.js";
import { candidate, harness, mail, timedOut, type Harness } from "./support.js";

describe("classify_email", () => {
  it("counts a timed-out write whose effect shows on the re-read as done (#1963)", async () => {
    const detail = mail();
    class LostAnswer extends FixturePegasus {
      override async correct(args: Parameters<FixturePegasus["correct"]>[0]): Promise<MailClassification> {
        await super.correct(args);
        throw timedOut();
      }
    }
    const pegasus = new LostAnswer({ candidates: [candidate(detail)] });
    const run = harness([candidate(detail)], { pegasus });
    const id = detail.summary.id;

    const first = await run.call("classify_email", { messageId: id, category: "correspondence", reason: "A chaser." });
    assert.equal(first.isError, false);
    assert.equal(first.text, "Classified as correspondence.");
    assert.ok(run.outcomes.verdicts.has(id));
    assert.ok(run.outcomes.written.has(id));
    assert.equal(run.outcomes.failed.size, 0);

    // The run now knows its own write, so a retry reads as already done, not
    // as a change by someone else.
    const retry = await run.call("classify_email", { messageId: id, category: "correspondence", reason: "A chaser." });
    assert.equal(retry.isError, false);
    assert.match(retry.text, /already correspondence; nothing changed/);
  });

  it("reports a write that changed nothing as refused, and counts it failed", async () => {
    const detail = mail();
    class Refusing extends FixturePegasus {
      override async correct(): Promise<MailClassification> {
        throw new Error("The classification has changed since it was read.");
      }
    }
    const run = harness([candidate(detail)], { pegasus: new Refusing({ candidates: [candidate(detail)] }) });
    const result = await run.call("classify_email", { messageId: detail.summary.id, category: "correspondence", reason: "A chaser." });
    assert.equal(result.isError, true);
    assert.match(result.text, /^Pegasus refused the classification/);
    assert.ok(run.outcomes.failed.has(detail.summary.id));
    assert.equal(run.outcomes.verdicts.size, 0);
  });

  it("says it cannot tell when the e-mail changed some other way after a lost answer", async () => {
    const detail = mail();
    class Overtaken extends FixturePegasus {
      override async correct(args: Parameters<FixturePegasus["correct"]>[0]): Promise<MailClassification> {
        await super.correct({ ...args, classificationKey: "cancellation" });
        throw timedOut();
      }
    }
    const run = harness([candidate(detail)], { pegasus: new Overtaken({ candidates: [candidate(detail)] }) });
    const result = await run.call("classify_email", { messageId: detail.summary.id, category: "correspondence", reason: "A chaser." });
    assert.equal(result.isError, true);
    assert.match(result.text, /not known whether the classification was applied/);
    assert.ok(run.outcomes.failed.has(detail.summary.id));
  });

  it("refuses a message staff decided since it was listed", async () => {
    const listed = mail();
    const now = structuredClone(listed);
    now.classification!.currentActor = "staff:alex";
    const run = harness([candidate(listed)], { pegasus: new FixturePegasus({ candidates: [candidate(now)] }) });
    const result = await run.call("classify_email", { messageId: listed.summary.id, category: "correspondence", reason: "A chaser." });
    assert.equal(result.isError, true);
    assert.match(result.text, /Staff have decided this message/);
  });
});

describe("classify_email cancellation", () => {
  it("refuses a cancellation on an e-mail with no Case", async () => {
    const detail = mail();
    const run = harness([candidate(detail)]);
    const result = await run.call("classify_email", { messageId: detail.summary.id, category: "cancellation", reason: "The sender cancels." });
    assert.equal(result.isError, true);
    assert.match(result.text, /link that Case first/);
    assert.deepEqual(run.pegasus.writes, []);
  });

  it("gives a cancellation once the e-mail is linked to the Case it cancels", async () => {
    const detail = mail({ caseId: randomUUID() });
    const run = harness([candidate(detail)]);
    const result = await run.call("classify_email", { messageId: detail.summary.id, category: "cancellation", reason: "The sender cancels." });
    assert.equal(result.isError, false, result.text);
    assert.equal(result.text, "Classified as cancellation.");
  });
});

describe("the classifier's tools", () => {
  it("serves exactly the tools a run allows", () => {
    const tools = createClassifierTools({
      pegasus: new FixturePegasus({ candidates: [] }),
      batch: new Map(),
      outcomes: newOutcomes(),
      dryRun: false,
      log: () => {},
    });
    assert.deepEqual(tools.map((item) => String(item.name)).sort(), [...ToolNames].map(String).sort());
  });
});

describe("mark_response_needed", () => {
  it("marks a listed e-mail without giving it an outcome", async () => {
    const detail = mail();
    const run = harness([candidate(detail)]);
    const result = await run.call("mark_response_needed", { messageId: detail.summary.id, reason: "The sender asks when the report will be ready." });
    assert.equal(result.isError, false);
    assert.equal(result.text, "Marked Response Needed.");
    assert.deepEqual(run.pegasus.writes.map((write) => [write.kind, write.detail]), [
      ["response-needed", "Classifier agent: The sender asks when the report will be ready."],
    ]);
    assert.equal(run.outcomes.verdicts.size, 0);
  });

  it("says so when staff removed the tag", async () => {
    const detail = mail();
    const pegasus = new FixturePegasus({ candidates: [candidate(detail)], removedResponseTags: [detail.summary.id] });
    const run = harness([candidate(detail)], { pegasus });
    const result = await run.call("mark_response_needed", { messageId: detail.summary.id, reason: "A chaser." });
    assert.equal(result.isError, false);
    assert.match(result.text, /^Staff removed Response Needed/);
    assert.equal(pegasus.writes.length, 0);
  });

  it("refuses an unlisted e-mail and one staff have decided", async () => {
    const listed = mail();
    const run = harness([candidate(listed)]);
    const unlisted = await run.call("mark_response_needed", { messageId: randomUUID(), reason: "A chaser." });
    assert.equal(unlisted.isError, true);

    const decided = mail();
    const staffDecided = new FixturePegasus({ candidates: [candidate({ ...decided, classification: { ...decided.classification!, currentActor: "staff:1" } })] });
    const second = harness([candidate(decided)], { pegasus: staffDecided });
    const refused = await second.call("mark_response_needed", { messageId: decided.summary.id, reason: "A chaser." });
    assert.equal(refused.isError, true);
    assert.equal(run.pegasus.writes.length + staffDecided.writes.length, 0);
  });

  it("writes nothing in a dry run", async () => {
    const detail = mail();
    const run = harness([candidate(detail)], { dryRun: true });
    const result = await run.call("mark_response_needed", { messageId: detail.summary.id, reason: "A chaser." });
    assert.equal(result.isError, false);
    assert.match(result.text, /^Dry run/);
    assert.equal(run.pegasus.writes.length, 0);
  });
});

describe("leave_email (#1915)", () => {
  it("is a verdict for an e-mail that already has a type", async () => {
    const detail = mail({ outcome: "Classified", category: "triage-request" });
    const run = harness([candidate(detail)]);
    const result = await run.call("leave_email", { messageId: detail.summary.id, reason: "No registration to open the Triage with." });
    assert.equal(result.isError, false);
    assert.ok(run.outcomes.verdicts.has(detail.summary.id));
  });

  it("refuses an Unclassified e-mail while the lookups answer", async () => {
    const detail = mail();
    const run = harness([candidate(detail)], { mailboxes: true, folders: true });
    await run.call("search_mailboxes", { messageId: detail.summary.id, query: "QDOS26001" });
    const result = await run.call("leave_email", { messageId: detail.summary.id, reason: "Nothing fits." });
    assert.equal(result.isError, true);
    assert.equal(run.outcomes.verdicts.size, 0);
    assert.equal(run.outcomes.deferred.size, 0);
  });

  it("defers an Unclassified e-mail when both its lookups were unavailable", async () => {
    const detail = mail();
    const run = harness([candidate(detail)]);
    const mailboxes = await run.call("search_mailboxes", { messageId: detail.summary.id, query: "QDOS26001" });
    assert.match(mailboxes.text, /"state": "unavailable"/);
    const folders = await run.call("search_old_system_folders", { messageId: detail.summary.id, query: "QDOS26001" });
    assert.match(folders.text, /"state": "unavailable"/);
    const result = await run.call("leave_email", { messageId: detail.summary.id, reason: "Neither lookup could be read." });
    assert.equal(result.isError, false);
    assert.ok(run.outcomes.deferred.has(detail.summary.id));
    assert.equal(run.outcomes.verdicts.size, 0);
  });

  it("refuses to defer when only one lookup was unavailable (#1982)", async () => {
    const detail = mail();
    const run = harness([candidate(detail)], { folders: true });
    await run.call("search_mailboxes", { messageId: detail.summary.id, query: "QDOS26001" });
    await run.call("search_old_system_folders", { messageId: detail.summary.id, query: "QDOS26001" });
    const result = await run.call("leave_email", { messageId: detail.summary.id, reason: "The mailboxes could not be searched." });
    assert.equal(result.isError, true);
    assert.equal(run.outcomes.deferred.size, 0);
  });

  it("refuses to defer an e-mail whose own lookups were never unavailable (#1982)", async () => {
    const searched = mail();
    const other = mail();
    const run = harness([candidate(searched), candidate(other)]);
    await run.call("search_mailboxes", { messageId: searched.summary.id, query: "QDOS26001" });
    await run.call("search_old_system_folders", { messageId: searched.summary.id, query: "QDOS26001" });
    const result = await run.call("leave_email", { messageId: other.summary.id, reason: "The lookups were down." });
    assert.equal(result.isError, true);
    assert.equal(run.outcomes.deferred.size, 0);
  });
});

describe("search_old_system_folders", () => {
  it("finds a job folder through what is filed in it, by the Principal's reference", async () => {
    const detail = mail();
    const pegasus = new FixturePegasus({
      candidates: [candidate(detail)],
      mailboxCorpus: [],
      folders: [
        { name: "OAK24183", modifiedAtUtc: "2024-12-11T11:50:04Z", contents: ["FW_ Our Ref_ NAD_AURANGZEB_S405449_001.msg", "Our Reference: S405449.001"] },
        { name: "s444bkr", modifiedAtUtc: null },
      ],
    });
    const run = harness([candidate(detail)], { pegasus });

    const mailboxes = await run.call("search_mailboxes", { messageId: detail.summary.id, query: "S405449.001" });
    assert.match(mailboxes.text, /"messages": \[\]/);
    const folders = await run.call("search_old_system_folders", { messageId: detail.summary.id, query: "S405449.001" });
    assert.equal(folders.isError, false);
    assert.match(folders.text, /"name": "OAK24183"/);
    assert.doesNotMatch(folders.text, /s444bkr/);

    const classified = await run.call("classify_email", {
      messageId: detail.summary.id,
      category: "pre-pegasus-case",
      reason: "Oakwood chases S405449.001, which Pegasus holds no Case for; the old system holds it as OAK24183.",
    });
    assert.equal(classified.isError, false);
    assert.ok(run.outcomes.verdicts.has(detail.summary.id));
  });
});

describe("open_triage (#1890)", () => {
  const triageRequest = (subject: string) => mail({ outcome: "Classified", category: "triage-request", subject });

  it("opens the Triage with a registration written in the subject", async () => {
    const detail = triageRequest("Triage request AB12 CDE");
    const run = harness([candidate(detail)]);
    const result = await run.call("open_triage", {
      messageId: detail.summary.id, vehicleRegistration: "ab12cde", source: "subject", reason: "The subject names AB12 CDE.",
    });
    assert.equal(result.isError, false, result.text);
    assert.match(result.text, /^Opened Triage t\.REPLAY-/);
    assert.deepEqual(run.pegasus.writes.map((write) => [write.kind, write.detail]), [["triage", "AB12CDE"]]);
    assert.ok(run.outcomes.verdicts.has(detail.summary.id));
  });

  it("refuses a registration that is not written where the model says", async () => {
    const detail = triageRequest("Triage request XAB12CDE");
    const run = harness([candidate(detail)]);
    const result = await run.call("open_triage", {
      messageId: detail.summary.id, vehicleRegistration: "AB12CDE", source: "subject", reason: "Read it.",
    });
    assert.equal(result.isError, true);
    assert.equal(run.pegasus.writes.length, 0);
    assert.equal(run.outcomes.verdicts.size, 0);
  });

  it("refuses a registration written only in the quoted history", async () => {
    const detail = mail({
      outcome: "Classified", category: "triage-request", subject: "Triage request",
      body: "Please assess the car.\n\nFrom: Desk\nSent: 1 November 2026\nTo: Sender\nSubject: An older job\n\nThe older vehicle was ZZ99 ZZZ.",
      freshBody: "Please assess the car.\n",
    });
    const run = harness([candidate(detail)]);
    const result = await run.call("open_triage", {
      messageId: detail.summary.id, vehicleRegistration: "ZZ99ZZZ", source: "body", reason: "The body names ZZ99 ZZZ.",
    });
    assert.equal(result.isError, true);
    assert.match(result.text, /does not appear in the e-mail's body/);
    assert.equal(run.pegasus.writes.length, 0);
    assert.equal(run.outcomes.verdicts.size, 0);
  });

  it("opens with a registration written in the fresh body or an attachment's text", async () => {
    const inBody = mail({
      outcome: "Classified", category: "triage-request", subject: "Triage request",
      body: "Please assess AB12 CDE.\n\nFrom: Desk\nSent: 1 November 2026\nTo: Sender\nSubject: An older job\n\nThanks.",
      freshBody: "Please assess AB12 CDE.\n",
    });
    const inAttachment = mail({
      outcome: "Classified", category: "triage-request", subject: "Triage request",
      attachments: [{ fileName: "request.pdf", mediaType: "application/pdf" }],
    });
    const run = harness([candidate(inBody), candidate(inAttachment, { attachmentTexts: ["Vehicle: CD34 EFG"] })]);

    const fromBody = await run.call("open_triage", {
      messageId: inBody.summary.id, vehicleRegistration: "AB12CDE", source: "body", reason: "The body names AB12 CDE.",
    });
    assert.equal(fromBody.isError, false, fromBody.text);
    const fromAttachment = await run.call("open_triage", {
      messageId: inAttachment.summary.id, vehicleRegistration: "CD34EFG", source: "attachment", attachmentOrdinal: 0,
      reason: "The attached request names CD34 EFG.",
    });
    assert.equal(fromAttachment.isError, false, fromAttachment.text);
    assert.deepEqual(run.pegasus.writes.map((write) => [write.kind, write.detail]), [["triage", "AB12CDE"], ["triage", "CD34EFG"]]);
  });

  it("refuses a body read when Pegasus gives no fresh body", async () => {
    const detail = mail({ outcome: "Classified", category: "triage-request", subject: "Triage request", body: "Please assess AB12 CDE.", freshBody: null });
    const run = harness([candidate(detail)]);
    const result = await run.call("open_triage", {
      messageId: detail.summary.id, vehicleRegistration: "AB12CDE", source: "body", reason: "The body names AB12 CDE.",
    });
    assert.equal(result.isError, true);
    assert.equal(run.pegasus.writes.length, 0);
  });

  it("opens from photographs only with the plate Pegasus's reader agreed on", async () => {
    const detail = triageRequest("Triage request");
    const reads = { state: "read" as const, registration: "AB12CDE", readRegistrations: ["AB12CDE"] };
    const run = harness([candidate(detail, { photoReads: reads })]);
    const args = { messageId: detail.summary.id, vehicleRegistration: "AB12CDE", source: "photos", reason: "Pegasus read AB12CDE." };

    const unread = await run.call("open_triage", args);
    assert.equal(unread.isError, true, "the photographs must be read first");

    await run.call("read_photos", { messageId: detail.summary.id });
    const opened = await run.call("open_triage", args);
    assert.equal(opened.isError, false, opened.text);

    const other = await run.call("open_triage", { ...args, vehicleRegistration: "ZZ99ZZZ" });
    assert.equal(other.isError, true);
  });

  it("refuses an e-mail that is not a triage-request", async () => {
    const detail = mail({ subject: "AB12CDE" });
    const run = harness([candidate(detail)]);
    const result = await run.call("open_triage", {
      messageId: detail.summary.id, vehicleRegistration: "AB12CDE", source: "subject", reason: "Read it.",
    });
    assert.equal(result.isError, true);
    assert.match(result.text, /classify it first/);
  });
});

/** The look for an existing job that create_case waits for (#2474): both searches and every non-image attachment read. */
async function lookForExistingJob(run: Harness, messageId: string, attachmentOrdinals: number[] = []): Promise<void> {
  await run.call("search_mailboxes", { messageId, query: "AB12CDE" });
  await run.call("search_old_system_folders", { messageId, query: "AB12CDE" });
  for (const attachmentOrdinal of attachmentOrdinals) {
    await run.call("read_attachment", { messageId, attachmentOrdinal });
  }
}

describe("create_case", () => {
  const facts = { claimantName: "Pat Example", claimNumber: "REF-1", vehicleRegistration: "AB12CDE" };

  /**
   * A new-instruction e-mail with no Case, and what pegasus_intake_get says of its received item.
   * Its lookups are made unless looked is false.
   */
  async function instruction(intake: Partial<IntakeDetail>, options: { subject?: string; body?: string; dryRun?: boolean; looked?: boolean } = {}) {
    const receiptId = randomUUID();
    const detail = mail({
      outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId,
      ...(options.subject ? { subject: options.subject } : {}),
      ...(options.body ? { body: options.body } : {}),
    });
    const candidates = [candidate(detail)];
    const pegasus = new FixturePegasus({ candidates, intake: { [receiptId]: intake } });
    const run = harness(candidates, { pegasus, ...(options.dryRun ? { dryRun: true } : {}) });
    if (options.looked !== false) {
      await lookForExistingJob(run, detail.summary.id);
    }
    return { detail, run };
  }

  it("creates the Case when Pegasus suggested no inspection address", async () => {
    const { detail, run } = await instruction({ inspectionAddressState: "Unresolved", inspectionAddressSuggestionFingerprint: null });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection." });
    assert.equal(result.isError, false, result.text);
    assert.match(result.text, /^Created Case REPLAY-/);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["case"]);
    assert.ok(!run.pegasus.writes[0]?.detail.includes("principalCode"), "an established Principal is never named again");
  });

  it("gives accept the sender's one directory Principal when the item established none", async () => {
    const { detail, run } = await instruction({
      establishedPrincipalCode: null, senderDirectoryPrincipalCode: "ABRAHAMS", draft: null,
      inspectionAddressState: "Unresolved",
    });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection.", ...facts });
    assert.equal(result.isError, false, result.text);
    assert.equal(JSON.parse(run.pegasus.writes[0]?.detail ?? "{}").principalCode, "ABRAHAMS");
  });

  describe("a sender the directory ties to several Principals", () => {
    const several = {
      establishedPrincipalCode: null, senderDirectoryPrincipalCode: null,
      senderDirectoryPrincipalChoices: ["ACSP", "RJS"], draft: null, inspectionAddressState: "Unresolved",
    };

    it("lists the codes first and writes nothing", async () => {
      const { detail, run } = await instruction(several);
      const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection.", ...facts });
      assert.equal(result.isError, true);
      assert.match(result.text, /several Principals: ACSP, RJS/);
      assert.deepEqual(run.pegasus.writes, []);
      assert.equal(run.outcomes.verdicts.has(detail.summary.id), false);
    });

    it("gives accept the chosen code, spelled as Pegasus lists it", async () => {
      const { detail, run } = await instruction(several);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "It asks for a private report.", principalCode: "acsp", ...facts,
      });
      assert.equal(result.isError, false, result.text);
      assert.equal(JSON.parse(run.pegasus.writes[0]?.detail ?? "{}").principalCode, "ACSP");
    });

    it("refuses a code outside the set without writing", async () => {
      const { detail, run } = await instruction(several);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "It names QDOS.", principalCode: "QDOS", ...facts,
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /not one of the Principals Pegasus ties this sender to: ACSP, RJS/);
      assert.deepEqual(run.pegasus.writes, []);
    });

    it("leaves the e-mail for staff when asked twice and the instruction names no one", async () => {
      const { detail, run } = await instruction(several);
      await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection.", ...facts });
      const second = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection.", ...facts });
      assert.equal(second.isError, true);
      assert.match(second.text, /does not say whose work it is/);
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
      assert.equal((await run.pegasus.get(detail.summary.id)).classification?.current.category, null);
    });

    it("takes the type away when Pegasus refuses the choice", async () => {
      const receiptId = randomUUID();
      const detail = mail({ outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId });
      class Refusing extends FixturePegasus {
        override async intakeAction(): Promise<never> {
          throw new Error('A Case for ACSP is made from this sender\'s e-mail only when it asks for a "private report", and this one does not.');
        }
      }
      const candidates = [candidate(detail)];
      const run = harness(candidates, { pegasus: new Refusing({ candidates, intake: { [receiptId]: several } }) });
      await lookForExistingJob(run, detail.summary.id);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "ACSP's work.", principalCode: "ACSP", ...facts,
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /Pegasus refused the Case: A Case for ACSP/);
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
    });

    it("never takes a code where Pegasus names the Principal", async () => {
      const { detail, run } = await instruction({});
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The letter instructs an inspection.", principalCode: "ACSP",
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /Pegasus names the Principal/);
      assert.deepEqual(run.pegasus.writes, []);
    });
  });

  for (const [hasEffectiveSender, refusal] of [
    [false, "Pegasus knows no Principal for this e-mail. The e-mail waits for staff."],
    [true, "Pegasus knows no Principal for this e-mail: its sender matched no route and belongs to no one active Principal Contact. The e-mail waits for staff."],
  ] as const) {
    it(`clears the type and records the refusal for ${hasEffectiveSender ? "an unmatched" : "an unproved"} sender`, async () => {
      const { detail, run } = await instruction({
        establishedPrincipalCode: null, hasEffectiveSender, senderDirectoryPrincipalCode: null, draft: null,
      });
      const messageId = detail.summary.id;
      const reason = "The letter instructs an inspection.";
      const result = await run.call("create_case", { messageId, reason, ...facts });
      assert.equal(result.isError, true);
      assert.equal(result.text, refusal);
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
      assert.equal(run.pegasus.writes[0]?.detail, `correspondence: Classifier agent: ${reason} ${refusal}`);
      assert.equal(run.outcomes.acts.get(messageId)?.refusal, refusal);
      assert.equal((await run.pegasus.get(messageId)).classification?.current.category, null);
      assert.ok(run.outcomes.verdicts.has(messageId));
    });
  }

  it("takes the type away when Pegasus refuses the Case", async () => {
    const receiptId = randomUUID();
    const detail = mail({ outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId });
    class Refusing extends FixturePegasus {
      override async intakeAction(): Promise<never> {
        throw new Error("Vehicle registration is needed before this item can become a case.");
      }
    }
    const candidates = [candidate(detail)];
    const run = harness(candidates, { pegasus: new Refusing({ candidates, intake: { [receiptId]: {} } }) });
    await lookForExistingJob(run, detail.summary.id);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection." });
    assert.equal(result.isError, true);
    assert.match(result.text, /Pegasus refused the Case: Vehicle registration is needed/);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
    assert.equal((await run.pegasus.get(detail.summary.id)).classification?.current.category, null);
  });

  it("retries a failed allocation once its cause is corrected, rather than accepting again", async () => {
    const receiptId = randomUUID();
    const attemptId = randomUUID();
    const detail = mail({ outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId });
    const actions: Record<string, unknown>[] = [];
    class Recording extends FixturePegasus {
      override async intakeAction(args: Parameters<FixturePegasus["intakeAction"]>[0]) {
        actions.push(args);
        return super.intakeAction(args);
      }
    }
    const candidates = [candidate(detail)];
    const pegasus = new Recording({
      candidates,
      intake: { [receiptId]: { allocation: { attemptId, status: "FailedRecoverable", safeReason: "The selected Principal is not available.", canRetry: true } } },
    });
    const run = harness(candidates, { pegasus });
    await lookForExistingJob(run, detail.summary.id);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "Park House instructs an inspection." });
    assert.equal(result.isError, false, result.text);
    assert.deepEqual(actions.map((item) => item.action), ["allocate"]);
    assert.equal(actions[0]?.expectedAttemptId, attemptId);
  });

  it("refuses a failed allocation Pegasus will not retry, without accepting again", async () => {
    const receiptId = randomUUID();
    const detail = mail({ outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId });
    const actions: Record<string, unknown>[] = [];
    class Recording extends FixturePegasus {
      override async intakeAction(args: Parameters<FixturePegasus["intakeAction"]>[0]) {
        actions.push(args);
        return super.intakeAction(args);
      }
    }
    const candidates = [candidate(detail)];
    const pegasus = new Recording({
      candidates,
      intake: { [receiptId]: { allocation: { attemptId: randomUUID(), status: "FailedBlocked", safeReason: "Review this item before creating a case.", canRetry: false } } },
    });
    const run = harness(candidates, { pegasus });
    await lookForExistingJob(run, detail.summary.id);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "Park House instructs an inspection." });
    assert.equal(result.isError, true);
    assert.match(result.text, /Review this item before creating a case/);
    assert.deepEqual(actions, []);
  });

  it("does not hold back a Case for a missing claimant name or claim number", async () => {
    const { detail, run } = await instruction({
      draft: { claimantName: null, claimNumber: null, vehicleRegistration: "AB12CDE", dateOfIncident: null },
      missingIdentityFields: [],
    });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection." });
    assert.equal(result.isError, false, result.text);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["case"]);
  });

  describe("a website enquiry", () => {
    const website = { websiteEnquiry: true, establishedPrincipalCode: null, senderDirectoryPrincipalCode: null, draft: null };
    const enquiry = { subject: "New General Enquiry - Pat Example", body: "Name: Pat Example\nRegistration: MJ15 UCT\nPlease inspect my car." };

    it("makes the private customer's one-off Case and links the e-mail to it", async () => {
      const { detail, run } = await instruction(website, enquiry);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example", vehicleRegistration: "mj15uct",
      });
      assert.equal(result.isError, false, result.text);
      assert.equal(result.text, "Created one-off Case MJ15UCT and linked the e-mail to it.");
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["one-off", "link"]);
      assert.equal(run.pegasus.writes[0]?.messageId, detail.summary.id);
      assert.equal((await run.pegasus.get(detail.summary.id)).summary.caseReference, "MJ15UCT");
      assert.ok(run.outcomes.written.has(detail.summary.id));
    });

    it("waits for staff with no type when the enquiry gives no registration", async () => {
      const { detail, run } = await instruction(website, enquiry);
      const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example" });
      assert.equal(result.isError, true);
      assert.match(result.text, /waits for staff/);
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
    });

    it("refuses a name or a registration the enquiry does not write", async () => {
      const { detail, run } = await instruction(website, enquiry);
      const wrongPlate = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example", vehicleRegistration: "AB12CDE",
      });
      const wrongName = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Sam Other", vehicleRegistration: "MJ15UCT",
      });
      assert.match(wrongPlate.text, /AB12CDE is not written in the enquiry/);
      assert.match(wrongName.text, /Sam Other is not written in the enquiry/);
      assert.deepEqual(run.pegasus.writes, []);
    });

    it("is refused without the lookups: no one-off Case and no link", async () => {
      const { detail, run } = await instruction(website, { ...enquiry, looked: false });
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example", vehicleRegistration: "MJ15 UCT",
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /^Before a Case is created, look for an existing job\./);
      assert.deepEqual(run.pegasus.writes, []);
      assert.equal((await run.pegasus.get(detail.summary.id)).summary.caseId, null);
    });

    it("makes the one-off Case and links the e-mail once the lookups are made", async () => {
      const { detail, run } = await instruction(website, { ...enquiry, looked: false });
      const refused = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example", vehicleRegistration: "MJ15UCT",
      });
      assert.equal(refused.isError, true);
      await lookForExistingJob(run, detail.summary.id);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example", vehicleRegistration: "MJ15UCT",
      });
      assert.equal(result.isError, false, result.text);
      assert.equal(result.text, "Created one-off Case MJ15UCT and linked the e-mail to it.");
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["one-off", "link"]);
    });

    it("writes nothing in a dry run", async () => {
      const { detail, run } = await instruction(website, { ...enquiry, dryRun: true });
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example", vehicleRegistration: "MJ15 UCT",
      });
      assert.equal(result.text, "Dry run: would create the one-off Case and link the e-mail to it.");
      assert.deepEqual(run.pegasus.writes, []);
    });
  });
});

describe("the read tools' bounds", () => {
  it("cuts the body at BodyLimit", async () => {
    const detail = mail({ body: "x".repeat(BodyLimit + 10) });
    const run = harness([candidate(detail)]);
    const result = await run.call("read_email", { messageId: detail.summary.id });
    const body = (JSON.parse(result.text) as { body: string }).body;
    assert.equal(body, `${"x".repeat(BodyLimit)}\n[truncated]`);
  });

  it("reads an attachment's text up to AttachmentTextLimit and refuses an ordinal past the list", async () => {
    const detail = mail({ attachments: [{ fileName: "letter.pdf", mediaType: "application/pdf" }] });
    const run = harness([candidate(detail, { attachmentTexts: ["y".repeat(AttachmentTextLimit + 5)] })]);
    const read = JSON.parse((await run.call("read_attachment", { messageId: detail.summary.id, attachmentOrdinal: 0 })).text) as { text: string; isTruncated: boolean };
    assert.equal(read.text.length, AttachmentTextLimit);
    assert.equal(read.isTruncated, true);
    const past = await run.call("read_attachment", { messageId: detail.summary.id, attachmentOrdinal: 1 });
    assert.equal(past.isError, true);
  });

  it("refuses a message that is not in the batch", async () => {
    const run = harness([candidate(mail())]);
    const result = await run.call("read_email", { messageId: "00000000-0000-4000-8000-000000000000" });
    assert.equal(result.isError, true);
  });
});

describe("appearsIn", () => {
  it("matches a registration as a whole token, spaced or not", () => {
    assert.ok(appearsIn("AB12CDE", "Please triage AB12 CDE today"));
    assert.ok(appearsIn("AB12CDE", "reg: ab12cde."));
    assert.ok(!appearsIn("AB12CDE", "ref XAB12CDE"));
    assert.ok(!appearsIn("AB12CDE", "AB12CDEF"));
    assert.ok(!appearsIn("AB12CDE", null));
  });
});

describe("read_case and open_query's guard", () => {
  const linkedCase = (state: string, hasOpenQuery = false) => ({
    reference: "QDOS26001",
    caseType: "Standard",
    principal: "QDOS",
    state,
    registration: "AB12CDE",
    claimant: "A Claimant",
    claimNumber: "CL-1",
    hasOpenQuery,
  });

  function setup(state: string, options: { dryRun?: boolean; hasOpenQuery?: boolean } = {}) {
    const caseId = randomUUID();
    const detail = mail({ caseId, category: "correspondence", outcome: "Classified" });
    const pegasus = new FixturePegasus({
      candidates: [candidate(detail)],
      linkedCases: { [caseId]: linkedCase(state, options.hasOpenQuery) },
    });
    const run = harness([candidate(detail)], { pegasus, ...(options.dryRun ? { dryRun: true } : {}) });
    return { run, id: detail.summary.id };
  }

  it("reads the linked Case's stage, report, query and identity facts", async () => {
    const { run, id } = setup("ReportSent", { hasOpenQuery: true });

    const result = await run.call("read_case", { messageId: id });

    assert.equal(result.isError, false, result.text);
    assert.deepEqual(JSON.parse(result.text), {
      reference: "QDOS26001",
      caseType: "Standard",
      principal: "QDOS",
      stage: "ReportSent",
      reportSent: true,
      hasOpenQuery: true,
      registration: "AB12CDE",
      claimant: "A Claimant",
      claimNumber: "CL-1",
    });
    assert.deepEqual(run.pegasus.writes, []);
  });

  it("says a Case before its report is sent has no report sent", async () => {
    const { run, id } = setup("ReportPreparation");

    const result = await run.call("read_case", { messageId: id });

    assert.equal(JSON.parse(result.text).reportSent, false);
  });

  it("refuses an e-mail with no Case, and one that is not listed", async () => {
    const detail = mail();
    const run = harness([candidate(detail)]);

    const unlinked = await run.call("read_case", { messageId: detail.summary.id });
    const unlisted = await run.call("read_case", { messageId: randomUUID() });

    assert.equal(unlinked.isError, true);
    assert.match(unlinked.text, /not linked to a Case/);
    assert.equal(unlisted.isError, true);
    assert.match(unlisted.text, /not in this run's eligible list/);
  });

  it("opens the query on a Case whose report is sent", async () => {
    const { run, id } = setup("ReportSent");

    const result = await run.call("open_query", { messageId: id, categoryType: "ClientQuery", category: "Pav" });

    assert.equal(result.isError, false, result.text);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["query"]);
    assert.match(run.pegasus.writes[0]?.detail ?? "", /ClientQuery:Pav/);
    assert.ok(run.outcomes.verdicts.has(id));
  });

  it("refuses disallowed query category combinations before calling Pegasus", async () => {
    const { run, id } = setup("ReportSent");

    const missing = await run.call("open_query", { messageId: id, categoryType: "TpiQuery" });
    const extra = await run.call("open_query", { messageId: id, categoryType: "Miscellaneous", category: "Pav" });
    const wrong = await run.call("open_query", { messageId: id, categoryType: "ClientQuery", category: "Consistency" });

    assert.equal(missing.isError, true);
    assert.equal(extra.isError, true);
    assert.equal(wrong.isError, true);
    assert.deepEqual(run.pegasus.writes, []);
  });

  it("does not open a query on a Case whose report is not sent, and writes nothing", async () => {
    const { run, id } = setup("ReportPreparation");

    const result = await run.call("open_query", { messageId: id, categoryType: "TpiQuery", category: "RepairCosts" });

    assert.equal(result.isError, true);
    assert.match(result.text, /QDOS26001 is at ReportPreparation, so its report is not sent/);
    assert.deepEqual(run.pegasus.writes, []);
    assert.equal(run.outcomes.verdicts.has(id), false);
    assert.equal(run.outcomes.failed.size, 0);
  });

  it("applies the same guard in a dry run", async () => {
    const sent = setup("ReportSent", { dryRun: true });
    const notSent = setup("NotReady", { dryRun: true });

    const would = await sent.run.call("open_query", { messageId: sent.id, categoryType: "Miscellaneous" });
    const refused = await notSent.run.call("open_query", { messageId: notSent.id, categoryType: "Miscellaneous" });

    assert.equal(would.text, "Dry run: would open a query.");
    assert.equal(refused.isError, true);
    assert.equal(notSent.run.outcomes.verdicts.has(notSent.id), false);
  });

  it("opens nothing and counts the attempt failed when the Case cannot be read", async () => {
    const caseId = randomUUID();
    const detail = mail({ caseId, category: "correspondence", outcome: "Classified" });
    const pegasus = new FixturePegasus({ candidates: [candidate(detail)] });
    const run = harness([candidate(detail)], { pegasus });

    const result = await run.call("open_query", { messageId: detail.summary.id, categoryType: "TpiQuery", category: "Salvage" });

    assert.equal(result.isError, true);
    assert.match(result.text, /could not read the linked Case/);
    assert.deepEqual(run.pegasus.writes, []);
    assert.ok(run.outcomes.failed.has(detail.summary.id));
  });
});

describe("new-instruction workType guidance and desktop inspection fixture (#2388)", () => {
  it("defines Inspection vs Audit in the prompt and classify_email description without forbidding desktop Audits", () => {
    assert.match(SystemPrompt, /Asking for it at a desk or from images does not make it an Audit/);
    assert.match(SystemPrompt, /audit or review another engineering firm's original report, attached or not/);
    assert.match(SystemPrompt, /ULA letter is an Audit of a garage's repair/);
    assert.match(SystemPrompt, /every instruction from PCH \(Performance Car Hire, pch-ltd\.com\) starts with Inspection/);
    assert.match(SystemPrompt, /includes "NEW INSTRUCTION \(Connexus Audit Report\)" with or without an original report/);
    assert.doesNotMatch(SystemPrompt, /never .* as Audit/i);

    const tools = createClassifierTools({
      pegasus: new FixturePegasus({ candidates: [] }),
      batch: new Map(),
      outcomes: newOutcomes(),
      dryRun: false,
      log: () => {},
    });
    const classify = tools.find((item) => item.name === "classify_email");
    assert.ok(classify?.description);
    assert.match(classify.description, /desktop or from images does not make it an Audit/);
    assert.match(classify.description, /audit or review another firm's original report, attached or not/);
    assert.match(classify.description, /Use Inspection for every PCH instruction including Connexus Audit Report and every QDOS ENGINEER NOTIFICATION/);
    assert.doesNotMatch(classify.description, /never .* as Audit/i);
  });

  it("states fixed-rules-first fallback order and defines core domain terms in the prompt and tools", () => {
    assert.match(SystemPrompt, /fixed rules decide first/i);
    assert.match(SystemPrompt, /only the fallback/i);
    assert.match(SystemPrompt, /Case: a permanent record of Collision Engineers work/);
    assert.match(SystemPrompt, /NotReady .* Review .* ReportPreparation .* ReportSent .* Held .* Closed/);
    assert.deepEqual(WorkTypes, ["Inspection", "Audit"]);
    assert.doesNotMatch(SystemPrompt, /InspectionAndAudit/);
    assert.match(SystemPrompt, /Use Inspection when the instruction asks for the firm's own report and a later Audit/);
    assert.match(SystemPrompt, /Triage Case/i);
    assert.match(SystemPrompt, /Query: a record on a Case opened once the report is sent.*dispute.*amendment request.*neither a mail category nor a Case state/s);
    assert.match(SystemPrompt, /Reply context \(isReplyContext\)/);
    assert.match(SystemPrompt, /Case correspondence; unlinked it waits in the Inbox's No Case Found scope/);

    const tools = createClassifierTools({
      pegasus: new FixturePegasus({ candidates: [] }),
      batch: new Map(),
      outcomes: newOutcomes(),
      dryRun: false,
      log: () => {},
    });
    const classify = tools.find((item) => item.name === "classify_email");
    const openQuery = tools.find((item) => item.name === "open_query");
    const openTriage = tools.find((item) => item.name === "open_triage");
    const readCase = tools.find((item) => item.name === "read_case");
    assert.match(classify?.description ?? "", /correspondence means no category/);
    assert.match(classify?.description ?? "", /triage-request is an assessment request/);
    assert.match(classify?.description ?? "", /pre-pegasus-case is mail about a case still run in the old system/);
    assert.match(openQuery?.description ?? "", /Query record \(not a mail category and not a Case state\).*dispute.*amendment request/);
    assert.match(openTriage?.description ?? "", /Triage Case \(t\. reference/);
    assert.match(readCase?.description ?? "", /NotReady, Review, ReportPreparation/);
  });

  it("classifies a Parkers Solicitors desktop report from images as new-instruction Inspection and creates the Case", async () => {
    const detail = mail({
      subject: "Parkers Case: P856335/001 - DL73 YHS",
      body: "Please find attached our letter of instruction.",
      attachments: [{ fileName: "instruction.pdf", mediaType: "application/pdf" }],
    });
    const receiptId = detail.summary.intakeReceiptId;
    assert.ok(receiptId);

    const item = candidate(detail, {
      attachmentTexts: ["Please provide a Desktop Report on the repair costs for DL73 YHS from the attached images."],
    });
    const pegasus = new FixturePegasus({
      candidates: [item],
      intake: {
        [receiptId]: {
          establishedPrincipalCode: "PARKERS",
          draft: {
            claimantName: "Jane Doe",
            claimNumber: "P856335/001",
            vehicleRegistration: "DL73 YHS",
            dateOfIncident: "2026-03-01",
          },
        },
      },
    });
    const run = harness([item], { pegasus });
    const id = detail.summary.id;

    const attachment = await run.call("read_attachment", { messageId: id, attachmentOrdinal: 0 });
    assert.equal(attachment.isError, false);
    assert.match(attachment.text, /Desktop Report/);

    const classified = await run.call("classify_email", {
      messageId: id,
      category: "new-instruction",
      workType: "Inspection",
      reason: "Parkers Solicitors instruction asking for a desktop report from images.",
    });
    assert.equal(classified.isError, false);
    assert.equal(classified.text, "Classified as new-instruction.");

    await lookForExistingJob(run, id);
    const created = await run.call("create_case", {
      messageId: id,
      reason: "Parkers Solicitors desktop inspection instruction.",
    });
    assert.equal(created.isError, false);
    assert.match(created.text, /^Created Case /);

    assert.equal((await pegasus.get(id)).classification?.current.caseType, "Inspection");
    const classifyWrite = pegasus.writes.find((write) => write.kind === "classify");
    assert.ok(classifyWrite);
    assert.match(classifyWrite.detail, /^new-instruction \(Inspection\):/);
    assert.ok(pegasus.writes.some((write) => write.kind === "case" && write.messageId === id));
  });
});

describe("create_case waits for a look at an existing job (#2474)", () => {
  const reason = "The letter instructs an inspection.";
  const pdf = (fileName: string) => ({ fileName, mediaType: "application/pdf" });
  const photo = (fileName: string) => ({ fileName, mediaType: "image/jpeg" });

  /** A new-instruction e-mail with no Case; its fixture has no folders or mailboxes, so both searches answer unavailable. */
  function newInstruction(options: { attachments?: { fileName: string; mediaType: string }[]; dryRun?: boolean; noText?: boolean; pegasus?: (candidates: ReturnType<typeof candidate>[], receiptId: string) => FixturePegasus } = {}) {
    const receiptId = randomUUID();
    const detail = mail({
      outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId,
      ...(options.attachments ? { attachments: options.attachments } : {}),
    });
    const candidates = [candidate(detail, { attachmentTexts: (options.attachments ?? []).map(() => (options.noText ? null : "Letter text.")) })];
    const pegasus = options.pegasus?.(candidates, receiptId) ?? new FixturePegasus({ candidates, intake: { [receiptId]: {} } });
    return { detail, run: harness(candidates, { pegasus, ...(options.dryRun ? { dryRun: true } : {}) }) };
  }

  it("refuses with nothing looked up, names all three things still to do and writes nothing", async () => {
    const { detail, run } = newInstruction({ attachments: [pdf("letter.pdf"), pdf("estimate.pdf"), photo("front.jpg")] });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(result.isError, true);
    assert.match(result.text, /^Before a Case is created, look for an existing job\./);
    assert.match(result.text, /search_mailboxes/);
    assert.match(result.text, /search_old_system_folders/);
    assert.match(result.text, /read_attachment for attachments 0 and 1\./);
    assert.deepEqual(run.pegasus.writes, []);
    assert.equal(run.outcomes.verdicts.size, 0);
    assert.equal(run.outcomes.failed.size, 0);
  });

  it("names only what is still missing", async () => {
    const { detail, run } = newInstruction({ attachments: [pdf("letter.pdf")] });
    await run.call("search_mailboxes", { messageId: detail.summary.id, query: "AB12CDE" });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(result.isError, true);
    assert.doesNotMatch(result.text, /search_mailboxes/);
    assert.match(result.text, /search_old_system_folders; read_attachment for attachment 0\./);
  });

  it("creates the Case once both searches are made and every non-image attachment is read; an image needs no read", async () => {
    const { detail, run } = newInstruction({ attachments: [pdf("letter.pdf"), photo("front.jpg")] });
    await lookForExistingJob(run, detail.summary.id, [0]);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(result.isError, false, result.text);
    assert.match(result.text, /^Created Case REPLAY-/);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["case"]);
  });

  it("counts a search that answered unavailable or threw", async () => {
    class Failing extends FixturePegasus {
      override async searchMailboxes(): Promise<never> {
        throw new Error("The mailboxes could not be read.");
      }
    }
    const { detail, run } = newInstruction({
      pegasus: (candidates, receiptId) => new Failing({ candidates, intake: { [receiptId]: {} } }),
    });
    const mailboxes = await run.call("search_mailboxes", { messageId: detail.summary.id, query: "AB12CDE" });
    assert.equal(mailboxes.isError, true);
    const folders = await run.call("search_old_system_folders", { messageId: detail.summary.id, query: "AB12CDE" });
    assert.match(folders.text, /"state": "unavailable"/);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(result.isError, false, result.text);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["case"]);
  });

  it("does not count a refused attachment read, and counts one that returned no text", async () => {
    class Refusing extends FixturePegasus {
      override async attachmentText(): Promise<never> {
        throw new Error("The reader is down.");
      }
    }
    const refused = newInstruction({
      attachments: [pdf("letter.pdf")],
      pegasus: (candidates, receiptId) => new Refusing({ candidates, intake: { [receiptId]: {} } }),
    });
    await lookForExistingJob(refused.run, refused.detail.summary.id);
    const read = await refused.run.call("read_attachment", { messageId: refused.detail.summary.id, attachmentOrdinal: 0 });
    assert.equal(read.isError, true);
    const result = await refused.run.call("create_case", { messageId: refused.detail.summary.id, reason });
    assert.equal(result.isError, true);
    assert.match(result.text, /read_attachment for attachment 0\./);
    assert.deepEqual(refused.run.pegasus.writes, []);

    const noText = newInstruction({ attachments: [pdf("scan.pdf")], noText: true });
    await lookForExistingJob(noText.run, noText.detail.summary.id);
    const empty = await noText.run.call("read_attachment", { messageId: noText.detail.summary.id, attachmentOrdinal: 0 });
    assert.equal(empty.isError, false);
    assert.match(empty.text, /"text": null/);
    const created = await noText.run.call("create_case", { messageId: noText.detail.summary.id, reason });
    assert.equal(created.isError, false, created.text);
  });

  /** A promise the test settles by hand. */
  function deferred() {
    let release!: () => void;
    const gate = new Promise<void>((resolveGate) => {
      release = resolveGate;
    });
    return { gate, release };
  }

  it("does not let create_case pass while a mailbox search is still pending", async () => {
    const { gate, release } = deferred();
    class Slow extends FixturePegasus {
      override async searchMailboxes(query: string, pageSize: number) {
        await gate;
        return super.searchMailboxes(query, pageSize);
      }
    }
    const { detail, run } = newInstruction({ pegasus: (candidates, receiptId) => new Slow({ candidates, intake: { [receiptId]: {} } }) });
    await run.call("search_old_system_folders", { messageId: detail.summary.id, query: "AB12CDE" });
    const pending = run.call("search_mailboxes", { messageId: detail.summary.id, query: "AB12CDE" });
    const early = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(early.isError, true);
    assert.match(early.text, /Still to do for this e-mail: search_mailboxes\./);
    assert.deepEqual(run.pegasus.writes, []);
    release();
    await pending;
    const late = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(late.isError, false, late.text);
  });

  it("does not let create_case pass while a folder search is still pending", async () => {
    const { gate, release } = deferred();
    class Slow extends FixturePegasus {
      override async searchOldSystemFolders(query: string, pageSize: number) {
        await gate;
        return super.searchOldSystemFolders(query, pageSize);
      }
    }
    const { detail, run } = newInstruction({ pegasus: (candidates, receiptId) => new Slow({ candidates, intake: { [receiptId]: {} } }) });
    await run.call("search_mailboxes", { messageId: detail.summary.id, query: "AB12CDE" });
    const pending = run.call("search_old_system_folders", { messageId: detail.summary.id, query: "AB12CDE" });
    const early = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(early.isError, true);
    assert.match(early.text, /Still to do for this e-mail: search_old_system_folders\./);
    assert.deepEqual(run.pegasus.writes, []);
    release();
    await pending;
    const late = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(late.isError, false, late.text);
  });

  it("does not let create_case pass while an attachment read is still pending", async () => {
    const { gate, release } = deferred();
    class Slow extends FixturePegasus {
      override async attachmentText(messageId: string, attachmentOrdinal: number, maximumCharacters: number) {
        await gate;
        return super.attachmentText(messageId, attachmentOrdinal, maximumCharacters);
      }
    }
    const { detail, run } = newInstruction({
      attachments: [pdf("letter.pdf")],
      pegasus: (candidates, receiptId) => new Slow({ candidates, intake: { [receiptId]: {} } }),
    });
    await lookForExistingJob(run, detail.summary.id);
    const pending = run.call("read_attachment", { messageId: detail.summary.id, attachmentOrdinal: 0 });
    const early = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(early.isError, true);
    assert.match(early.text, /read_attachment for attachment 0\./);
    assert.deepEqual(run.pegasus.writes, []);
    release();
    await pending;
    const late = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(late.isError, false, late.text);
  });

  it("does not count a read of an ordinal the e-mail does not have", async () => {
    const { detail, run } = newInstruction({ attachments: [pdf("letter.pdf")] });
    await lookForExistingJob(run, detail.summary.id);
    const past = await run.call("read_attachment", { messageId: detail.summary.id, attachmentOrdinal: 5 });
    assert.equal(past.isError, true);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(result.isError, true);
    assert.match(result.text, /read_attachment for attachment 0\./);
    assert.deepEqual(run.pegasus.writes, []);
  });

  it("does not count lookups made for another e-mail", async () => {
    const first = newInstruction();
    const second = mail({ outcome: "Classified", category: "new-instruction", caseType: "Inspection" });
    const secondReceipt = second.summary.intakeReceiptId ?? "";
    const candidates = [candidate(first.detail), candidate(second)];
    const run = harness(candidates, { pegasus: new FixturePegasus({ candidates, intake: { [secondReceipt]: {} } }) });
    await lookForExistingJob(run, first.detail.summary.id);
    const refused = await run.call("create_case", { messageId: second.summary.id, reason });
    assert.equal(refused.isError, true);
    assert.match(refused.text, /search_mailboxes; search_old_system_folders\./);
    assert.deepEqual(run.pegasus.writes, []);
    await lookForExistingJob(run, second.summary.id);
    const created = await run.call("create_case", { messageId: second.summary.id, reason });
    assert.equal(created.isError, false, created.text);
  });

  it("refuses in a dry run too", async () => {
    const { detail, run } = newInstruction({ dryRun: true });
    const refused = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(refused.isError, true);
    assert.match(refused.text, /^Before a Case is created, look for an existing job\./);
    await lookForExistingJob(run, detail.summary.id);
    const allowed = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.equal(allowed.isError, false, allowed.text);
    assert.deepEqual(run.pegasus.writes, []);
  });

  it("keeps the earlier refusals first: an e-mail that is not new-instruction is told to classify it", async () => {
    const detail = mail({ outcome: "Unclassified" });
    const run = harness([candidate(detail)]);
    const result = await run.call("create_case", { messageId: detail.summary.id, reason });
    assert.match(result.text, /classify it first/);
  });
});

describe("the prompt's work tells and existing-job check (#2474)", () => {
  /** The first column of the table under "### Work type" in docs/product/principals.md. */
  function workTypeCodes(): string[] {
    const document = readFileSync(resolve(process.cwd(), "../../docs/product/principals.md"), "utf8");
    const section = document.split(/^### Work type$/m)[1]?.split(/^### /m)[0] ?? "";
    const codes = section.split("\n")
      .filter((line) => line.startsWith("| ") && !line.startsWith("| Principal") && !line.startsWith("| ---"))
      .map((line) => line.split("|")[1]?.trim() ?? "");
    return [...new Set(codes)];
  }

  it("has a line for every Principal in the Work type table, and QDOS with its three tells", () => {
    const codes = workTypeCodes();
    assert.ok(codes.length >= 10, `the Work type table read as ${codes.join(", ")}`);
    const block = SystemPrompt.slice(
      SystemPrompt.indexOf("How each Principal's instructions look."),
      SystemPrompt.indexOf("Types (use the code):"));
    assert.ok(block.length > 0);
    for (const code of codes) {
      assert.match(block, new RegExp(`^- ${code}: `, "m"), `the prompt has no line for ${code}`);
    }
    assert.match(block, /^- QDOS: /m);
    assert.match(block, /"AUDIT REPORT NOTIFICATION" is Audit/);
    assert.match(block, /"ENGINEER NOTIFICATION" is Inspection, with or without "REPORT \+ AUDIT REPORT"/);
    assert.match(block, /One of each engineer letter is one instruction/);
  });

  it("pins the challenge to the firm's own report and step 4's refusal sentence", () => {
    assert.match(SystemPrompt, /A challenge to Collision Engineers' own report is a query, never new work\./);
    assert.match(SystemPrompt, /It is never an Audit: an Audit is the Principal's own instruction to audit an original report\./);
    assert.match(SystemPrompt, /Another party's report sent for the firm's comments on a job it already reported on is not an Audit instruction \(see above\)\./);
    assert.match(SystemPrompt, /create_case refuses until each attachment that is not an image has been read\./);
    assert.match(SystemPrompt, /create_case refuses until both have been called for the e-mail\./);
    assert.match(SystemPrompt, /Before create_case, read every attached document \(step 4\)\./);
    assert.match(SystemPrompt, /A definitive instruction that follows a Triage is still new work and gets its own Case\./);
    assert.match(SystemPrompt, /If a read is refused, do not create the Case: the e-mail keeps its type and staff create the Case\./);
    assert.match(SystemPrompt, /any Principal may instruct any work type\./);
    assert.match(SystemPrompt, /- QDOS: generated text with its exact casing in an attached document \(a person writing the same words is not the tell\)/);
    assert.match(SystemPrompt, /even beside the generic inspection footer of the same document/);
    assert.match(SystemPrompt, /Pegasus's fixed rules choose nothing\./);
    assert.match(SystemPrompt, /- ULA: every instruction letter Pegasus's rules select by its signature is Audit/);
  });

  it("says in create_case's description that it refuses until the look is made", () => {
    const tools = createClassifierTools({
      pegasus: new FixturePegasus({ candidates: [] }),
      batch: new Map(),
      outcomes: newOutcomes(),
      dryRun: false,
      log: () => {},
    });
    const create = tools.find((item) => item.name === "create_case");
    assert.match(create?.description ?? "", /refuses until, for this e-mail, search_mailboxes and search_old_system_folders have each been called and every attachment that is not an image has been read/);
  });
});

describe("the existing-job replay fixture (#2474)", () => {
  const fixture = JSON.parse(readFileSync(resolve(process.cwd(), "fixtures/existing-job-consistency-report.json"), "utf8")) as Fixture;

  it("lets the lookups the agent should make find the earlier job, and gives it two documents to read", async () => {
    const pegasus = new FixturePegasus(fixture);
    for (const term of ["oak99001", "S900001.001", "ZZ99TST"]) {
      const folders = await pegasus.searchOldSystemFolders(term, 10);
      assert.deepEqual(folders.items.map((item) => item.name), ["OAK99001"], term);
    }
    const mailboxes = await pegasus.searchMailboxes("oak99001", 10);
    assert.equal(mailboxes.items.length, 1);
    const [only] = fixture.candidates;
    assert.equal(only?.detail.attachments.length, 2);
    assert.equal(only?.attachmentTexts?.length, 2);
    assert.equal(only?.detail.summary.caseId, null);
  });

  it("gives the instruction after a Triage a Triage thread to find and no old-system folder", async () => {
    const triage = JSON.parse(readFileSync(resolve(process.cwd(), "fixtures/instruction-after-triage.json"), "utf8")) as Fixture;
    const pegasus = new FixturePegasus(triage);
    const mailboxes = await pegasus.searchMailboxes("YY88 TRI", 10);
    assert.equal(mailboxes.items.length, 1);
    assert.deepEqual((await pegasus.searchOldSystemFolders("YY88 TRI", 10)).items, []);
    assert.equal((await pegasus.searchOldSystemFolders("YY88 TRI", 10)).state, "available");
    assert.equal(triage.candidates[0]?.detail.summary.caseId, null);
  });
});
