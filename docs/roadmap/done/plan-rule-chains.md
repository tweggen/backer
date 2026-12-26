# Rules that build on each other

Status: **approved on 2026-12-26, implemented.** Ticket: BAK-100. Written against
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
  source does not have. An ordinary failure is not even remembered: the job just goes back to waiting.
- **Two settings do nothing:** `MaxTimeAfterSourceModification` and `DailyTriggerTime` are stored, and
  the scheduler never reads them. Poe offers "Daily Trigger Time".

## Design

Two new, nullable columns on `Rule`. They are not on `RuleState`, because "Run now" deletes that.

- **`SourceChangedAt`:** the last time another rule changed this rule's source. The rule is due when its
  maximum age has passed, or when this time is later than the creation of its last job and the waiting
  time (D2) is over. After a failure `MinRetryTime` still applies.
- **`IncompleteSince`:** set when a job of the rule fails, goes silent or is aborted; cleared by the next
  job that ends with success or with errors. As long as it is set, a Sync that reads what this rule writes is held back (D3).
- **The agent says whether a job changed anything** (`JobStatus.Changed`, optional): rclone from the
  statistics of that job, git by comparing the refs before and after. An agent that does not say counts
  as "no", which is today's behaviour; one that cannot read its statistics says "yes".
- **The job that clears `IncompleteSince` counts as a change.** The interrupted run may have copied
  everything, and the repetition would then find nothing new.
- **Only the direct dependants are marked,** in the same transaction as the end of the job. Chains follow
  by themselves: rule 2 changes D and thereby marks rule 3.
- **No marks and no holding back between rules of the same cycle.** They keep their maximum age, as
  today. Otherwise `A:/` to `B:/a` together with `B:/` to `A:/b` would nest one level deeper every few
  minutes until the disk is full, and two failed Syncs could hold each other forever.

## Decided by the owner on 2026-12-26

As recommended, except for D4. On D5 the owner added that there should be a button to try again. That
is "Run now" on the rule that waits, see D3 and gate 1.6.

| | Question | Decision |
|---|---|---|
| D1 | What starts the next rule? | Only a successful job that changed something. A job with errors counts too if it changed something, because part of the data is new |
| D2 | How long to wait after a change? | 5 minutes for all rules. Several changes in a row then cause one run. Poe has no field for `MaxTimeAfterSourceModification`, and nobody has asked for one |
| D3 | Sync after a failed upstream job? | Hold it back until the upstream rule has succeeded again, also longer than D5, and show that in Poe. "Run now" on the Sync overrides this and an upstream job that is waiting, but not one that is running. Copy may run. A job with errors does not hold it back, or one unreadable file would do so forever |
| D4 | "Daily Trigger Time"? | It stays in Poe and in the database. The owner's idea is "do not start before this time of day"; what exactly that means is worked out later, not in this plan. Until then it has no effect. (Recommended was to remove it) |
| D5 | How long may a waiting job block others? | One day from its creation; retries do not start the day again. Its dependants then run with what is there, except for a Sync held back by D3. A job that is running blocks as long as it runs |

## Steps

Each step is one ticket and one PR.

### Step 1: a lock without gaps (server only, no migration)
- [x] 1.1 `/data`, `data`, `data/` and `\data` are the same folder, and the whole storage contains every
      folder on it. The comparison is ordinal. *(`PathOverlapTests`, `ConcurrencySafetyTests.AC2a`)*
- [x] 1.2 Changing an endpoint's path or storage rebuilds the dependencies. *(They are rebuilt whenever
      a rule is due, so that an import counts too; `EndpointUpdatedEvent` is removed.
      `ChangedEndpoint_ChangesWhoWaitsForWhom`)*
- [x] 1.3 Of several due rules the writer starts first. Cycles do not block. *(Also across several rules
      in a row: a rule that still waits for its own writer holds up those that read from it, for one day
      at most. `RulesDueTogether_StartWriterFirst`, `RuleWhoseWriterWaits_IsHeldBackForOneDay`,
      `RulesInACycle_DoNotWaitForEachOther`)*
- [x] 1.4 Which rules are active is read from the database. That includes a failed job that waits for its
      next attempt, and a job that its agent took up again after silence (BAK-99). *(`UpstreamJobThatBecomesActiveAgain_BlocksItsDependant`)*
- [x] 1.5 A waiting job blocks its dependants for the time in D5 at most, also if it fails and is
      repeated again and again. The protection that never
      worked is removed, with the test that pins it. *(BAK-81;
      `WaitingUpstreamJob_BlocksItsDependant_ForOneDay_AlsoAfterAFailedAttempt`. A failed job goes to the
      end of the queue: `A_rule_gets_its_turn_although_the_one_before_it_fails_again_and_again`)*
- [x] 1.6 "Run now" does not wait for an upstream job that only waits, but for one that is running.
      *(The job is created at once, and agents get it when nobody writes any more.
      `RunNow_CreatesTheJobAtOnce`, `A_rule_that_reads_what_another_one_is_writing_runs_after_it`,
      `Two_rules_started_in_a_row_are_carried_out_in_this_order`)*
- [x] 1.7 Nobody reads what is being written, also when several agents ask at the same moment. *(Added in
      the review. For the same reason an endpoint in use cannot be moved, also not by an import, only the
      owner of a job can report it, and an agent that was silent for too long has to stop if its folders
      are in use by then.
      `Agents_that_ask_at_the_same_time_do_not_get_the_writer_and_the_reader`,
      `An_endpoint_cannot_move_while_a_job_uses_it`, `FoldersInUseTests`)*

**Two locks:** the scheduler holds back a job for the sake of the order, for one day at most. After that
the job exists, also while the upstream job is still running. D5 ("a job that is running blocks as long
as it runs") is then kept by the server when it hands out jobs (`AcquireNextJobAsync`) and when an agent
comes back to one (`ReportJobAsync`). The day starts again when the server restarts or somebody edits the
waiting rule. That only the owner reports a job takes effect when the agents are updated: until then, all
of them have the same name. Not covered:
- Deleting the rule, an endpoint or a storage of a running job, also by an import that replaces everything.
  The agent stops with its next report, seconds later.
- Changing the base path of a local storage while a job uses it.

### Step 2: the agent says whether something changed (server and agent)
- [x] 2.1 rclone: right for copy and sync, for new, changed, deleted and renamed files, and for a run
      without changes, also while a second job runs. The end state ("with errors" or not) comes from the
      same job statistics; today it comes from a counter shared by all jobs. No suite starts rclone, so
      this is proved by a script against the real rclone, with its output in the PR. *(Output in the
      PR; `RCloneJobResultTests` has the same cases. rclone counts neither new empty folders nor
      changed file times, so they do not count as a change here)*
- [x] 2.2 git: right for new, moved and deleted refs, and for a run without changes. *(Also for a push
      that the destination refuses. `GitMirrorEngineOfflineTests`, `GitMirrorEngineGuardTests`)*
- [x] 2.3 Old agent with new server, and new agent with old server, both work. *(Run with real agents)*

**What counts as failed:** an rclone job is done "with errors" if it copied, deleted or at least compared
files. Otherwise one unreadable file would keep the rule failing. If it achieved nothing, for example
because the source folder does not exist, it has failed, and the rule tries again after its
`MinRetryTime`. Before, such a job came back at once and without end. A job that was interrupted still
goes back to waiting, and so does one that could not be started and an ordinary failure of git.

A rule that failed holds up those that read from it like a waiting job does (D5): until it succeeds, for
one day from its first failure at most, and not within a cycle. *(Found in the review: without this, a Sync
deleted files when the job before it had been interrupted and its repetition did not find the source. After
the day it still can; only D3 in step 3 prevents that)* Of a rule that fails again and again, only the last
two failed jobs at most are in the list.

### Step 3: the chain (server, one migration)
- [x] 3.1 The example under "Goal" works from end to end, with a new file reaching the third
      destination in one pass and in the right order. *(Run with a real agent and rclone, output in the
      PR; `RuleChainTests.A_change_reaches_the_end_of_the_chain_in_the_right_order`)*
- [x] 3.2 A run without changes starts nothing, except after an incomplete run. Rules in a cycle run no
      more often than today, nested folders included. *(`Only_a_change_starts_the_next_rule`,
      `The_repetition_of_an_interrupted_job_counts_as_a_change`, `Rules_in_a_cycle_do_not_start_each_other`)*
- [x] 3.3 A change is not forgotten when the server restarts, when the next job fails, when it arrives
      while the dependent rule waits or runs, or when the upstream job is interrupted after copying and
      its repetition copies nothing. *(`A_change_survives_a_restart_of_the_server`,
      `A_change_is_still_known_after_a_failed_job`, `A_job_that_waits_covers_the_change`,
      `A_change_during_a_job_causes_another_one`)*
- [x] 3.4 D3 holds: a Sync does not delete after a failed upstream job, "Run now" on the upstream rule
      included. It is released by the upstream rule's success, by deleting that rule, by moving one of the
      two to another folder, by "Run now" on the Sync, and by an upstream job that ends with errors. Tested
      with both kinds of failure: a job that goes back to waiting, and one that has failed for good. *(`A_sync_is_held_back_until_the_rule_before_it_succeeds`,
      `A_sync_is_released`, `SilentJob_HoldsBackASync_ForLongerThanADay`)*
- [x] 3.5 Poe shows why a rule is due or held back. *(On the rule's card, from `GET rule-states`.
      `The_state_of_a_rule_says_what_it_waits_for`)*

**Added while implementing:**
- A Sync job that already waits when the rule before it fails is withdrawn, or its computer would carry it
  out once it is switched on. One that somebody asks for afterwards stays
  (`A_sync_that_waits_already_is_withdrawn`). The scheduler therefore creates jobs under the lock with
  which jobs end (`No_sync_slips_through_while_the_rule_before_it_fails`).
- No agent gets a Sync job whose source is incomplete, nor can it return to one after a silence. That is
  decided by the folders of the job, because its rule, the rule before it or an endpoint may have been
  changed since (`No_agent_gets_a_sync_with_an_incomplete_source`). It includes a folder to which an
  interrupted job still has to write, although its rule has another destination by now. The exception is
  a job that somebody asked for when the source was already incomplete (`Job.IncompleteSourceAcceptedAt`),
  as long as it has not been completed and become incomplete again since. "Run now" also gives that
  consent to a job that waits already
  (`Run_now_releases_a_waiting_sync_that_nobody_gets`, `Consent_ends_when_the_source_is_complete_again`).
- A job without an effect (`Nop`) neither changes nor completes anything, and a rule without one makes no
  cycle (`A_rule_that_does_nothing_makes_no_cycle`). "Suspend all rules" only concerns jobs that no agent
  has yet: the others go on with what they were told.
- The migration takes over the failures from before it: rules whose last job has failed are incomplete.
- A reader whose job has not started yet is not marked. That job will see the change.
- If changes keep coming less than 5 minutes apart, the 5 minutes start again each time. The rule then runs
  when its maximum age has passed, as before.

## Not included

- **Changes made by a person.** Noticing them needs a listing or a notification from every provider.
  `MaxDestinationAge` remains the way to find them; a run without changes is cheap.
- Two storages that point to the same place.
- Upper and lower case: whether it matters depends on the provider.

## Risk

Backups will run more often where rules build on each other. D2 limits this, and Step 3 is only useful
once the agents report changes. Going back means deploying the previous version; the new columns are
nullable and ignored by older code.
