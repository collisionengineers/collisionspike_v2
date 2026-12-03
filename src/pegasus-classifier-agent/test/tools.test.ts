import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { describe, it } from "node:test";
import { FixturePegasus } from "../src/fixture-pegasus.js";
import type { IntakeDetail, MailClassification } from "../src/pegasus.js";
import { SystemPrompt } from "../src/prompt.js";
import { appearsIn, AttachmentTextLimit, BodyLimit, createClassifierTools, newOutcomes } from "../src/tools.js";
import { candidate, harness, mail, timedOut } from "./support.js";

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

describe("create_case", () => {
  const facts = { claimantName: "Pat Example", claimNumber: "REF-1", vehicleRegistration: "AB12CDE" };

  /** A new-instruction e-mail with no Case, and what pegasus_intake_get says of its received item. */
  function instruction(intake: Partial<IntakeDetail>, options: { subject?: string; body?: string; dryRun?: boolean } = {}) {
    const receiptId = randomUUID();
    const detail = mail({
      outcome: "Classified", category: "new-instruction", caseType: "Inspection", receiptId,
      ...(options.subject ? { subject: options.subject } : {}),
      ...(options.body ? { body: options.body } : {}),
    });
    const candidates = [candidate(detail)];
    const pegasus = new FixturePegasus({ candidates, intake: { [receiptId]: intake } });
    return { detail, run: harness(candidates, { pegasus, ...(options.dryRun ? { dryRun: true } : {}) }) };
  }

  it("creates the Case when Pegasus suggested no inspection address", async () => {
    const { detail, run } = instruction({ inspectionAddressState: "Unresolved", inspectionAddressSuggestionFingerprint: null });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection." });
    assert.equal(result.isError, false, result.text);
    assert.match(result.text, /^Created Case REPLAY-/);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["case"]);
    assert.ok(!run.pegasus.writes[0]?.detail.includes("principalCode"), "an established Principal is never named again");
  });

  it("gives accept the sender's one directory Principal when the item established none", async () => {
    const { detail, run } = instruction({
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
      const { detail, run } = instruction(several);
      const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection.", ...facts });
      assert.equal(result.isError, true);
      assert.match(result.text, /several Principals: ACSP, RJS/);
      assert.deepEqual(run.pegasus.writes, []);
      assert.equal(run.outcomes.verdicts.has(detail.summary.id), false);
    });

    it("gives accept the chosen code, spelled as Pegasus lists it", async () => {
      const { detail, run } = instruction(several);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "It asks for a private report.", principalCode: "acsp", ...facts,
      });
      assert.equal(result.isError, false, result.text);
      assert.equal(JSON.parse(run.pegasus.writes[0]?.detail ?? "{}").principalCode, "ACSP");
    });

    it("refuses a code outside the set without writing", async () => {
      const { detail, run } = instruction(several);
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "It names QDOS.", principalCode: "QDOS", ...facts,
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /not one of the Principals Pegasus ties this sender to: ACSP, RJS/);
      assert.deepEqual(run.pegasus.writes, []);
    });

    it("leaves the e-mail for staff when asked twice and the instruction names no one", async () => {
      const { detail, run } = instruction(several);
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
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "ACSP's work.", principalCode: "ACSP", ...facts,
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /Pegasus refused the Case: A Case for ACSP/);
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
    });

    it("never takes a code where Pegasus names the Principal", async () => {
      const { detail, run } = instruction({});
      const result = await run.call("create_case", {
        messageId: detail.summary.id, reason: "The letter instructs an inspection.", principalCode: "ACSP",
      });
      assert.equal(result.isError, true);
      assert.match(result.text, /Pegasus names the Principal/);
      assert.deepEqual(run.pegasus.writes, []);
    });
  });

  it("takes the type away when Pegasus knows no Principal for it", async () => {
    const { detail, run } = instruction({ establishedPrincipalCode: null, senderDirectoryPrincipalCode: null, draft: null });
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The letter instructs an inspection.", ...facts });
    assert.equal(result.isError, true);
    assert.match(result.text, /knows no Principal/);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
    assert.match(run.pegasus.writes[0]?.detail ?? "", /^correspondence: Classifier agent: The letter instructs an inspection\. Pegasus knows no Principal/);
    assert.equal((await run.pegasus.get(detail.summary.id)).classification?.current.category, null);
    assert.ok(run.outcomes.verdicts.has(detail.summary.id));
  });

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
    const result = await run.call("create_case", { messageId: detail.summary.id, reason: "Park House instructs an inspection." });
    assert.equal(result.isError, true);
    assert.match(result.text, /Review this item before creating a case/);
    assert.deepEqual(actions, []);
  });

  it("does not hold back a Case for a missing claimant name or claim number", async () => {
    const { detail, run } = instruction({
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
      const { detail, run } = instruction(website, enquiry);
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
      const { detail, run } = instruction(website, enquiry);
      const result = await run.call("create_case", { messageId: detail.summary.id, reason: "The enquiry asks for an inspection.", claimantName: "Pat Example" });
      assert.equal(result.isError, true);
      assert.match(result.text, /waits for staff/);
      assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["classify"]);
    });

    it("refuses a name or a registration the enquiry does not write", async () => {
      const { detail, run } = instruction(website, enquiry);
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

    it("writes nothing in a dry run", async () => {
      const { detail, run } = instruction(website, { ...enquiry, dryRun: true });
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

    const result = await run.call("open_query", { messageId: id });

    assert.equal(result.isError, false, result.text);
    assert.deepEqual(run.pegasus.writes.map((write) => write.kind), ["query"]);
    assert.ok(run.outcomes.verdicts.has(id));
  });

  it("does not open a query on a Case whose report is not sent, and writes nothing", async () => {
    const { run, id } = setup("ReportPreparation");

    const result = await run.call("open_query", { messageId: id });

    assert.equal(result.isError, true);
    assert.match(result.text, /QDOS26001 is at ReportPreparation, so its report is not sent/);
    assert.deepEqual(run.pegasus.writes, []);
    assert.equal(run.outcomes.verdicts.has(id), false);
    assert.equal(run.outcomes.failed.size, 0);
  });

  it("applies the same guard in a dry run", async () => {
    const sent = setup("ReportSent", { dryRun: true });
    const notSent = setup("NotReady", { dryRun: true });

    const would = await sent.run.call("open_query", { messageId: sent.id });
    const refused = await notSent.run.call("open_query", { messageId: notSent.id });

    assert.equal(would.text, "Dry run: would open a query.");
    assert.equal(refused.isError, true);
    assert.equal(notSent.run.outcomes.verdicts.has(notSent.id), false);
  });

  it("opens nothing and counts the attempt failed when the Case cannot be read", async () => {
    const caseId = randomUUID();
    const detail = mail({ caseId, category: "correspondence", outcome: "Classified" });
    const pegasus = new FixturePegasus({ candidates: [candidate(detail)] });
    const run = harness([candidate(detail)], { pegasus });

    const result = await run.call("open_query", { messageId: detail.summary.id });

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
    assert.doesNotMatch(classify.description, /never .* as Audit/i);
  });

  it("states fixed-rules-first fallback order and defines core domain terms in the prompt and tools", () => {
    assert.match(SystemPrompt, /fixed rules decide first/i);
    assert.match(SystemPrompt, /only the fallback/i);
    assert.match(SystemPrompt, /Case: a permanent record of Collision Engineers work/);
    assert.match(SystemPrompt, /NotReady .* Review .* ReportPreparation .* ReportSent .* Held .* Closed/);
    assert.match(SystemPrompt, /InspectionAndAudit: one Case holding Collision Engineers' Inspection and, where one is needed, an Audit of it/);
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
