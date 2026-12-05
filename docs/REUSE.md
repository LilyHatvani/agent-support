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
- **What the owner holds the copyright in comes in under this repository's licence:** the engine, and code from her
  own sibling repositories (Agent Blog, agent-kit), whatever licence those publish it under. Their rows name the
  source so the origin stays checkable. **Code someone else wrote keeps its own licence notice** in the file, and its
  row says so; before copying from a sibling, check that the lines copied have no outside contributor.
- **Later fixes flow one way.** After the import, a fix lands here first. While Echo of Dreams still runs its in-tree
  engine (until AS2), a fix copied back names this repository's commit.

## Reused so far

| Here | From | Commit | Notes |
| --- | --- | --- | --- |
| `.gitattributes`, `.editorconfig`, `.gitignore`, `.dockerignore` | [agent-blog](https://github.com/LilyHatvani/agent-blog) | `28d8f3772` | as is |
| `global.json`, `server/Directory.Build.props` (version stamping), `server/Dockerfile` | agent-blog | `28d8f3772` | renamed; without Npgsql's system libraries (no database yet); the commit comes from a neutral `BUILD_SHA` build argument |
| `server/AgentSupport.Api/Program.cs` (the port, `/healthz`, `/version`, `BuildInfo`), `appsettings.json`, `server/AgentSupport.slnx` | agent-blog `server/AgentBlog.Server/` | `28d8f3772` | only those parts; `/version` also returns the commit on its own |
| `server/AgentSupport.Api.Tests/` (`HealthTests.cs`, the csproj and its package pins) | agent-blog `server/AgentBlog.Server.Tests/` | `28d8f3772` | a plain `WebApplicationFactory` instead of the database fixture; the version test also checks the commit |
| `compose.yaml`, `.env.example`, `.github/workflows/ci.yml` (action pins included), the shape of `CONTRIBUTING.md` and `SECURITY.md` | agent-blog | `28d8f3772` | renamed; CI adds the name check and checks that `/version` names the commit; contributions take the CLA instead of the DCO |
| `.github/workflows/release.yml`, the cross-compiling build stage of `server/Dockerfile` | agent-blog | `13f16fd`, with its `fix/audit-2026-11-25` release fixes | renamed; the version is the tag's alone (decision 0004), so `:edge` reports `0.1.0-dev`; the smoke job runs the image without a database and checks that `/version` names the release's version and commit, with `packages: read` to pull it while the package is private |
| `LICENSE` | [polyformproject/polyform-licenses](https://github.com/polyformproject/polyform-licenses) `PolyForm-Noncommercial-1.0.0.md` | `a2316cf` | unmodified (git blob `5ecc88cf`), with the Required Notice line above it |
| `CLA.md` | the Apache Software Foundation's [Individual Contributor License Agreement V2.2](https://www.apache.org/licenses/icla.pdf) | V2.2 | adapted; the changes are listed at the end of the file |
| `server/AgentSupport.Api/Demo/` (the guest session, the write guard with sign-out excepted, the refusal text's form, "off ends it"), `docs/specs/demo.md` (its shape) | agent-blog `server/AgentBlog.Server/Demo/Demo.cs`, `docs/specs/demo.md` | `a5e2e95` | the shape only, rewritten: two guests instead of one, a cookie session instead of a session row, a sample in code instead of rows, a sample version that signs old sessions out |
