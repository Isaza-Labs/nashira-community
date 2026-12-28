# Defense in depth: Git egress, device_ping, browser sessions, security headers, MCP OAuth callbacks

This page describes five controls that close gaps between other protections. Each one fails
closed: when a check cannot decide, the operation is refused.

## 1. Git repositories: egress, credentials and the working tree

**One URL form.** A repository URL is stored and used in one canonical form: `https://`, a host (the
IDN/punycode form for international names; IP literals as normalized, so `https://0x7f.1/` is
`https://127.0.0.1/`), an optional non-default port, a path and query. User information (a name or
password in the URL), any other scheme, `%` or `@` in the authority, backslashes, whitespace, fragments
and IPv6 zone ids are refused with `git_url_invalid`. A row stored earlier with user information is refused
at use until an Admin corrects it, and its URL is returned and exported without the user information.

**Egress.** The canonical URL is checked by the URL guard (the same rules as integrations and MCP servers,
`EgressAddressPolicy`) on create and update, and again before every clone, fetch, pull and push. The URL,
`allow_private_network` and the linked credential used for a network call are read from the database right
before that call, not taken from the row the operation loaded: an operation queued behind another one on the
same repository (or one making a second network call) goes out with the settings as they are then, and a
repository removed meanwhile is not touched.

- Loopback, IPv6 loopback, link-local, IPv6 unique-local (`fc00::/7`), the cloud metadata addresses and
  the other always-refused ranges are refused whatever the repository says. This is also checked by
  GitService itself, so the guard's development bypass (`Security:AllowInternalUrls`, Development and
  Testing only) never opens them; that bypass relaxes private ranges only.
- Private destinations (RFC 1918 and carrier-grade NAT) are refused unless the repository has
  `allow_private_network` set (Admin only, default false; migration
  `Phase28_GitRepositoryPrivateNetwork`). Withdrawing the opt-in is always allowed, even while the URL is
  private; the next network operation is then refused. An update that resends the stored URL (the console
  form sends every field) counts as no URL change: only a different canonical URL is judged as a new one.
- Refusals are fixed text with the code `egress_refused`, never the host or what it resolved to.

**Only origin.** Fetch, pull and push go only through the `origin` remote, pinned to the canonical URL
before each call and verified after pinning. Pull fetches origin and merges `origin/<branch>`; push always
pushes to origin by refspec. A branch that tracks another remote, an origin whose effective URL differs, or
any `url.*.insteadOf` / `pushInsteadOf` rewrite in the configuration refuses the operation
(`git_remote_refused`) before anything connects. The first fetch of a new clone is checked the same way, so
a rewrite inherited from the system, global or XDG configuration refuses the clone before it fetches.

**The egress proxy (redirects and DNS).** LibGit2Sharp 0.31 sets libgit2's `follow_redirects` to
"initial" in its own option structures (the managed API has no setting, so `http.followRedirects` in the
repository configuration is never consulted), and libgit2 would resolve and connect on its own. So every
Git network operation runs through a short-lived HTTP CONNECT proxy on loopback, handed to libgit2 as its
proxy:

- it opens a tunnel only to the repository's own host and port; a CONNECT for any other host or port (a
  redirect target) is answered 403 before any connection to it is made;
- it resolves the host once, judges every answer (the repository's private-network opt-in applies; the
  always-refused ranges never pass) and connects to the judged address. libgit2 never resolves the
  destination itself, so a DNS answer that changes after the check (rebinding) cannot move the connection;
- TLS is end to end inside the tunnel: libgit2 still validates the server certificate for the host name.
- libgit2 keeps its connection to the proxy open and writes its next CONNECT into it (for example to follow
  a redirect). The proxy reads the client side of a tunnel record by record (TLS framing), so the next
  request on the same connection is recognized and judged like the first, and refused for another host.

As further layers, the TLS certificate callback refuses any other host, and the credentials callback hands
the token only to `https` on the repository's own host.

**Credentials.** A repository with a linked credential uses it only when the credential exists and is
active, its allowed hosts (`CredentialScope`) cover the repository's canonical host (checked before
anything is decrypted; an unscoped credential covers nothing), it is a `token` credential (or a legacy
`password` credential holding the token), and it decrypts to a value. Anything else fails the operation
(`git_credential_unavailable` or `credential_out_of_scope`); it never falls back to anonymous access. A
repository with no credential runs anonymously. An Admin can detach a credential by sending
`auth_credential_id: null`; omitting the field leaves it alone.

**Working tree.** A path an Operator writes, commits or diffs is refused when it names the `.git` directory
or an alias of it (any letter case, trailing dots or spaces, Unicode format characters such as
zero-width joiners, the NTFS short name `GIT~1`), or uses pathspec syntax (`* ? [ ] :`). Writes are made with
no-follow, root-relative opens on Linux (x64 and arm64): each directory is opened relative to its parent
with `O_NOFOLLOW | O_DIRECTORY`, missing directories are created with `mkdirat`, and the file is opened
with `O_NOFOLLOW | O_CREAT`. A link swapped into the path after the inspection is therefore refused at the
write, not followed. Staging and working-tree diffs list every entry they would read (a named file,
everything under a named directory, or every change) and refuse if any of them passes through or is a link;
entries are then staged or diffed as explicit paths, never as pathspecs. Reading a file reads the object
store and refuses a link entry.

New clones are made by initializing the repository, applying `core.symlinks=false`, `core.hooksPath=/dev/null`
and `http.followRedirects=false`, checking origin as above, then fetching and checking out the default
branch, so links in any branch arrive as plain files. Existing working copies get the same settings on their
next operation. The clone is built in a new staging directory next to the working copy and moved into place
only when complete. A failed clone (a refused origin, a fetch error, a missing branch) removes only that
staging directory. A working copy directory that already holds files but no `.git` is never cloned over or
deleted: the clone is refused and an Admin has to move the files away (or restore `.git`) first.

**Refusals as tool results.** When the agent writes, commits, pulls or checks out through a Git tool, an
operation that did not succeed (a refused path or link, a merge with conflicts, a missing branch) is a failed
tool call: it is reported and audited as a failure, not as a success with `ok: false`. A write or commit that
was asked to push and whose push was refused or failed is a failure as well: the commit stands and its SHA is
returned, together with the push refusal's code. Any other failure once the commit exists (while the push is
prepared, for example a database read or the egress proxy's listener, or while it is sent, an error libgit2
reports such as a refused proxy tunnel) returns the same result with fixed text and `git_error`, so the commit
is never lost from the result and the error's own message (which can name the remote or carry its diagnostics)
is only logged; only the caller's own cancellation propagates as an exception. The Git tool result carries
`git_error` as `code` with no `error_code`, since it is not final. The Git policy refusals are final (they
are not handed to
self-correction, which would write or stage a different file): `git_remote_refused`,
`git_credential_unavailable`, `git_path_refused` (a path naming `.git` or using pathspec syntax) and
`git_path_symlink` (a path through a link in the working tree). Each path refusal carries its own code on
every path that reads the working tree: write, commit and working-tree diff, for a named path and for every
changed entry the operation would read. Workflow `git` steps keep these codes as the step's error code
(also when the step's output is withheld) instead of `bad_input` or `git_rejected`. `git_error` is not one of
them, so a step whose push failed that way stores `git_rejected`, is not retried, and carries the same fixed
text in its error, output and logs. A commit whose push was refused or failed fails the step and is still
recorded as a change: the run counts it in its changed steps,
writes its audit event, leaves it out of the rollback plan and ends `failed`, not `rolled_back`, since the
commit stays in the repository. The same applies when an earlier attempt of a retried step made the change,
and when the step fans out `per_device`: any device the handler measured as changed (a device that failed
after its commit, or a device that succeeded while another failed) marks the failed step as changed. A failed
`subflow` step does the same for its parent run when any step of the child run changed something or failed
after changing something; a nested child passes it up level by level. Only a change the step measured counts
for a snippet step, not the author's declaration; a failed step that changed nothing, and a failed subflow
whose child changed nothing, are recorded with no change.

**Known limits.**

- Hard links: `O_NOFOLLOW` does not apply to a hard link. Git never creates one and the API cannot, so only
  another writer with direct access to the working copy could plant one inside the tree.
- On platforms other than Linux x64/arm64 the write falls back to the inspection-then-write path, which has
  a check-to-use window.
- A same-host redirect is answered by the proxy like any other request to that host (the tunnel is for the
  host, not a path).

## 2. device_ping: inventory only

`device_ping` is autonomous (no confirmation), so it must not be usable as a port scanner.

- The target must be an active inventory device, named by its device name or by its address. An IP
  literal matches a device only when both normalize to the same address (IPv4-mapped IPv6 and the
  shorthand IPv4 forms compare equal).
- The device's address is then judged by the egress address policy. Private ranges (RFC 1918 and
  carrier-grade NAT) are allowed, because that is where devices live. Loopback, link-local, IPv6
  unique-local (`fc00::/7`, which includes `fd00::/8`), metadata and the other always-refused ranges are
  refused, even for a device that is in inventory: a device on an IPv6 unique-local address cannot be
  pinged.
- A device addressed by name is resolved once, every answer is judged, and the socket goes to the
  judged address.
- Inside a workflow run the device must allow the run's environment (`DeviceEnvironmentPolicy`, as
  for `device_connect`). The refusal keeps its `environment_denied` code with fixed text; the device name and
  its allowed environments go to the log only.
- When a literal matched a device by address, the device is loaded again and its address checked again, so
  an inventory edit in between cannot change where the check goes.
- Every refusal about the target returns the same fixed message, before any socket is opened.

## 3. Browser sessions: HttpOnly refresh cookie

The browser no longer stores tokens in `localStorage`. The access token lives in memory only. The
refresh token lives in a cookie that page script cannot read:

```
nashira_refresh=<token>; Path=/api/auth; HttpOnly; SameSite=Strict; Secure (over HTTPS); Expires=<refresh lifetime>
```

`Secure` follows the request scheme, which the backend takes from `X-Forwarded-Proto` only for proxies
listed in `Network:TrustedProxies`. The shipped compose file trusts the frontend's network.

- **Opting in.** A request asks for the cookie session with the header `X-Nashira-Session: cookie`.
  Login then sets the cookie and leaves `refresh_token` out of the JSON body. Refresh reads the cookie,
  rotates it in the cookie and leaves the new token out of the body. Logout revokes the cookie's token
  (and a body token, if one is sent) server-side and clears the cookie.
- **API and CLI clients** keep the body contract unchanged: send `refresh_token` in the body and get the
  new one back in the body. No cookie is read or written for a request without the header, and a token
  in the body always takes the body path.
- **On page load** the console restores the session with one silent refresh. Earlier versions persisted
  both tokens under `localStorage["nashira:auth"]`; the console removes that entry on start, so users
  sign in once after upgrading.

**CSRF.** The cookie authenticates refresh (and, together with the bearer token, logout). The frontend
proxy removes `Origin` and `Referer` before forwarding, so an Origin check on the backend would see
nothing. Instead there are three layers, each sufficient on its own in a current browser:

1. `SameSite=Strict`: the browser does not attach the cookie to requests started by another site.
2. The custom header is required before the cookie is read or written. A cross-site form cannot set
   a header, and a cross-site `fetch` that sets one needs a CORS preflight, which only
   `Cors:AllowedOrigins` pass.
3. `Sec-Fetch-Site`, when the browser sends it, must be `same-origin`. Page script cannot set this
   header, and the proxy forwards it unchanged. A cross-site or same-site request is refused with 403
   `cross_site_request_refused` before the cookie is used.

**Rotation and replay.** Rotation is atomic: the presented token is claimed with one conditional update
(still live, not expired) and its successor is inserted in the same short transaction, so of two concurrent
presentations exactly one mints a successor. The other is answered 401 `refresh_superseded`: nothing is
issued and nothing is revoked. That happens only when both requests read the token while it was live and the
winning rotation's session is still live; a token revoked between the read and the claim without a rotation
(a logout, a password change), or whose successors were revoked since, is answered as a dead session (401
`invalid_credentials`, the cookie is cleared). A token that was already rotated when it was read is replay and
revokes every session of the user, from any address and by any delivery. There is no grace by time, address
or header.

**Several tabs.** Tabs share one cookie, so the console never lets two of them present it at once:

- every request that makes the server set or clear the cookie (sign-in, refresh, sign-out) is serialized
  across tabs with Web Locks where the browser offers it (secure contexts), or otherwise with a short lease
  in localStorage that holds an id and a deadline, no session data. The lease is written for 20 seconds and
  renewed every 5 seconds for as long as the operation runs (a sign-in can take its full request timeout
  after finishing a pending sign-out; that timeout also covers reading the sign-in's answer, so a stalled
  response body cannot hold the lock), so it does not expire under a slow operation; a dead tab's lease
  expires on its own. A tab that cannot get the lease within 60 seconds does not run the operation without
  it: the refresh fails as transient, and a sign-in or sign-out reports that another tab is still busy. A
  browser applies a response's
  `Set-Cookie` before page script sees the response, so a refresh still in flight when another tab signs in
  as someone else would otherwise put the previous account's token back in the jar, and a reload would
  restore the previous account;
- a tab that refreshed or signed in announces its new session over a BroadcastChannel (memory only); a tab
  that was waiting adopts it instead of presenting the cookie again. Each announcement says when its session
  was obtained, and a tab ignores one older than the newest event it accepted (a late announcement cannot
  undo a newer sign-in or sign-out). A newer announcement of the same account whose token the tab does not
  take (its own lasts as long or longer) still counts as accepted, so an older one delivered after it, from
  another account included, is ignored too; only a session actually installed wakes a tab waiting for one;
- a tab answered `refresh_superseded` uses the winner's session when its announcement already arrived while
  the request was on the way, and otherwise waits briefly for it. Without it, the request fails as transient
  and the cookie is not presented again: the winner's rotation may be committed while its `Set-Cookie` is
  still on the way, and presenting the cookie again could present the rotated token (replay).

**Requests across identities.** A request remembers the user and the session generation it was sent under;
after a refresh it is replayed only for the same user in the same generation. A refresh that returns another
account (another tab signed in as someone else) switches the tab to that account and the pending request is
not repeated. A chat turn records its user and generation before it refreshes a token that is about to
expire; if the refresh comes back with another account, the turn is not sent at all (`account_changed`). The
outcome of that proactive refresh is kept: when it was transient the turn is not sent
(`session_unavailable`), and when the server refused the session it is not sent either (`session_expired`),
so a turn never goes out with the expired token only to refresh a second time after the 401. A refused
session (before the turn, or on the refresh after a 401) is then cleared and the user is sent to sign in, as
the API client does for any request, but only while the user and generation are still the ones the turn
started with.

**Refresh outcomes.** A refresh is bounded by a timeout, which also covers reading its body. A server
refusal (401, 400, 403) ends the session; an unreachable server, a 5xx or 429, a timeout or an unresolved
concurrent refresh does not: the request fails and the session is kept. A 401 is a refusal only once its body
was read in full and does not say `refresh_superseded`; a 401 whose body was cut off or timed out may have
been that code, so it is transient too. A page-load restore that failed can be tried again without a reload.

**Sign-out.** Signing out clears the tab's session at once (a refresh still in flight is then discarded),
tells the other tabs, and asks the server, under the same cross-tab lock, to revoke the cookie's token and
every successor a concurrent refresh made from it, and to clear the cookie. Page script cannot delete the
HttpOnly cookie, so until the server confirms, a mark (`nashira:signout-pending`, a random id per sign-out, no
token or identity) stays in localStorage: a reload then retries the sign-out instead of restoring the session,
and the sign-in page says so. The retry checks the mark again once it holds the cross-tab lock: a sign-in in
another tab finishes a pending sign-out before it signs in, and a retry queued before that sign-in must not
revoke the new session. A sign-in reads the mark when it starts (holding the lock), finishes that pending
sign-out first, and on confirmation clears only that mark. A sign-out asked for (in any tab) after the sign-in
started writes a new mark: if it arrived while the older sign-out was being finished, the sign-in sends
nothing; if it arrived while the sign-in request was in flight, the sign-in ends its new session on the
server. Either way nothing is published, the sign-in fails as cancelled, and the newer sign-out is still
carried out rather than reported done on a mark that was cleared under it.
The logout endpoint also accepts the browser session by its cookie alone (with the same CSRF layers as
refresh), without an access token. A body-only logout still needs the access token.

**Known limits.**

- The localStorage lease is best effort. Two tabs that write it at the same moment can both believe they hold
  it, and a browser that throttles a background tab's timers heavily can renew a lease late enough for it to
  expire. In both cases the backend's atomic rotation answers the collision with `refresh_superseded` and
  revokes nothing. Web Locks (any HTTPS deployment) has neither gap.
- When the browser offers neither Web Locks nor a writable localStorage, there is nothing the tabs can share,
  and operations are serialized within each tab only.

## 4. HTTP security headers

Backend responses, set when the response starts (so exception-handler responses carry them too):

| Header | Value |
| --- | --- |
| `X-Content-Type-Options` | `nosniff` |
| `X-Frame-Options` | `DENY` |
| `Referrer-Policy` | `no-referrer` |
| `Permissions-Policy` | `camera=(), microphone=(), geolocation=()` |
| `Content-Security-Policy` | `default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'` for the API; for the Development-only API docs at `/scalar`, a scoped policy: own origin, inline script and style (Scalar's configuration script), no `unsafe-eval` |
| `Strict-Transport-Security` | `max-age=<Security:HstsMaxAgeSeconds>` (default one year), only over HTTPS (directly or via a trusted proxy); 0 turns it off; anything but plain decimal digits up to 2147483647 is the default |

The console's Node entry (`server.js`, the container's command) writes the same baseline headers on every
response before the adapter-node handler runs, so static assets under `/_app/` and the responses SvelteKit
builds itself (trailing-slash redirects, the cross-site form refusal) carry them too. Rendered pages get a
`Content-Security-Policy` from `kit.csp`: a fresh nonce per response for SvelteKit's bootstrap script and the
inline theme script in `app.html`, `script-src 'self'` plus that nonce, `connect-src 'self'`,
`frame-ancestors 'none'` and no `unsafe-eval`. `style-src` keeps `'unsafe-inline'`, because Svelte
transitions, Mermaid diagrams, the environment ribbon and component style attributes add inline styles at
runtime. Proxied backend responses keep the backend's headers; the proxy fills in only missing ones.

**One HSTS policy.** `HSTS_MAX_AGE_SECONDS` (frontend) and `Security:HstsMaxAgeSeconds` (backend) are wired
from one compose variable, `HSTS_MAX_AGE_SECONDS`, and read by the same strict rules (unset or empty: the
default; 0: off; after trimming spaces, tabs and line breaks, only plain ASCII decimal digits up to 2147483647
are read, and anything else, such as `-5`, `0.0`, `0x0`, `1e3` or `2147483648`, is the default on both). On every response the console serves, proxied ones
included, HSTS follows that setting: the backend's own value is replaced, and with 0 none is sent. HTTPS is
decided like adapter-node decides the URL: `ORIGIN`, or `PROTOCOL_HEADER` behind a trusted proxy.

`no-referrer` was chosen over `strict-origin-when-cross-origin`. Nothing in the app relies on a
`Referer`, and the OAuth providers the console sends the browser to do not need one. One side effect:
same-origin POST requests then carry `Origin: null`. That is harmless here, because the CSRF design above
does not rely on `Origin`.

Known limits:

- Responses SvelteKit builds itself (a redirect, the form refusal) carry the baseline headers but no page
  CSP; they are not documents that run script.
- The `/scalar` policy was checked against the shape of the shipped Scalar page (local scripts plus one
  inline configuration script), not in a browser. It is Development-only.

## 5. MCP OAuth callback binding

- The callback route's server id must equal the server id inside the signed `state`. A mismatch
  redirects with `mcp_error=invalid_callback` and leaves the pending authorization alone.
- Every writer of the encrypted auth config replaces it by compare-and-swap (one conditional `UPDATE`): the
  callback, the authorize start, the token service and an admin edit. An admin edit runs that swap and the
  save of its other fields in one transaction, so an edit that fails afterwards (a name taken meanwhile, 409)
  leaves the credentials as they were. So a
  token refresh that read the config before a callback can neither restore the consumed pending fields nor
  overwrite the tokens the callback stored: it merges its tokens into the current config, and only while
  nobody else stored different tokens. A refresh that lands while an authorization is pending keeps it, and
  the callback still completes. An admin edit that loses such a race is refused with 409. The token service
  returns the token it obtained without copying the stored config onto the caller's copy of the server, so a
  later save of that copy (a health check, a sync) cannot write an older config back.
- The pending authorization is claimed before the outbound token exchange; of several concurrent callbacks,
  exactly one exchanges the code. Claiming consumes it: an error callback, a missing code, a failed, refused
  or indeterminate exchange all leave nothing to replay, and a new attempt needs a fresh `oauth/start`.
- `oauth/start` records the initiating admin and a hash of the configuration it was started for (server
  URL, auth type, linked credential, network settings, authorization and token endpoints, client id,
  redirect), inside the encrypted auth config (no migration). The callback refuses if the server is no
  longer authorization-code OAuth or the configuration changed. The final write re-checks, in the same
  statement, that the initiator still exists, is active and is still an admin, and that the server still has
  the URL, linked credential and network settings the callback was checked against, so authority lost or the
  server reconfigured during the exchange installs nothing. A failed callback marks the server
  `needs_authorization` only while its config is still the one that callback claimed, so it cannot downgrade
  a newer successful authorization.
- The authorize start and token renewal are bound to the server configuration too: their writes require, in
  the same statement, the server URL, linked credential, network settings and auth type they ran against. An
  admin edit of those settings leaves the encrypted config unchanged when no authorization is pending, so the
  ciphertext comparison alone would not notice it; with the binding, tokens or discovered endpoints from the
  old configuration are never stored on the new one. When renewal finds the config changed meanwhile, it
  merges its tokens only while the config still describes the same grant: the same stored tokens and
  generation, and the same client id, client secret, token endpoint and scope. A config replaced with another
  client stands.
- The authorization generation changes only when a callback stores its tokens; token refreshes keep it.
  Claiming a pending authorization records the claim separately and leaves the installed grant's generation
  alone, so a token renewal that overlaps a callback that is then denied or fails still stores its rotated
  refresh token. A callback stores its tokens into a config changed meanwhile only while its own claim is
  still the one recorded and the generation is still the one it saw at its claim: an older exchange that
  finishes after a newer claim or a newer completed authorization stores nothing, so the stored grant always
  belongs to the latest authorization.
- An admin change to the server's URL, auth type, linked credential or network settings clears a pending
  authorization, and a client-supplied `auth_config` can never set the pending fields, the authorization
  generation or the claim.
- A pending authorization started before this release has no initiator recorded. It is consumed and
  refused: start the authorization again.
- A stale or replayed state finds no matching pending authorization and changes nothing, so it cannot
  downgrade a healthy server.
