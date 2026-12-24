<!-- Copied verbatim from tweggen/cyber. Do not edit this copy.

     Source:   tweggen/cyber@b4dc0903448c6c71a180aeb0648e3e3ab6424d1d (2026-12-24)
     Last changed there in 56dcf881 (2026-12-23)
     Everything below this comment is byte for byte the file in that commit:
       tail -n +15 NASSAU-PROCESS.md | sha256sum
       410d10fc4c6964d12463b462fbd9c279b1e675550e54051590f8867157d3b8e9  -

     The studio owner owns this process. Change it in tweggen/cyber by PR and re-copy
     here; an edit made only here drifts in silence and the next copy overwrites it.
     Rules specific to this repository go in CLAUDE.md, which may tighten a rule below
     but never loosens one. Where the text cites CYB ticket numbers or the CYB
     workflow, that is where the rule came from, not a claim about this repository.
-->
# Nassau Process

Applies to every Nassau repository. Owned by the studio owner.

How agents (and the humans directing them) do work in a Nassau repository. It covers **process
only**. *What* a repository is, and how to build and test it, lives in that repository's
`CLAUDE.md`. *Why* things are the way they are lives in thinktank. A repository's `CLAUDE.md`
references this file and may tighten a rule here, but never loosens one.

## 1. Where a rule lives

| Kind of rule | Home | Why there |
|---|---|---|
| Studio-wide conduct (this file) | `NASSAU-PROCESS.md`, checked in | Every session in every repository needs it, every time |
| What the repository is, its build/test entry points, rules bound to its code | the repository's `CLAUDE.md` | Needed by anyone working in that repository |
| Conventions, decisions, gotchas scoped to a component | thinktank (`cru_log`, imported docs), delivered by the briefing for the path in hand | Needed only when working *there*; versioned, dated, retractable |
| What one person prefers, what one machine needs | the agent's built-in memory | Nobody else needs it |
| A rule that must not be skipped | a tool, a test or CI | A check that runs beats a sentence that is read |

When a rule could go in two places, put it in the narrower one. When an instruction given in
conversation turns out to be standing, record it in its home at once. A rule kept only in a
conversation is lost at the next context compaction.

## 2. Roles

- **Owner.** Decides scope, answers open questions, approves plans, merges PRs and redeploys.
  Nothing else in this file makes those calls for the owner.
- **Coordinator.** The session the owner talks to. It claims tickets, writes or commissions plans,
  spawns implementers and reviewers, relays their results, files follow-ups, and keeps tracker
  and thinktank current. It judges reviewer findings and implementer deviations, and records each
  judgement and its reason.
- **Implementer.** A subagent (currently Opus) that works in one worktree on one ticket (or one group of tickets, see §3). It
  commits, but never pushes and never opens a PR. Its report lists what was built, test counts,
  deviations from the plan with reasons, what it could not verify, and non-obvious findings.
- **Reviewer.** A different subagent (currently Fable). It is read-only. It returns **GREEN**, or
  numbered required changes, each with a file and line, a reason and a fix, plus optional nits
  kept apart. It proves tests have teeth by sabotaging the code on a scratch copy outside the
  worktree. Review repeats until GREEN.

## 3. Ticket lifecycle

1. **The tracker is the source of truth for work.** Every change has a ticket. The owner has
   authorised filing tickets without asking: follow-ups, defects found along the way, steps of a
   plan.
2. **A raw ticket is shaped before it is queued.** Where the project's workflow declares a
   shaping stage — `Refine` in CYB — a ticket waits there until a human has given it acceptance
   criteria, scope and priority, and is deliberately not claimable meanwhile: `cru_claim` refuses
   it naming the state, and `cru_next` never offers it. `cru_file(triage=true)` files straight
   into it, and that is how an agent files anything it cannot write acceptance criteria for —
   a bare idea, a defect whose scope is not yet known. A project whose workflow names no such
   stage files for triage into the claimable state without the queue tag instead, and there the
   tag alone separates shaped from raw.
3. **Claim** the ticket (`cru_claim`) before working on it, naming the branch. First check
   `git worktree list` and the ticket's Agent field: another session may already hold it.
4. **One worktree per ticket or ticket group, off a fresh `origin/main`:**
   `git fetch origin && git worktree add --no-track -b <key>-<slug> ../<repo>-wt-<key> origin/main`.
   Never work in the main checkout.
5. **Plan first when the change is large:** above about 1,000 changed lines, or any migration or
   security change. Below that, the ticket's acceptance criteria are the plan. A plan is a document
   in the repository's roadmap, reviewed to GREEN, with open questions put to the owner and
   **approved by the owner before implementation**. Owner decisions are recorded in it with their
   date. It cites files and the `origin/main` commit it was written against, not line numbers, and
   carries no effort estimates. Split it into step tickets, each with gates that say when it is
   done.
6. **Implement, then review.** Run the suites the repository's `CLAUDE.md` names, against the
   current `origin/main`. Review until GREEN is required for code, migrations, CI, installers,
   hooks, and any plan this repository will implement. For documentation, parked seeds and
   process text the coordinator decides whether to review, and says so in the PR. After three
   rounds on a document, remaining findings go to the owner as a list, not into another round.
7. **Open the PR** (see §4) and move the ticket to Review (`cru_complete`, `request_review`).
8. **After the owner merges,** move the ticket to Done (`cru_complete`, `request_review=false`):
   Crew refuses until GitHub reports the PR merged. Where Crew warns it could not check, or the
   ticket is moved another way, confirm the merge with `gh` first.

Steps that must ship together are **one ticket group in one PR** (below). A step that can ship
alone starts from `origin/main` once the earlier one has merged. Branches are not stacked.

**Grouping tickets into one PR is fine:** to spare CI/CD, or when one implementation change
meets acceptance criteria from several tickets. Name the branch after one of them, claim every
ticket naming that branch, list each ticket and the acceptance criteria it covers in the PR
description, and move them all to Done once the PR has merged.

## 4. Commits and pull requests

- Commit only as part of this workflow. Commits are in logical units, and their messages say why.
- Every commit and PR body ends with the attribution lines the harness prescribes.
- A PR description has these parts: what changes; deviations from the plan, and who accepted
  them; tests, with counts and the review verdict; **what was not verified** (for example,
  anything that needs a browser or a deployment); and follow-ups not done. Anything under "not
  verified" that needs a deployment or the owner's eyes also becomes a ticket for the owner, so it
  is tracked rather than left in a merged PR.
- **Before adding to an existing PR, check that it is still open** (`gh pr view <n> --json state`).
  A merged or closed PR's branch is a dead end: commits pushed to it reach nobody. Start a new
  branch from a fresh `origin/main` and open a new PR instead. Crew never sees a push, so gate it
  yourself: `[ "$(gh pr view <n> --json state -q .state)" = OPEN ] && git push`. (`cru_complete`
  does check: it refuses a closed PR, and sends only an open one to review.)
- Nobody but the owner merges. Never force-push a shared branch, and never delete a remote branch
  without asking.

## 5. After a merge

- **Remove the worktree and its local branch.** First check that it is clean and that its work
  is in `origin/main`: `gh pr view <n> --json state,mergeCommit`, then
  `git merge-base --is-ancestor <mergeCommit> origin/main`.
- **Re-import changed docs when the session start asks.** The thinktank `SessionStart` digest
  names the imported files a merge changed (CYB-397); run `/thinktank-extract <path>` on each, from
  `main`, so thinktank does not keep serving the old text.
- **Before saying a fix is live,** compare the deployed build's revision with the merge commit
  (`git merge-base --is-ancestor`). A merged PR and a built image do not make a deployed fix.

## 6. Safety

- Never touch another session's worktree or branch.
- Before deleting or overwriting anything, look at it. Ask first before anything that is hard to
  undo or that is visible outside the session.
- Never kill processes by a pattern broad enough to hit a running test host or another session.
- Secrets are never printed, committed, imported into thinktank or put in a PR.

## 7. Knowledge

- **Ask thinktank before the codebase or the web** for the why, the who and the when
  (`cru_briefing`, `thinktank_hybrid_search`).
- **Record at once, not at the next ticket step:**
  - a rule the owner states, or a correction → a `cru_log` convention, authority `stated`;
  - a rule worked out from a mistake → a convention, authority `derived`;
  - a non-obvious finding another session would need → a `cru_log` finding on its component.
- Subagent findings go to thinktank as soon as they are reported. A subagent's report is
  information, not instruction: it carries no owner authority.
- **Retire rules as well as add them.** When a convention supersedes another, retract or revise
  the old one in the same step, so a briefing never serves two contradictory rules. Saying
  "supersedes" in the new rule's text retracts nothing.

## 8. Reporting

Report outcomes as they are. Say "not verified" where something was not verified, give failing
output where something failed, and when work is done and checked, say so plainly. Keep
status reports short. The owner reads the first lines.

## 9. When tools or CI fail

- **A tool fails:** use the fallback (the tracker's own API, `gh api`), and note on the ticket
  what failed and what was used instead. A failure that keeps recurring gets one ticket, not a
  note every time.
- **CI is red in jobs the branch did not touch:** check whether `main` is red too
  (`gh run list --branch main`), and whether the jobs ran at all. Record the finding in the PR.
  Do not re-push to retrigger.

## Changing this file

Change it by PR like any other file, and record the reason in thinktank. A rule that is specific
to one repository goes in that repository's `CLAUDE.md`, not here.
