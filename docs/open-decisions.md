# Open decisions

Product or technical choices still waiting for the operator. Each names its
owner, what it affects and the decision needed. An item leaves this page
once its answer is written into the doc that owns it.

## Photo capture: a custom capture domain

- **Owner**: the operator.
- **Affects**: `PhotoCapture:PublicOrigin`
  ([configuration](engineering/configuration.md)) and the links
  [photo capture](product/photo-capture.md) prints.
- **Decision needed**: whether photo links move to a Collision Engineers
  domain. Links carry the Pegasus hostname until then. Links already sent
  keep the hostname they were sent with until they expire.

## Mail classifier: how long its runs are kept

- **Owner**: the operator.
- **Affects**: the classifier's run record and the Mail classifier page
  ([administration](product/administration.md)), the `ClassifierRuns` and
  `ClassifierRunItems` tables, and the live classifier's `runs` table that
  the hosted test instance reads.
- **Decision needed**: whether runs are deleted after a period, and which.
  The proposal was 90 days. Nothing deletes a log-like row today: the only
  age purge is the staff notifications' 30 days, an hourly step on the
  Worker's one-minute sweep, which a run purge would join, with a Worker
  delete grant on the two tables. Until this is decided, runs are kept; at
  one run every 15 minutes the database gains about 96 runs a day.

## Returning completed Cases to a Principal by API: what PCH needs

- **Owner**: the operator, with PCH.
- **Affects**: the return of completed Cases and rejections to a Principal
  by API, an extension of the [Principal API](product/principal-api.md) that
  is not built. Decided ahead of the build:
  - the return goes when staff send the report, as part of that send, so it
    is not an automatic send;
  - a setting per Principal chooses whether its report, and a Close case
    rejection, go by e-mail, by API or both; it is off by default and on for
    PCH only, and each further Principal is an explicit decision;
  - for a Principal whose setting is API only, a pushed delivery's success
    answer moves the Case to Report sent, and a refused or failed delivery
    leaves it short of Report sent and visible to staff; pulled, publishing
    the result when staff press Send counts, as an e-mail's Sent item does.
- **Decision needed**, each "to clarify with PCH" in the operator's words:
  - whether the return also covers PCH Cases instructed by e-mail,
    correlated on the claim number;
  - how Pegasus holds PCH's own reference to quote back: an optional
    `returnReference` member in the submission, or the `Idempotency-Key`
    kept;
  - whether a supplementary or revised report is sent again as a new
    completed result with a higher sequence carrying the whole result (the
    recommended option, which the operator likely agrees with), or only the
    first report is returned.

  Push or pull, and PCH's schemas for a completed result and a rejection,
  are also still to come from PCH.
