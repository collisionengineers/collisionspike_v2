---
name: pegasus-wipe-intake-data
description: Clear intake-generated Blob and SQL data from the Pegasus production estate on exact-target operator approval, with an explicit full test-estate option that retains only alex and restarts the current QDOS counter. The estate is live and a wipe destroys real Cases. Use whenever an operator asks to wipe, clear, reset or sterilize intake data.
---

# Wiping Pegasus intake-generated data

Intake (Outlook mail, image intake, manual upload) writes to exactly two
places: Azure Blob Storage (the artifact bytes) and Azure SQL (everything the
Web UI actually renders — cases, receipts, retained mail, documents). Both
must be cleared together, or cases and emails keep showing in the UI even
after the blobs are gone. Prior runs are rows in `docs/operations-history.md`;
use the script below rather than re-deriving the preserve list or account names by
hand.

**The estate is live.** Production carries real Cases: a wipe destroys real
Cases, documents, evidence and history, and the approval names that. Nothing
in this skill is a standing grant.

## The estate

| Thing | Exact name |
| --- | --- |
| Resource group | `rg-pegasus-prod` |
| Subscription | `e6076573-23a5-46a8-acef-7e22d264e5db` |
| Custody storage account | `pegcustody252ow37gij` |
| Intake artifact container (wiped) | `transient-intake` |
| SQL | `pegasus-prod-sql-252ow37gij` / database `pegasus` |

Same estate as [`pegasus-release`](../pegasus-release/SKILL.md) — this skill
touches a subset of it.

## What gets wiped

- **All blobs in `pegcustody252ow37gij/transient-intake`** — both the
  content-addressed `sha256/*` store and in-flight `staging/*` blobs. There
  is no case/date prefix in the path, so the whole container is always the
  target.
- **Every SQL table on the script's declared wipe list, as reported by the
  fresh dry run** — everything intake and case-handling writes: `Cases`,
  `CaseDocuments`, `CaseHistory`, `IntakeReceipts`,
  `IntakeStagedReceipts`, `IntakeAssets`, `RetainedMailboxMessages`,
  `RetainedMailboxAttachments`, `DocumentVersions`/`DocumentOccurrences`,
  `Triage`/`UnidentifiedItems`, `ActionHistory`, and the rest of the
  intake/case pipeline. The dry run and `-Execute` refuse while any table is
  on neither the preserve list nor the wipe list.

With `-ResetTestEstate`, the same transaction also removes every account except
the single `alex` Administrator, including its Identity children, OpenIddict
authorizations/tokens and `SecurityEvents` where the removed account is the
subject or actor. It resets only the current London-year QDOS case sequence to
zero, so the next allocation is `QDOSyy001`.

## What never gets touched, and why

- **`authentication-ring`** — ASP.NET Core Data Protection key ring
  (`keys.xml`, persisted by `PersistKeysToAzureBlobStorage` in
  `src/Pegasus.Web/Program.cs`, about line 250) and Brego's session
  (`brego-session.json`). Deleting it would invalidate every live auth cookie
  and every stored login it protects. Not test data.
- **`box-links`** — provisioned but currently unreferenced by any
  application code; not part of the intake artifact path.
- **`pegtrans252ow37gij`** (separate storage account) — Azure Functions
  runtime storage (`app-package`, `azure-webjobs-*`, work queues). Intake wake
  and work identifiers do live here; the wipe leaves them intact. On resume,
  queued mail notifications must use the new persisted receive-time cutoff.
- **For an ordinary wipe, the SQL preserve list** — identity/auth
  (`AspNet*`, `OpenIddict*`), each staff member's stored external credential
  (`UserExternalCredentials`, e.g. the Glass's login, which only its owner can
  re-enter), the integrations' logins (`IntegrationLogins`, preserved where
  the schema has it), mailbox configuration and Graph subscriptions,
  `Organizations*`/`Principals*`, `InspectionLocation*`, `PrincipalDomain*`/
  `PrincipalReferences`, `WorkflowConfigurations`, `SendToAiControl`,
  `SecurityEvents`, `ValuationPresets`, `EmailTemplates`, `CaseListPresets`,
  `ReleaseNotes`/`ReleaseNoteAcknowledgements`, `PrincipalApiCredentials` and
  `UnroadworthyReasons` (administrator-managed configuration; the wipe never
  deletes the last four), `ImageTags` (the image-tag
  vocabulary, whose built-in rows only a migration seeds),
  and the reference-sequence tables `CaseSequences`, `ImageIntakeSequences`
  and `UnidentifiedSequences`, plus `TriageSequences` only while the schema
  still has it (so no case/image/Triage/unidentified reference is ever
  reused). A Triage Case's `t.` reference comes from `CaseSequences`; the
  script preserves whichever of the two schemas it finds.
- **Outlook and Box themselves** — the script only touches Azure Blob and
  Azure SQL; no Graph or Box API call exists in it.

Inbox poll rows survive, but their cursor/lease is cleared and their existing
`StartBoundaryUtc` advances to the wipe cutoff. Sent poll rows keep their
cursor and their `StartBoundaryUtc` advances to the cutoff. Missing poll rows
are seeded at that cutoff: an Inbox row for each activated approved mailbox
that has none, and a Sent row for each Sent-capable (Outgoing) approved
mailbox that has none. Original mailbox activation times remain unchanged.
Preserving an old cursor alone is insufficient: Graph can expire it and
enumerate old messages whose occurrence identities the wipe removed.

## Procedure

1. **Dry run (read-only, no approval needed):**
   ```powershell
   pwsh ./scripts/Invoke-IntakeDataWipe.ps1
   ```
   Prints the current blob count/size and the SQL table/row breakdown to be
   wiped. This *is* the fresh inventory the runbook's operational authority
   requires — always re-run it immediately before executing, never reuse a
   stale count.

   For the full test-estate reset, use:
   ```powershell
   pwsh ./scripts/Invoke-IntakeDataWipe.ps1 -ResetTestEstate
   ```
   It additionally prints the retained `alex` account, every account and trace
   count to remove, and the QDOS sequence that would restart. It refuses unless
   exactly one `alex` account exists with the Administrator role and QDOS has
   exactly one sequence lineage.

2. **Get explicit approval** naming the exact targets — *clear all blobs in
   `pegcustody252ow37gij/transient-intake` and delete rows from the N
   reported non-preserved tables in database `pegasus` on
   `pegasus-prod-sql-252ow37gij`.* Both are production writes on a live
   estate; per `docs/runbook.md`'s operational authority this needs approval
   before running with `-Execute` — plan approval alone is not enough, and the
   approval names that real Cases are destroyed.

   Approval for `-ResetTestEstate` must also name every reported non-`alex`
   account, its attributable trace counts, and the reported current-year QDOS
   sequence reset. Approval for an ordinary wipe does not authorize those
   additional writes.

3. **Execute (only after approval):** for the approved maintenance window,
   stop both writers, the exact Worker app `pegasus-prod-worker-252ow37gij`
   and the classifier Function App `pegasus-prod-classifier-252ow37gij`, read
   both back as `Stopped`, and exclude application writes. The script
   refuses `-Execute` unless the Worker is already stopped; it does not
   change service state itself and does not check the classifier. It also refuses when no built-in image tag
   exists: the report reads Overview and Close-up by their seeded
   identifiers, so restore the rows first.
   ```powershell
   pwsh ./scripts/Invoke-IntakeDataWipe.ps1 -Execute
   ```
   Deletes the blobs first, then the SQL rows in one transaction (`NOCHECK
   CONSTRAINT` → `DELETE` → `WITH CHECK CHECK CONSTRAINT`, so a preserved
   table referencing a deleted row would fail the check). The same SQL
   transaction records the cutoff captured before blob deletion. On success,
   old notifications and delta resets cannot re-ingest pre-cutoff mail;
   newly received or forwarded mail remains eligible.

   Use `-ResetTestEstate -Execute` only when the expanded targets were included
   in the immediately preceding approval.

4. **Verify:** the script's own post-run output reports blobs remaining
   (expect 0) and "Wiped tables still holding rows" (expect 0), plus an
   exact before/after comparison of every value in the reference-sequence
   tables (`CaseSequences`/`ImageIntakeSequences`/`UnidentifiedSequences`, and
   `TriageSequences` where it still exists) and the `ValuationPresets`,
   `EmailTemplates` and built-in image tag row counts (expect 0 changes). The
   expanded reset instead expects only its inventoried QDOS row
   to become zero and verifies that `alex` is the sole remaining account with
   no attributable OpenIddict or security-event rows for deleted account IDs.
   Reload the
   Pegasus Web UI and confirm no cases/emails remain — that's the actual
   end-to-end signal an operator cares about.

5. **Record it** as one row in `docs/operations-history.md`, following the
   phrasing of prior wipe rows: date, exact blob and row/table counts,
   preserve count, confirmation that `authentication-ring`, `box-links`,
   `pegtrans252ow37gij`, Outlook and Box were untouched, and the unchanged
   sequence values and committed mail cutoff. Update in place the
   current-estate facts in `docs/operations.md` that the wipe changed (with
   `-ResetTestEstate`, the retained account and the QDOS numbering). Resume
   the Worker and the classifier only after successful verification.

## Never

- Run `-Execute` without a fresh dry run immediately before it — state may
  have changed since the last check.
- Target any container/account other than `pegcustody252ow37gij/transient-intake`.
- Skip the table-list self-checks — if one throws ("Preserve list has
  missing tables", or "Tables on neither the preserve nor the wipe list"),
  stop and investigate schema drift rather than editing a list to make it
  pass. Which list a new table joins is the operator's decision.
- Use `-ResetTestEstate` to select arbitrary retained users or principals. It
  has one bounded meaning: retain `alex` and reset current-year QDOS only.
- Call Outlook, Graph, or Box from this process — the wipe is Azure-only by
  design; mailbox/Box cleanup is a separate, differently-approved operation.
