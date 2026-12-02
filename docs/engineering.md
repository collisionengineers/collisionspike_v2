# Engineering

How work in this repository is verified, shaped and released. Product
behaviour is in the [product docs](product/README.md), technical design in
[architecture](architecture.md), procedures in the [runbook](runbook.md),
and the deployed estate in [operations](operations.md).

## Verification

CI on the exact head is the evidence, and nothing CI runs is repeated
locally.

- `.github/workflows/ci.yml` picks the lanes a change set needs from the
  paths its whole pull request touches. Markdown, `docs/` (bar the brand
  logos the report renderer embeds and the report-sending SOP YAML a test
  hashes), skills and most scripts need no .NET build or test; the documentation link check runs on every change set.
- A push to `dev` needs every lane green on the merged tree; that run is the
  exact-head evidence for the test instance and the release. A lane that has
  already passed on its identical input tree (the files that lane's own path
  rule selects) is not run again: it reports skipped, which counts as passed,
  and its `changes` log names the run that passed it. So a documentation-only
  commit on a code pull request repeats no .NET lane. Checks that read the
  pull request body always run. A push to `main` runs the history guard
  alone.
- Every lane runs on GitHub's `ubuntu-latest` runners. The SQL integration
  lane runs all six shards whenever code changes; shards are not scoped to
  the changed files.
- `scripts/Get-CiStatus.ps1` prints a failing run's test names from the job
  log.
- The primary agent records the candidate SHA and names one verifier for
  heavy checks on this host. Use PowerShell 7 on Windows or Linux, one
  platform per evidence run. Full-solution checks run only when shared
  impact, explicit acceptance criteria or the release procedure require
  them, not after each prose edit.
- Documentation correctness comes before an obsolete parser or placement
  rule. Record such a consumer for amendment or retirement rather than
  keeping a wrong documentation contract to make it pass, and never report
  its failure as an application regression.

### Required evidence tiers

Prove the actual caller. A registration, a file, a green build, a deployment
and an accepted feature are different claims: name what was traversed and
what remains unproved, and never collapse them into "done". A closed feature
or composition gate is not delivery; an inert UI preview exists only where
its accepted interface contract permits it.

| Claim | Evidence |
| --- | --- |
| Policy behaves correctly | Focused meaningful tests against the owning doc's rule, including supported failures. |
| Adapter or persistence behaviour works | Relevant boundary, authorization, concurrency and recovery evidence. |
| Feature is wired | A named application caller traverses the intended policy and adapter. |
| Artifact works in an environment | Exact artifact identity, configuration and observed runtime behaviour. |
| Operator workflow is accepted | Explicit acceptance by its designated authority. Live use since the cutover is the acceptance; there is no staff UAT round. |

Registration, a green build and deployment do not establish the next tier.
The table is not a sequence of gates for every documentation edit.

- Exercise representative retained input through the actual caller;
  idealized fixtures and registrations alone are not enough.
- A test written from the same mistaken reading as the implementation proves
  only self-consistency. Review literal business values against their source
  independently, and test realistic contradictions with explicit evidence
  precedence.
- Keep a guard while it protects a supported failure mode; remove one whose
  requirement is obsolete. Absence of a recorded failure does not prove a
  guard redundant.
- Review a broad edit against its exact base and resulting tree for lost
  behaviour.

## Code shape

### One Core owner

- Every business policy belongs to one named Core use case or query; Web and
  Worker translate requests or events and orchestrate only their own
  boundary.
- A business rule, classifier, allocator, parser, workflow transition or
  external effect has one implementation. Shared code is consumed through
  project references, never by copying source.
- A second implementation of a policy is duplication: consolidate the
  affected owners within the requested scope; do not wait for a third copy.
  Reuse the existing external client and custody boundary.

### Existing owners

Before a PR adds a mechanism it names the existing owner of the same job and
reuses it or removes it in the same PR:

| Job | Owner |
| --- | --- |
| In-process caching | `IMemoryCache` through `EvictableCacheEntry` |
| Edit authority | The Case edit lease and the record edit scope |
| Operator-facing text | `OperatorLabels` and `CaseWorkspaceLabels` |
| A behaviour rule | The owning product doc |

### Capability organization

Organize by business capability in Collision Engineers' language. No
horizontal `Common`, `Helpers`, `Utilities` or undifferentiated `Services`
folders; `V2`, `New`, `Manager`, `Helper` or `Util` do not justify another
layer. `Audit` and `Triage` keep their reserved business meanings.

### Abstractions

A Core use case is a class registered by its own type. An interface exists
only for an external boundary (SQL stores, Box, Graph, the valuation
providers, the queue), a use case a test fakes, or a second implementation.
Build no dormant registration, unused endpoint or dark destructive code for
hypothetical future work: wire required code to its real caller and remove
superseded code within the affected scope. Wanted but unbuilt work belongs
in an issue; an unresolved choice in [open decisions](open-decisions.md).

### Classifiers and failure semantics

- Evidence ordering in extraction is explicit and tested against
  contradictions. Mailbox route predicates are mutually exclusive; an overlap
  is a defect to correct, not a winner chosen by precedence or score.
  Recheck the whole rule set whenever a predicate is added.
- Every external client and catch path classifies a dependency failure at
  its boundary as `terminal`, `transient` or `unknown`. A terminal outcome
  parks the work and stops retries; an exception is never turned into
  business truth. Exhausted or poison work is shown with a supported
  recovery action, not as repeated opaque exceptions.
- Metrics count successful effects, not attempts; a zero-error signal means
  something only beside a heartbeat proving work occurred.

### Fault handling shape

- Adapters name faults (`IntakeDependencyUnavailableException`); Core
  matches intake types, plus BCL types only where no adapter sits between.
- One classifier per decision, looking through `InnerException`: EF wraps a
  SQL deadlock in `DbUpdateException`, and a store's retry helper rethrows
  the last attempt.
- A designed refusal (a lost edit lease, a stale version, a closed Case) is
  logged as a Warning with its type and message and no exception object, so
  it does not reach the exception index that pages on-call
  (`DesignedCaseRefusal`). Only an unexpected fault logs its payload.
- The catch-all is the shared safety policy
  (`IntakeExceptionPolicy.IsRecoverable`), never a local
  `is not OperationCanceledException`.
- Persist a terminal state before rethrowing an unexpected fault, so the
  host logs it in full and a redelivery finds the work settled. Do not
  swallow it into a bounded outcome or carry an `Exception` in a Core result.
  What staff see of a failed item is the owning product doc's.

### Balance

Never trade clarity for compactness. Prefer explicit code; avoid nested
ternaries and clever one-liners; keep abstractions that improve
organisation; do not combine unrelated concerns in one function or
component; do not remove a name, a type or a step a reader relies on.
Comments that narrate what the code visibly does are removed; comments that
carry a reason stay.

### Test support

One fake per concept, in the shared driver, `internal`; one helper for each
composition fact tests must repeat ("Web does not register the processor" is
`IntakeWebDriver.CreateProcessor`); one drain loop. A fake or helper copied
into a second test file is the third-copy rule applied to tests.

A new assertion on text an operator reads uses the label constant the page
renders (`OperatorLabels`, `CaseWorkspaceLabels`) where one exists.

Synthetic fixtures built in code are ordinary tests that run in ordinary CI;
`corpus/` itself stays excluded and immutable.

### Case Workspace v2 fixture values

Test fixtures may use the Case Workspace v2 mockup's corpus-derived fixture
values, real claimant names and telephone numbers included. No corpus file
is committed, renamed or modified.

## Efficiency

### Page budgets

Server time at p95 over a week of real use, read from the request timing
filter's rows in Application Insights with one query a week and recorded in
[operations](operations.md):

| Page | Budget |
| --- | --- |
| Work Centre, Inbox list, Cases list, Case page open, Photo capture lists | 500 ms |
| Save, handler fetches, dialog loads, refresh | 300 ms |
| Everything else (administration, reports, logs) | 1 second |
| Report PDF render, exports, first Preview of a Word document | 3 seconds, behind a busy state |

A page within budget gets no efficiency work. A change is built only when it
brings a page under its budget or saves at least 100 ms at p95 on one, and
its PR records the before and after figures. A reviewer flags a regression
only when it adds 50 ms or more to a hot page's p95. A query-count test
asserts an upper bound or a no-growth pair (six rows cost the same
statements as three), never an exact total, which would break every other
PR that touches the page.

## Plans

A plan states its diff estimate first. Six real steps beat thirteen
procedural ones; a step that only re-runs what CI runs, or re-checks what
`git diff` shows, is deleted. Research separates verified facts (read-only
checks, with the command) from assumptions, and an assumption a five-minute
query would settle is run, not defended.

## Branches and releases

- The repository, its issues and its pull requests are on GitHub
  (`collisionengineers/pegasus`); GitLab holds a push mirror. A `!N` in an
  older commit subject is a GitLab merge request.
- `main` is the live deployment. It moves only once the Web App, Worker and
  classifier read back the released SHA and the full smoke passes, so a
  failed release leaves `main` at the live SHA. A range that deploys nothing
  takes the promotion-only route.
- `dev` is what the hosted test instance runs by default; the operator may
  point it at a branch or pull request, and it is back on `dev`'s tip before
  a release. Every branch is created from `dev`, except that a change may
  branch from an open task branch it depends on and target it.
- Rulesets make `dev` take only pull requests with a green
  `repository-check`, and `main` and the `v*` tags take only the release's
  push from the operator's account; the [runbook](runbook.md) holds their
  specification.
- A release is a Semantic Version, named in the approval and tagged with an
  annotated `v<version>` on the released SHA in the promotion push; there is
  no GitHub Release. The version heads the release's record in operations
  ("Release <version>"), its artifact folder and the titles of issues it
  owes. No pull request bumps a version in source. There is no hotfix
  branch: a fix ships as a PATCH of `dev`'s tip, vetted on the test instance
  like any change.
- Release as often as verifying a change needs, at any hour. A normal
  release has no window and no staff notice: its restart is the outage, and
  the Web's start-up warm-up fetches the Graph token so the first send after
  it does not wait. A destructive release keeps its approved window.
- A release record is at most 15 lines, and anything still owed after a
  release becomes a GitHub issue.
- The release judges each workflow by its latest run on the pull request and
  each check by its latest attempt; a latest run that is not green holds the
  candidate. The `pegasus-release` skill owns the procedure.

## Migrations

- A migration or SQL that changes a user's roles, claims or enabled state
  also sets a new `SecurityStamp` for that user. Signed-in sessions are
  refused only when the stamp changes.
- A migration that creates a table, or changes what a runtime role may do on
  one, also changes that table's rows in
  `src/Pegasus.Infrastructure/Persistence/RuntimePermissions.csv`, the
  runtime-role permission record (one row per grant or denial for each role;
  a `none` row for a table neither role touches).
  `RuntimePermissionRecordTests` proves a fresh database holds exactly the
  recorded rows, and the release's database bootstrap proves production
  does.
- **Classification.** A migration that only adds (a table, a column with a
  default, an index) is additive and runs on the normal release route before
  the packages. One that drops, renames, narrows or rewrites is
  non-additive: it runs only on the contained destructive route, in an
  operator-approved window outside typical usage. There are no
  expand/contract pairs across releases.
- **Destructive route.** The approval request names each non-additive
  operation, the capability it affects and the forward-only recovery
  boundary; uncertainty is resolved before approval. The classifier, Worker
  and Web App are stopped and read back before SQL, and the release records
  the database's `earliestRestoreDate` and a UTC restore point before SQL.
  Once destructive SQL begins, old bytes are never revived, and the release
  is incomplete until the new Web and Worker are active, healthy and smoked.
  The `pegasus-release` skill owns the procedure.
- **Declaration.** CI classifies each migration a pull request changes from
  the operations its `Up` runs (`scripts/Test-MigrationClass.ps1`). An
  additive one passes. A Drop, a Rename or an `AlterColumn` fails unless the
  body's `## Migration` section declares it non-additive, names each
  operation and names the destructive route; a `DropIndex` that swaps an
  index for its filtered form stays additive. Raw SQL cannot be classified by
  keyword, so a migration whose `Up` runs `Sql(...)` fails until that section
  declares its class. The body declares the class and route only; the window
  stays in the release approval.

`Invoke-ProductionAdministratorBootstrap.ps1` runs only when a release
changes administrator bootstrap behaviour or the approved task requires
administrator reconciliation; it is not a routine migration step.

## Destructive operations

Before a destructive or bulk operation, enumerate the exact targets, inspect
the baseline read-only under the intended identity and role, and confirm
that the current authorization covers the operation. Limited permissions are
not proof that a database is empty. Where real data or consumers must be
preserved, verify the recovery source and a compatible artifact before
acting, and rehearse against the identified targets. Stop if the observed
targets or consequences differ from the plan.
