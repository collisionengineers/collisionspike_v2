// The Pegasus Automation MCP server, reached as the pegasus-automation client
// with the automation.mail scope, automation.cases for reading the Case an e-mail is linked to, and automation.intake for creating a Case from
// a received instruction and opening a Triage from a Triage request. Tokens last ten minutes, so each request
// carries a token refreshed shortly before it expires.

import { Client } from "@modelcontextprotocol/sdk/client/index.js";
import { StreamableHTTPClientTransport } from "@modelcontextprotocol/sdk/client/streamableHttp.js";
import type { ClassifierConfig } from "./config.js";

export interface ClassificationResult {
  outcome: string;
  category: string | null;
  reason: string;
  caseType: string | null;
  /** The pipeline's predicates, with which matched; null on a list row. */
  predicates?: { key: string; matched: boolean; detail: string }[] | null;
  isReplyContext?: boolean;
}

/** The versioned classification decision, as get and correct_classification return it. */
export interface MailClassification {
  version: number;
  current: ClassificationResult;
  currentActor: string;
}

export interface MailSummary {
  id: string;
  mailboxAddress: string;
  senderAddress: string | null;
  /** The original sender behind a staff forward; the sender itself otherwise. */
  effectiveSenderAddress: string | null;
  senderDisplayName: string | null;
  subject: string | null;
  receivedAtUtc: string;
  attachmentCount: number;
  caseId: string | null;
  caseReference: string | null;
  isTriageCase: boolean;
  /** The received item a Case is created from; null for mail intake never took. */
  intakeReceiptId: string | null;
  classification: ClassificationResult | null;
  /** Who decided the current type, as get's currentActor names it; null with no decision. */
  classificationActor: string | null;
}

export interface MailPage {
  items: MailSummary[];
  continuation: string | null;
  /**
   * On the first page only: Inbox mail the pipeline decided that is
   * Unclassified or has no Case, counted outside the list's own filters, so a
   * list that hides mail can be told from a quiet Inbox (#1892).
   */
  awaitingDecisionCount?: number | null;
}

export interface MailDetail {
  summary: MailSummary;
  toAddresses: string[];
  ccAddresses: string[];
  bodyPlainText: string | null;
  /** The body without the history quoted beneath it; absent from a Pegasus that does not give it. */
  freshBodyPlainText?: string | null;
  attachments: { fileName: string; mediaType: string; contentLength: number }[];
  thread: { senderAddress: string | null; subject: string | null; receivedAtUtc: string }[];
  /** The pipeline's route decision: accepted, no_match and the like. */
  routeDisposition: string | null;
  classification: MailClassification | null;
  intakeVersion: number | null;
  canLinkCase: boolean;
}

export interface LinkDestination {
  caseId: string;
  reference: string;
  registration: string | null;
  claimant: string | null;
  principal: string | null;
  state: string | null;
  triageState: string | null;
  isTriageCase: boolean;
  version: number;
}

/**
 * The Case an e-mail is linked to, as pegasus_case_get's summary gives it. state
 * is the Case's stage: ReportSent once its report is sent.
 */
export interface LinkedCase {
  caseId: string;
  reference: string;
  caseType: string;
  principal: string;
  state: string;
  registration: string | null;
  claimant: string | null;
  claimNumber: string | null;
  hasOpenQuery: boolean;
}

/** One attachment's extracted text, as pegasus_mail_attachment_text returns it. */
export interface MailAttachmentText {
  messageId: string;
  attachmentOrdinal: number;
  fileName: string;
  mediaType: string;
  text: string | null;
  isTruncated: boolean;
}

/** The instruction draft's identity facts, as pegasus_intake_get returns them. */
export interface InstructionDraft {
  claimantName: string | null;
  claimNumber: string | null;
  vehicleRegistration: string | null;
  dateOfIncident: string | null;
}

/** One received item as the Create case page reviews it (pegasus_intake_get). */
export interface IntakeDetail {
  receiptId: string;
  version: number;
  decision: string;
  caseId: string | null;
  caseReference: string | null;
  classifiedCaseType: string | null;
  /** The Principal the item established: its draft's, else its accepted mail route's. */
  establishedPrincipalCode: string | null;
  /**
   * With none established: the one active Principal Contact the sender
   * belongs to by the Contacts directory, which accept takes as principalCode.
   * Pegasus works it out; the model never names a Principal.
   */
  senderDirectoryPrincipalCode: string | null;
  /**
   * With none established and a sender the directory ties to several
   * Principals (its own and those it is a Claim Source for): exactly those
   * codes. accept takes one as principalCode when the instruction says whose
   * work it is; Pegasus refuses any other, and a firm's own work without its
   * marker. Empty otherwise.
   */
  senderDirectoryPrincipalChoices: string[];
  /** The firm's website form sent it: a private customer's enquiry. */
  websiteEnquiry: boolean;
  draft: InstructionDraft | null;
  missingIdentityFields: string[];
  /** The item's latest allocation attempt, when one was made. */
  allocation?: IntakeAllocation | null;
  inspectionAddressState: string;
  inspectionAddressSuggestion: string | null;
  inspectionAddressSuggestionFingerprint: string | null;
}

/** A received item's latest allocation attempt, as pegasus_intake_get names it. */
export interface IntakeAllocation {
  attemptId: string;
  /** Pending, Succeeded, FailedRecoverable or FailedBlocked. */
  status: string;
  safeReason: string | null;
  canRetry: boolean;
}

/** What pegasus_case_create answers. */
export interface CaseCreateResult {
  caseId: string;
  reference: string;
}

/** What pegasus_intake_action answers. */
export interface IntakeActionResult {
  receiptId: string;
  action: string;
  allocationStatus: string | null;
  caseId: string | null;
  caseReference: string | null;
  safeReason: string | null;
}

/**
 * The plate Pegasus's own reader agreed on across an e-mail's photographs, as
 * the Worker recorded it at intake (pegasus_mail_photo_registrations). read:
 * one registration at the accepted bar; none: nothing read, or not read yet;
 * disagree: more than one.
 */
export interface MailPhotoRegistrations {
  messageId: string;
  state: "read" | "none" | "disagree";
  registration: string | null;
  readRegistrations: string[];
}

export interface OldSystemFolderSearch {
  query: string;
  items: { folderId: string; name: string; modifiedAtUtc: string | null }[];
  isTruncated: boolean;
  state: "available" | "unavailable";
}

export interface MailboxSearch {
  query: string;
  items: {
    mailboxId: string;
    mailboxAddress: string;
    messageId: string;
    subject: string | null;
    senderAddress: string | null;
    receivedAtUtc: string | null;
    preview: string | null;
  }[];
  mailboxes: { mailboxId: string; mailboxAddress: string; state: "available" | "unavailable" }[];
  isTruncated: boolean;
  state: "available" | "unavailable";
}

/** What the run did with one message, as its record in Pegasus shows it. */
export type RunAction =
  | "classified" | "linked" | "case_created" | "one_off_case" | "triage_opened" | "query_opened"
  | "left" | "left_for_staff" | "deferred" | "failed" | "set_aside" | "not_reached";

/** One message of a run's batch, as pegasus_classifier_run_record takes it. */
export interface RunItem {
  messageId: string;
  action: RunAction;
  /** The mail category code the run gave the message, when it gave one. */
  category?: string;
  /** The Case linked or created, or the Triage opened, when known. */
  caseId?: string;
  caseReference?: string;
  /** The model's reason for the act. */
  reason?: string;
  /** Pegasus's refusal, or why the message failed. */
  refusal?: string;
  /** When the act was, on the classifier's clock. */
  at?: string;
}

/** How a run was set up; sent on both stages, so a close whose open was lost still makes the run. */
export interface RunFacts {
  dryRun: boolean;
  model: string;
  batch: number;
  scanPages: number;
  maxBudgetUsd: number;
  agentVersion: string;
}

/** What a run came to, sent on close. */
export interface RunResult {
  /** runClassifier's RunSummary outcome. */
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
  /** The model's closing summary. */
  summary?: string;
  items: RunItem[];
}

// A type, not an interface, so it passes as call's arguments.
export type RunRecord = {
  runId: string;
  stage: "open" | "close";
  operationKey: string;
  facts: RunFacts;
  result?: RunResult;
};

/** What pegasus_classifier_run_record answers. */
export interface RunRecorded {
  runId: string;
  stage: string;
  isReplay: boolean;
  startedAtUtc: string;
  finishedAtUtc: string | null;
  correlationId: string;
}

const Scope = "automation.mail automation.intake automation.cases";

/**
 * The token request met a Web that is not serving: 403 from a stopped Web,
 * 503 from a restarting one. Every other status is a plain Error.
 */
export class PegasusUnavailableError extends Error {
  constructor(readonly status: number) {
    super(`The Pegasus token request failed with ${status}.`);
    this.name = "PegasusUnavailableError";
  }
}

export class PegasusMail {
  private token: { value: string; expiresAt: number } | undefined;
  private client: Client | undefined;

  constructor(private readonly config: ClassifierConfig) {}

  async connect(): Promise<void> {
    const transport = new StreamableHTTPClientTransport(new URL(this.config.mcpUrl), {
      fetch: async (url, init) => {
        // The transport's only GET opens the server stream, which the
        // stateless /mcp never offers; it answers 405, which the
        // transport reads as "no stream". Answering here saves the request
        // and token.
        if (init?.method === "GET") {
          return new Response(null, { status: 405 });
        }
        const headers = new Headers(init?.headers);
        headers.set("Authorization", `Bearer ${await this.accessToken()}`);
        return fetch(url, { ...init, headers });
      },
    });
    this.client = new Client({ name: "pegasus-classifier-agent", version: "1.0.0" });
    await this.client.connect(transport);
  }

  async close(): Promise<void> {
    await this.client?.close();
  }

  list(continuation: string | null): Promise<MailPage> {
    return this.call("pegasus_mail_list", {
      folder: "inbox",
      pageSize: 100,
      ...(continuation ? { continuation } : {}),
    });
  }

  get(messageId: string): Promise<MailDetail> {
    return this.call("pegasus_mail_get", { messageId });
  }

  /** The matched suggestions, or with a query, a search over reference, registration, claimant and claim number. */
  async linkDestinations(messageId: string, query?: string): Promise<LinkDestination[]> {
    const result = await this.call<{ items: LinkDestination[] }>(
      "pegasus_mail_link_destinations",
      { messageId, ...(query ? { query } : {}) });
    return result.items;
  }

  /**
   * The Case's summary, from pegasus_case_get (the agent reads nothing else of
   * it: the smallest page of its documents and history is asked for).
   */
  async caseGet(caseId: string): Promise<LinkedCase> {
    const result = await this.call<{ summary: LinkedCase }>("pegasus_case_get", { caseId, limit: 1 });
    return result.summary;
  }

  intakeGet(receiptId: string): Promise<IntakeDetail> {
    return this.call("pegasus_intake_get", { receiptId });
  }

  /**
   * accept: Create case on the received item, as staff do. principalCode
   * is given only as pegasus_intake_get's senderDirectoryPrincipalCode or
   * one of its senderDirectoryPrincipalChoices.
   * resolve_inspection_address: accept Pegasus's own suggested address, no other.
   * open_triage: Open the Triage on a Triage request, with the registration read.
   */
  intakeAction(args: {
    receiptId: string;
    action: "accept" | "allocate" | "resolve_inspection_address" | "open_triage";
    expectedReceiptVersion: number;
    operationKey: string;
    /** allocate: the failed attempt it retries, and why. */
    expectedAttemptId?: string;
    reason?: string;
    principalCode?: string;
    claimantName?: string;
    claimNumber?: string;
    vehicleRegistration?: string;
    incidentDate?: string;
    addressSuggestionFingerprint?: string;
  }): Promise<IntakeActionResult> {
    return this.call("pegasus_intake_action", args);
  }

  /**
   * A one-off Case for a private customer, as staff New case with the Private
   * customer tick makes it: the route a website enquiry takes, since a
   * received item is never accepted for PRIVATE.
   */
  caseCreate(args: {
    caseType: string;
    privateCustomer: true;
    claimantName: string;
    vehicleRegistration: string;
    incidentDate?: string;
    operationKey: string;
  }): Promise<CaseCreateResult> {
    return this.call("pegasus_case_create", args);
  }

  correct(args: {
    messageId: string;
    expectedClassificationVersion: number;
    classificationKey: string;
    workType?: string;
    reason: string;
    operationKey: string;
  }): Promise<MailClassification> {
    return this.call("pegasus_mail_correct_classification", args);
  }

  openQuery(args: { messageId: string; operationKey: string }): Promise<{ queryId: string }> {
    return this.call("pegasus_mail_open_query", args);
  }

  /** The text the intake reader extracted from one attachment, bounded; never the bytes. */
  attachmentText(messageId: string, attachmentOrdinal: number, maximumCharacters: number): Promise<MailAttachmentText> {
    return this.call("pegasus_mail_attachment_text", { messageId, attachmentOrdinal, maximumCharacters });
  }

  /** The plate reads the Worker recorded for the e-mail's photographs; nothing is read here. */
  photoRegistrations(messageId: string): Promise<MailPhotoRegistrations> {
    return this.call("pegasus_mail_photo_registrations", { messageId });
  }

  /** The read-only old-system folder search: names and identities only. */
  searchOldSystemFolders(query: string, pageSize: number): Promise<OldSystemFolderSearch> {
    return this.call("pegasus_old_system_folder_search", { query, pageSize });
  }

  /** The read-only approved-mailbox search: message headers only. */
  searchMailboxes(query: string, pageSize: number): Promise<MailboxSearch> {
    return this.call("pegasus_mail_mailbox_search", { query, pageSize });
  }

  link(args: {
    messageId: string;
    caseId: string;
    expectedIntakeVersion: number;
    expectedCaseVersion: number;
    reason: string;
    operationKey: string;
  }): Promise<MailDetail> {
    return this.call("pegasus_mail_link_case", args);
  }

  /**
   * Records the run for the Administration page. Pegasus replays a stage by
   * its key, so a repeated open or close changes nothing.
   */
  recordRun(args: RunRecord): Promise<RunRecorded> {
    return this.call("pegasus_classifier_run_record", args);
  }

  private async call<T>(name: string, args: Record<string, unknown>): Promise<T> {
    if (!this.client) {
      throw new Error("Pegasus is not connected.");
    }
    const result = await this.client.callTool({ name, arguments: args });
    if (result.isError) {
      const content = Array.isArray(result.content) ? result.content : [];
      const text = content
        .map((block) => (block.type === "text" ? block.text : ""))
        .join(" ")
        .trim();
      throw new Error(text || `${name} failed.`);
    }
    return result.structuredContent as T;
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
        scope: Scope,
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
