# 0004 — Source-available under PolyForm Noncommercial, a CLA for contributions, released as an image

Status: **accepted** (the owner, 2026-11-22: commercial use is reserved to the owner, under PolyForm Noncommercial;
the CLA instead of the series' DCO, the same day)

## Licence: PolyForm Noncommercial 1.0.0

- **Anyone may run it, study it and change it for a noncommercial purpose:** a Discord community running its own desk,
  a club, a school, a charity, a hobby project. That's the self-host offer, "make it your own".
- **Commercial use needs a licence from the owner.** That covers selling hosting of it, a paid fork, and a company
  running it for its own business. Commercial licensing is the owner's, next to the hosted service.
- It is **source-available, not open source** in the OSI sense. The README and every description say "source-available,
  free for noncommercial use", never "open source".
- [LICENSE](../../LICENSE) is the unmodified PolyForm text with the owner's `Required Notice:` line above it; anyone
  passing the software on must pass both.

This differs from the series' default (MIT for Agent Blog and agent-kit, GPL for Agent Ready, which WordPress requires).
Consequence: code doesn't move from here into an MIT sibling or into agent-kit without the owner's say. Code the owner
copies in from her own siblings comes under this licence, with a row in [REUSE.md](../REUSE.md); code someone else
wrote keeps its own licence notice.

## Contributions: a CLA, not a DCO

- Issues are open; pull requests are welcome for fixes, docs and self-host improvements; anything that changes
  behaviour or a principle starts as an issue.
- **Every pull request needs the [contributor licence agreement](../../CLA.md)**, adapted from the Apache ICLA V2.2 and
  signed once with a pull-request comment. It grants the owner a licence to the contribution, including the right to
  license it under any terms, commercial ones included. The contributor keeps their copyright.
- **Why not the series' DCO:** a DCO certifies that the contributor may submit the code under the project's licence.
  It grants nothing beyond that licence, so the owner couldn't offer a contribution under a commercial licence. The
  CLA closes that gap. (Owner, 2026-11-22: this repository deliberately differs from the series here.)
- No outside pull request is merged before its author has signed.

## History and releases

- **History is public**, so commit addresses are public. Commits use a GitHub `noreply` address, never a personal one.
- **Releases:** a container image on GHCR, `ghcr.io/lilyhatvani/agent-support`, with semver tags, built by a release
  workflow on a tag. **The version comes from the git tag** (`vX.Y.Z` builds `X.Y.Z`); `/version` names the version
  and the commit. The release workflow (`.github/workflows/release.yml`) passes the tag's version to the build; any
  other build is `0.1.0-dev`, and the earlier build-number counter is gone. Its first tagged run is ROADMAP AS1's box. The
  Railway template pins an exact tag, so a stranger never deploys an unreleased commit.
- **Auto Updates track patch-only until 1.0.** Before 1.0 a minor version may break, so a self-hosted instance takes
  patches on its own, and moving to a new minor version is its owner's step.
- **The additive rule starts at 1.0.** From 1.0.0, within a major version, migrations are additive and the previous
  minor version runs against the new schema, so rolling back to the last image works. A breaking schema change is a
  major version.
- **0002 is a one-way cutover; after it commits, rollback means restoring the rehearsed backup**
  ([0003](0003-home-and-engine-import.md#the-schema-after-the-move)). It meets live data on Echo of Dreams' database at
  AS2, and on no other as long as no build carries `0001` without `0002`.
