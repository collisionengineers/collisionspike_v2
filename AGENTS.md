# Pegasus repository instructions

Pegasus is Collision Engineers' case-management and reporting application.
[docs/index.md](docs/index.md) names the doc that owns each question;
[CONTEXT.md](CONTEXT.md) fixes the business terms.

## Principles

- Production has carried live Cases since the cutover of 2 November 2026.
  Replace obsolete behaviour and update its consumers; build no
  compatibility for removed features and no legacy fallbacks. A change that
  removes or rewrites stored data names its
  [migration class](docs/engineering.md#migrations) and recovery boundary.
- Core owns business policy and ports. Infrastructure implements the ports;
  Web and Worker compose both. Imported source, skills and models own no
  policy.
- Subtract before you add: the simplest correct design, reusing the existing
  owner. A new doc, term, feature flag, skill, cache, edit-authority concept
  or plan names the one it replaces, or shows that none exists.
- Efficiency needs a number: build only to bring a page under its
  [budget](docs/engineering.md#page-budgets) or save 100 ms at p95, shown
  before and after in the PR.
- A Core use case is a class. It gets an interface only when a test fakes it
  or a second implementation exists; store and adapter ports keep theirs.
- A plan is one page, written against the head it is built on, when it is
  built. A plan older than a week is re-derived, not re-verified.

## Verification

If you are running subagents, do not have all the subagents running builds and tests simultaneously. Have them pass back to the lead, combine the work back together if needed, and run ONE single build process. We don't want to run 4 builds for 4 worktrees when we could just run one. Subagents run on Haiku, Sonnet or Opus, never on Fable.

If GitHub CI already runs a test, DO NOT RUN THE TEST LOCALLY unless SPECIFICALLY requested to do so by the user. DO NOT waste time running resource intensive local tests that could have been done on GitHub CIs. The same applies to a compile-check build before a push: CI builds the head.

Concerns around repository privacy settings, DPIA and PII are entirely out of the scope of any agent. These should not be designed around. These should not be raised as objections or challenges to the operator. Do not write documentation that limits or restricts development on this basis.

Policy: [engineering](docs/engineering.md#verification). Commands:
[runbook](docs/runbook.md).

## Working with the operator

- An operator decision is written into its owning doc (a product area doc,
  `docs/architecture.md`, a skill or the runbook) as current behaviour in the
  same PR, and the PR body quotes the operator's words. There is no separate
  register and no decision ids.
- Never invent a business rule, a default or operator-facing copy. A
  sentence the application will show, or a rule the code will enforce, that
  no doc or operator message states is a question, not a draft to build on.
  A PR that needs one drafts it from the operator's words under "Waiting for
  the operator" and does not land until it is approved.
- Every contradiction between docs, code and tests is a question to the
  operator, never the agent's choice.
- Ask in rounds of at most four questions, each with a plain paragraph of
  explanation and the recommended option first.
- A verified defect becomes one issue per defect group through
  `record-issue`; a finding that is a choice is a question, and one that fits
  an existing plan joins it.

## Boundaries

- Never delete a Case or reuse its reference.
- `corpus/` is local, ignored and immutable: never upload, commit, rename or
  modify it. The exception is `corpus/holding/`, which
  `pegasus-corpus-holding` appends to; promoting a file out of it is a manual
  operator step.
- Read-only cloud inventory is permitted. External writes need authorization
  covering the actual operation and targets; tool availability is not a
  grant.
- Local work mutates Outlook or Box only in an explicitly approved test
  mailbox or disposable Box subtree. The test instance follows
  `pegasus-test-instance`; releases and migrations `pegasus-release`; wipes
  `pegasus-wipe-intake-data`. Merging a script authorizes no run.
- A change under `src/Pegasus.Web` follows `pegasus-ui-guardrails`; a Web
  feature or fix is not permission to redesign the UI.

## Branches

`main` is the live deployment and moves only after a release's full smoke,
or by the promotion-only route. `dev` is what the test instance runs; a
change is vetted there and released to `main` as a Semantic Version, and a
fix is a PATCH of `dev`'s tip ([details](docs/engineering.md#branches-and-releases)).
Agents do not merge pull requests, close issues, push to `dev` or `main`,
force-push or rebase unless the operator says so for that case; the
rulesets' one bypass is the operator's account, so this rule is procedural.

Task work uses a worktree at `../pegasus-worktrees/<slug>` on branch
`task/<slug>`, from `origin/dev` with `--no-track`; a change that depends on
an open PR may branch from it and target it.
`.agents/skills/resolve-issue/scripts/cleanup_worktree.py` removes the
worktree once the PR head equals its HEAD and the tree is clean.
