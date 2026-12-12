# Trailhead API

| | |
|---|---|
| Plugin id | `e88e0913-0a07-4904-bcdc-80f925458cac` |
| Base path | `/trailhead/` |
| Jellyfin | 12.0 and later |

The routes below are the ones Trailhead's setup page calls. They change in any release until Trailhead's first stable
release. JSON is PascalCase, as Jellyfin's is, and is read in either casing.

## All routes

Every route needs an administrator (`admin`: a signed-in administrator, or an API key from Dashboard, API Keys),
except the one listed again under Anonymous routes.

| Method | Path | Level | Purpose |
|---|---|---|---|
| `GET` | `/trailhead/edge/echo` | anonymous | Part of Trailhead's own self-test. Answers 404 to every other caller. |
| `GET` | `/trailhead/setup` | admin | The state the setup page draws itself from. Never holds the Dynu key. |
| `POST` | `/trailhead/dynu-key` | admin | Checks a Dynu API key with Dynu and, if Dynu accepts it, saves it sealed. |
| `POST` | `/trailhead/name/check` | admin | Looks a name up on the Dynu account. Saves nothing. |
| `POST` | `/trailhead/name/claim` | admin | Creates the name on the Dynu account (or finds it) and saves it as the domain name. |
| `GET` | `/trailhead/strings/{lang}` | admin | The page's text in one language, with fallbacks merged in. |
| `GET` | `/trailhead/health` | admin | The last health report, and whether it is over an hour old. |
| `POST` | `/trailhead/health/run` | admin | Runs the health check now and answers its report. |
| `POST` | `/trailhead/phone-test` | admin | Makes a new phone-test link. The one before stops working. |
| `GET` | `/trailhead/phone-test` | admin | Where the phone test is. |
| `GET` | `/trailhead/phone-test/qr` | admin | The live phone-test link as a QR code (`image/svg+xml`). |
| `GET` | `/trailhead/address/qr` | admin | The server's domain name as a QR code (`image/svg+xml`). |
| `POST` | `/trailhead/setup/phone-failed` | admin | "It didn't work from my phone": tries port 10443 once, or releases that try. |
| `POST` | `/trailhead/setup/move-port` | admin | Another server answers on Trailhead's outside port: starts a move that checks again, then moves to Trailhead's own port. |
| `GET` | `/trailhead/setup/move-port` | admin | Whether that move is still running, and how the last one ended. |
| `POST` | `/trailhead/firewall/allow-public` | admin | Adds Trailhead's firewall rule for a Windows network marked Public too. |
| `POST` | `/trailhead/firewall/retry` | admin | Tries setup's firewall rule again, through the admin prompt. |
| `POST` | `/trailhead/firewall/remove-blocks` | admin | Removes Windows Firewall rules that block Jellyfin. |
| `POST` | `/trailhead/setup/run` | admin | Starts setup after the name, or continues it. Answers at once with the runner state. |
| `POST` | `/trailhead/setup/answer` | admin | Answers one of setup's questions: the proxy choice, the Docker home subnet, "leave the router for later", the admin warning seen. |
| `GET` | `/trailhead/remove` | admin | What Remove would do: the settings it puts back, the router forwards and firewall rules it deletes, the name. |
| `POST` | `/trailhead/remove` | admin | Runs Remove, keeping the settings the admin chose, then restarts Jellyfin. |
| `GET` | `/trailhead/status` | admin | The status page's data: address, certificate expiry, last health run, router values, end state, drift, the "Needs attention" items, the Jellyfin update check and the two opt-outs. |
| `POST` | `/trailhead/drift/{key}/restore` | admin | Writes one drifted Jellyfin setting back to what Trailhead set. |
| `POST` | `/trailhead/journal/acknowledge` | admin | The admin has seen that the undo record was unreadable; changes may be recorded again. |
| `GET` | `/trailhead/ports` | admin | Other plugins' port requests (`campground.ports.v1`) and the "open without asking" toggle. |
| `POST` | `/trailhead/ports/approve` | admin | Approves one pending request (`{"key": "..."}`) and opens it. Answers why when it can't (`Refused`). |
| `POST` | `/trailhead/ports/revoke` | admin | Closes one plugin's range and drops its approval. |
| `POST` | `/trailhead/ports/auto` | admin | Turns "Open ports for Campground plugins without asking" on or off (`{"enabled": true}`). |
| `POST` | `/trailhead/router/close-old` | admin | "Close these": removes the old router forwards of Jellyfin's own ports (the ports it listens on, read from its settings, 8096 and 8920 by default, plus UDP 1900 and 7359) that the check found pointing at this server, on the router the check saw, and no others. |
| `POST` | `/trailhead/router/follow-edge` | admin | Retry for "Remote access stopped: Trailhead had to move to port N". Trailhead's own router forwards move to the listener's port on the router they were made on (same outside port, recorded first, read back), and its firewall rules follow, through the admin prompt if needed. Answers `{"router": [...], "firewall": null or {"outcome", "steps", "command"}, "movedTo": n or null}`; `movedTo` is null once everything follows the listener. The lease task does the same every ten minutes, without a prompt. |
| `POST` | `/trailhead/router/close-left` | admin | "Try again" for router forwards still to close: forwards whose release (Remove, a closed plugin range) the router didn't finish. Releases only those, and only on the router each was made on. Answers `{"results": [...], "left": n}`. The lease task also retries them every ten minutes and never renews them. |
| `POST` | `/trailhead/proxy/trust` | admin | Trust my proxy, after setup chose Keep my proxy: takes `{ Address }`, the address the page showed, and adds it to Known proxies (journalled). Any other address is `proxy_changed`. |
| `POST` | `/trailhead/restart` | admin | Restarts Jellyfin, for a saved setting that waits for it. |
| `POST` | `/trailhead/attention/dismiss` | admin | Hides one "Needs attention" item until it changes (`{"id": "...", "fingerprint": "..."}`). |
| `POST` | `/trailhead/status/public-note-seen` | admin | The "your name is public" note has been read; it isn't shown again. |
| `POST` | `/trailhead/settings/checks` | admin | The opt-outs: `outsideCheckAllowed` (check-host.net) and `updateCheckAllowed` (GitHub's Jellyfin releases). |
| `GET` | `/trailhead/router/guide` | admin | The router guide with this server's values filled in: the matched router, or `?key=` from the picker, and the picker's choices. |
| `GET` | `/trailhead/diagnostics` | admin | A zip of Trailhead's log lines, health, settings and undo record. Keys, tokens and the listener's marker are always removed; the name and public addresses too unless `?addresses=true`. |

## Anonymous routes

| Method | Path | Why it needs no login | What keeps it closed |
|---|---|---|---|
| `GET` | `/trailhead/edge/echo` | Trailhead's listener checks itself before it lets outside traffic in: it asks Jellyfin which client address it saw. That check has no Jellyfin login. | It answers 404, the same as a missing route, unless the request carries a secret made at each Jellyfin start and came from the listener's own address. The listener passes this path on only for its own check. The answer holds only the caller's own address and the value it sent. |

## Trailhead's listener

Once setup has a name and a certificate, Trailhead listens for HTTPS on port 8443 (or the next free one of 8444,
9443, 10443 and 18443), and on 443 too when the system allows it, and passes requests on to Jellyfin unchanged apart
from these:

- `X-Forwarded-For`, `X-Forwarded-Proto` (`https`) and `X-Forwarded-Host` are set by Trailhead; a client's own copies,
  and `Forwarded`, `X-Real-IP` and `X-Original-*`, are dropped.
- Headers named in the client's `Connection` header, and `Keep-Alive` and `Proxy-Connection`, are dropped.
- Until its self-test passes, it answers `503` with `Retry-After` and a short plain-text reason, to everyone.
- Failed sign-ins on `POST /Users/AuthenticateByName`, `POST /Users/{id}/Authenticate`,
  `POST /Users/AuthenticateWithQuickConnect` and `POST /Users/ForgotPassword/Pin` slow down: after 3 failures for one
  name from one address (or 20 for any names from one address), each next try waits, from 1 second doubling to 30.
  Tries in flight count too, but no try waits more than 30 seconds, and a success clears it. Only when 256 tries are
  waiting at once, across every address, does a new one get `429` with `Retry-After`.
- Paths under `/.trailhead/` are Trailhead's own and never reach Jellyfin. `GET /.trailhead/phone/{token}` answers a
  short HTML page while the token from `POST /trailhead/phone-test` is live (15 minutes, one at a time); a request
  from outside the home network uses it up. `GET /.trailhead/check/{token}` answers `299 Trailhead` while a token the
  outside check made is live (5 minutes), so a checker can tell Trailhead from another server. Everything else there
  is `404`. Like every other path, it answers `503` until the self-test passes.

Trailhead also writes to Jellyfin's activity log when a problem with remote access starts, once a day while it lasts,
and once when it clears.

## Changed Jellyfin routes

| Route | What changes | When | Registered type | Opt out | Do-no-harm test |
|---|---|---|---|---|---|
| `POST /Plugins/e88e0913-0a07-4904-bcdc-80f925458cac/Configuration` | The posted `Hostname`, `DynuKey`, `PendingName`, `NameCreatedByTrailhead`, `KeepMyProxy`, `OpenPortsWithoutAsking`, `Dismissed` and `PublicNoteSeen` are ignored; the saved ones stay. Everything else is saved as Jellyfin does. | Always, for Trailhead's own configuration | `Jellyfin.Plugin.Trailhead.Plugin` (`UpdateConfiguration`) | None: a plain-text key posted here would be saved unsealed. | `ConfigGateTests.The_generic_save_keeps_the_owned_settings` |

## Authentication

Jellyfin's own: the `Authorization: MediaBrowser Token="..."` header (the older `X-Emby-Token` header only works if the server has legacy authorization turned on). A missing token gives 401, a user who isn't an
administrator gives 403. The Dynu key goes in a request body only, never the query.

## Request and response shapes

`GET /trailhead/setup` answers `{ DynuKey, Hostname, Parents, Renewal, Runner, Check, Answers, Done, Interrupted, SuggestedSubnet }`.

- `Runner` is `{ State, Step, Question, Next, LastSafe, Outcome, Certificate, Live }`, or null on a host without the
  runner. `State` is `idle`, `running`, `waiting` (see `Question`: `proxy`, `admin_warning` or `docker_subnet`),
  `restarting` or `finished`. `Outcome` is `{ State, Reason, At }`: `State` is `working`, `works_at_home`,
  `proxy_kept` or `stopped`, and `Reason` a code. `Certificate` is `{ StartedAt, ElapsedSeconds, Nameservers }` during
  the certificate step. `Live` lists what plays now, shown before the restart.
- `Check` is the network check (kinds and codes, no addresses except an untrusted proxy's). `Interrupted` is true when
  setup started and stopped without an end, so the page offers Continue or Remove.
- `SuggestedSubnet` is the /24 of the caller's private IPv4 address for the Docker question, or null.

`POST /trailhead/setup/run` answers the runner state. `POST /trailhead/setup/answer` takes any of
`{ Proxy, ProxyAddress, DockerSubnet, FinishRouterLater, AdminWarningSeen }` (`Proxy` is `keep`, `trust` or `full`; an empty
`DockerSubnet` means none) and answers the runner state. `trust` needs `ProxyAddress`, the address the check offered
(`Check.UntrustedProxy`, shown on the button): missing or unreadable is `bad_request`, any other address `proxy_changed`.
Only a private home address seen steadily as the forwarder is ever offered.

`GET /trailhead/remove` answers `{ Settings, Forwards, FirewallRules, Name, DeletesName, HasCertificate, RestartNeeded }`.
`POST /trailhead/remove` takes `{ Keep, DeleteCertificate }` (`Keep` is a list of setting ids from `Settings`;
`DeleteCertificate` defaults to true) and answers `{ Parts }`, one `{ Part, Outcome, Items }` per part, in order.

`GET /trailhead/status` answers `{ Address, EndState, EndReason, CertificateExpires, CertificateSource, LastHealth,
LastHealthAgeSeconds, HealthStale, Overall, Router, DockerPorts, FirewallCommand, Drift, Attention, JournalDamaged,
RouterOutcome, FirewallOutcome, ShowPublicNote, Update, OutsideCheckAllowed, UpdateCheckAllowed, TestCertificates }`.
`TestCertificates` is true when this build gets its certificates from Let's Encrypt staging. `Attention` is the
"Needs attention" box: `{ Id, Fingerprint, Fix, Values }` per item, already without the ones dismissed at their current
fingerprint; `Fix` is `trust_proxy`, `allow_public`, `close_old_forwards` or null. `RouterOutcome` is how the router step went (`Mapped`, `MappedWithLease`, `Remapped`,
`AlreadyForwarded`, `docker`, or `manual_` and the reason, such as `manual_NoRouter`), and `FirewallOutcome` the firewall
rule's (`Added`, `Manual`, `Docker`, ...).

- `DynuKey` is `None`, `Saved` or `Reenter` (a key is saved but can't be opened on this server).
- `Hostname` is empty until a name is saved.
- `Parents` is `[{ Name, IsDefault }]`, best first.
- `Renewal` is `{ State, Outcome, At }`. `State` is `NotRunYet`, `NotSetUp`, `Ran` or `BuildFailed`. `Outcome` is
  `Issued`, `UpToDate`, `Blocked`, `Failed` or null. `At` is when the last check finished, or null.

`POST /trailhead/dynu-key` takes `{ Key }` and answers `{ NameCleared, Setup }`. `NameCleared` is true when the new
key's account doesn't have the saved name, so the name was cleared.

`POST /trailhead/name/check` takes `{ Label, Parent }` and answers `{ Kind, Name, Problem, Message }`. `Kind` is `Ours`,
`Unchecked` or `Invalid`.

`POST /trailhead/name/claim` takes `{ Label, Parent }` and answers
`{ Kind, Name, Problem, Message, Alternatives, Setup }`. `Kind` is `Claimed`, `Ours`, `Taken`, `AccountFull`,
`DynuRefused` or `Invalid`. These are answers about the name, not failures. `Alternatives` has up to three other
endings for a taken name. `Problem` is null, or the rule an invalid name broke. `Message` is the words, translated.

`GET /trailhead/health` and `POST /trailhead/health/run` answer `{ Report, Stale, Running }`. `Running` is true
while a run is going on. `Report` is null until the first run, then `{ CheckedAt, Overall, Checks, PhoneTest, Hairpin, PublicAddressHash }`:

- `Overall` is `ok`, `problem`, `unknown` (something couldn't be checked, so it isn't called OK) or `not_set_up`.
- `Checks` is `[{ Id, State, Code, Since, Alerting, Facts }]` for `certificate`, `listener`, `settings`, `router`,
  `address` and `outside`. `State` is `Ok`, `Problem`, `CouldNotTell` or `Off`. `Alerting` is true once a problem
  has lasted long enough to go to the activity log. `Facts` holds dates, codes and setting names, never addresses.
- `Hairpin` is `{ LastSeen, Count }` when Trailhead's listener has had connections from this server's own public
  address (a home device going out and back in through the router), else null.
- `PublicAddressHash` is a keyed hash of the public address, so a change shows without the address.

`POST /trailhead/phone-test` answers `{ Url, ExpiresAt }`. `GET /trailhead/phone-test` answers
`{ Status, ExpiresAt, HitAt, Family, Port, Url }`. `Status` is `None`, `Waiting`, `FromHome` (the link was opened from the home
network, which proves nothing), `Passed` or `Expired`. `Family` is `IPv4` or `IPv6`; `Port` is the port the hit came in on;
`Url` is the live link while it can still be used, so a page opened later can show it again.

`POST /trailhead/phone-test` makes its link on port 10443 while that one try is open. The QR routes draw only links
the server made; `phone-test/qr` answers 404 `no_test_link` once the link is used up or expired.

`POST /trailhead/setup/phone-failed` answers `{ Outcome, Port }`. `Outcome` is `trying` (port `Port` is mapped: make
a new phone-test link and try again), `released` (the try failed too and is gone), `already_tried`, `no_forward`
(the forward wasn't made by Trailhead, so there is nothing to try from here), `map_failed` or `not_now`. While setup
runs it answers 409 `setup_running`.

`POST /trailhead/setup/move-port` starts the move and answers at once with `{ Outcome: "started" }`: the move checks
from outside up to four times and can take a few minutes. A press while a move runs joins it.
`GET /trailhead/setup/move-port` answers `{ Running, Outcome }`; once `Running` is false, `Outcome` is how the last
move ended: `moved` (outside port = Trailhead's own port, proven from outside, and the published address carries it),
`not_taken` (Trailhead answers on the port it has, so nothing moved), `waiting` (Trailhead's own port is forwarded
but doesn't answer from outside yet; the forward stays, each health run checks again, and after 30 minutes without
an answer it goes), `failed` (another server answers on Trailhead's own port too, or the wait ran out; its forwards
are gone) or `could_not_check` (the outside check is off or gave no answer). Before any move `Outcome` is null. Only
Trailhead's own forwards are touched. The health run does the same by itself when its daily outside check finds
another server. While setup runs the POST answers 409 `setup_running`, and while Remove runs 409 `remove_running`.

`POST /trailhead/firewall/allow-public` answers `{ Outcome, Command, Steps }`. When Jellyfin isn't running as
administrator, the call waits while Windows' admin prompt is up on the server. `Outcome` is `Added`, `Declined` (the
prompt was turned down or timed out), `Manual` (no prompt could appear, for example Jellyfin runs as a service),
`Failed` or `NothingNeeded` (not Windows). With `Declined`, `Manual` and `Failed`, `Steps` holds what the page needs
for click-by-click steps: `{ Kind, Add, Name, Ports, Protocol, Program, Profiles }`. `Command` is only set on Linux,
for server admins. The rule allows Jellyfin's program on the listener's port only, and Remove deletes it. 409
`not_set_up` before there is a name, `no_listener` before the listener has a port.

`POST /trailhead/firewall/retry` tries setup's own firewall rule again, the same way, and answers the same shape.

`POST /trailhead/firewall/remove-blocks` removes the enabled Windows Firewall rules that block Jellyfin's program on
the way in (Windows makes them when someone presses Cancel on its first popup for Jellyfin). It answers
`{ Outcome, Steps }`: `Removed`, `Declined` or `Manual`. Each rule is recorded before it is removed, and Remove puts it
back. The status page's `FirewallPrompting` is true while an admin prompt is up; while it is, `firewall/allow-public`,
`firewall/retry`, `firewall/remove-blocks` and `router/follow-edge` answer 409 `prompt_open` rather than open a second.

`GET /trailhead/strings/{lang}` answers one flat object of key to text. `lang` is a language tag such as `en` or
`pt-br`. One that Trailhead has no table for answers in the closest language it has, or English.

## Errors

The body is plain text for the user, translated by `Accept-Language`, and its wording can change in any release.
`X-Campground-Error` carries the code, which doesn't. A caller treats a code it doesn't know by its status. 429 and 503
come with `Retry-After`.

| Code | Status | Meaning |
|---|---|---|
| `dynu_key_invalid` | 400 | The key is empty, over 256 characters, or has spaces, control characters or non-ASCII characters. Nothing was sent to Dynu. |
| `dynu_key_rejected` | 400 or 409 | Dynu refused the key. 400 from the key route, 409 from a name route (the saved key no longer works). |
| `dynu_key_missing` | 409 | No key is saved, or the saved one can't be opened on this server. |
| `dynu_unavailable` | 503 | Dynu didn't answer in time, or answered with an error. Nothing was saved. |
| `rate_limited` | 429 | Too many tries. |
| `bad_request` | 400 | The body isn't the JSON the route takes, or `lang` isn't a language tag. |
| `request_too_large` | 400 | The body is over 4 KB. |
| `save_failed` | 500 | A setting was written and didn't read back the same. |
| `not_set_up` | 409 | There is no name yet, so there is nothing to test. |
| `setup_running` | 409 | Setup is running; the route waits for it to stop. |
| `remove_running` | 409 | Remove is running; `setup/run`, `setup/phone-failed` and a second `remove` wait for it. |
| `prompt_open` | 409 | An admin prompt is already up on the server; the firewall routes wait for it to be answered. |
| `answer_too_late` | 409 | Jellyfin's settings are already written, so this answer can't change them. Remove is the way back. |
| `proxy_changed` | 409 | The proxy address the check offers isn't the one sent: the page is out of date. |
| `not_found` | 404 | Trailhead has no undo record for that setting. |
| `no_test_link` | 404 | There is no live phone-test link (`phone-test/qr`). |
| `no_listener` | 409 | `firewall/allow-public` before Trailhead's listener has a port. |
| `internal` | 500 | A bug. Jellyfin's log has the type of the error. |

## Rate limits

Counted before the work is done, for the whole server.

| Routes | Attempts | Window |
|---|---|---|
| `POST /trailhead/dynu-key` | 10 | 10 minutes |
| `POST /trailhead/name/check` | 60 | 1 minute |
| `POST /trailhead/name/claim` | 10 | 1 minute |

## Caching

`GET /trailhead/strings/{lang}` sends an `ETag` and answers `If-None-Match` with 304. Other routes send nothing to
cache.

## Stability

Fields keep their type and meaning within a major version. Callers ignore fields they don't know.

## For other plugins

`campground.https.v1`, minor 1, in-process through Campground.Shared `HttpsClient`:

- `status` answers `HttpsStatus(Configured, PublicUrl, Edge)`; `Edge` is Trailhead's own HTTPS listener. `Edge.Active` is true only while the listener runs
  and its self-test passes; `Edge.Marker` is set only then.
- `provision` never starts setup by itself (it opens a port): it answers `Started: false` and a `FollowUpUrl` to
  Trailhead's page.

`campground.ports.v1`, minor 0, in-process through Campground.Shared `PortsClient`:

- `request` waits as `pending` until an admin approves it on Trailhead's page, unless "Open ports for Campground
  plugins without asking" is on or exactly the same request was approved before. An approval covers the plugin, protocol, range,
  router or firewall-only, and purpose; a request that changes any of them waits as `pending` again. An approved
  range is one router forward per port (outside port = inside port) and, when asked, a firewall rule for Jellyfin's
  program. It answers within about 8 seconds; a range that takes longer answers `pending` and the plugin asks
  `status` later.
- Refused before the router is asked: more than 100 ports in a range or in all of one plugin's ranges; more than 10
  waiting requests from one plugin or 50 in all; ports below 1024 and the remote-login ports 135, 139, 445, 3389,
  5900, 5985 and 5986; Jellyfin's own ports (the ones in its settings and the ones it listens on, plus UDP 1900 and
  7359); Trailhead's own (443, 10443 and its listener's port); a range that overlaps another approved one or another
  owner's forward; and a port something outside Jellyfin holds, checked again when the range opens and while it
  stays open (a range closes if another program starts on one of its ports).
- `release` closes the forwards and keeps the approval. `status` answers the state and, for `manual`, the steps.
- When Jellyfin's plugin list says the plugin is disabled, its forwards close (the approval stays). When it's
  uninstalled, the approval goes too. There is no timer: a server switched off for a weekend keeps its forwards.
