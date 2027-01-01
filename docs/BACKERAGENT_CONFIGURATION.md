# BackerAgent Configuration Flow

## Configuration Model

**`RCloneServiceOptions`** (`worker/WorkerRClone/Configuration/RCloneServiceOptions.cs`) is the central configuration class:

| Property | Type | Purpose |
|----------|------|---------|
| `BackerUsername` | `string?` | Credentials for API authentication |
| `BackerPassword` | `string?` | Credentials for API authentication |
| `RClonePath` | `string?` | Path to the rclone executable |
| `RCloneOptions` | `string?` | CLI options passed to rclone. Flags for its remote control (`--rc-addr`, `--rc-user`, `--rc-pass`, `--rc-htpasswd`, `--rc-no-auth`) are taken out: the agent decides those itself |
| `ComputerId` | `string?` | Written by the agent itself, see [which computer a folder is on](#which-computer-a-folder-is-on). Read only from `config.json` |
| `MaxSmbConnections` | `int?` | How many connections all jobs together may have to SMB servers, 10 if not set. See [jobs at the same time](#jobs-at-the-same-time) |
| `UrlSignalR` | `string?` | Must be set, but the agent connects to `HannibalServiceClient:BaseUrl` |
| `Autostart` | `bool` | Whether to begin rclone operations automatically on startup |

The agent has no OAuth client secrets. It refreshes the tokens of a storage with the client id and
secret stored with that storage on the server, as rclone does.

**`GitWorkerOptions`** (`worker/WorkerGit/Configuration/GitWorkerOptions.cs`,
bound from the `GitWorker` section) configures the second transfer engine. Two
of its properties matter to deployment:

| Property | Type | Purpose |
|----------|------|---------|
| `GitPath` | `string` | Path (or bare name, resolved via `PATH`) of the git executable |
| `CacheRoot` | `string?` | Bare mirror cache; defaults to `<config dir>\git-cache` |

`GitPath` defaults to `"git"`, which only works when git is on the *service
account's* `PATH` — it usually is not. The Windows installer therefore bundles
MinGit and rewrites this setting to `{app}\contrib\git\cmd\git.exe`, the same
way it rewrites `RClonePath` (`BackerInstaller.iss`, `docs/THIRD-PARTY.md`).
When the executable is missing or older than 2.31, the agent logs the failed
startup probe and never advertises the `git` capability, so git jobs simply
stay queued — check the probe first when git rules do not run. The Debian package depends on `git`
of the system instead.

## Configuration Source Layering

Sources are listed lowest to highest precedence:

1. **`appsettings.json`** — base settings (rclone path, options, API URL)
2. **`appsettings.{Environment}.json`** — environment-specific overrides
3. **`appsettings.{Environment}.{MachineName}.json`** — machine-specific overrides
4. **`config.json`** — runtime-writable config, loaded by `ConfigHelper`
5. **User secrets** — development only (`AddUserSecrets<Program>`), not when systemd started the agent
6. **Environment variables**
7. **Command-line arguments**

## ConfigHelper — Runtime Configuration Persistence

`ConfigHelper<T>` (`Tools/ConfigHelper.cs`) manages the `config.json` file:

- **Config directory resolution**:
  - Dev/Interactive mode: uses `Directory.GetCurrentDirectory()`
  - Service/Production mode: platform-specific paths via `EnvironmentDetector.GetConfigDir("Backer")`:
    - Windows: `%ProgramData%\Backer\Config`
    - macOS: `/Library/Application Support/Backer/Config`
    - Linux: `~/.config/Backer` (or `$XDG_CONFIG_HOME/Backer`), as the agent is a service of the user
  - On Windows the installer leaves `%ProgramData%\Backer`, with the configuration and the logs, to
    the service and to administrators, also when it updates an existing installation. It then also
    empties the logs and `Config\git-cache`
  - On Linux and macOS a new directory, `config.json` and `backer-rclone.conf` are for their owner only
- **`Save(TOptions)`**: writes the options wrapped in the section name (e.g. `{"RCloneService": {...}}`) atomically to `config.json`. Other sections of the file stay
- **`Load()`**: reads back what `Save` wrote, without the other sources
- **`Update(change)`**: changes some of it and keeps the rest
- The `PUT /config` endpoint in `Program.cs` calls `configHelper.Update()` — this is how YourBacker (the desktop app) writes configuration to the agent

## Jobs at the same time

An agent runs up to 10 rclone jobs at once. Fewer if they use SMB: an SMB server starts one process for
each connection, and a small NAS does not survive many of them.

- `RCloneService:MaxSmbConnections` is the limit for all SMB servers together, **10** if not set. A job with
  SMB needs up to 5, so that means two such jobs at once; 20 would be four. Less than 5 counts as 5.
- While there is no room for another job with SMB, the agent asks for no job at all, also not for one
  without SMB, because the server decides which one it would get.
- Each agent has its own limit. With agents on three computers, a NAS can get three times as many connections.
- Within a job with SMB, rclone transfers fewer files at once than usual: 3 from a NAS, 2 to a NAS, 1 from NAS
  to NAS. Flags for that in `RCloneOptions` only count for jobs without SMB.

To change it, set it in `config.json` and restart the agent:
`{ "RCloneService": { …, "MaxSmbConnections": 20 } }`.

## The agent on Linux (Debian package)

**Do you have an agent on another computer already?** Update that one to 1.5.0 as well, best on the same
day, and then [choose the computer of each storage](#which-computer-a-folder-is-on).

`sudo apt install ./backer_<version>_amd64.deb` installs the agent, YourBacker and rclone to
`/opt/backer`. Nothing runs yet: open **YourBacker** from the application menu. That starts the agent for
you, now and at every login, and opens the configuration.

| | |
|---|---|
| State | `systemctl --user status backeragent` |
| Stop, and not start again at the login | `systemctl --user disable --now backeragent` |
| Start | open YourBacker, or `systemctl --user enable --now backeragent` |
| Restart, for another account | `systemctl --user restart backeragent` |
| Logs | `journalctl --user -u backeragent`, or `~/.local/state/Backer/Logs` |
| Settings | `~/.config/Backer`: `config.json` is written by YourBacker, an `appsettings.json` of your own can change the defaults |
| Run while nobody is logged in | `sudo loginctl enable-linger $USER` |
| Remove | `sudo apt remove backer`. The settings stay, delete `~/.config/Backer` and `~/.local/state/Backer` yourself. Also the choice to have an agent stays: after a new installation it runs again. To end that, disable it as above before you remove the package |

- An update restarts a running agent. Transfers that it interrupts start again later.
- The agent runs as you, never as root: it can back up what you can read, and restored files are yours.
- There can be one agent per computer, because its port is fixed. A second user who opens YourBacker
  sees the agent of the first and can change its settings, as there is no login on that port.
- After 15 failed starts within three minutes systemd gives up. Opening YourBacker tries again.

## Which computer a folder is on

One account can have agents on several computers. A storage that is a folder (type "local", or git with a
path) belongs to one of them, and only the agent of that computer gets its jobs. Backer cannot know which one
that is, so **somebody has to choose it once per storage: on the website, Storages, edit the storage, Computer.**

- **Until then, its backups wait,** from the moment the first agent from 1.5.0 on asks for a job. That
  also goes for folders of computers whose agent is older: update it, or the computer is not in the list.
  **This cannot be undone:** an agent that goes back to an earlier version gets no more jobs for folders.
- The agent's log names the storages that wait, and so does YourBacker in its configuration window; its
  menu says that there are some. The log and that window also say what this computer is called. The notice
  goes away by itself after the choice.
- To try out a new agent without all that, set `RCloneService:SkipJobAcquisition` before it starts for the
  first time. It then does no jobs and does not make its computer known.

The agent recognises its computer by the id of the operating system: `/etc/machine-id` on Linux, `MachineGuid` in
the registry on Windows. It sends and logs only a value computed from it (`For Backer it has the id …` at
every start). So the computer stays the same after a restart, an update or a new installation of Backer.

- **After Windows or Linux was installed again, it is a new computer.** Restore the folders first, then
  choose it. Otherwise a Sync from the empty folders would delete the backup.
- **A copy of a whole system** (disk image, virtual machine, container image with a `/etc/machine-id`) has the
  id of the original, unless it was given a new one. Two such computers must not both have an agent of the same account.
- **Without an id of the system,** as in many containers and on macOS, the agent makes one and keeps it as
  `ComputerId` in `config.json`. Do not copy that file to another computer. A container that does not keep
  it is a new computer at every start. If the file cannot be written, the agent sends no id, says so
  in the log, and gets no jobs for folders once the account has a known computer.
- **If the system has an id that cannot be read for once,** the agent sends none, says so in the log and tries
  again before each request for a job. Until then the folders of a chosen computer wait.

## DI Registration Chain (Program.cs)

```
ConfigHelper<RCloneServiceOptions>     <- loads config.json + user secrets
   | (merged into builder.Configuration)
   v
Configure<RCloneServiceOptions>        <- binds "RCloneService" section to options
AddIdentityApiClient                   <- HTTP client for token endpoint
AddBackgroundHannibalServiceClient     <- HTTP client with AutoAuthHandler (auto JWT refresh)
AddRCloneService                       <- OAuth2ClientFactory + storage providers + RCloneService hosted service
```

### AddRCloneService (worker/WorkerRClone/DependencyInjection.cs)

- Binds `RCloneServiceOptions` from the `"RCloneService"` configuration section
- Registers `OAuth2ClientFactory` as singleton, without credentials of its own
- Registers storage providers via `AddStorageProviders()`
- Registers `RCloneService` as a hosted service

### AddBackgroundHannibalServiceClient (BackerAgent/DependencyInjection.cs)

- Binds `HannibalServiceClientOptions` from the `"HannibalServiceClient"` section
- Creates an `HttpClient` with `AutoAuthHandler` that:
  1. Attaches JWT token to requests
  2. Intercepts 401 Unauthorized responses
  3. Auto-refreshes token using `BackerUsername`/`BackerPassword` from `RCloneServiceOptions`
  4. Retries the original request with the new token

## RCloneConfigManager — rclone INI Configuration

Separate from the .NET configuration system, `RCloneConfigManager` (`worker/WorkerRClone/Services/RCloneConfigManager.cs`) manages the **rclone config file** (INI format with `[remoteName]` sections):

- Writes the rclone INI format (`SaveToFile()`). The file is never read back: it is rebuilt from the
  storages of the agent's account at every start, so nothing of an earlier account stays in it
- Tracks remotes as `Dictionary<remoteName, Dictionary<key, value>>`
- `AddOrUpdateRemote()` returns `bool` indicating whether anything actually changed — powers the "smart restart" decision during storage reauthentication
- Thread-safe via lock
- Atomic file writes, readable for the owner only (`Tools.PrivateFile`)

The name of a remote is the name of its storage (`UriSchema`). The agent addresses an endpoint as
`{name}:/{path}`, or as `{name}:{base path}/{path}` in a local storage with a base path (`Host`), for
example `mypc:D:/Data/Documents` (`LocalStorage.RCloneUri`). There is no slash in front of the drive
letter, because rclone would take `D:` for a folder. A job fails if the base path is not one of the
agent's system, such as `D:/Data` on Linux, or if the endpoint's path leaves it. Such a job is not
queued again; the rule makes its next one after its minimum retry time. With agents on both systems,
use `Networks` to keep them apart, which works only if they are in different networks.

Agents from before BAK-97 ignore the base path and start at the root, where a Sync could delete files
in the wrong folder. An agent that knows it therefore asks for jobs with the capabilities
`rclone,local-base-path`. Without that word the server hands out no job with a base path: the job
stays `Ready`, and the server's log names the agent to update.

## Drives that are not mounted

The folder of a drive that is not mounted is usually still there, and empty. rclone would then delete the
whole backup (Sync), or write it to the system disk (as destination), and call both a success. So before
the agent starts a transfer, it looks at the folders. It does not start the job

- if the source of a **Sync** has no file, whatever the storage. Folders without files or that cannot be read,
  symbolic links and what Backer never transfers (`desktop.ini`, `.DS_Store` and the like) do not count, as rclone sees none of them
- if a local folder is in or below a mount point of `/etc/fstab` where nothing is mounted (Linux). For a
  source that also applies to mount points below it. `noauto` makes no difference. Lines of the type
  `iso9660` (CD) do not count, but those of the type `auto` for a CD or floppy drive do. An automount gets the
  chance to mount first
- if the base path of a local storage does not exist, for example `/media/me/USB` or `E:/`
- if a local folder does not answer within 30 seconds, for example on a network drive that is gone

The log says which folder and why (`Job … is not started`). The rule tries again after its minimum retry
time (15 minutes if it has none), so it goes on by itself once the drive is there. Until then, a Sync that
reads the destination of this job waits as after any other failure.

**You emptied the source on purpose?** Then empty the destination yourself.

**A drive below the source is usually not mounted?** Then its rule never runs, for example with the source
`/home/me` and a `noauto` line for `/home/me/stick`. Remove the line from `/etc/fstab` if nobody needs it,
or move its mount point out of the source, or make rules for the folders beside it.

**The agent cannot read `/etc/fstab`,** because the system keeps it for root? Then it logs a warning and goes on
without this check. The other ones still apply.

**Not recognised:** a destination on a drive that is mounted by hand and is not in `/etc/fstab`, if its folder
is there without the drive. Either add it to `/etc/fstab` with `noauto`, or use a folder that only exists on
the drive as the base path of the storage. The same goes for a drive that has a systemd mount unit only, and
on Windows for a drive that is mounted into a folder.

Nor is a drive whose mount point in `/etc/fstab` leads through a symbolic link on a network or FUSE drive, if the job
uses another name for the folder. The agent does not look into such drives if the job does not need them, as they may hang.

Git jobs need none of this: an unmounted folder is no repository, and git refuses it as source and destination.

## The rclone process

The agent always starts its own rclone and stops it again when it stops. rclone listens on a free
port of 127.0.0.1 with a login that is new at every start, which it gets through its environment. An
rclone that is already running is never used. Only tests set `RCloneService:RCloneUrl`, login
included (`http://user:password@127.0.0.1:1234`), to use a stub instead.

## Network Ports

Both listen on this computer only (127.0.0.1 and ::1). `BackerAgent/LocalRequestGuard.cs` refuses
other host names than `localhost`, `127.0.0.1` and `[::1]`, and requests with the `Origin` of another
site, so that a web page open on the same computer cannot control the agent. The OAuth2 return page
is exempt from the second check. There is no login: every program on this computer can use the port.

| Port | Purpose |
|------|---------|
| **5931** | BackerAgent HTTP API (config endpoints, job control, status, SignalR hub for YourBacker desktop client) |
| **53682** | OAuth2 redirect endpoint (rclone standard callback port) |

## Runtime Configuration Endpoints

| Endpoint | Method | Purpose |
|----------|--------|---------|
| `/config` | GET | Returns the server address, the user name, autostart and whether a password is stored (`AgentConfig`), never the password |
| `/config` | PUT | Saves those settings and the password (`AgentConfigUpdate`) via ConfigHelper. Without a password the stored one stays, but another user name needs one |
| `/storages` | PUT | Updates storage-specific options at runtime |
| `/status` | GET | Returns current state machine state and the names of the storages that wait for their computer |
| `/start` | POST | Start job processing |
| `/stop` | POST | Stop job processing. Running rclone transfers end, and their jobs wait at the server; git jobs go on |
| `/quit` | POST | Shut down the service |
| `/jobs/{jobId}/abort` | POST | Abort a specific running job |
| `/jobtransfers` | GET | Get current job transfer statistics |
| `/health` | GET | Health check |

`PUT /config` accepts nothing else: what the agent starts and where it writes its files is not for the desktop control app to decide. Everything else in `config.json` stays, also other sections, but not comments.

## Key Files

| File | Purpose |
|------|---------|
| `BackerAgent/Program.cs` | Application startup, DI wiring, endpoint definitions |
| `BackerAgent/appsettings.json` | Base configuration |
| `BackerAgent/config.json` | Runtime-writable configuration (credentials, API URL) |
| `worker/WorkerRClone/Configuration/RCloneServiceOptions.cs` | Central options model |
| `worker/WorkerRClone/DependencyInjection.cs` | `AddRCloneService` registration |
| `BackerAgent/DependencyInjection.cs` | `AddBackgroundHannibalServiceClient` registration |
| `BackerAgent/ComputerIdentifier.cs` | On which computer the agent runs |
| `BackerAgent/LocalRequestGuard.cs` | Refuses requests from other sites |
| `Tools/ConfigHelper.cs` | Runtime config load/save to `config.json` |
| `Tools/AutoAuthHandler.cs` | JWT auto-refresh HTTP handler |
| `Tools/ConstantTokenProvider.cs` | In-memory JWT token holder |
| `Tools/NetworkIdentifierHostedService.cs` | Network change monitoring |
| `worker/WorkerRClone/Services/RCloneConfigManager.cs` | Writes the rclone INI config |
| `application/Hannibal/OAuth2ClientFactory.cs` | OAuth2 client creation per provider |
