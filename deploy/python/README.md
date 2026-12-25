# deploy/python — SSH runner (netmiko)

Nashira runs multi-vendor SSH through a **Python + netmiko runner** embedded in the
Docker image and invoked by the C# `SshCommandRunner` over a stdin/stdout JSON contract.
There is no pure-.NET equivalent for vendor-aware CLI handling; this mirrors flow-weaver's
approach (see `nashira_refactor.md` §6.2). The runner code was lifted from flow-weaver and
renamed; the two projects share the runner at the design/contract level only, not as a
live dependency.

## Files

- `nashira_ssh_runner.py`  — main runner. Two transports: netmiko (interactive PTY, default)
  and direct-exec (Paramiko `exec_command`, no PTY; auto-selected for `nokia_srl`). SHA256
  host-key pinning, password/key auth, enable mode, ANSI/control-char sanitation, optional
  TextFSM structured output.
- `nashira_ssh_parsers.py` — `device_type` normalization (`VENDOR_ALIASES`) + parser dispatch
  (local TextFSM bundle first, then upstream `ntc-templates`, then generic key-value).
- `nashira_ssh_clean.py`   — separator-line + generic key-value cleaning.
- `ntc_templates_extra/`  — local TextFSM template bundle (walked before upstream).
- `tests/`                — pytest suite for parsers and cleaning (`pytest deploy/python`).

## Invocation contract

The C# side spawns `python3 nashira_ssh_runner.py` and writes one JSON object to stdin.

### Input (stdin)

```json
{
  "host": "10.0.0.1",          "port": 22,
  "username": "netops",
  "password": "…",             "private_key": "-----BEGIN …",
  "key_passphrase": "…",       "enable_secret": "…",
  "device_type": "cisco_ios",  "commands": ["show version"],
  "stop_on_error": true,       "timeout_seconds": 30,
  "use_structured": false,     "preserve_ansi": false,
  "direct_exec": null,         "expected_fingerprint": "SHA256:…"
}
```

`host`, `username`, `commands` (non-empty) are required; at least one of `password` /
`private_key` must be present. `timeout_seconds` is clamped to `[5, 300]`.

### Output (stdout, exit 0)

```json
{
  "results": [
    { "command": "show version", "output": "…", "output_raw": "…",
      "parsed": null, "parser_used": null, "template_name": null,
      "elapsed_ms": 412, "ok": true, "error": null }
  ],
  "device_type": "cisco_ios", "device_type_resolved_from": null,
  "vendor": "cisco", "host_key_fingerprint": "SHA256:…",
  "device_type_fallback": null
}
```

### Exit codes (fatal errors: empty stdout, message on stderr)

| Code | Meaning |
|------|---------|
| 0 | Success (per-command failures are reported inside `results[].ok`) |
| 1 | Input parse error (invalid JSON, empty `commands`, missing required field) |
| 2 | Authentication failed |
| 3 | Connection timeout (TCP/SSH handshake) |
| 4 | Host-key mismatch (`expected_fingerprint` did not match) |
| 5 | Unexpected connect failure (unsupported device_type, I/O) |
| 99 | Unhandled runner exception (traceback on stderr) |

## C# side

- `Services/Ssh/SshCommandRunner` spawns the runner, writes the payload, reads stdout/stderr,
  enforces a `timeout_seconds + 30s` process deadline, and parses the result. It receives
  already-decrypted credentials; it never touches the database.
- `DeviceConnectHandler` (agent tool `device_connect`) resolves the device from inventory,
  decrypts the stored credential via `ISecretProtector`, and calls the runner.

Config keys (with defaults):

- `Python:Executable`   — `python3`
- `Python:SshRunnerPath` — `/usr/local/lib/nashira_python/nashira_ssh_runner.py`

## Runtime (hybrid .NET + Python image)

The image installs `python3 + pip` and the exact set pinned in `requirements.txt`:

```
pip3 install --no-cache-dir --break-system-packages --ignore-installed \
  --require-hashes --only-binary :all: --no-deps -r requirements.txt && pip3 check
```

then copies the runner + helpers to `/usr/local/lib/` and sets `PYTHONPATH`. For the
**air-gapped** tier these dependencies are vendored (wheels) so the image builds and runs
without internet.

That install is the **system** environment. Admins can define others under
**Admin → Python environments** — each a requirements list (and optionally a Python
version) that the backend builds at runtime with `uv` (copied into the image, pinned) into
`/app/pyenv/envs/<name>`, with `UV_CACHE_DIR` on the same volume. A device can pick one for
its SSH sessions: the runner is then started with that environment's interpreter, and
`PYTHONPATH` still points here so the sibling modules import.

Why: paramiko 5 removed the `ssh-rsa` host key algorithm, so a device that offers nothing
else (Extreme EXOS on OpenSSH 8.1) fails with
`Incompatible ssh peer (no acceptable host key)`. The seeded `ssh-legacy` environment pins
`netmiko>=4,<5`, `paramiko>=3.5,<5`, `textfsm>=1.1`, `ntc-templates>=4` and is the SSH
fallback: a session failing with that error is retried once under it, and the output says
so (`python_environment`, `ssh_env_fallback`, `ssh_env_fallback_error`).

The runner works under paramiko 3, 4 and 5: `_load_pkey` no longer names `paramiko.DSSKey`
(removed in 4.0) directly, which used to break every key-based credential.

## Hashed requirements

`requirements.txt` pins every package the runner needs, transitive dependencies included, and
lists the sha256 of every file PyPI publishes for each pinned version (all wheels and the
sdist). The image installs it with `--require-hashes` (a downloaded file whose hash is not
listed fails the build), `--only-binary :all:` (wheels only, so no package build code runs)
and `--no-deps` (nothing outside the list is installed); `pip3 check` then fails the build if
the list is missing a dependency. Because every published file is hashed, the same file
verifies on linux/amd64, linux/arm64 and any other platform pip selects a wheel for.

`pylock.toml` ([PEP 751](https://peps.python.org/pep-0751/)) is generated from the same pins
and names every file that can be installed on Python 3.12 or later, with its hash.
`SupplyChainPinningTests` reads both files: every file in `pylock.toml` must be hashed in
`requirements.txt` (which may also hash wheels for older Pythons, since uv lists every file
on the index), and each package must have a hashed wheel for CPython 3.12 on manylinux
x86_64 and aarch64.

Regenerate both after changing a pin, from `deploy/python/` with [uv](https://docs.astral.sh/uv/):

```sh
# 1. The pins only, one name==version per line. Edit versions here.
grep -E '^[A-Za-z0-9]' requirements.txt | sed 's/ *\\$//' > pins.in
# 2. Re-hash every pinned version and keep the header comment.
{ grep '^#' requirements.txt
  uv pip compile pins.in --generate-hashes --universal --python-version 3.12 \
    --no-deps --no-header --no-annotate --quiet
} > requirements.new && mv requirements.new requirements.txt
# 3. List every file of every pin, by name.
uv pip compile pins.in --universal --python-version 3.12 --no-deps --no-header --quiet \
  --format pylock.toml -o pylock.toml
rm pins.in
```

Run against unchanged files, this reproduces both byte for byte. When a new version brings in a
new dependency, add its pin to `pins.in` too: `--no-deps` installs only what is listed.

Dependabot (the `pip` entry in `.github/dependabot.yml`) bumps one pin per pull request and
rewrites that pin's `--hash` lines with the hashes of every file PyPI publishes for the new
version. It does not update `pylock.toml`, add new transitive dependencies or re-pin the others.
On such a pull request `SupplyChainPinningTests` fails until both files are regenerated with
the commands above, and a bump that needs a new dependency also fails the image build at
`pip3 check`.
