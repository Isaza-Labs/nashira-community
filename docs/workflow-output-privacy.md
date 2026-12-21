# Workflow output privacy

`config_overrides.redact_output` accepts only a JSON boolean. `true` withholds
output, logs and error details. `false` (the default) preserves them **only for
steps that did not receive resolved stored-secret material** (the caller's own session
reference does not count; see below).

A withheld failure reports the error code `output_redacted`, except for decisions the
host makes itself before or instead of running any step code: `secret_access_denied`
and the Python sandbox codes `unsandboxed_admin_required`, `sandbox_not_configured`,
`sandbox_invalid` and `runtime_unavailable`. These keep their code, so a denial can be
told apart from a failure, while the output, logs and error text stay withheld; none
of them is retried. The other host decisions keep their code the same way: the policy
refusals (`policy_blocked`, `environment_denied` and the others `StepOutputPrivacy`
lists), the hub gate's refusals, and the egress refusals `egress_refused` and
`redirect_refused` (a destination the URL guard refused, and a redirect that is never
followed: each has a fixed message and nothing was sent to the refused address). A code
that a handler builds from a script exit, a remote response or a status line (`http_*`,
`script_error`, `timeout`) is always replaced, so a withheld step reports
`output_redacted` for those failures: an `integration_action` or `rest_call` step that
sent a linked credential and got an HTTP 400, 429 or 500 reports `output_redacted`, not
`http_400`, `http_429` or `http_500`.

Withholding keeps the step's retry eligibility as its handler set it, which differs by
handler:

- `integration_action`, and a `rest_call` step that calls a raw URL, mark an HTTP 429 and
  any 5xx retryable.
- A `rest_call` step that runs a catalogued operation marks only a 5xx retryable; its 429
  is not.
- Any other 4xx from the API being called is not retryable.

These are the API's own answers. An OAuth client-credentials grant that fails before the
API is called is not one of them:
- In `integration_action` it reports `auth_failed` and is retryable, whatever the token
  endpoint answered (a 4xx included). Withheld, it reports `output_redacted` and stays
  retryable.
- In a `rest_call` that runs a catalogued operation, a token request that runs out of
  time reports `rest_error`, which is retryable (a timeout, like the API call's own). A
  grant that fails in any other way (the token endpoint answers an error, or its answer
  holds no token) is not caught by the executor: it ends the step as a handler failure
  (`exception`), which is not retryable. Withheld, either reports `output_redacted`, with
  its eligibility unchanged.
- In both, a token endpoint that redirects (`redirect_refused`) or whose address is
  refused (`egress_refused`) is final, and keeps its code.

Eligibility is not a retry by itself: a retryable failure is attempted again only when
the snippet's retry policy allows another attempt and the step is idempotent. The default
policy makes one attempt, so by default nothing is retried.

A snippet that runs once per device (`target_mode: per_device`) applies all of this to
each device on its own: each device's run is withheld, or not, by what that run
received, and its entry in the aggregated output (`devices[i]`) carries the result.
Withholding never changes whether a run succeeded. A withheld run that succeeded keeps
`success: true` with a null `error_code` and its `output` `[redacted]`; a withheld run
that failed has `error_code` `output_redacted` (or its kept host code), and `error` and
`output` `[redacted]`. The node fails only when at least one device's run failed: it then
reports `device_failures`, which is not retryable (each device's own attempts were made
under the retry policy already), its error names the devices that failed, and the
aggregate's `total` and `failed` counts stay visible. When every device's run succeeded,
withheld or not, the node succeeds with `failed: 0`.

Successful resolution of stored material through `ISecretResolver` marks the current
execution as sensitive, including credential usernames/client IDs stored in clear. So
does an OAuth access token that was derived from stored secrets or whose provenance is
unknown, and so does an integration's linked credential once it supplies material to a
request (its password, token or API key, or the client secret an OAuth grant is made with,
read from the credential store, where the method in use sends it and the integration's
inline `auth_config` does not override it; an overridden link is not decrypted and marks
nothing). The entire output of a marked step is replaced by `[redacted]` before run
persistence or downstream template resolution. The same applies to Python's direct
handler path. Reverse/base64, split strings, numeric encodings, property names, printed
text and exceptions do not bypass this boundary. Non-secret sibling steps retain their
output when `redact_output:false`; the flag never authorizes secret disclosure.

The caller's own session reference (`${secret:session:current:jwt}`, which the built-in
`na_*` specs use) is the exception. It lends the caller's bearer to this backend and
reads nothing from the secrets tables, so it does not mark the execution: a step that
resolves only a session reference keeps the output rules it had before, and its output
stays visible with `redact_output:false`. A step that also resolves stored material is
marked, and withheld, like any other.

Arbitrary code with plaintext can encode it in any return field. Nashira cannot
prove that a particular sibling field from that same execution is public. Split
public diagnostics into a separate step that never receives the secret. This is
a deliberate limit: same-execution public fields are withheld too, and downstream
steps cannot consume the withheld data. Unresolved markers remain literal for
authorized callers; unauthorized resolution still stops the step.

This governs workflow result payloads, not arbitrary network/filesystem side
effects or timing/status covert channels. Keep the OS sandbox, secret Admin
authorization and UrlGuard enabled. Existing handler paths that use credentials
directly rather than `ISecretResolver` retain their own security controls; this
change does not redesign those credential-use APIs.

## Upgrade note: OAuth integrations

An integration using the OAuth2 client-credentials method obtains its access token from
the client ID, client secret and token URL in its settings. If any of them is a
stored-secret reference (`${secret:...}`), the token is derived from stored secrets:
reusing it, whether it is obtained now or was already held in memory, requires an
Admin, and a step that used it has its output withheld like any other step that
received resolved secret material. Operators and Viewers get `secret_access_denied`,
which is final and not retried. Integrations whose OAuth settings are literal values
or come from a linked credential keep their authorization (a step that used a linked
credential still has its output withheld); their token requests no
longer follow redirects, so a token endpoint that redirects fails with `redirect_refused`
and has to be configured with its final URL.
