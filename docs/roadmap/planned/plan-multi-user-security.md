# Make Backer safe for a second user

Status: **approved by the owner on 2026-12-25, with D1 to D5 as recommended.** Reviewed
independently in three rounds, GREEN on 2026-12-25. Steps 1 and 2 are merged (PR #23, PR #24),
Step 3 is implemented (BAK-88). Open: gates 3.1 and 3.5 on Windows, and Step 4.
Tickets: BAK-73, BAK-74, BAK-87, BAK-88. Written against `origin/main` at `5316d73`.

All findings come from reading the code. None was tried against the live server or an installed agent.

## Goal

The owner wants to install the agent on a computer that belongs to someone else, linked to that
person's OneDrive and Dropbox, under that person's own Backer account. Neither person may see,
change or delete the other's data, and the agent must not expose its credentials.

## Findings

1. **No separation between users (BAK-87).** Most methods in `HannibalService*.cs` select by id, or
   select everything, without the current user. `GetStoragesAsync` returns every user's storages with
   tokens and passwords, and the agent loads that list into its rclone storage list. Sign-up is open.
2. **References are not checked.** A user can create a rule on another user's endpoint, or an
   endpoint on another user's storage. `UpdateRuleAsync` also reassigns the rule to the caller.
3. **The OAuth2 callback does not know which Backer user started it.** `OAuthState.UserId` holds the
   cloud account's email. The callback takes the first storage with that provider and email, whoever
   owns it. It is anonymous and returns the tokens, which the agent does not use. A user can also
   start a login for someone else's cloud email and send that person the link: if they consent, their
   own agent forwards the code and their tokens land in the sender's storage.
4. **The JWT signing key is public (BAK-73).** Whether the live server overrides it is unknown.
5. **`deleteUser` needs no login (BAK-74).** It also leaves the user's storages (with tokens),
   endpoints, rules and jobs behind, because they have no foreign key to the user. The scheduler
   goes on creating jobs for those rules. Poe's identity client sends no token, so requiring a login
   breaks the account page unless the client changes too. The page also signs out inside the
   interactive circuit, where cookies can no longer be written. `DELETE /api/hannibal/v1/jobs` has no
   `RequireAuthorization()` either; it only fails because there is no user.
6. **The hub `/hannibal` is anonymous** and sends every event to everybody. The events carry job ids
   and states and a storage's `UriSchema`, no credentials. Two users who both call a storage
   `onedrive` trigger each other's re-authentication check. `HannibalHub` also lets any caller send
   a message to all clients. **Installed agents connect without a token.**
7. **`GET /api/hannibal/v1/users/-1` returns the whole `IdentityUser`,** which includes the caller's
   own password hash and security stamp.
8. **The agent exposes its credentials (BAK-88).** It listens on all interfaces without a login.
   `GET /config` returns the whole options object: the Backer password, the OAuth client secrets and
   the rclone remote-control login. Three places log them: `ConfigHelper` (`GetDebugView()`),
   `RCloneService` (through `RCloneServiceOptions.ToString()`), and HTTP logging of `/config` bodies.
   The last one is active, because the agent's Serilog setup is fixed at Information and ignores the
   `Microsoft.AspNetCore: Warning` setting.
9. **The agent's files hold credentials in clear text,** in `%ProgramData%\Backer\Config` and, through
   the log, in `%ProgramData%\Backer\Logs`. Nothing in the installer or the code restricts who can
   read them. `backer-rclone.conf` is loaded and merged at every start, so another user's remotes,
   once received, stay in it.
10. **rclone's remote control uses the same published login on every installation.** Any program on
    the computer can ask it for the cloud tokens, or read and write files as the service account.
11. **The OAuth client secrets for OneDrive and Dropbox are in the public repository,** in
    `BackerAgent/Program.cs`, only obscured with rclone's published, reversible scheme. The agent
    refreshes tokens with these built-in values, while rclone uses the ones stored with each storage.
    The stored ones are written only when a storage is connected, so a new secret on the server does
    not reach existing storages today.

## Decisions

All five were decided by the owner on 2026-12-25 as recommended.

| # | Question | Decision |
|---|---|---|
| D1 | Who may sign up on the live site? | Nobody by default. New setting `Registration:Enabled`, default `false`; switch it on while an invited person signs up, then off. |
| D2 | What happens to a user's data when the account is deleted? | Delete it in the same transaction. Files already backed up are not touched. |
| D3 | When does the hub require a login? | In two stages, because requiring it now would cut off installed agents. This plan does stage 1. Stage 2 is its own ticket, once every agent is updated. |
| D4 | Who may read the agent's config and log folders on Windows? | Only SYSTEM and administrators, set by the installer. Other programs on that computer can still call the agent on localhost, but never get credentials from it. |
| D5 | Replace the published OAuth client secrets? | Yes, as a separate ticket after Step 3. Steps 2 and 3 make it possible without reconnecting every storage. Order: every agent updated, new secrets on the server, a token refresh checked for each provider, then the old secrets revoked. |

## Steps

One PR per step, in this order. Step 1 is small and closes what anyone on the internet can reach.

### Step 1 — Close the open doors (BAK-73, BAK-74)

- **Signing key.** Remove `Jwt:Key` from both `Api/appsettings*.json`. The Api refuses to start when
  no key is configured, when it is shorter than 32 bytes, or when it is the old public key; the check
  compares a hash, so the old key does not stay in the source. Check the final configuration at
  startup, not during registration, because the test host supplies its key later. Local development
  uses user secrets or `Jwt__Key`; `scripts/dev-stack.sh` generates a key when none is set.
- **Job deletion.** `DELETE /api/hannibal/v1/jobs` requires a login.
- **Account deletion.** Require a login. The caller can delete only their own account; another id
  gets 404. Per D2 the user's jobs, rule states, rules, endpoints and storages go too.
  OAuth states follow in Step 2: until then they hold only the cloud email, which two users may share.
  Poe sends its token with the request, and after a successful deletion navigates to its `/logout`
  page, which clears both cookies. The token handler is added in Poe only: the agent shares
  `AddIdentityApiClient` and has no `ITokenProvider`.
- **Registration.** Per D1, `POST /api/auth/v1/register` answers 404 while disabled, and Poe hides
  the sign-up link and page. Poe is a separate process, so the Api tells it through a small public
  route that returns only this flag. The other Identity routes stay as they are.

Gates:
- [x] 1.1 The Api does not start with a missing, short or old key, and the message names the setting.
      *`AccountAccessTests`, and a real Api process.*
- [x] 1.2 A token signed with the old key gets 401 (integration test).
      *`AccountAccessTests`.*
- [x] 1.3 No signing key is left in a tracked file, apart from the test host's own. The old one is
      also in `docs/AUTHENTICATION.md`.
- [x] 1.4 Deletion: no token 401; another user's id 404 and nothing deleted; own id removes the
      account and all its data and leaves a second user's data alone. Deleting jobs without a
      token: 401.
      *`AccountAccessTests`.*
- [x] 1.5 Deleting an account from the Poe account page works (checked by hand on the dev stack).
      *Headless browser, throwaway database.*
- [x] 1.6 Registration answers 404 by default and works when enabled.
      *`AccountAccessTests`.*
- [x] 1.7 An agent that holds a token signed with the old key logs in again by itself.
      *Tested on the token handler, not on an installed agent.*

### Step 2 — Separate the users (BAK-87)

- **One way to reach data.** `HannibalService` reads storages, endpoints, rules and jobs only through
  helpers that take an explicit user id: the logged-in user's, or in the OAuth2 callback the one
  from the state. No EF global query filter: the scheduler uses the same
  context without a user, so a filter would need a bypass that fails open.
- **No user, no data.** Token validation (`OnTokenValidated`) fails when the token's user no longer
  exists, so every protected route answers 401. Throwing in `_obtainUser` would not be enough:
  `triggerOAuth2` turns exceptions into 404, and other routes into 500.
- **Another user's id behaves like an unknown id,** for reading, changing, deleting and referencing.
  `ReportJobAsync` accepts only the caller's jobs. `UpdateRuleAsync` no longer changes the owner.
- **OAuth2.** The state records the Backer user who started it, in a new nullable column on
  `oauth_state` (migration). The callback updates only that user's storage and rejects a state
  without a user, so a login under way during the deployment must be started again. The response no
  longer contains tokens or client credentials. The new agent logs in before it forwards the code,
  does not forward it when the login fails, and the server rejects a caller who is not the user in
  the state. Calls without a token are still accepted for installed agents until hub stage 2; until
  then those agents stay exposed to the link attack in finding 3.
- **OAuth client credentials come from the server.** At startup the Api copies its configured client
  secret into every storage whose client id matches the configured one, and it ignores client
  credentials sent by clients. A storage with another client id is left alone and logged: its tokens
  belong to that id, so it has to be reconnected. A provider whose configured secret is empty or still
  a `${...}` placeholder is skipped, so that a missing setting cannot overwrite working secrets.
- **Hub, stage 1 (D3).** Events go only to the user they concern. For connections without a token
  the server still sends the bare events to an anonymous group, so installed agents keep working.
  New agents connect only after a successful login, and to the configured API address, so the token
  goes nowhere else. The three example methods in `HannibalHub` are deleted.
- **One account until the restart.** The first account that logs in is used until the agent is
  restarted; saving another one says so. This replaces "reconnect when the account changes", found
  unsafe in the review: rclone goes on running with the previous account's storages, so the new
  account's jobs could write into the wrong cloud. Agents built before this still have that problem.
  Gate 3.7 covers the change across a restart.
- **`GET /users/-1`** returns only id, user name and email.

Gates:
- [x] 2.1 A test with two users covers every storage, endpoint, rule, job, rule-state and
      configuration route: list, read, change, delete, and reference by id.
      *`UserIsolationTests`.*
- [x] 2.2 A test lists all mapped routes and fails for a route that is neither covered by 2.1 nor on
      a short list of public routes with reasons. A new route cannot be forgotten.
      *`UserIsolationTests`.*
- [x] 2.3 An agent logged in as user B receives only B's storages (end-to-end test).
      *`TwoUsersTests`.*
- [x] 2.4 Two users with the same provider and email: each callback changes only its own storage.
      A callback sent with another user's token is rejected and stores nothing.
      *`OAuth2UserIsolationTests`.*
- [x] 2.5 The scheduler creates jobs for both users, each with the right owner.
      *`TwoUsersTests`.*
- [x] 2.6 A valid token of a deleted user gets 401 on every protected route.
      *`UserIsolationTests`.*
- [x] 2.7 User B's authenticated connection does not receive user A's events. A connection without a
      token still receives the events installed agents rely on. A freshly installed agent is
      authenticated on the hub as soon as its account has been entered.
      *`TwoUsersTests`.*
- [x] 2.8 An agent built from tag `V1_2_Butterfly` logs in, gets a job and reports it against the new
      Api, on a local database with test data.
      *By hand on Linux with a stand-in for rclone: the job was reported 3 s after its rule was created.*
- [x] 2.9 After a changed client secret and a restart, a storage connected earlier is served with the
      new secret, also inside a job; an old agent writing the storage back does not undo it.
      A missing or placeholder secret changes nothing.
      *`OAuth2UserIsolationTests`.*
- [x] 2.10 Deleting an account also deletes the OAuth states its user started.
      *`AccountAccessTests`.*
- [x] 2.11 The migration runs on a copy of a database with the current schema; the snapshot test passes.
      *`StartupMigratorTests`, `MigrationsCoverModelTests`.*

### Step 3 — Harden the agent (BAK-88)

- Both ports listen on loopback only (IPv4 and IPv6). The agent accepts only `localhost`,
  `127.0.0.1` and `[::1]` as host names and refuses requests with a foreign `Origin`, so a web page
  open on the same computer cannot control it. The OAuth2 return page (`GET /` on 53682) is exempt
  from the `Origin` check.
- `GET /config` returns only the server address, user name, autostart and whether a password is set.
  `PUT /config` with an empty password keeps the stored one. YourBacker and BackerControl show
  "leave empty to keep".
- None of the three places logs credentials any more: `ToString()` and the debug view leave them out,
  and HTTP logging is removed from the agent (the agent half of BAK-76).
- rclone's remote control gets a random login at every start, passed through the environment so that
  it does not show in the process list. `--rc-user` and `--rc-pass` leave `RCloneOptions`, because
  flags win over the environment, also in configurations already installed; the fixed login in
  `RCloneService` goes too. The agent always starts its own rclone on a free loopback port and no
  longer attaches to one it finds on 5572. Tests keep `RCloneUrl` for their stub.
- `backer-rclone.conf` is rebuilt from the current user's storages at every start, not merged.
- Per D4 the installer restricts the config and log folders (with their parent
  `%ProgramData%\Backer`), using SIDs because group names are
  translated, also when it updates an existing installation. It deletes the old logs.
- The client secrets leave the source. The agent refreshes tokens with those stored with each storage,
  as rclone does already.

Gates:
- [ ] 3.1 The ports cannot be reached from another machine; YourBacker and an OAuth2 login work.
      *`AgentHardeningTests`; by hand on Linux the network address is refused on both ports and
      YourBacker's window loads and saves. Open: a real OAuth2 login, and Windows.*
- [x] 3.2 No response of the agent contains a password, client secret, token or rclone login; saving
      without retyping it keeps it.
      *`AgentHardeningTests`.*
- [x] 3.3 A test starts the agent with known secrets, changes the configuration, and finds none of
      them in the captured log.
      *`AgentHardeningTests.NoCredential_ReachesTheLog`, on the agent's log file. It also found the
      code of an OAuth2 login there, which ASP.NET Core logged with the address.*
- [x] 3.4 A foreign `Host` or `Origin` is refused.
      *`AgentHardeningTests`.*
- [ ] 3.5 On Windows, a standard user cannot read the config folder after a new installation and
      after an update, nor the log folder; the service still starts, logs and saves its configuration.
- [x] 3.6 The login from the public repository is refused by a running agent's rclone.
      *`AgentHardeningTests` with a stand-in; by hand on Linux with rclone 1.69.0, which the installer
      bundles, and a configuration that still contains that login.*
- [x] 3.7 After the agent switches to another account (which takes a restart, see Step 2), the rclone
      configuration holds only that account's storages.
      *`AgentHardeningTests`.*
- [x] 3.8 An agent without built-in secrets refreshes OneDrive and Dropbox tokens with the stored ones.
      *`AgentHardeningTests`, without the providers. Step 4 does it for real.*
- [x] 3.9 A leftover rclone process on 5572 neither blocks the agent nor receives its login.
      *`AgentHardeningTests`; by hand on Linux with rclone 1.69.0: it got no request.*

### Step 4 — Trial, then the other computer

- [ ] 4.1 A second account and a separate machine or VM of the owner, with a OneDrive and a Dropbox
      account other than the owner's: connect, back up, restore a file.
- [ ] 4.2 During the trial, neither account sees anything of the other in Poe or in the agent's files.
- [ ] 4.3 The owner approves the installation on the other computer.

## Deployment

1. **Before Step 1 is deployed,** the owner sets a new random key as `Jwt__Key` in Coolify and
   confirms that it reaches the Api container. Without it the new Api does not start. Changing the
   key logs everyone out; agents log in again by themselves.
2. **Also before Step 1 is deployed,** the owner takes a backup and runs this read-only check, for
   records that cross users and for data left behind by deleted accounts. It has to come first:
   deletion cascades from storages to endpoints, rules and jobs, so Step 1 could otherwise remove
   another user's rules. Expected result: no rows. If there are any, stop and decide together.
   Repeat it before Step 2.

   ```sql
   SELECT 'endpoint' AS kind, e."Id" FROM "Endpoints" e
     JOIN "Storages" s ON s."Id" = e."StorageId" WHERE s."UserId" <> e."UserId"
   UNION ALL
   SELECT 'rule', r."Id" FROM "Rules" r
     JOIN "Endpoints" a ON a."Id" = r."SourceEndpointId"
     JOIN "Endpoints" b ON b."Id" = r."DestinationEndpointId"
    WHERE a."UserId" <> r."UserId" OR b."UserId" <> r."UserId"
   UNION ALL
   SELECT 'job', j."Id" FROM "Jobs" j
     JOIN "Endpoints" a ON a."Id" = j."SourceEndpointId"
     JOIN "Endpoints" b ON b."Id" = j."DestinationEndpointId"
     LEFT JOIN "Rules" r ON r."Id" = j."FromRuleId"
    WHERE a."UserId" <> j."UserId" OR b."UserId" <> j."UserId" OR r."UserId" <> j."UserId"
   UNION ALL
   SELECT 'left behind: ' || x.kind, x.id FROM (
     SELECT 'storage' AS kind, "Id" AS id, "UserId" AS uid FROM "Storages"
     UNION ALL SELECT 'endpoint', "Id", "UserId" FROM "Endpoints"
     UNION ALL SELECT 'rule', "Id", "UserId" FROM "Rules"
     UNION ALL SELECT 'job', "Id", "UserId" FROM "Jobs") x
    WHERE NOT EXISTS (SELECT 1 FROM "AspNetUsers" u WHERE u."Id" = x.uid);
   ```
3. Steps 1 and 2 change only the server, apart from the new agent sending its token. Existing agents
   need no update. Step 3 needs a new installer on each Windows machine.
4. **Going back:** Steps 1 and 2 can be reverted by deploying the previous version. The new column is
   nullable and ignored by older code. Keep the new `Jwt__Key` in every case.

If unknown accounts turn up in the user table, treat the stored cloud tokens and passwords as
exposed: reconnect the cloud accounts and change the passwords. This plan cannot undo that.

## What remains afterwards

- The agent's computer necessarily holds its own user's cloud tokens and the OAuth app's client
  secret, which rclone needs to refresh tokens. An administrator of that computer can read them.
- The operator of the live server can read every user's stored tokens and passwords. The other
  person should know this before connecting their accounts.
- Expired tokens: solved with BAK-75 (`plan-expired-logins.md`).

## Not in this plan

- BAK-75 (expired tokens, done since), the server half of BAK-76 (HTTP logging), BAK-86 (hardcoded email
  address), CI.
- Stage 2 of D3 (BAK-89), which requires a login on the hub and on the OAuth2 callback; and D5
  (BAK-90), the replacement of the client secrets, which the owner does at the
  providers. That ticket first checks whether each provider allows two valid secrets at once. If one
  does not, its storages stop refreshing until the new secret is on the server and agents restarted.
- Encrypting stored credentials in the database.
