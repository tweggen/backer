# Local folders belong to a computer

Status: **proposed, waits for the owner's decisions D1 to D4.** Ticket: BAK-127. Written against
`origin/main` at `8176781`.

## Goal

One account can have agents on several computers. A job that reads or writes a folder of a computer is
done by the agent of that computer, and by no other.

## What happens today

- `AcquireNextJobAsync` gives a job to the first agent that asks and has the engine, the capability for
  base paths and the right `Networks`. Nothing says to which computer a storage of the type "local"
  belongs. `Networks` is the address of the router, the same for all computers at home.
- **A path that exists on both computers is used on the wrong one.** A Sync then replaces the backup of
  one computer with the files of the other and deletes the rest. A Copy mixes them.
- A base path of the other system (`D:/…` on Linux) is refused by the agent, so the job fails.
- **A git storage can be a folder too** (`Host` is a path instead of an address). It has the same problem.
- The server cannot tell agents apart: `Owner` is a new random id at every start.

Nobody has to do anything wrong for this. A second agent in the same network is enough.

## Design

**Agents still pull jobs, and the server assigns none** (convention `agents-pull-jobs`). There is one
more condition for getting a job, next to engine and network.

- **An agent says on which computer it runs:** `AcquireParams` gets `ComputerId` and `ComputerName`.
  The id comes from the operating system (Linux `/etc/machine-id`, Windows `MachineGuid`), hashed
  together with a text of Backer, as neither should be sent to others as it is. The name is only for people.
- **The server remembers the computers of an account** in a new table: account, id, name, last seen. An
  agent gets there by asking for a job. "Last seen" is written once an hour at most, as agents ask every
  few seconds.
- **A storage in a folder has a computer:** new, nullable column `Storage.ComputerId`, for the type
  "local" and for git with a path. All other storages have none and work as today. The database allows
  only computers of the same account.
- **Who gets a job** with such a storage as source or destination:

  | | Storage has a computer | Storage has none |
  |---|---|---|
  | Agent with the same id | yes | no (D1) |
  | Agent with another id | no | no (D1) |
  | Old agent, sends no id | no | yes, as today |
  | Agent that cannot read its id, sends an empty one | no | no |

  Both sides of the job must allow it. A new agent on a second computer therefore never touches the
  folders of the first one, also while the first one still has an old agent.
- **Poe:** a storage in a folder has a field "Computer", a list of the known ones with the time they were
  last seen. With exactly one known computer, a new storage has it preselected. Without any (only old
  agents), the field says that an agent has to be updated first.
- **Poe says why nothing happens:** once the account has a known computer, a storage without one shows
  "Please choose the computer", and its rules say that they wait for that. A rule between folders of two
  different computers says that no agent can run it. A cloud in between, with two rules, does that.
- **Changing the computer** is like moving the folder. It takes `_lockFoldersInUseAsync` and is refused
  while a job uses the storage. A silent agent that comes back later must not continue its job
  (`ReportJobAsync`): the change takes the failed jobs of that storage away from their agents.
- **A computer can be changed but not removed,** like the base path. A request without the field leaves it
  as it is, because an old agent writes back whole storages and does not know the field.
- **Export and import** contain the id. If the account does not know that computer, the storage has none
  after the import. If the file does not have the field, an existing storage keeps its computer.

## For the owner to decide

| | Question | Recommendation |
|---|---|---|
| D1 | What about existing local storages when their agent is updated? | **They wait until somebody chooses the computer on the website, once per storage.** Until then their backups pause, which Poe shows. The alternative is that an updated agent takes all storages without a computer. Nothing pauses, but with two computers the first one updated takes those of the other as well, and nobody notices |
| D2 | How is a computer recognised? | **By the id of its operating system.** After Windows or Linux was installed again, it is a new computer and has to be chosen again. By name it would go on at once, and a Sync from the folders that are still empty would delete the backup |
| D3 | What happens to a Sync when a storage gets another computer? | **Poe asks for confirmation and names the Sync rules that delete at their destination what the new computer does not have.** The alternative is to hold them back until "Run now" |
| D4 | Do we release 1.4.0 for Linux before this? | **No, 1.5.0 with this plan is the first one.** 1.4.0 sends no id, so beside another agent it has the problem described above. Until then: one agent per account |

## Steps

Each step is one ticket and one PR. After step 1 alone, everything works as before.

### Step 1: the server and Poe (one migration)
- [ ] 1.1 Every cell of the table above, for source and destination, for local storages and git folders.
- [ ] 1.2 Jobs between clouds, SMB and Nextcloud go to the same agents as before.
- [ ] 1.3 The computers of an account are remembered, a new name replaces the old one, and "last seen" is
      not written with every request. An agent that asks twice at the same moment is there once.
- [ ] 1.4 No account sees or can choose the computer of another one (`UserIsolationTests`). Deleting an
      account deletes its computers.
- [ ] 1.5 The computer of a storage cannot be changed while a job uses it, also not by an import. An agent
      that was silent and returns after the change has to stop.
- [ ] 1.6 A storage written back by an old agent keeps its computer. Export and import as described.
- [ ] 1.7 An empty database and one with existing storages both migrate. Existing storages have no computer.
- [ ] 1.8 Checked in a browser: choose, change with confirmation, no computer known yet, a rule that waits
      for the choice, a rule between two computers.

### Step 2: the agent (version 1.5.0)
- [ ] 2.1 The rclone and the git worker send id and name. The id stays the same after a restart, an update
      and a new installation of Backer. The id of the operating system is neither sent nor logged as it is.
- [ ] 2.2 Without a readable id the agent sends an empty one, says so in its log, and still does the jobs
      between clouds.
- [ ] 2.3 Two agents with different ids and the same folder path, against one server: each does only its
      own jobs, with a real rclone, a Sync included.
- [ ] 2.4 A new agent works with an old server.
- [ ] 2.5 Checked on Windows, as service: the id can be read. *(Needs the owner's computer)*
- [ ] 2.6 The warning in `docs/BACKERAGENT_CONFIGURATION.md` is replaced by how to choose the computer, and
      `CLAUDE.md` describes the rule.

**Order when it goes live:** server first, then the agents, best all of them on the same day.

## Not covered

- **Two old computers in one account, and only one is updated:** until its storages have a computer, the
  other old agent still gets their jobs, as it can today.
- **A copied system** (disk image, virtual machine) has the same id as the original, unless the tool that
  copies it makes a new one. Both then count as one computer.
- An agent on macOS: there is no installer for it. It sends an empty id until somebody needs more.
- Two local storages of one computer whose base paths overlap are still different folders for the server.
- Removing a computer from the list. Old ones stay in it, with the time they were last seen.
