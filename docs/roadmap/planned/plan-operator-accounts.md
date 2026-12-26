# Operator page: list and delete accounts

Status: **approved on 2026-12-26, waits for BAK-75 (D4).** Ticket: BAK-95. Written against `origin/main`
at `a897da5`.

## Goal

The operator of a Backer server can see all accounts and delete one on the website, without `psql`.
Nobody else can use it or see it in Poe. That it exists is no secret, because the source code is public.

## Decided by the owner on 2026-12-25

- It is a page in Poe.
- The operator is named by an environment variable of the server (Coolify). Without it there is none.
- Resetting a lost password is a separate ticket (BAK-96).

## Design

- **Who is the operator:** `Operator__UserId` holds the internal id of one account. Not the email
  address, because Backer does not confirm addresses: if the named account did not exist, whoever signs
  up with its address would become operator. Poe's Account page shows the id, to copy it from there.
- **Routes:** `GET /api/hannibal/v1/operator/accounts` and `DELETE /api/hannibal/v1/operator/accounts/{id}`.
  The server decides on every request. Without a valid login the answer is 401, as everywhere; for a
  signed-in account that is not the operator it is 404.
- **The list** has the email address, the id, and the number of storages, endpoints, rules and jobs.
  No tokens, no passwords or hashes, no names or contents of storages.
- **Deleting** uses the same transaction as "Delete Account", moved into one method, so that both remove
  the same data. The log records which account was deleted, by its id.
- **What deleting does not do:** a transfer that is running on that person's computer finishes, a Sync
  including its deletions, and the cloud logins stored there remain until the agent is removed. No new job
  starts. The page says so.
- **Poe:** asks for the list, and shows the menu entry "Accounts" only if the answer is 200. Whoever opens
  the address directly without being the operator sees "Page not found". Before deleting, the operator
  types the email address of the account. "Delete Account" on the Account page also names the account.

## Decided by the owner on 2026-12-26

All as recommended.

| | Question | Decision |
|---|---|---|
| D1 | One operator or several? | One. A list can be added when it is needed |
| D2 | Can the operator delete the own account here? | No, only on the Account page. The route answers 409 |
| D3 | Confirm by typing the address? | Yes. A deletion cannot be undone, and accounts look alike |
| D4 | Before or after BAK-75 (the server accepts expired logins forever)? | After. A stolen login of the operator could otherwise delete every account at any time, even after a password change |

## Gates

- [ ] 1 Without the variable, with an unknown id in it, and for every other account, both routes answer
      404, Poe shows no menu entry, and the page's address leads nowhere. Without a login: 401.
- [ ] 2 The operator sees all accounts. The answer contains exactly the fields named above.
- [ ] 3 Deleting removes all data of that account, and only that. Afterwards that account's
      agent gets no more jobs.
- [ ] 4 Both routes are covered in `UserIsolationTests`.
- [ ] 5 Checked in a browser: list, wrong address, right address, menu for operator and others.
- [ ] 6 `CLAUDE.md` describes the setting.

One step, one PR, no migration, no new agent.

## Risk

Whoever takes over the operator's account can delete all others. The operator's password should be used
nowhere else.
