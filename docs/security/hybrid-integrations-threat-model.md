# Hybrid integrations: threat model

## Purpose and scope

This document models the threats to the Hybrid integrations work. That work adds:

- a hub where users connect MCP servers;
- import of OpenAPI documents as tools;
- pasting an `mcp.json` file;
- per-tool grants;
- exact-call approvals for write tools;
- deferred tool-list updates.

The model covers the backend's outbound calls (egress), the stored connection credentials, the tool-call path from the agent and from workflows, and the documents users paste or upload. It is updated with each phase. A phase is not done until a security review by a reviewer other than its implementer has checked the threats that phase touches.

It does not cover the chat front end's own authentication, the LLM providers, or the messaging channels. Those are documented elsewhere.

Status: written for phase P0, which adds groundwork only. That groundwork is pinned egress, address rules, request size limits, a canonical-JSON hash, audit event names, ownership columns and the private-network migration report. Controls marked *(P0)* exist now. Controls marked with a later phase are planned and not yet enforced.

## Assets

| Asset | Why it matters |
|---|---|
| Connection credentials (API keys, bearer tokens, OAuth client secrets and tokens) | Each one is the authority to act in another system. |
| The internal network reachable from the backend (loopback, private ranges, cloud metadata) | An outbound request that can be steered becomes a request from inside the trust boundary (SSRF). |
| Tool calls with side effects (writes and deletes in connected systems) | They act with a real credential, on instructions that may come from untrusted text. |
| The audit trail | It is the record of who allowed what; it must not be skippable or forgeable. |
| Users' private connections ("Only me") | They must not become visible to, or usable by, other users. |

## Actors and trust boundaries

- **Signed-in users** (viewer, operator, admin). They are trusted to act within their role, but not to see or use other users' private connections.
- **The agent (LLM).** Its tool arguments are untrusted. Instructions can reach it from tool results, documents and web content (prompt injection).
- **Remote systems:** MCP servers, REST APIs, OAuth authorization servers. Untrusted. They choose their own tool descriptions, annotations, redirects, DNS answers and responses.
- **Pasted or uploaded documents** (`mcp.json`, OpenAPI). Untrusted input, even when the user pasting them is trusted, because they are often copied from elsewhere.
- **Operators**, who control configuration. They are trusted. Development-only settings are refused in Production.

The main boundaries are:

1. backend to remote system (egress);
2. user to backend (API input);
3. remote content to agent (tool results and descriptions);
4. one user's connections to another's.

## Threats and controls

### T1 Server-side request forgery (SSRF), including DNS rebinding

A URL, base URL, token endpoint or redirect makes the backend connect to loopback, the metadata address, link-local, multicast, a private range it was not allowed, or a host whose DNS answer changes between the check and the connection.

**Controls:**
- *(P0)* Every guarded HTTP client is pinned. At socket time the transport resolves the host once and judges every answer. It connects only to an address it judged, so a second, different DNS answer is never used.
- *(P0)* A failed lookup, an empty answer, or one refused address among several refuses the connection.
- *(P0)* The same address rules are applied before the request (URL check) and at the socket.
- *(P0)* Loopback, link-local and the metadata addresses (`169.254.169.254`, and `100.100.100.200` inside the carrier-grade NAT range), `0.0.0.0/8`, IPv4 multicast, broadcast and `240.0.0.0/4`, the special-use ranges `198.18.0.0/15`, `192.0.0.0/24` and `192.88.99.0/24`, and IPv6 unique-local, link-local, site-local, multicast, IPv4-compatible, 6to4 and Teredo forms are refused whatever the connection's private-network setting is. The rest of `100.64.0.0/10` is private, like RFC 1918.
- *(P0)* Addresses that carry an IPv4 address are judged by the address they carry:
  - IPv4-mapped (`::ffff:a.b.c.d`), IPv4-translated (`::ffff:0:a.b.c.d`) and the NAT64 well-known prefix (`64:ff9b::/96`): by the IPv4 address in the last four bytes.
  - The local-use NAT64 prefix (`64:ff9b:1::/48`): by the IPv4 address read at **every** RFC 6052 position a prefix inside the block can use (lengths 48, 56, 64 and 96; a /32 or /40 prefix is shorter than the block, and inside it those positions hold the block's own fixed bits), whatever the suffix and u-octet bits hold, because the translator reads its own position, may ignore the rest, and which position it uses cannot be known here. The address is accepted only when **none** of the four readings is refused; a reading in `0.0.0.0/8` is refused like any other. A non-zero u-octet (bits 64-71) is refused as malformed. This over-refuses on purpose: the zero padding of a well-formed /48 or /56 embedding, and of the canonical /96 form with a zero operator prefix (`64:ff9b:1::a.b.c.d`), reads as `0.0.0.0/8` at another position, so those forms are refused even for an otherwise allowed address; and an allowed address whose bytes fall in a denied range at another position is refused too (for example `8.10.0.1` at /48 reads `10.0.1.0` at /56). Local-use NAT64 destinations are reachable only when every position reads an allowed address.
  - Any other address in `::/8` (for example the well-known prefix with the IPv4 address at a /48 position) is reserved and refused.
  - Other operator-chosen NAT64 prefixes are not recognised; see the residual risks.
- *(P0)* A refusal is reported with fixed text and the `egress_refused` code, as a final failure that is not retried. It never carries the host, the resolved address or the URL; logs carry a reason category and an id. The framework HttpClient logging on guarded clients and the MCP client library's own logging are both off, because both write the transport exception, whose text names `host:port`.
- *(P0)* Each network policy (public, private, self-call) has its own client and connection pool. A connection opened under a permissive policy is never reused under a strict one.
- *(P0)* MCP OAuth discovery, client registration, token and refresh requests go through the same pinned clients, under the server's own policy.
- *(P0)* Redirects are not followed by guarded clients. A redirect is refused as final whatever its target, also when the check of its target is cut off by a sender's own time budget while the caller is still waiting; that is reported as a refused redirect, never as a timeout to retry. Only the caller's own cancellation stays cancellation.
- *(P0)* Guarded clients do not use an HTTP proxy, which would move the destination lookup out of reach of both checks.
- *(P0)* The development switch that disables these checks is refused at boot in Production.
- *(P0)* The backend's trusted calls to its own API use a separate transport that may reach loopback, but only at the one configured self endpoint.
- *(P4)* Imported OpenAPI connections default to no private network. A private destination needs an explicit, audited approval.
- *(P0 report, later enforcement)* Connections that allow private networks are listed at boot, with whether that was chosen or inherited from the legacy default, so they can be reviewed before any default changes.

### T2 Credential disclosure

A secret appears in an API response, a log line, an exception, an audit record, a pasted-document preview, or the agent's context.

**Controls:**
- Existing: secrets are encrypted at rest and only referenced by name. Responses expose "has credentials", not values. Telemetry redacts secret-named arguments.
- *(P0)* Refusal messages from the pinned connector carry a fixed reason code, never the resolved address or remote-chosen text. The private-network report logs kind, id, name and origin only, never URLs, which can embed secret references.
- *(P0)* Audit event names are defined with the rule that payloads carry hashes and redacted arguments, never secret values or raw pasted text.
- *(P2)* Personal credentials are resolved only for their owner, at call time, and never fall back to a shared credential.
- *(P3)* Values in a pasted `mcp.json` `env` or `headers` are stripped before anything is stored or echoed.

### T3 Unauthorized tool execution

The agent, or text it read, causes a write or delete the user did not intend, or a broad approval is reused for a different call.

**Controls:**
- *(P0)* A canonical JSON hash (RFC 8785) lets an approval be bound to the exact arguments of one call. The same arguments always give the same hash and different arguments a different one. Malformed input is refused rather than normalized.
- *(P1)* Exact-call approvals are one-shot and bound to the user, the conversation or run, the connection, the credential binding, the tool version, the argument hash and an expiry. Name-only approvals no longer cover hub tools.
- *(P1)* Per-tool grants start unticked. Server annotations can raise a tool's risk tier but never lower it.

### T4 Malicious or changed tool descriptions (tool poisoning, rug pull)

A server ships a description that instructs the agent, claims a write tool is read-only, or changes after it was reviewed.

**Controls:**
- *(P5)* Tool lists are pinned per connection. Changes are shown as a diff and take effect only when the owner applies them. Changed tools lose their grants. New destinations stay blocked until approved.
- *(P1/P6)* Descriptions, arguments and results are screened. Results are fenced as untrusted data. Screening that cannot reach a verdict fails closed.

### T5 Hostile documents

A pasted `mcp.json` or uploaded OpenAPI document exhausts resources, smuggles a command, or makes the backend fetch remote references.

**Controls:**
- *(P0)* A request body size limit helper answers 413 before model binding, for declared lengths and chunked bodies alike. Limits: 64 KiB for `mcp.json`, 2 MiB for OpenAPI documents, 16 KiB for commands. Existing endpoints are unchanged.
- *(P3)* `mcp.json` stdio entries are never executed. Shell metacharacters are displayed inertly.
- *(P4)* YAML alias, depth and size limits apply. Only local `$ref` is allowed, and a remote `$ref` is an error.

### T6 Cross-user access to private connections

A user lists, calls, or resolves the credentials of another user's "Only me" connection, or learns that it exists.

**Controls:**
- *(P0)* Ownership and visibility columns exist on MCP servers, integrations and API specs. Existing rows are backfilled as shared, with their creator as owner. New rows default to owner-only only when the hub flag is on. Nothing enforces visibility in P0.
- *(P2)* Authorization runs before any secret or data access. Another user's private connection answers "not found".

### T7 Unbounded waits and resource exhaustion

A remote server never answers, or answers forever, and holds a worker.

**Controls:**
- *(P0)* Every MCP call has one end-to-end deadline that covers building the connection (including OAuth token work), the handshake and the operation. The MCP HTTP clients have a finite timeout as a backstop, replacing an infinite one.
- Existing: MCP result content is truncated, and REST and OAuth calls have per-request timeouts.

### T8 Audit gaps

An action that should be recorded is not, or a record can be altered.

**Controls:**
- Existing: the audit trail is hash-chained and append-only.
- *(P0)* Event names for every Hybrid action are fixed in one place.
- *(P1)* Approval and grant events are written with the required-audit path, so the action fails if its record cannot be written.
- Known limit: the chain is serialized in-process, which supports a single backend replica only.

## Residual risks and open items

- **Pinning fixes the address a connection goes to, not what the remote server does.** A server that changes its behaviour without changing its manifest is caught only by argument and result screening and by approvals.
- **The legacy default for API specs allows private networks.** P0 only reports it. Changing it needs the review step described in the P0 notes, and an explicit opt-in.
- **Guarded clients no longer honour a system HTTP proxy.** A deployment that requires a proxy for outbound traffic needs a deliberate, separately reviewed egress design.
- **NAT64 with an operator-specific prefix is not recognised.** A network that translates through a prefix other than `64:ff9b::/96` or `64:ff9b:1::/48` can spell an internal IPv4 address as a public-looking IPv6 one. The address rules cannot know such a prefix; it would need to be configured.
- **The self-call transport trusts the configured self endpoint.** That endpoint is operator configuration and is covered by T1's boot-time and address rules. Specs that point at it are a later phase's concern.
- **LLM provider and messaging clients are not guarded clients.** Their destinations are operator configuration, outside this model's scope.
