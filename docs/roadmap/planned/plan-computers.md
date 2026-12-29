# Local folders belong to a computer

Status: **approved by the owner on 2026-12-29, with D1 to D4 as recommended.** Tickets: BAK-127, step 1
BAK-131, step 2 BAK-132. Written against `origin/main` at `8176781`.

## Goal

One account can have agents on several computers. A job that reads or writes a folder of a computer is
done by the agent of that computer, and by no other.

## What happens today

- `AcquireNextJobAsync` gives a job to the first agent that asks and has the engine, the capability for
  base paths and the right `Networks`. Nothing says to which computer a storage of the type "local"
  belongs. `Networks` is the address of the router, the same for all computers at home.
- **A path that exists on both computers is used on the wrong one.** A Sync then replaces the backup of
  one computer with the files of the other and deletes the rest. A Copy mixes them.
- A base path of the other system (`D:/…` on Linux) is refused by the agent, so the job fails. Files are at
  risk with two computers of the same system, and with storages without a base path.
- **A git storage can be a folder too** (`Host` is a path instead of an address). It has the same problem.
- The server cannot tell agents apart: `Owner` is a new random id at every start.

Nobody has to do anything wrong for this. A second agent in the same network is enough.

## Design

**Agents still pull jobs, and the server assigns none** (convention `agents-pull-jobs`). There is one
more condition for getting a job, next to engine and network.

- **An agent says on which computer it runs:** `AcquireParams` gets `ComputerId` and `ComputerName`.
  The id comes from the operating system (Linux `/etc/machine-id`, Windows `MachineGuid`), hashed
  together with a text of Backer, as neither should be sent to others as it is. Where there is none
  (also if the file is empty or says `uninitialized`), the agent makes a random one and keeps it in its settings. The name is only for people.
- **The server remembers the computers of an account** in a new table: account, id, name, last seen. An
  agent gets there by asking for a job. "Last seen" is written once an hour at most.
- **A storage in a folder has a computer:** new, nullable column `Storage.ComputerId`. In a folder are the
  type "local", and git if its `Host` is not an http(s) address. All other storages have no computer and
  work as today; a storage that becomes one of them loses it. The database allows only computers of the
  same account.
- **Who gets a job** with such a storage as source or destination. Both sides must allow it:

  | | Storage has a computer | Storage has none |
  |---|---|---|
  | Agent with the same id | yes | no (D1) |
  | Agent with another id | no | no (D1) |
  | Old agent, sends no id | no | only while the account has no known computer |

  So nothing changes for an account until its first new agent asks for a job. From then on, no agent
  works on a folder of which nobody has said where it is. **This cannot be undone:** one request of a new
  agent is enough, and an agent that goes back to 1.4.0 gets no more jobs for folders.
- **Poe:** a storage in a folder has a field "Computer", a list of the known ones with the time they were
  last seen. With exactly one known computer, a new storage has it preselected. Without any (only old
  agents), the field says that an agent has to be updated first.
- **Poe says why nothing happens:** once the account has a known computer, a storage without one shows
  "Please choose the computer. If it is not in the list, update its agent first", and its rules say that
  they wait for that. A rule between folders of two
  different computers says that no agent can run it. A cloud in between, with two rules, does that.
- **The computer says it too,** because whoever updates an agent is not on the website: the agent writes
  into its log which storages still need a computer, and YourBacker shows it.
- **Choosing or changing the computer** is like moving the folder. It takes the lock of the folders in use
  and is refused while a job uses the storage. A silent agent that comes back later must not continue its
  job (`ReportJobAsync`): the change takes the failed jobs of that storage away from their agents.
- **A computer can be changed but not removed,** like the base path. A request without the field leaves it
  as it is, because an old agent writes back whole storages and does not know the field.
- **Export and import** contain the id. An existing storage keeps its computer if the file has none or one
  that the account does not know. A new storage then has none; so have all of them after "replace all"
  with an older file, and they wait for the choice.

## Decisions of the owner (2026-12-29)

| | Question | Decision |
|---|---|---|
| D1 | What about existing local storages? | **They wait until somebody chooses the computer on the website, once per storage.** Their backups pause from the moment the first new agent of the account is there, also those of a second computer that still has an old agent: that one has to be updated before it can be chosen. Poe, YourBacker and the log say so. It cannot be undone: also an agent that somebody only tries out starts it, and with 1.4.0 again an agent gets no jobs for folders. The alternative is that an updated agent takes all storages without a computer. Nothing pauses, but with two computers the first one updated takes those of the other as well, and nobody notices |
| D2 | How is a computer recognised? | **By the id of its operating system.** After Windows or Linux was installed again, it is a new computer and has to be chosen again. By name it would go on at once, and a Sync from the folders that are still empty would delete the backup. An id that Backer makes itself and keeps in its settings works everywhere, but goes along when somebody copies the settings to a second computer; so it is only the fallback |
| D3 | What happens to a Sync when a storage gets another computer? | **Poe asks for confirmation and names the Sync rules that delete at their destination what the new computer does not have.** The alternative is to hold them back until "Run now". **Extended by the owner on 2026-12-29 (BAK-137):** it also asks when an existing storage gets its first computer, because a wrong choice there has the same effect |
| D4 | Do we release 1.4.0 for Linux before this? | **No, 1.5.0 with this plan is the first one.** 1.4.0 sends no id, so beside another Linux agent it has the problem described above, and beside one on Windows its jobs fail or, without a base path, use the wrong folders. Until then: one agent per account |

## Steps

Each step is one ticket and one PR. After step 1 alone, everything works as before.

### Step 1: the server and Poe (one migration, BAK-131)
- [x] 1.1 Every cell of the table above, for source and destination, for local storages and git folders.
      Also for `D:/…` as git folder, which a server on Linux does not recognise as a path.
      *`ComputerTests`: the whole table, with four kinds of folders as source and as destination.
      The server on Linux refused to save `D:/…`, so its computer could not have been chosen; it accepts it now.*
- [x] 1.2 Jobs between clouds, SMB, Nextcloud and git addresses go to the same agents as before. A storage
      that is no longer in a folder has no computer any more; while a job uses it, that change is refused too.
      *`ComputerTests`, for `onedrive`, `smb`, `nextcloud` and a git address, and for the change in both directions.*
- [x] 1.3 The computers of an account are remembered, a new name replaces the old one, and "last seen" is
      not written with every request. An agent that asks twice at the same moment is there once.
      *`ComputerTests`, with six requests at once.*
- [x] 1.4 No account sees or can choose the computer of another one (`UserIsolationTests`). Deleting an
      account deletes its computers.
      *`UserIsolationTests` (reading, choosing, two users on the same computer), `AccountAccessTests`; the
      database refuses it too (`ComputerTests`).*
- [x] 1.5 The computer of a storage cannot be changed while a job uses it, also not by an import. An agent
      that was silent and returns after the change has to stop.
      *`ComputerTests`, also with an agent that takes the job at the same moment (30 rounds). "Replace all" deletes the
      storages with their rules and jobs, as before, also while a job runs.*
- [x] 1.6 A storage written back by an old agent keeps its computer. Export and import as described, with a
      file without the field, with an unknown computer, and with "replace all".
      *`ComputerTests`, seven combinations.*
- [x] 1.7 An empty database and one with existing storages both migrate. Existing storages have no computer.
      *`StartupMigratorTests`.*
- [x] 1.8 Checked in a browser: choose, change with confirmation, no computer known yet, a rule that waits
      for the choice, a rule between two computers, "Run now" on both of them.
      *Chromium against a local server with example data, all of these, and a change while a job runs. "Run now"
      is refused with the reason. The confirmation also names the Sync rules that write to the storage, as
      they delete on the new computer.*
- [x] 1.9 `CLAUDE.md` describes the rule.
      *Under "Key Domain Concepts".*

### Step 2: the agent (version 1.5.0, BAK-132)
- [x] 2.1 The rclone and the git worker send id and name. The id stays the same after a restart, an update
      and a new installation of Backer. The id of the operating system is neither sent nor logged as it is.
      *`ComputerTests` of the agent: both workers, and neither request nor log has the system's id. In containers the
      id was the same after a restart. An update or a new installation does not touch where it comes from.*
- [x] 2.2 Without a readable id the agent uses its own, and the same one after a restart, as long as its
      settings stay.
      *`ComputerTests`, and in a container without `/etc/machine-id` content and with `uninitialized`. An id that
      cannot be saved is not used: it would be a new computer at every start. Neither does the agent make one if the
      system has an id that cannot be read for once: that would be a second computer, which nobody can remove.*
- [x] 2.3 Two agents with different ids and the same folder path, against one server: each does only its
      own jobs. Automated in `Backer.E2ETests` with the rclone stub and an id set for tests only; once by
      hand with the real rclone, a Sync included, in two containers and with a test account, never a live one. The output goes
      into the PR.
      *`TwoComputersTests` with Copy, Sync and git; two containers with the real rclone 1.76.1 and a Samba server.*
- [x] 2.4 A new agent works with an old server.
      *`ComputerTests`, and a container against the server at `8176781`.*
- [ ] 2.5 Checked on Windows, as service: the id can be read. *(Needs the owner's computer)*
- [x] 2.6 The log and YourBacker name the storages that need a computer, and stop when it is chosen.
      *`ComputerTests`: the log once per change, `/status` and the event for YourBacker without a restart. The
      configuration window was looked at with example data, the menu was not.*
- [x] 2.7 An agent with `RCloneService:SkipJobAcquisition` does not make its computer known, so it can still
      be tried out beside live ones.
      *`ComputerTests`: such an agent asks for no job, and only that makes a computer known.*
- [x] 2.8 The warning in `docs/BACKERAGENT_CONFIGURATION.md` is replaced by how to choose the computer. The
      text of the release says that local backups pause until then.
      *"Which computer a folder is on" there. The text of the release is drafted; it goes out with 1.5.0.*

**Order when it goes live:** server first, then the agents, best all of them on the same day. BAK-130 (see
below) should be in the agent before 1.5.0 is released for Linux.

## Not covered

- **A drive that is not mounted** (the owner's question when approving). It is the right computer, but its
  folder is empty: a Sync from there deletes the backup, and a backup to there lands on the system disk.
  Both count as a success. That is so today and has nothing to do with which computer it is, so it has its
  own ticket, BAK-130.
- **A copied system** (disk image, virtual machine, container) has the same id as the original, unless the
  tool that copies it makes a new one. Both then count as one computer.
  A container that keeps neither that id nor its settings is a new computer at every start.
- **A network drive that several computers have in the same place,** set up as "local": only the chosen
  computer uses it from then on. As an SMB storage, all of them can.
- **Moving an endpoint to a storage of another computer, or changing the base path,** has the same effect on
  a Sync as changing the computer, without the confirmation of D3. That is so today, see BAK-129.
- Two local storages of one computer whose base paths overlap are still different folders for the server.
- Removing a computer from the list. Old ones stay in it, with the time they were last seen.
