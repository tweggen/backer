# Logins that end

Status: **approved on 2026-12-26, implemented.** Ticket: BAK-75. Written against `origin/main` at `a6f3a51`.

## Problem

The server signs each login for one hour, but never checks the hour (`ValidateLifetime = false` in
`Api/Program.cs`). A copied login works forever, even after the password was changed. Only deleting the
account, or replacing `Jwt__Key` for everybody, ends it.

## What happens if the check is just switched on

- **Agents: nothing visible.** When the server refuses a login, the agent logs in again with its stored
  password and repeats the request (`AutoAuthHandler`). For the hub it logs in at every connect.
- **Website: everybody has to log in again every hour.** It keeps its login in a cookie, for 30 days with
  "Remember me", and cannot renew it. Tried in a browser with a login the server refuses: all pages lead
  to the login page, except the home page, which still says "Logged in as …". On a page that was already
  open, buttons fail instead; deleting a storage even ends in "An unhandled error has occurred".

## Design

- **The server checks the time.** Five minutes of tolerance, the default of .NET, remain.
- **The website gets a login that lasts as long as its cookie.** It asks for the duration when logging in:
  90 days with "Remember me", 72 hours without, counted from the login. The server gives nobody more than
  90 days. Whoever does not ask, which is every agent, gets one hour as today.
- **Both cookies of the website end together with the login.** Then the website itself knows that nobody
  is logged in any more, and every page, also the home page, leads to the login page.
- **A refused request on an open page leads to the login page**, whatever button caused it. The code for
  this exists (`FrontendHttpRedirectHandler`), but it tells a different object than the one the page asks.
- **A new password ends all logins.** ASP.NET Identity keeps a value for each account that changes with
  the password (the security stamp). The login contains a hash of it, and the server compares it on every
  request. It reads the account on every request already, so this costs nothing.
- **The Account page gets "Change password".** The server has the function, the website has no page for it.
- **The agent says in its log when the server refuses its password.** Today it says nothing there. This
  part arrives with the next installer; everything else works with the agents that are installed.

## Decisions for the owner

| | Question | Recommendation |
|---|---|---|
| D1 | How long does a login on the website last? | **Decided on 2026-12-26:** 90 days with "Remember me", which is less of a nuisance than 30, and 72 hours without, so that it lasts for a weekend |
| D2 | Does a new password end all logins? | **Decided:** Yes. Otherwise a stolen login stays valid for up to 90 days. The agents stop at once then, until they are given the new password. A transfer that is running goes on, but counts as failed if that takes more than two minutes (found in the review; ending it is BAK-109) |
| D3 | Renew the website's login silently instead? | **Decided:** No. That needs a second kind of login, stored on the server, and more code that has to be right. It can be added if logging in every three months is a nuisance |
| D4 | "Change password" in the same step? | **Decided:** Yes. Without it, D2 helps nobody |

## Gates

- [x] 1 On every route that needs a login, an expired one gets 401; so does one whose account has a new
      password since. Integration tests for both, and for the limit of 90 days.
      *(`A_token_is_worth_nothing_once_it_expired_or_its_user_is_deleted_or_has_a_new_password`,
      `A_login_lasts_as_long_as_asked_for_but_90_days_at_most`)*
- [x] 2 An agent whose login expires carries on: next request, running transfer, and reconnect of the hub.
      Tested with a login of a few seconds and the tolerance switched off. *(`AnAgentWhoseLoginExpires_CarriesOn`)*
- [x] 3 In a browser: after the login has expired, every page leads to the login page, and logging in works
      from there. With and without "Remember me". *(The start page `/` offers "Sign In" instead)*
- [x] 4 A page that stays open while its login expires leads to the login page with the next click: tried
      with a menu entry, "Delete" of a storage and of a rule, "Clear Finished Jobs" and "Delete Account".
- [x] 5 Changing the password in a browser: wrong old password, right one, and then the login page.
- [x] 6 `CLAUDE.md` and `docs/AUTHENTICATION.md` describe it, and `plan-multi-user-security.md` no longer
      lists it as open.

One step, one PR, no migration.

## After the deployment

- Everybody logs in once more on the website. If the home page still shows the name, open any other page.
- Agents carry on by themselves.

## Not covered

The hub, which tells agents that there is work. It still accepts connections without a valid login, and an
open one stays open. Its messages contain ids, states and names of storages, no credentials and no files.
BAK-89 has to take care of both.

## Risk

- An agent with a wrong stored password keeps working today until it is restarted. With this change it
  stops within about an hour. That is intended, but it can surprise.
- A login that was copied from the browser still works until it expires or the password is changed.
  Logging out only deletes it in the browser.
- Changing the settings for two-factor login ends all logins too. The website has no page for them.
- After a new password, other browsers still show the name on the home page until another page is opened.
