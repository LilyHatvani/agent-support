# Reuse map

Every piece that comes from another project names its source and commit, so drift can be checked and the licence of
each piece is clear. Packages from [agent-kit](https://github.com/LilyHatvani/agent-kit) are consumed from nuget.org,
not copied, and don't appear here.

## The policy for the engine import (AS1)

- **A clean import from one commit.** The ticket engine comes from Echo of Dreams' support engine at one pinned commit
  ([0003](decisions/0003-home-and-engine-import.md)). Files are copied, not merged with history: no Echo of Dreams
  commit or commit message enters this repository.
- **One row per file or folder**, naming the source path, the source commit and what changed in the import (a rename
  into `AgentSupport.*`, a host-specific name made generic, code dropped).
- **Echo of Dreams' repository is private.** Its paths and commits don't resolve for readers outside the project;
  they're kept as provenance. This file is the only place they appear: CI's name check excepts it.
- **The owner wrote the engine**, so it comes in under this repository's licence. Code copied from an MIT sibling
  (Agent Blog, agent-kit) keeps its MIT notice in the file, and its row says so.
- **Later fixes flow one way.** After the import, a fix lands here first. While Echo of Dreams still runs its in-tree
  engine (until AS2), a fix copied back names this repository's commit.

## Reused so far

| Here | From | Commit | Notes |
| --- | --- | --- | --- |
| `.gitattributes`, `.editorconfig`, `.gitignore` | [agent-blog](https://github.com/LilyHatvani/agent-blog) | `28d8f3772` | as is (MIT; settings files, no code) |
| `server/Dockerfile`, `server/Directory.Build.props` version stamping, `global.json`, `.github/workflows/ci.yml` shape | agent-blog | `28d8f3772` | without Npgsql's system libraries (no database yet); the commit comes from a neutral `BUILD_SHA` build argument |
| `LICENSE` | [polyformproject/polyform-licenses](https://github.com/polyformproject/polyform-licenses) `PolyForm-Noncommercial-1.0.0.md` | `a2316cf` | unmodified (git blob `5ecc88cf`), with the Required Notice line above it |
| `CLA.md` | the Apache Software Foundation's [Individual Contributor License Agreement V2.2](https://www.apache.org/licenses/icla.pdf) | V2.2 | adapted; the changes are listed at the end of the file |
