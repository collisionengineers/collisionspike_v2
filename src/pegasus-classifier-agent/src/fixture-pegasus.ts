// The fixture-backed Pegasus the replay harness and the tests run the tools
// against: it holds a batch in memory, applies each write the way Pegasus
// would, and records it, as it records each run record. Nothing reaches
// Pegasus.
//
// The fixture is { candidates, mailboxCorpus?, folders?, cases?, intake? }:
//   candidates     the batch, in the shape collectBatch builds (MailDetail
//                  plus the suggested Cases for linking), with
//                  attachmentTexts per attachment ordinal and photoReads, the
//                  plate reads pegasus_mail_photo_registrations returns
//   mailboxCorpus  what search_mailboxes may find: message headers with a
//                  preview; a term matches a header whose subject or preview
//                  contains it, case-insensitively. Absent: the search is
//                  unavailable.
//   folders        what search_old_system_folders may find: folder names and,
//                  in contents, the names or text of what is filed in them; a
//                  term matches a folder whose name contains it as a whole
//                  token, as Pegasus matches a reference-shaped term, or
//                  whose contents contain it as a phrase,
//                  case-insensitively. Absent: the search is unavailable.
//   cases          what search_cases may find: link destinations; a term
//                  matches a reference, registration, claimant or claim
//                  number containing it, case-insensitively. Absent: none.
//   linkedCases    per Case id, what read_case and open_query's guard read: the
//                  Case's reference, stage (state ReportSent once its report is
//                  sent) and open query. Absent: the Case is not found.
//   intake         per intakeReceiptId, what pegasus_intake_get returns for
//                  create_case and open_triage. Absent: a draft with every
//                  identity fact, an established Principal and a settled
//                  inspection address, so create_case succeeds.

import { randomUUID } from "node:crypto";
import type {
  CaseCreateResult,
  IntakeActionResult,
  IntakeDetail,
  LinkDestination,
  LinkedCase,
  MailAttachmentText,
  MailboxSearch,
  MailClassification,
  MailDetail,
  MailPhotoRegistrations,
  OldSystemFolderSearch,
  RunRecord,
  RunRecorded,
} from "./pegasus.js";
import type { Candidate, ClassifierPegasus } from "./tools.js";

/** A mailbox header the search may return; text, when given, is what the term is matched against. */
export type CorpusItem = MailboxSearch["items"][number] & { text?: string };

/**
 * A batch member; attachmentTexts holds the reader's text per attachment
 * ordinal (null: none), photos the plate reads recorded for its photographs.
 */
export type FixtureCandidate = Candidate & {
  attachmentTexts?: (string | null)[];
  photoReads?: Omit<MailPhotoRegistrations, "messageId">;
};

export interface Fixture {
  candidates: FixtureCandidate[];
  mailboxCorpus?: CorpusItem[];
  folders?: { name: string; modifiedAtUtc: string | null; contents?: string[] }[];
  cases?: (LinkDestination & { claimNumber?: string | null })[];
  intake?: Record<string, Partial<IntakeDetail>>;
  /** what pegasus_case_get returns per Case id; absent: the Case is not found. */
  linkedCases?: Record<string, Omit<LinkedCase, "caseId">>;
}

export interface Write {
  kind: "classify" | "link" | "query" | "case" | "one-off" | "triage";
  messageId: string;
  detail: string;
}

export class FixturePegasus implements ClassifierPegasus {
  readonly writes: Write[] = [];
  readonly runRecords: RunRecord[] = [];
  private readonly details = new Map<string, MailDetail>();
  private readonly created = new Map<string, string>();
  private readonly oneOffs: (LinkDestination & { claimNumber?: string | null })[] = [];
  private readonly oneOffKeys = new Map<string, CaseCreateResult>();

  constructor(private readonly fixture: Fixture) {
    for (const candidate of fixture.candidates) {
      this.details.set(candidate.detail.summary.id, structuredClone(candidate.detail));
    }
  }

  async get(messageId: string): Promise<MailDetail> {
    const detail = this.details.get(messageId);
    if (!detail) {
      throw new Error("No such message.");
    }
    return structuredClone(detail);
  }

  async correct(args: {
    messageId: string;
    expectedClassificationVersion: number;
    classificationKey: string;
    workType?: string;
    reason: string;
    operationKey: string;
  }): Promise<MailClassification> {
    const detail = await this.require(args.messageId);
    const current = detail.classification!;
    if (current.version !== args.expectedClassificationVersion) {
      throw new Error("The classification has changed since it was read.");
    }
    const isCategory = args.classificationKey !== "correspondence";
    const next: MailClassification = {
      version: current.version + 1,
      currentActor: "automation:replay",
      current: {
        outcome: isCategory ? "Classified" : "Unclassified",
        category: isCategory ? args.classificationKey : null,
        caseType: args.workType ?? null,
        reason: args.reason,
      },
    };
    detail.classification = next;
    detail.summary.classification = next.current;
    detail.summary.classificationActor = next.currentActor;
    this.writes.push({
      kind: "classify",
      messageId: args.messageId,
      detail: `${args.classificationKey}${args.workType ? ` (${args.workType})` : ""}: ${args.reason}`,
    });
    return structuredClone(next);
  }

  async link(args: {
    messageId: string;
    caseId: string;
    expectedIntakeVersion: number;
    expectedCaseVersion: number;
    reason: string;
    operationKey: string;
  }): Promise<MailDetail> {
    const detail = await this.require(args.messageId);
    const candidate = this.fixture.candidates.find((item) => item.detail.summary.id === args.messageId);
    const destination = candidate?.destinations.find((item) => item.caseId === args.caseId)
      ?? candidate?.found?.find((item) => item.caseId === args.caseId)
      ?? this.fixture.cases?.find((item) => item.caseId === args.caseId)
      ?? this.oneOffs.find((item) => item.caseId === args.caseId);
    if (!destination) {
      throw new Error("That Case is not a link destination for the message.");
    }
    detail.summary.caseId = destination.caseId;
    detail.summary.caseReference = destination.reference;
    detail.canLinkCase = false;
    this.writes.push({ kind: "link", messageId: args.messageId, detail: `${destination.reference}: ${args.reason}` });
    return structuredClone(detail);
  }

  async attachmentText(messageId: string, attachmentOrdinal: number, maximumCharacters: number): Promise<MailAttachmentText> {
    const candidate = this.fixture.candidates.find((item) => item.detail.summary.id === messageId);
    const attachment = candidate?.detail.attachments[attachmentOrdinal];
    if (!candidate || !attachment) {
      throw new Error("The message has no attachment at that position.");
    }
    const full = candidate.attachmentTexts?.[attachmentOrdinal] ?? null;
    const isTruncated = full !== null && full.length > maximumCharacters;
    return {
      messageId,
      attachmentOrdinal,
      fileName: attachment.fileName,
      mediaType: attachment.mediaType,
      text: isTruncated ? full.slice(0, maximumCharacters) : full,
      isTruncated,
    };
  }

  async caseGet(caseId: string): Promise<LinkedCase> {
    const found = this.fixture.linkedCases?.[caseId];
    if (!found) {
      throw new Error("The case was not found.");
    }
    return { caseId, ...found };
  }

  async openQuery(args: { messageId: string; operationKey: string }): Promise<{ queryId: string }> {
    await this.require(args.messageId);
    const queryId = randomUUID();
    this.writes.push({ kind: "query", messageId: args.messageId, detail: queryId });
    return { queryId };
  }

  async photoRegistrations(messageId: string): Promise<MailPhotoRegistrations> {
    const candidate = this.fixture.candidates.find((item) => item.detail.summary.id === messageId);
    if (!candidate) {
      throw new Error("No such message.");
    }
    return { messageId, ...(candidate.photoReads ?? { state: "none", registration: null, readRegistrations: [] }) };
  }

  async searchOldSystemFolders(query: string, pageSize: number): Promise<OldSystemFolderSearch> {
    const folders = this.fixture.folders;
    if (!folders) {
      return { query, items: [], isTruncated: false, state: "unavailable" };
    }
    const wanted = query.trim().toLowerCase();
    const hits = folders
      .filter((folder) => folder.name.toLowerCase().split(/[\s_\-,()[\]/;]+/).includes(wanted)
        || (folder.contents ?? []).some((item) => item.toLowerCase().includes(wanted)))
      .map((folder) => ({ folderId: randomUUID(), name: folder.name, modifiedAtUtc: folder.modifiedAtUtc }));
    return { query, items: hits.slice(0, pageSize), isTruncated: hits.length > pageSize, state: "available" };
  }

  async searchMailboxes(query: string, pageSize: number): Promise<MailboxSearch> {
    const corpus = this.fixture.mailboxCorpus;
    if (!corpus) {
      return { query, items: [], mailboxes: [], isTruncated: false, state: "unavailable" };
    }
    const wanted = query.trim().toLowerCase();
    const hits = corpus
      .filter((item) =>
        (item.subject ?? "").toLowerCase().includes(wanted)
        || (item.text ?? item.preview ?? "").toLowerCase().includes(wanted))
      .map(({ text: _text, ...item }) => item);
    const mailboxes = [...new Map(corpus.map((item) => [item.mailboxAddress, item.mailboxId])).entries()]
      .map(([mailboxAddress, mailboxId]) => ({ mailboxId, mailboxAddress, state: "available" as const }));
    return { query, items: hits.slice(0, pageSize), mailboxes, isTruncated: hits.length > pageSize, state: "available" };
  }

  async linkDestinations(_messageId: string, query?: string): Promise<LinkDestination[]> {
    const wanted = (query ?? "").trim().toLowerCase();
    if (!wanted) {
      return [];
    }
    return [...(this.fixture.cases ?? []), ...this.oneOffs]
      .filter((item) => [item.reference, item.registration, item.claimant, item.claimNumber]
        .some((value) => (value ?? "").toLowerCase().includes(wanted)))
      .map(({ claimNumber: _claimNumber, ...item }) => item);
  }

  async intakeGet(receiptId: string): Promise<IntakeDetail> {
    const given = this.fixture.intake?.[receiptId] ?? {};
    const created = this.created.get(receiptId);
    return {
      receiptId,
      version: 1,
      decision: "needs_sorting",
      caseId: created ?? null,
      caseReference: created ? `REPLAY-${created.slice(0, 8)}` : null,
      classifiedCaseType: null,
      establishedPrincipalCode: "REPLAY",
      senderDirectoryPrincipalCode: null,
      senderDirectoryPrincipalChoices: [],
      websiteEnquiry: false,
      draft: { claimantName: "Replay", claimNumber: "Replay", vehicleRegistration: "AB12CDE", dateOfIncident: "2026-01-01" },
      missingIdentityFields: [],
      inspectionAddressState: "Accepted",
      inspectionAddressSuggestion: null,
      inspectionAddressSuggestionFingerprint: null,
      ...given,
    };
  }

  async intakeAction(args: {
    receiptId: string;
    action: "accept" | "allocate" | "resolve_inspection_address" | "open_triage";
    expectedReceiptVersion: number;
    operationKey: string;
    expectedAttemptId?: string;
    reason?: string;
    principalCode?: string;
    claimantName?: string;
    claimNumber?: string;
    vehicleRegistration?: string;
    incidentDate?: string;
  }): Promise<IntakeActionResult> {
    const intake = await this.intakeGet(args.receiptId);
    if (args.action === "resolve_inspection_address") {
      return { receiptId: args.receiptId, action: args.action, allocationStatus: null, caseId: null, caseReference: null, safeReason: null };
    }
    if (args.action === "open_triage") {
      const message = [...this.details.values()].find((item) => item.summary.intakeReceiptId === args.receiptId);
      if (!message || message.summary.caseId != null || message.classification?.current.category !== "triage-request") {
        throw new Error("A Triage cannot be opened from this item.");
      }
      const triageId = randomUUID();
      message.summary.caseId = triageId;
      message.summary.caseReference = `t.REPLAY-${triageId.slice(0, 8)}`;
      message.summary.isTriageCase = true;
      message.canLinkCase = false;
      this.writes.push({ kind: "triage", messageId: message.summary.id, detail: args.vehicleRegistration ?? "" });
      return { receiptId: args.receiptId, action: args.action, allocationStatus: null, caseId: triageId, caseReference: message.summary.caseReference, safeReason: null };
    }
    if (intake.missingIdentityFields.length > 0 && !args.claimantName && !args.claimNumber && !args.vehicleRegistration) {
      throw new Error(`The draft lacks ${intake.missingIdentityFields.join(", ")}.`);
    }
    if (!(args.principalCode ?? intake.establishedPrincipalCode)) {
      throw new Error("A principal code is required.");
    }
    if (args.principalCode && intake.establishedPrincipalCode == null && intake.senderDirectoryPrincipalChoices.length > 0
      && !intake.senderDirectoryPrincipalChoices.includes(args.principalCode)) {
      throw new Error(`${args.principalCode} is not one of the Principals the Contacts directory ties this e-mail's sender to (${intake.senderDirectoryPrincipalChoices.join(", ")}). The e-mail waits for staff.`);
    }
    const caseId = randomUUID();
    this.created.set(args.receiptId, caseId);
    const detail = [...this.details.values()].find((item) => item.summary.intakeReceiptId === args.receiptId);
    if (detail) {
      detail.summary.caseId = caseId;
      detail.summary.caseReference = `REPLAY-${caseId.slice(0, 8)}`;
      detail.canLinkCase = false;
      this.writes.push({
        kind: "case",
        messageId: detail.summary.id,
        detail: JSON.stringify({
          ...(args.principalCode ? { principalCode: args.principalCode } : {}),
          claimantName: args.claimantName, claimNumber: args.claimNumber, vehicleRegistration: args.vehicleRegistration, incidentDate: args.incidentDate,
        }),
      });
    }
    return { receiptId: args.receiptId, action: args.action, allocationStatus: "Succeeded", caseId, caseReference: `REPLAY-${caseId.slice(0, 8)}`, safeReason: null };
  }

  /** A one-off Case, referenced by its registration, and at once a link destination. */
  async caseCreate(args: {
    caseType: string;
    privateCustomer: true;
    claimantName: string;
    vehicleRegistration: string;
    incidentDate?: string;
    operationKey: string;
  }): Promise<CaseCreateResult> {
    const replayed = this.oneOffKeys.get(args.operationKey);
    if (replayed) {
      return replayed;
    }
    const created = { caseId: randomUUID(), reference: args.vehicleRegistration };
    this.oneOffKeys.set(args.operationKey, created);
    this.oneOffs.push({
      caseId: created.caseId,
      reference: created.reference,
      registration: args.vehicleRegistration,
      claimant: args.claimantName,
      principal: "PRIVATE",
      state: "NotReady",
      triageState: null,
      isTriageCase: false,
      version: 1,
    });
    // The key names its message without the dashes (tools.ts operationKey).
    const keyed = args.operationKey.split(":")[2] ?? "";
    const messageId = [...this.details.keys()].find((id) => id.replaceAll("-", "") === keyed) ?? keyed;
    this.writes.push({ kind: "one-off", messageId, detail: `${args.caseType} ${args.vehicleRegistration} ${args.claimantName}` });
    return created;
  }

  async recordRun(args: RunRecord): Promise<RunRecorded> {
    this.runRecords.push(structuredClone(args));
    const now = new Date().toISOString();
    return {
      runId: args.runId,
      stage: args.stage,
      isReplay: false,
      startedAtUtc: now,
      finishedAtUtc: args.stage === "close" ? now : null,
      correlationId: randomUUID(),
    };
  }

  private async require(messageId: string): Promise<MailDetail> {
    const detail = this.details.get(messageId);
    if (!detail) {
      throw new Error("No such message.");
    }
    return detail;
  }
}
