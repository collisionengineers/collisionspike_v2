# Reference evidence

Supplied and raw material is evidence, not a requirement, implementation proof,
current directory, or authorization. Accepted behavior lives in
[the product docs](../docs/product/README.md), source structure in
[architecture](../docs/architecture.md), unresolved questions in
[open decisions](../docs/open-decisions.md), and UI rules in
[design](../docs/design/README.md).

Never infer currentness from a filename. Do not copy personal names, addresses,
or contact rows into canonical prose. Workbooks and samples are not import
authority.

## Retained sources

- `case_export/` — the two known-good thirteen-field JSON samples the Case
  export's layout is checked against.
- `workproviders-and-repairers/` — raw historical provider, repairer, contact,
  and job spreadsheets; no automatic import. Its versioned
  `principal-identification-corpus.v1.json` is a reviewed, hash-bound crosswalk
  and criteria dossier over those sources, immutable local mail, and the
  read-only CollisionSpike evidence; `principal-domains.v1.json` is the July
  2026 approved-domain package it cites, kept as evidence only since the
  database snapshot of it was dropped (13 October 2026). Neither JSON is
  loaded by runtime code; accepted behaviour remains explicit in versioned
  Core policies.
- `rendererref1/` — supplied report samples, design notes, logo, and signature
  sources. Its logo and three signature files are byte-identical to the four
  same-named governed assets under `docs/design/brand/`. Both placements remain:
  `reference/` preserves the supplied evidence grouping while `docs/design/` owns
  runtime use, so byte equality does not make either role or path redundant.

## Retained reviewed reports

These reports remain source-labelled evidence and accepted-decision provenance.
Their current product rules live in
[the product docs](../docs/product/README.md); retention does not make predecessor
implementation or raw source rows authoritative. Reports overtaken by current
documentation are removed; git history retains them.

- [Collision Engineers administrative workflow observations](reports/collision_engineers_admin_overview.md)
- [UI/UX interaction findings](reports/ui-ux.md)

## Handling rules

- Preserve retained raw bytes. Treat supplied schemas, screenshots, examples,
  workbooks, and contact exports as temporal evidence, not product policy or
  live integration proof.
- Preserve source evidence outside the tracked package as well: the package
  deduplicates originals by SHA-256 and records source locations, metadata,
  deterministic groups, and development/holdout assignment without rewriting
  an email, PDF, Office document, image, fixture, workbook, or CollisionSpike
  file.
- Any future import or directory use requires operator review, an accepted data
  contract, and separately authorized target operations. The accepted data
  contract is the reviewed register, loaded by the operator-run loader
  ([contacts and access](../docs/product/contacts-and-access.md)).
