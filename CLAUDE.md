# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Process

@NASSAU-PROCESS.md

That file is the studio-wide process shared by every Nassau repository. Bahamas compiles it from the
private repository `tweggen/nassau-process`: change it there and run `bahamas upgrade` here, never edit it
in this repository. This file covers what this repository is and how to build and test it; thinktank covers why.
For this repository specifically:

- **Tracker:** YouTrack project `BAK`; the state field is **State** — YouTrack's stock name, where
  CYB renamed its own to `Stage` — the queue tag `agent-ready`, and a raw ticket waits in
  **Refine**, not claimable, until a human gives it acceptance criteria, scope and priority
  (CYB-504). Crew reads those names from the workflow entry at `/projects/BAK/workflow` in the
  notebook, never from this file, so a rename belongs there and `crew_mcp.py --doctor` is what
  checks the project against it. Thinktank notebook `backer`.
- **A fresh worktree does not build.** `external/OAuth2` is a submodule and `Backer.sln`
  references `external/OAuth2/OAuth2/OAuth2.csproj`, so the worktree command in
  `NASSAU-PROCESS.md` §3.4 leaves it empty and every build stops with
  `error MSB3202: The project file … was not found`. Run
  `git submodule update --init --recursive` in the new worktree before anything else.
- **The SDK has to be a .NET 10 one.** `global.json` asks for `10.0.100` with `latestFeature`
  roll-forward, so any 10.0 SDK will do. With none, every `dotnet` command fails with "A compatible
  .NET SDK was not found" before it reads a single project — check with `dotnet --list-sdks`.
- **Packages with known vulnerabilities** show up as `NU1903` in any build, indirect ones included.
  `dotnet list <project> package --vulnerable --include-transitive` names them all.
- **Test before a PR: one project per `dotnet test`.** A `dotnet test` naming more than one
  project fails with `MSB1008: Only one project can be specified`. This file and
  `docs/TESTING.md` each documented such a command until 2026-12-24; neither had ever worked.
  On Linux `dotnet test Backer.sln` cannot run at all — `BackerControl` targets `net10.0-windows`
  and stops the build with `NETSDK1100` — so run the projects your change touched, one at a time:
  `for p in Hannibal.Tests WorkerRClone.Tests Tools.Tests WorkerGit.Tests; do dotnet test tests/$p/; done`.
  Seven failures on Linux are expected and are not yours, from exactly two causes. Two
  `GitRemoteUrlTests.Normalize_FilesystemRootHost_*` cases resolve a `D:/…` path against the
  working directory. The other five write a `git-stub*.cmd` and try to execute it, which Linux
  will not do: one in `WorkerGit.Tests` (`GitWatchdogTests`), three in
  `BackerAgent.IntegrationTests` (`GitJobAbortTests`, `GitJobShutdownTests` — each reports "the
  stub git process … never started"), and `AC8_LongRunningGitJob_SurvivesThe120sServerTimeout_ViaHeartbeat`
  in `Backer.E2ETests`. Those five are Windows-only by construction, not broken code. Green
  otherwise; all seven suites measured on Linux 2026-12-26 against a local PostgreSQL:
  `Hannibal.Tests` 228 of 230 (2026-12-29), `WorkerRClone.Tests` 112 of 113 (2026-12-29, the opt-in OneDrive check skips),
  `Tools.Tests` 22 of 22 (2026-12-29), `WorkerGit.Tests` 28 of 30 (one skips), `Hannibal.IntegrationTests` 323
  of 323 (2026-12-29), `BackerAgent.IntegrationTests` 127 of 130 (2026-12-29), `Backer.E2ETests` 13 of 14. `Hannibal.IntegrationTests`
  and `Backer.E2ETests` skip cleanly with no PostgreSQL — a fully skipped suite also exits 0, so
  confirm they ran before calling integration coverage green.
- **CI does not test the code.** `.github/workflows/process.yml` fails when `NASSAU-PROCESS.md` no longer
  matches its digest in `.bahamas.lock`. `package-linux.yml` builds and tries out the Debian package, but
  only for a tag, on demand, and in a PR that changes the packaging. Nothing else builds or tests a PR:
  the migration-snapshot test, the suites and the installer are worth exactly the run you did by
  hand, so the PR description says which suites were run and on which operating system.
- **Plans and documentation:** a plan is `plan-<topic>.md` in `docs/roadmap/` — `proposed/` while
  it is being written, `planned/` once the owner has approved it, `done/` after the implementation
  merges; `git mv` the file and keep its name. Its gates are updated in place and are the record of
  what was met and how it was proved (`docs/roadmap/done/plan-phase2-gates.md`), and its status line
  names the ticket for anything still open. Code comments cite a plan by file name only, so moving
  it touches no code. After a change, update `CLAUDE.md` first, then `README.md`, then the documents
  the change touches.
- **Code hygiene:** prefer a pattern already in the codebase; delete unused code outright instead
  of keeping a compatibility shim; no error handling for states that cannot occur; no utility
  written for a single call site.
- **Never apply a migration with the ef CLI.** `dotnet ef database update` resolves its connection
  from `ConnectionStrings:DefaultConnection`, else `HANNIBAL_DB_CONNECTION` — which is what the
  live deployment uses — so run from a shell that has it set, the command migrates a machine
  people's backups depend on. The ef CLI is for *authoring* a migration
  (`dotnet ef migrations add`); applying one is `StartupMigrator`'s job at startup, see
  "Database Migrations" below.
- **Merge shape:** every PR so far has landed as a merge commit with the branch commits on `main`
  under their original ids, but all three merge buttons stay enabled, so verify rather than assume
  — `gh pr view <n> --json state,mergeCommit`, then
  `git merge-base --is-ancestor <oid> origin/main`, which answers either shape.
- **Deployed revision:** every program knows its version and commit (`Tools.VersionInfo`). The agent
  answers with them at `GET /version` and writes them into its first log line, YourBacker shows both
  its own and the agent's in the configuration window, the website shows its own and the server's on
  the account page. "Commit unknown" means that the build had no git folder; for the server the commit
  comes from Coolify's `SOURCE_COMMIT`. Uncommitted changes do not show.
- **The version number** is in `Directory.Build.props`, for all programs and both installers.
  Raise it in the pull request after which a new installer is handed out: the last number for
  corrections, the middle one for new features.

## Project Overview

Backer is a distributed backup/file synchronization system supporting multiple workstations, cloud providers (OneDrive, Dropbox, Google Drive), local NAS devices, and Nextcloud. The system uses rclone as the underlying file transfer engine.

## Build Commands

```bash
# Build the entire solution
dotnet build Backer.sln

# Build for release
dotnet build Backer.sln -c Release

# Run all tests (see docs/TESTING.md)
dotnet test Backer.sln

# Run unit tests only - no database needed; one project per dotnet test
for p in Hannibal.Tests WorkerRClone.Tests Tools.Tests WorkerGit.Tests; do dotnet test tests/$p/; done

# Run a single test
dotnet test tests/Hannibal.Tests/ --filter "FullyQualifiedName~TestMethodName"

# Author a database migration. Never apply one with the ef CLI: StartupMigrator
# does that at startup, see "Database Migrations" below
dotnet ef migrations add <Name> --project application/Hannibal/ --startup-project Api/

# Run individual projects
dotnet run --project Api/                    # Web API
dotnet run --project BackerAgent/            # Background service
dotnet run --project frontend/Poe/           # Blazor web UI

# Local dev stack (Git Bash on Windows): API + Poe + BackerAgent, all pointed
# at localhost. See the header of the script for the why.
scripts/dev-stack.sh              # start everything, follow the logs
scripts/dev-stack.sh stop         # free the ports again
scripts/dev-stack.sh test         # headless: the E2E git tests, no servers

# Docker deployment
docker-compose up

# Windows installer (Inno Setup). Fetch the bundled git client first - the
# compile aborts with "No files found matching ...\contrib\git\*" without it.
# For win-x64 both projects publish self-contained, with .NET inside. Do not turn
# that off: installed over such a version, neither program would start.
# The installer packs everything in the publish folders and everybody can read it,
# so no local file may get there. The scripts (Git Bash) empty the folders first.
powershell -ExecutionPolicy Bypass -File contrib\fetch-mingit.ps1
./BackerAgent/release.sh && ./YourBacker/release.sh
& "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe" BackerInstaller.iss

# Debian package, into dist/. The test installs it, starts the agent, updates and removes it. It
# refuses to run outside of the workflow or a container with systemd: it would replace your agent.
packaging/debian/build-deb.sh
packaging/debian/test-deb.sh dist/backer_<version>_amd64.deb
```

## Technology Stack

- **.NET 10** (supported until 2028-11-14; `global.json` accepts any 10.0 SDK)
- **Blazor Server** for web frontend (Poe)
- **Avalonia** for cross-platform desktop (YourBacker)
- **Entity Framework Core 10** with PostgreSQL
- **SignalR** for real-time communication
- **xUnit + FluentAssertions** for testing

## Architecture

```
┌─────────────────────────────────────────────────────────┐
│                    FRONTEND LAYER                       │
│  Poe (Blazor Web UI)       YourBacker (Avalonia Desktop)│
└──────────────────────────┬──────────────────────────────┘
                           │ HTTP/SignalR
                           ▼
┌─────────────────────────────────────────────────────────┐
│                   API LAYER (Api/)                      │
│  - ASP.NET Core Web API                                 │
│  - JWT authentication                                   │
│  - RuleScheduler (event-driven job creation)            │
│  - Core business logic in application/Hannibal/         │
└──────────────────────────┬──────────────────────────────┘
                           │ HTTP/SignalR
                           ▼
┌─────────────────────────────────────────────────────────┐
│               WORKER LAYER (BackerAgent/)               │
│  - Windows Service / Linux Systemd                      │
│  - WorkerRClone (worker/WorkerRClone/)                  │
│  - RCloneStateMachine controls service lifecycle        │
│  - Storage providers for OAuth2 & local storage         │
└──────────────────────────┬──────────────────────────────┘
                           │
                           ▼
                    ┌──────────────┐
                    │   rclone     │ (external CLI tool)
                    └──────────────┘
```

## Key Projects

| Project | Path | Purpose |
|---------|------|---------|
| Api | `Api/` | ASP.NET Core Web API with JWT auth, Swagger docs |
| Hannibal | `application/Hannibal/` | Core library: services, EF Core models, scheduling |
| Higgins | `application/Higgins/` | **Empty.** One `.csproj` and no source file; not in `Backer.sln`, targets `net8.0`, and its one `Reference` is an absolute `HintPath` into a Windows `Program Files`. Nothing builds it |
| BackerAgent | `BackerAgent/` | Background service host (Windows/Linux) |
| WorkerRClone | `worker/WorkerRClone/` | RClone wrapper, state machine, storage providers |
| WorkerGit | `worker/WorkerGit/` | Git mirror engine, cache manager, guarded `git` CLI runner |
| Poe | `frontend/Poe/` | Blazor Server web frontend |
| YourBacker | `YourBacker/` | Avalonia cross-platform desktop control app |
| BackerControl | `BackerControl/` | WPF (`net10.0-windows`) twin of YourBacker — same `ConfigWindow`, `TransferWindow`, `TransferManager`, `FileTransferViewModel`, `FileTransferStats`. It is in `Backer.sln`, which is why `dotnet build Backer.sln` cannot run on Linux (`NETSDK1100`) |
| Tools | `Tools/` | Shared utilities (auth handlers, token services) |
| Hannibal.Tests | `tests/Hannibal.Tests/` | Unit tests: scheduling, path overlap, OAuth2 client, migration-snapshot drift |
| WorkerRClone.Tests | `tests/WorkerRClone.Tests/` | Unit tests: password obscurer, Graph provider |
| WorkerGit.Tests | `tests/WorkerGit.Tests/` | Unit tests: remote-url normalising, git guard, cache |
| Tools.Tests | `tests/Tools.Tests/` | Unit tests: HTTP auth handlers |
| Hannibal.IntegrationTests | `tests/Hannibal.IntegrationTests/` | API + DB integration (needs PostgreSQL) |
| BackerAgent.IntegrationTests | `tests/BackerAgent.IntegrationTests/` | Hosts the agent against an in-process rclone stub |
| Backer.E2ETests | `tests/Backer.E2ETests/` | Full loop (needs PostgreSQL) |
| TestSupport.* | `tests/TestSupport.{Agent,Api,RClone}/` | Harness libraries the suites above share — not test projects |

## Key Domain Concepts

- **Rule**: Defines what to backup (source/destination endpoints, schedule)
- **Job**: A single execution instance of a Rule
- **Storage**: Cloud or local storage configuration (credentials, provider type)
  - `UriSchema` is its name, and that of the rclone remote, never a path. `StorageName` has the rules,
    for all technologies; a new or changed name must follow them and be unique for the user. Old ones
    may do neither, so saving a storage without renaming it must not fail. A **local** storage has its
    base path in `Host`; without one, paths start at the root. The rules for both, and the uri that
    rclone gets, are in `LocalStorage` (`application/Hannibal/Models/`), used by server, Poe and agent.
    Only agents with the capability `local-base-path` get jobs with a base path
  - People have several storages of one technology, such as two OneDrive accounts. Whatever belongs to a
    storage is found by the storage, never by its technology: the agent once used one login for all of them
  - **A storage that is a folder belongs to a computer** (`Storage.ComputerId`, `StorageComputer`): local
    ones, and git with a path in `Host`. Agents say with `AcquireParams` on which computer they run, which
    also makes it known (`Computers`), and get only jobs whose folders are all there. Once an account has
    a known computer, a folder without one goes to nobody until somebody chooses it on the website. An
    agent before 1.5.0 sends no id and gets folders only until then. The agent makes its id of that of the
    operating system, or keeps one in `config.json` where there is none (`ComputerIdentifier`); there is
    no setting to choose it, and the system's own id is neither sent nor logged. The log and YourBacker
    name the storages that wait (`StoragesWithoutComputer`). Changing the computer counts as moving the
    folder: not while a job uses it. A request without the field leaves the computer as it is
- **Endpoint**: A specific path within a Storage, relative to the base path of a local one
- **RuleScheduler**: Event-driven scheduler that creates Jobs from Rules. Who writes to a folder comes
  before who reads it: a rule waits for its job while a rule that writes to its source has one or
  waits itself, for one day at most and not at all after "Run now". That is only for the order.
- **Rule chains** (`RuleChain`, `docs/roadmap/done/plan-rule-chains.md`): when a job ends, the server
  records on `Rule` what that means for others. `SourceChangedAt`: another rule changed the source, so
  this one runs 5 minutes later. `IncompleteSince`: its last job did not finish, so a Sync that reads
  from there is held back without a time limit, because it would delete what is only missing. "Run now"
  overrides that. Neither applies between rules of the same cycle. A Sync job that already exists is
  judged by its own folders when an agent asks for it (`IncompleteSources`), as people may
  have changed the rules since
- **What keeps a job from reading a folder that is being written** is `AcquireNextJobAsync`: agents get
  no job whose endpoints are in use, nor can they return to one after a silence (`ReportJobAsync`).
  Whatever decides on the folders in use or moves them takes `_lockFoldersInUseAsync` first.
  `HannibalService.EndpointKey` decides whether two endpoints overlap
- **The landscape page** draws every rule, and judges by folder, never by storage: two storages may back
  up different folders to each other. `BackupLandscape` (`application/Hannibal/Models/`) decides what is
  safe to work on and what is drawn together, the page only shows it
- **The agent looks at the folders before rclone does** (`LocalFolders`, `RCloneService._hasFileAsync`): the
  folder of a drive that is not mounted is there and empty, so a Sync would delete the backup and a
  destination would be the system disk, both as a success. Such a job fails with `Terminal`, which means
  "not at once again": the server waits for the retry time of the rule
- **An agent ends a transfer before it reports that** (`RCloneService._endJobsAsync`), because with the
  report the server may give the folders to somebody else. It also ends one that it cannot report, just
  before the server gives the job up (`JobReporting`)

## Authentication

JWT-based authentication with auto-refresh:
- API issues tokens via `/api/authb/v1/token`. They last an hour, or as long as the caller asks, 90 days
  at most. A token also ends when its account is deleted or gets a new password (`ITokenService.IsCurrent`)
- `AutoAuthHandler` in BackerAgent intercepts 401s and auto-refreshes
- Frontend uses cookie auth with `HttpContextTokenProvider` for API calls. A login lasts 90 days with
  "Remember me" and 72 hours without; both cookies end with the token. When the Api refuses it,
  `FrontendHttpRedirectHandler` leads to the login page, so pages need no code for that. Protected
  pages carry `[Authorize]`
- `Jwt:Issuer` and `Jwt:Audience` are in `appsettings.json`; `Jwt:Key` is not in the repository.
  Set `Jwt__Key` (live: in Coolify) or the user secret `Jwt:Key`; `scripts/dev-stack.sh` generates
  one. The Api refuses to start without a key of at least 32 bytes
- Signing up is closed unless `Registration:Enabled` is true, which only
  `appsettings.Development.json` sets. To invite somebody to the live site, set
  `Registration__Enabled=true` for as long as they need to sign up
- **Users are separate.** `HannibalService` reads storages, endpoints, rules, rule states and jobs
  only through `_storagesOf(userId)` and its siblings; another user's id behaves like an unknown
  one. A new route needs a check in `UserIsolationTests`, or a reason there why it is public: the
  suite fails without either
- **Hub events go to one user** (`HannibalHubContextExtensions.NotifyUserAsync`, never
  `Clients.All`), plus the group `anonymous` for installed agents that connect without a token.
  Their OAuth2 callbacks carry no token either. Both exceptions end with BAK-89
- **An agent keeps the account it first logged in with until it is restarted** (`AgentLogin`):
  rclone runs with that account's storages, and another account's jobs must not reach them
- **OAuth client ids and secrets come from the server's configuration only.** The Api ignores the
  ones clients send, and at startup copies a changed secret into connected storages
  (`OAuthClientSecrets`). The agent has none; it uses those stored with each storage
- **The agent's port 5931 has no login.** It listens on loopback only and `LocalRequestGuard` keeps
  web pages out, but every program on the computer can use it, so no answer may contain a credential.
  `docs/BACKERAGENT_CONFIGURATION.md` says what it accepts

## Storage Providers

Located in `worker/WorkerRClone/Services/Providers/`:
- **OAuth2**: OneDrive, Dropbox, Google Drive
- **Local**: SMB, Local filesystem, Nextcloud

## Configuration

- `appsettings.json` - base configuration
- `appsettings.{Environment}.json` - environment overrides
- `appsettings.{MachineName}.json` - machine-specific
- Database connection string: `ConnectionStrings:DefaultConnection`, else the
  `HANNIBAL_DB_CONNECTION` environment variable (what the live deployment uses),
  else a localhost fallback
- `Jwt:Key`, `Registration:Enabled` - see "Authentication" above
- `Hannibal:SkipStartupMigration` - skip the StartupMigrator at startup
  (default false; tests set it because their fixture already migrated)
- `OAuth2:RedirectUri` - OAuth2 callback, defaults to `http://localhost:53682/`
  (the BackerAgent's local listener)
- BackerAgent credentials: `RCloneService:BackerUsername/BackerPassword`
- On Linux the installed agent is a systemd service of the **user** (`packaging/debian/`), with its
  files in `~/.config/Backer` and `~/.local/state/Backer`. The package turns it on for nobody; YourBacker
  does, for whoever opens it, as only one agent per computer can have its port. `SystemdHelpers` says
  whether systemd started the agent, `Environment.UserInteractive` is always true on Linux
- `GitWorker:GitPath` - the git executable for the git transfer engine
  (default `git`, i.e. a PATH lookup). The Windows installer bundles MinGit
  and rewrites this to an absolute path; without a working git >= 2.31 the
  agent never advertises the `git` capability and git jobs stay queued
- `RCloneService:SkipJobAcquisition` - agent logs in, connects and starts rclone
  but never acquires jobs, rclone or git, nor makes its computer known (for smoke tests beside
  the user's live agents); `GitWorker:SkipJobAcquisition` gates only the git worker
- rclone is always the agent's own process, on a free loopback port with a new login at every start.
  `RCloneService:RCloneUrl` (with the login in it) is for tests only

## Database Migrations

Every schema change ships as an EF migration in the same PR
(`dotnet ef migrations add <Name> --project application/Hannibal/ --startup-project Api/`) — a
no-database unit test fails the suite when the model drifts from the
migration snapshot. Never use `EnsureCreated`; the startup path is
`StartupMigrator` (`application/Hannibal/Data/StartupMigrator.cs`).
Deploy runbook and rationale:
`docs/roadmap/done/plan-db-migration-strategy.md` and `docs/TESTING.md`.

## Testing

See `docs/TESTING.md`. Seven test projects; `tests/Hannibal.IntegrationTests`
and `tests/Backer.E2ETests` need a local PostgreSQL and skip cleanly without
one. No test touches live backup data or starts rclone.
