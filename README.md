# Pegasus

Pegasus is Collision Engineers' case-management and reporting application.
It takes in instructions and vehicle images by e-mail, upload, photo link
and the Principal API, carries each Case through to its sent report, and
keeps the Case's files in Box. It is built with .NET 10, ASP.NET Core Razor
Pages and SQL Server, and runs on Azure. Production has carried live Cases
since the cutover of 2 November 2026.

## Get started

Use PowerShell 7 on Windows or Linux, one platform per run. The
[runbook](docs/runbook.md) covers the prerequisites, the local lifecycle and
the hosted test instance. A first local run is:

```powershell
pwsh -NoProfile -File ./scripts/Initialize-LocalDevelopment.ps1
pwsh -NoProfile -File ./scripts/Invoke-LocalDevelopment.ps1 -Action Start
```

CI checks every pull request on its exact head; a documentation edit alone
needs no local build.

## Documentation

- [Documentation index](docs/index.md): which doc owns which question.
- [Product overview](docs/product/README.md): what Pegasus does, area by
  area.
- [Architecture](docs/architecture.md): how it is built.
- [Runbook](docs/runbook.md): how to run, verify and operate it.
- [CONTEXT.md](CONTEXT.md): the business terms.
- [AGENTS.md](AGENTS.md): how agents work in this repository.

`corpus/` is local, ignored and immutable, apart from the append-only
`corpus/holding/` that mailbox exports write to. Generated evaluation and
build artifacts go under the ignored `artifacts/`.
