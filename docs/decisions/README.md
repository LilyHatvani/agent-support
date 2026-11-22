# Decisions

One file per decision: the question, the decision, why, and what was considered. A record is **accepted** or
**proposed**; a proposed one names its default if nobody answers.

| # | Decision | Status |
| --- | --- | --- |
| [0001](0001-agent-levels.md) | Agent levels: Propose, Reply, Full, per connection; approval requests above the level | accepted; the name "Reply" proposed |
| [0002](0002-stack.md) | Stack: the series' skeleton and the agent-kit packages | accepted; the console framework proposed |
| [0003](0003-home-and-engine-import.md) | This repository is the engine's home; the engine comes in as a clean import | proposed, default A |
| [0004](0004-release-and-licence.md) | Source-available under PolyForm Noncommercial, a CLA for contributions, released as an image | accepted |
| [0005](0005-hosted-and-self-hosted.md) | Hosted by Echo of Dreams first, then self-hosted from a Railway template | accepted, four open points |
| [0006](0006-send-hold.md) | An agent's reply waits out a hold; after delivery it can be retracted, not undone | proposed, default 60 s + categories |
