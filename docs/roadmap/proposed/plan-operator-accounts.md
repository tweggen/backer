# Operator page: list and delete accounts

Status: **proposed, waiting for the owner's approval.** Ticket: BAK-95. Written against `origin/main`
at `a897da5`.

## Goal

The operator of a Backer server can see all accounts and delete one on the website, without `psql`.
Everybody else must not notice that the function exists.

## Decided by the owner on 2026-12-25

- It is a page in Poe.
- The operator is named by an environment variable of the server (Coolify). Without it there is none.
- Resetting a lost password is a separate ticket (BAK-96).

## Design

- **Who is the operator:** `Operator__UserId` holds the internal id of one account. Not the email
  address, because Backer does not confirm addresses: if the named account did not exist, whoever signs
  up with its address would become operator. Poe's Account page shows the id, to copy it from there.
- **Routes:** `GET /api/hannibal/v1/operator/accounts` and `DELETE /api/hannibal/v1/operator/accounts/{id}`.
  The server decides on every request. For everyone but the operator the answer is 404, as for an
  unknown route.
- **The list** has the email address, the id, and the number of storages, endpoints, rules and jobs.
  No tokens, no passwords or hashes, no names or contents of storages.
- **Deleting** uses the same transaction as "Delete Account", moved into one method, so that both remove
  the same data. The log records which account was deleted, by its id.
- **Poe:** the page "Accounts" appears in the menu only for the operator. Before deleting, the operator
  types the email address of the account. "Delete Account" on the Account page also names the account.

## Decisions for the owner

| | Question | Recommendation |
|---|---|---|
| D1 | One operator or several? | One. A list can be added when it is needed |
| D2 | Can the operator delete the own account here? | No, only on the Account page |
| D3 | Confirm by typing the address? | Yes. A deletion cannot be undone, and accounts look alike |

## Gates

- [ ] 1 Without the variable, with an unknown id in it, and for every other account, both routes answer
      404 and Poe shows no menu entry.
- [ ] 2 The operator sees all accounts. The answer contains exactly the fields named above.
- [ ] 3 Deleting removes all data of that account, and only that. A job that is running there ends without
      harm: the agent's next request is refused.
- [ ] 4 Both routes are covered in `UserIsolationTests`.
- [ ] 5 Checked in a browser: list, wrong address, right address, menu for operator and others.
- [ ] 6 `CLAUDE.md` describes the setting.

One step, one PR, no migration, no new agent.

## Risk

Whoever takes over the operator's account can delete all others. The operator's password should be used
nowhere else. Expired logins are still accepted until BAK-75 is done; BAK-75 should therefore come soon
after this.
