# syntax=docker/dockerfile:1.7@sha256:a57df69d0ea827fb7266491f2813635de6f17269be881f696fbfdf2d83dda33e

# nashira backend — API only. The SvelteKit frontend is its own service/image
# (see deploy/Dockerfile.frontend + the `frontend` service in docker-compose.yml).
# Base images carry the tag (tracked by Dependabot) and the multi-arch index digest.
FROM mcr.microsoft.com/dotnet/sdk:10.0@sha256:20ea3ff66cb468380b277c332b64cf816a385e44179a11f43fbd9385de4b0f60 AS build
WORKDIR /src

COPY nashira_backend/nashira_backend.csproj nashira_backend/packages.lock.json nashira_backend/
RUN dotnet restore nashira_backend/nashira_backend.csproj --locked-mode

COPY nashira_backend/ nashira_backend/
RUN dotnet publish nashira_backend/nashira_backend.csproj \
    -c Release --no-restore -o /app/publish /p:UseAppHost=false

FROM mcr.microsoft.com/dotnet/aspnet:11.0@sha256:7307feb1b08419ff3d001b9f0280fbc090f5ec31f8de3caddac5b460e9e284a9 AS runtime
WORKDIR /app

# Hybrid .NET + Python image. Python backs the multi-vendor SSH runner (netmiko);
# see deploy/python/README.md. iputils-ping is a diagnostic for operators (the
# workflow `ping` snippet is a TCP connect and needs no ICMP).
#
# The package ships /usr/bin/ping with the file capability cap_net_raw=ep. Compose
# runs the backend with every capability dropped and no-new-privileges, and the
# kernel refuses to exec a file whose effective capability bit names a capability
# it cannot grant (EPERM before ping even starts). Copying the binary drops the
# capability (cp does not carry extended attributes), so ping runs unprivileged and
# uses an ICMP datagram socket, which the kernel allows for any group inside
# net.ipv4.ping_group_range (Docker sets it to all groups per container). The python
# check fails the build if the capability is still there.
#
# fonts-dejavu-core is for PDF exports. QuestPDF bundles Lato and its own native
# renderer, so a PDF builds without it — but with no monospace font on the image the
# code blocks in a report fall back to a proportional face, and pasted CLI output
# loses the column alignment that made it worth pasting. ~1.5 MB for that.
#
# openssh-client and sshpass are the runtime dependencies of an ansible_playbook step's password login:
# Ansible's default `ssh` connection plugin runs the OpenSSH client and, for a password, hands it over
# through sshpass (on a file descriptor, never the command line). ansible-core itself comes from the
# Python environment the snippet names; these system tools cannot.
RUN apt-get update \
 && apt-get install -y --no-install-recommends python3 python3-pip iputils-ping fonts-dejavu-core \
      openssh-client sshpass \
 && rm -rf /var/lib/apt/lists/* \
 && cp /usr/bin/ping /usr/bin/ping.nocap \
 && mv -f /usr/bin/ping.nocap /usr/bin/ping \
 && chmod 0755 /usr/bin/ping \
 && python3 -c "import os, sys; sys.exit('security.capability' in os.listxattr('/usr/bin/ping'))"

# netmiko/paramiko back the SSH runner. Pinned to netmiko 4.x. This is the "system"
# Python environment — what every execution uses unless an admin points it at another.
# requirements.txt pins every package, transitive ones included, with sha256 hashes:
# --require-hashes refuses any file whose hash is not listed, --only-binary :all: installs
# wheels only (no sdist build code runs), and --no-deps installs exactly the listed set.
# pip check then fails the build if that set is missing a dependency.
COPY deploy/python/requirements.txt /usr/local/lib/nashira_python/requirements.txt
RUN pip3 install --no-cache-dir --break-system-packages --ignore-installed \
      --require-hashes --only-binary :all: --no-deps \
      -r /usr/local/lib/nashira_python/requirements.txt \
 && pip3 check

# uv builds the Python environments admins define under Admin → Python environments
# (each with its own exact pins) when runtime provisioning is enabled. Static binaries
# copied from the official image, pinned to an exact release and its multi-arch index digest.
COPY --from=ghcr.io/astral-sh/uv:0.13.8@sha256:5cc1805e2426484abca4ad46ea783bab281fdb225fd82d8ce6d66a81254bac85 /uv /uvx /usr/local/bin/

# The `ssh-legacy` environment, pre-built: paramiko 4.0.0 for devices that only offer the
# ssh-rsa host key paramiko 5 removed. It is the SSH fallback, so it has to work with
# runtime provisioning off. Built here from requirements-ssh-legacy.txt with the same rules
# as the system install (every package pinned with sha256 hashes, wheels only, exactly the
# listed set, pip check), using the image's python3 and no interpreter download.
#
# It lives outside /app/pyenv on purpose: that path is the backend_pyenv volume, and Docker
# copies image content into a named volume only the first time an EMPTY volume is mounted,
# so an existing deployment would never see it there. Root-owned and read-only to `app`. At
# startup the backend points /app/pyenv/envs/ssh-legacy at it and marks the row ready
# (PythonEnvironmentSeeder.AdoptPrebuiltAsync). The marker file is written last: its
# presence means the install and the check completed.
COPY deploy/python/requirements-ssh-legacy.txt /usr/local/lib/nashira_python/requirements-ssh-legacy.txt
RUN uv venv /opt/nashira/python-envs/ssh-legacy --python /usr/bin/python3 --relocatable \
      --no-config --no-python-downloads --no-cache \
 && pip3 --python /opt/nashira/python-envs/ssh-legacy/bin/python install --no-cache-dir \
      --ignore-installed --require-hashes --only-binary :all: --no-deps \
      -r /usr/local/lib/nashira_python/requirements-ssh-legacy.txt \
 && pip3 --python=/opt/nashira/python-envs/ssh-legacy/bin/python check \
 && cp /usr/local/lib/nashira_python/requirements-ssh-legacy.txt \
      /opt/nashira/python-envs/ssh-legacy/.nashira-requirements.txt

# SSH runner + helpers (nashira_ssh_runner.py + parsers/clean + ntc_templates_extra),
# lifted from flow-weaver. Imported as sibling modules via PYTHONPATH.
COPY deploy/python/ /usr/local/lib/nashira_python/
ENV PYTHONPATH=/usr/local/lib/nashira_python

# Every directory a named volume mounts over has to exist in the IMAGE and be owned
# by `app`. Docker seeds a fresh volume from whatever is at the mount point, and
# creates the mount point as root when nothing is there — leaving a root-owned volume
# the non-root process cannot write to.
#
#   /app/keyring    data-protection keys
#   /app/pyenv/site pip packages the provisioner installs
#   /app/pyenv/envs Python environments the uv builder builds (+ uv-cache, python)
#   /app/data/git   repository checkouts (Git:Root = ./data/git, relative to /app)
#
# This was written for pyenv and git was left out of it, so every clone failed with a
# permission error and the git screen had never worked.
#
# Only those mount points belong to `app`. The application itself (the published
# binaries, Skills/, Specs/, KnowledgeSeed/) stays root-owned and read-only to the
# process, so even with a writable root filesystem the backend cannot rewrite its own
# code or prompts; compose also runs it with read_only: true. Built-in skill edits are
# stored in the database, never in Skills/. /home/app is the app user's HOME, where
# compose mounts a small tmpfs.
RUN mkdir -p /app/keyring /app/pyenv/site /app/pyenv/envs /app/pyenv/uv-cache /app/pyenv/python \
      /app/data/git /home/app \
 && chown -R app:app /app/keyring /app/pyenv /app/data/git /home/app
COPY --from=build /app/publish ./

ENV ASPNETCORE_URLS=http://+:8080 \
    ASPNETCORE_ENVIRONMENT=Production \
    DataProtection__KeyRingPath=/app/keyring \
    Python__PackagesDir=/app/pyenv \
    UV_CACHE_DIR=/app/pyenv/uv-cache \
    UV_PYTHON_INSTALL_DIR=/app/pyenv/python \
    DOTNET_RUNNING_IN_CONTAINER=true

USER app
EXPOSE 8080
ENTRYPOINT ["dotnet", "nashira_backend.dll"]
