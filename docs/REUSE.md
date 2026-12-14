# Reuse map

Every piece that comes from another project names its source and commit, so drift can be checked and the licence of
each piece is clear. Packages from [agent-kit](https://github.com/LilyHatvani/agent-kit) are consumed from nuget.org,
not copied, and don't appear here.

## The policy for the engine import (AS1, imported 2026-12-14)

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
| `server/AgentSupport.Core/` (all but `Logging/`, `SupportSchema.cs`, `Migrations/0002_generic_names.sql`, `Schema/grants.sql`) | Echo of Dreams `server/EchoOfDreams.Support.Core/` | `2ec9a759042e` | the ticket engine's domain; namespaces `AgentSupport.Core.*`; the reserved tenant kind became `Integrated`, the adapter capability source and delivery owner `Adapter`, the three platform callers `platform` / `bot` / `importer`; comments rewritten without the host's names or its private document references |
| `server/AgentSupport.Core/Migrations/0001_import.sql` | Echo of Dreams `database-community/tables/03_support_tables.sql`, `functions/03_support_functions.sql`, `views/03_support_views.sql`, `views/03_support_grants.sql`, concatenated in that order | `2ec9a759042e` | the code exactly as imported, byte for byte outside comments (decision 0003: the import's shape); comments rewritten; excepted from CI's name check because its stored values still carry the host's name until `0002` |
| `server/AgentSupport.Core/Migrations/0002_generic_names.sql`, `server/AgentSupport.Core/Schema/grants.sql` | the same functions and grants files | `2ec9a759042e` | new header (the generic values, constraints, index and comments; the seeded tenant removed while untouched); then the functions and grants with the generic names |
| `server/AgentSupport.Core/Logging/` | Echo of Dreams `server/EchoOfDreams.Foundation/Common/Logging/Interfaces/` (`ILogger`, `ILoggerFactory`, `LogLevel`) | `2ec9a759042e` | the interface shape only, rewritten; the console factory is new |
| `server/AgentSupport.Client/` | Echo of Dreams `server/EchoOfDreams.Support.Client/` | `2ec9a759042e` | the wire contract and the service client; the issuer and the integrated tenant's key are configuration (`SUPPORT_TOKEN_ISSUER`, `SUPPORT_INTEGRATED_TENANT_KEY`), no default; the caller ids and secret variables generic |
| `server/AgentSupport.Api/` `Adapter/`, `Auth/`, `Fanout/`, `Hosting/`, `Http/`, `Routes/`, `Storage/`, `Wire/`, `Workers/`, `HelpdeskServicePaths.cs`; the engine's half of `Program.cs` | Echo of Dreams `server/EchoOfDreams.SupportAPI/` | `2ec9a759042e` | merged into this host; the trusted issuer configured, never built in, its keys over https except on loopback (`Auth/SupportTokenSettings.cs` rewritten); the database from `DATABASE_URL`, its schema migrated at boot; without a database the engine's routes answer 503; the integrated tenant from configuration; `EodAdapterClient` became `TenantAdapterClient`. Its `Dockerfile` was not imported |
| `server/AgentSupport.Api/Hosting/SupportDatabaseConnection.cs` (`FromUrl`) | agent-blog `server/AgentBlog.Server/Database/ConnectionSettings.cs` | `9352f3f` | the `DATABASE_URL` parser only |
| `server/AgentSupport.Core.Tests/`, `server/AgentSupport.Client.Tests/`, `server/AgentSupport.Api.Tests/Engine/` | Echo of Dreams `server/EchoOfDreams.Support.Core.Tests/`, `EchoOfDreams.Support.Client.Tests/`, `EchoOfDreams.SupportAPI.Tests/` | `2ec9a759042e` | all 290 tests (203, 21 and 66 `[Fact]`/`[Theory]`), none dropped; the scratch database is migrated by `SupportSchema` and the integrated tenant arranged by the fixture (key `main`) instead of seeded; two schema tests read the replayed grants through the boot migration's re-asserted grants |
| `server/AgentSupport.Api/Standalone/StandaloneSignIn.cs` (the setup, sign-in and bind completion, the CSRF header on cookie writes), `server/AgentSupport.Api/Standalone/SupportSessions.cs` | agent-blog `server/AgentBlog.Server/Auth/SignIn.cs`, `Sessions.cs` | `b2c8a37` | the shape only, rewritten: sessions and the setup claim are `support.fn_*` calls (the engine's rule: the runtime reaches no table); anyone may sign in (a requester), and only the setup token makes the instance's owner; the header is `X-Support-Request` |
| `server/AgentSupport.Core/Migrations/0005_requests.sql`, `server/AgentSupport.Core/Requests/`, `server/AgentSupport.Api/Routes/RequestRoutes.cs`, `server/AgentSupport.Api/Standalone/RequestPages.cs` | Echo of Dreams `database/v1/362_tables_filed_reports.sql`, `database/v1/functions/178_filed_report_functions.sql` (filed reports) | `2ec9a759042e` | the behaviour only, rewritten for the engine: tenant-scoped, kinds a tenant lists instead of three fixed ones, the bug fields and files on each reporter's filing (a merge shows nobody another's words), a reverse for every staff change, ask the reporter as one transaction over the engine's own tickets, the engine's erasure; the status vocabulary and its reporter labels, merge-keeps-every-reporter, the shipped mark and next-waiting kept |
