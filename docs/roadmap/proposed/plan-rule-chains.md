# Rules that build on each other

Status: **proposed, waiting for the owner's approval.** Ticket: BAK-100. Written against
`origin/main` at `a897da5`; BAK-98 ("Run now") and BAK-99 (silent agents) are assumed to be merged.

## Goal

Rule 1 writes to `B:/data/photos`, rule 2 copies `B:/data` to D, rule 3 copies D onwards. When rule 1
brings new data, rules 2 and 3 follow soon and in this order, instead of each waiting for its own
maximum age. Rules that have nothing new to copy do not run more often than today.

## What happens today

Found by an independent review; points marked (run) were also tried with the real scheduler.

- **There is a lock.** A rule gets no new job while a rule that writes to its source has an unfinished
  one, and no agent gets a job whose endpoints are in use. Subtrees count in both directions.
- **There is no invalidation (run).** When rule 1 ends, `RuleScheduler` wakes rule 2,
  `ScheduleCalculator` finds it younger than `MaxDestinationAge`, and it goes back to its old time.
- **The lock has gaps:**
  - `/data` and `data` count as different folders (run); so do the whole storage (`""`) and `data`.
  - A changed endpoint does not rebuild the dependencies. `EndpointUpdatedEvent` is never sent.
  - Rules that are due together start in no particular order.
  - A failed job goes back to waiting, but its rule no longer counts as active.
  - A job waiting for a computer that is switched off blocks its dependants without limit. The
    protection meant for this never takes effect, and a test pins that.
- **A Sync runs after its upstream rule failed** and deletes at the destination what the incomplete
  source does not have.
- **Two settings do nothing:** `MaxTimeAfterSourceModification` and `DailyTriggerTime` are stored, and
  the scheduler never reads them. Poe offers "Daily Trigger Time".

## Design

- **One fact per rule:** `RuleState.SourceChangedAt`, the last time another rule changed its source. A
  rule is due when its maximum age has passed, or when its source changed after its last job started
  and the waiting time (D2) is over.
- **The agent says whether a job changed anything** (`JobStatus.Changed`, optional): rclone from its
  transfers, deletes and renames, git from its updated refs. An agent that does not say counts as "no",
  which is today's behaviour.
- **Only the direct dependants are marked.** Chains follow by themselves: rule 2 changes D and thereby
  marks rule 3. Cycles, such as a copy in both directions, end by themselves: a run that changes
  nothing marks nobody.
- "Run now" stays as it is.

## Decisions for the owner

| | Question | Recommendation |
|---|---|---|
| D1 | What starts the next rule? | Only a successful job that changed something. A job with errors counts too if it changed something, because part of the data is new |
| D2 | How long to wait after a change? | `MaxTimeAfterSourceModification`, at least 5 minutes. Several changes in a row then cause one run |
| D3 | Sync after a failed upstream job? | Hold it back until the upstream rule has succeeded again, and show that in Poe. Copy may run |
| D4 | "Daily Trigger Time"? | Remove it from Poe and from the model. Offering a setting without effect is misleading; a real time window would be its own ticket |
| D5 | How long may a waiting job block others? | One day. Its dependants then run with what is there |

## Steps

Each step is one ticket and one PR.

### Step 1: a lock without gaps (server only, no migration)
- [ ] 1.1 `/data`, `data`, `data/` and `\data` are the same folder, and the whole storage contains every
      folder on it. The comparison is ordinal.
- [ ] 1.2 Changing an endpoint's path or storage rebuilds the dependencies.
- [ ] 1.3 Of several due rules the writer starts first. Cycles do not block.
- [ ] 1.4 A failed job that waits for its next attempt still counts as active.
- [ ] 1.5 A waiting job blocks its dependants for the time in D5 at most. The protection that never
      worked is removed, with the test that pins it.

### Step 2: the agent says whether something changed (server and agent)
- [ ] 2.1 rclone: right for copy and sync, for new, changed, deleted and renamed files, and for a run
      without changes. Checked with the real rclone, two jobs at the same time included.
- [ ] 2.2 git: right for new, moved and deleted refs, and for a run without changes.
- [ ] 2.3 Old agent with new server, and new agent with old server, both work.

### Step 3: the chain (server, one migration)
- [ ] 3.1 The example under "Goal" works from end to end, with a new file reaching the third
      destination in one pass and in the right order.
- [ ] 3.2 A run without changes starts nothing. A copy in both directions comes to rest.
- [ ] 3.3 A change is not forgotten when the server restarts, when the next job fails, or when it
      arrives while the dependent rule is waiting.
- [ ] 3.4 D3 holds: a Sync does not delete after a failed upstream job.
- [ ] 3.5 Poe shows why a rule is due or held back. Settings without effect are gone (D4).

## Not included

- **Changes made by a person.** Noticing them needs a listing or a notification from every provider.
  `MaxDestinationAge` remains the way to find them; a run without changes is cheap.
- Two storages that point to the same place.
- Upper and lower case: whether it matters depends on the provider.

## Risk

Backups will run more often where rules build on each other. D2 limits this, and Step 3 is only useful
once the agents report changes. Going back means deploying the previous version; the new column is
nullable and ignored by older code.
