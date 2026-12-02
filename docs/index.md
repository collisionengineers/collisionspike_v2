# Repository documentation

Each question has one owning doc; read that owner, not every doc. The
operator's current instructions set intent, the docs state what Pegasus does
now, the source shows how it is built, and operations records what is
deployed. A green test does not override a documented rule or prove live
acceptance.

| Question | Owner |
| --- | --- |
| Business terms | [CONTEXT](../CONTEXT.md) |
| What Pegasus does, area by area | [Product overview](product/README.md) and the area docs beside it |
| What WhatsApp stores, keeps and shows | [WhatsApp](product/whatsapp.md) |
| How it is built: hosting, data, ports, caching, tests, CI | [Architecture](architecture.md) |
| Engineering and verification policy, page budgets, migrations, branches and releases | [Engineering](engineering.md) |
| What each configuration setting means | [Configuration](engineering/configuration.md) |
| What the test instance's verification walk proves | [Local live verification](engineering/local-live-verification.md) |
| How to run, verify and diagnose: local runs, the test instance, an Exchange or Graph outage, restore | [Runbook](runbook.md) and the skills in `.agents/skills/` |
| The deployed estate now | [Operations](operations.md) |
| Past releases | [Operations history](operations-history.md) |
| Visual design: tokens, components, icons | [Design](design/README.md) |
| Questions waiting for the operator | [Open decisions](open-decisions.md) |
| Principal-policy evidence | [Principal profiles](principal-profiles/README.md) |
| Supplied domain evidence | [Reference](../reference/README.md) |
| Supplied vendor and component contracts | [External component documents](external-component-documents/README.md) |
| Past mockup rounds | [Design archive](https://github.com/collisionengineers/pegasus-design-archive): history, not requirements |
| Current work, scope and authorization | The operator's task and its pull request and CI records |

Before 2 December 2026 the repository kept FRDs, ADRs, a rulings register, a
PRD and a capability register. Read them with `git show dd1662589:<path>`;
they are history, not requirements. Old tickets and retired plans are
history too.

## Writing docs

- State current truth only. Product docs and the architecture doc carry no
  dates, no ruling, FRD, ADR, capability, issue or PR numbers, no "was",
  "used to" or "no longer", and no names of who decided.
- One owner per fact. Another doc gives one sentence and a link to the
  owner. Nothing cites a file the repository does not hold.
- A behaviour change or an operator decision edits its owning doc in the same
  PR.
- An open question goes in [open decisions](open-decisions.md) with its owner
  and the decision needed, and leaves once its answer is in the owning doc.
- Procedures stay in the runbook and the existing skills; do not create a
  skill for a documentation section. Engineering references may live under
  `docs/engineering/`; vendor evidence stays under
  `docs/external-component-documents/`.
- A temporary review artifact the operator asks for is marked temporary and
  removed once its results are in their owning docs.

## Markdown format

- Start ordinary prose with an H1. Supported YAML frontmatter and managed
  preambles may precede it. Preserve generated formats and vendor source
  fidelity.
- Separate headings and lists from surrounding prose with blank lines.
- Use compact Markdown tables with `| --- |` delimiters, without alignment
  padding.
- Hard-wrap ordinary prose near 78 columns; tables, code and link-dense
  lines may run longer. Readability matters more than a line-count target.
- Use relative links to the owning doc; repair inbound links when moving or
  retiring a heading. CI checks that every relative link resolves. Immutable
  supplied evidence is not reformatted merely to satisfy prose conventions.
