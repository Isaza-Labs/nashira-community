using System.Collections.Concurrent;
using System.Net;
using System.Text;
using LibGit2Sharp;
using LibGit2Sharp.Handlers;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Exceptions;
using nashira_backend.Services.Common;
using nashira_backend.Services.Security;
using nashira_backend.Services.Identity;
using nashira_backend.Services.Net;
using GitRepoEntity = nashira_backend.Data.Models.GitRepository;
// LibGit2Sharp also exports NotFoundException — bind the bare name to ours.
using NotFoundException = nashira_backend.Exceptions.NotFoundException;
using nashira_backend.Services.Settings;

namespace nashira_backend.Services.Git;

// HTTPS+token implementation, adapted from flow-weaver. SSH-key transport is
// deferred: every clone/fetch/push uses the PAT stored in the linked Credential
// row (auth_method "token"; legacy rows kept the PAT in EncryptedPassword).
//
// Egress: repository URLs are stored and used in one canonical https form (GitUrl: no
// user information, IDN host). Every network operation (clone, fetch, pull, push) first
// runs the URL guard on it (RFC 1918 and carrier-grade NAT only with the repository's
// AllowPrivateNetwork) and then a check of its own that the development bypass of the
// guard does not skip (loopback, link-local, metadata and the other always-refused
// ranges). Fetch and push go only through the "origin" remote, pinned to that URL and
// verified after pinning (the first fetch of a clone included); a branch that tracks any
// other remote, or a url.*.insteadOf rewrite, is refused. libgit2 itself connects only to
// GitEgressProxy, a loopback CONNECT proxy for this one operation: it tunnels only to the
// repository's own host and port (so a redirect to another host is refused), resolves the
// host itself, judges every answer and connects to the judged address, so a DNS answer that
// changes after the check (rebinding) cannot move the connection. The TLS certificate
// callback refuses any other host as a further layer. See docs/security/defense-in-depth.md,
// "The egress proxy".
//
// Credentials: a linked credential is sent only to a host its CredentialScope covers,
// checked before anything is decrypted. A linked credential that is missing, inactive,
// unreadable or out of scope fails the operation; it never falls back to anonymous
// access. A repository with no credential linked is public and runs anonymously.
//
// Working tree: a path an operator names must not pass through (or end at) a symbolic
// link or reparse point, must not name the .git directory (or an alias of it), and may
// not use pathspec syntax. Files are written with no-follow, root-relative opens
// (NoFollowFile), so a link swapped in after the inspection is refused, not followed.
// Staging and working-tree diffs check every entry they would read. New clones are
// checked out with core.symlinks=false, so links in the tree arrive as plain files, and
// core.hooksPath points at /dev/null (libgit2 runs no hooks itself; this keeps a later
// git CLI from running any either).
//
// Concurrency: a per-repository SemaphoreSlim serializes index mutations within
// the process. Multiple processes would still race the same checkout — production
// must pin Git work to a single replica until a queued worker exists.
public sealed class GitService : IGitService
{
    private static readonly ConcurrentDictionary<Guid, SemaphoreSlim> Locks = new();

    private readonly AppDbContext _db;
    private readonly ICurrentUser _user;
    private readonly ISecretProtector _crypto;
    private readonly IUrlGuard _urlGuard;
    private readonly IEgressResolver _resolver;
    private readonly ILogger<GitService> _logger;
    private readonly string _gitRoot;
    private readonly long _maxFileBytes;
    private readonly string _defaultAuthorName;
    private readonly string _defaultAuthorEmail;

    public GitService(
        AppDbContext db,
        ICurrentUser user,
        ISecretProtector crypto,
        IUrlGuard urlGuard,
        IConfiguration config,
        AppSettingsProvider settings,
        IHostEnvironment env,
        ILogger<GitService> logger)
        : this(db, user, crypto, urlGuard, config, settings, env, logger, new DnsEgressResolver())
    {
    }

    // Tests replace the resolver used by the always-denied check.
    internal GitService(
        AppDbContext db,
        ICurrentUser user,
        ISecretProtector crypto,
        IUrlGuard urlGuard,
        IConfiguration config,
        AppSettingsProvider settings,
        IHostEnvironment env,
        ILogger<GitService> logger,
        IEgressResolver resolver)
    {
        _resolver = resolver;
        _db = db;
        _user = user;
        _crypto = crypto;
        _urlGuard = urlGuard;
        _logger = logger;
        var configured = config["Git:Root"] ?? "./data/git";
        _gitRoot = Path.IsPathRooted(configured) ? configured : Path.Combine(env.ContentRootPath, configured);
        _maxFileBytes = settings.GetLong("Git:MaxFileBytes", 5 * 1024 * 1024);
        _defaultAuthorName = config["Git:DefaultAuthorName"] ?? "nashira";
        _defaultAuthorEmail = config["Git:DefaultAuthorEmail"] ?? "nashira@localhost";
    }

    // ─── CRUD ───────────────────────────────────────────────────────

    public async Task<ListResponse<GitRepositoryResponse>> ListAsync(int limit, int offset, CancellationToken ct)
    {
        (limit, offset) = Pagination.Clamp(limit, offset);
        var q = _db.GitRepositories.AsNoTracking().Where(r => r.IsActive);
        var total = await q.CountAsync(ct);
        var rows = await q.OrderBy(r => r.Name).Skip(offset).Take(limit).ToListAsync(ct);
        return new ListResponse<GitRepositoryResponse>
        {
            Items = rows.Select(ToResponse).ToList(),
            Total = total,
            Limit = limit,
            Offset = offset,
        };
    }

    public async Task<GitRepositoryResponse> GetAsync(Guid id, CancellationToken ct) =>
        ToResponse(await Require(id, ct));

    public async Task<GitRepositoryResponse> CreateAsync(CreateGitRepository dto, CancellationToken ct)
    {
        var name = (dto.Name ?? string.Empty).Trim();
        var url = (dto.Url ?? string.Empty).Trim();
        if (name.Length == 0) throw new ValidationException("name is required");
        if (url.Length == 0) throw new ValidationException("url is required");
        if (!GitUrl.TryCanonicalize(url, out var canonical, out var host))
            throw new ValidationException(GitUrl.InvalidMessage, GitUrl.InvalidCode);
        url = canonical;
        var allowPrivate = dto.AllowPrivateNetwork ?? false;
        await EnsureUrlAllowedAsync(url, host, allowPrivate, null, ct);

        if (await _db.GitRepositories.AnyAsync(r => r.Name == name && r.IsActive, ct))
            throw new ConflictException("a repository with that name already exists", "git_repo_name_taken");

        if (dto.AuthCredentialId is { } credId)
        {
            var exists = await _db.Credentials.AnyAsync(
                c => c.CredentialId == credId && c.IsActive, ct);
            if (!exists) throw new ValidationException("auth_credential_id not found");
        }

        var now = DateTime.UtcNow;
        var row = new GitRepoEntity
        {
            GitRepositoryId = Guid.NewGuid(),
            Name = name,
            Url = url,
            DefaultBranch = string.IsNullOrWhiteSpace(dto.DefaultBranch) ? "main" : dto.DefaultBranch.Trim(),
            AuthCredentialId = dto.AuthCredentialId,
            Description = dto.Description,
            AllowPrivateNetwork = allowPrivate,
            IsActive = true,
            CreatedAt = now,
            UpdatedAt = now,
        };
        row.LocalPath = ComputeLocalPath(row);
        _db.GitRepositories.Add(row);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("git.repo.created repo_id={RepoId} name={Name} allow_private={AllowPrivate}",
            row.GitRepositoryId, row.Name, row.AllowPrivateNetwork);
        return ToResponse(row);
    }

    public async Task<GitRepositoryResponse> UpdateAsync(Guid id, UpdateGitRepository dto, CancellationToken ct)
    {
        var row = await Require(id, ct);

        // Everything is validated before anything is changed, so a refused update leaves the
        // tracked row as it was.
        string? newUrl = null;
        string? newHost = null;
        if (dto.Url is { } u && u.Trim().Length > 0)
        {
            if (!GitUrl.TryCanonicalize(u, out var canonical, out var host))
                throw new ValidationException(GitUrl.InvalidMessage, GitUrl.InvalidCode);
            // The console form sends the URL with every update. The same URL as stored (in its canonical form)
            // is no change, so withdrawing allow_private_network with the form is not judged as a new URL.
            if (!string.Equals(canonical, row.Url, StringComparison.Ordinal))
            {
                newUrl = canonical;
                newHost = host;
            }
        }
        var effectivePrivate = dto.AllowPrivateNetwork ?? row.AllowPrivateNetwork;
        // Only a change that could widen where the repository connects is judged here: a new URL, or the
        // private-network opt-in being turned on. Withdrawing the opt-in is always allowed, even while the
        // stored URL is private or unreachable; the next network operation is then refused by the guard.
        var widens = newUrl is not null || (effectivePrivate && !row.AllowPrivateNetwork);
        if (widens)
        {
            var url = newUrl ?? row.Url;
            if (!GitUrl.TryCanonicalize(url, out var canonical, out var host))
                throw new ValidationException(GitUrl.InvalidMessage, GitUrl.InvalidCode);
            await EnsureUrlAllowedAsync(canonical, host, effectivePrivate, row.GitRepositoryId, ct);
        }

        // auth_credential_id is tri-state: absent leaves the link alone, null detaches it (the repository
        // becomes public and runs anonymously), a GUID relinks it to an existing active credential.
        var credentialChange = false;
        Guid? newCredential = null;
        switch (dto.AuthCredentialId.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Undefined:
                break;
            case System.Text.Json.JsonValueKind.Null:
                credentialChange = true;
                break;
            default:
                if (dto.AuthCredentialId.ValueKind != System.Text.Json.JsonValueKind.String
                    || !dto.AuthCredentialId.TryGetGuid(out var credId))
                    throw new ValidationException("auth_credential_id must be a GUID or null");
                if (credId != row.AuthCredentialId
                    && !await _db.Credentials.AnyAsync(c => c.CredentialId == credId && c.IsActive, ct))
                    throw new ValidationException("auth_credential_id not found");
                credentialChange = true;
                newCredential = credId;
                break;
        }

        if (dto.Name is { } n && n.Trim().Length > 0) row.Name = n.Trim();
        if (newUrl is not null) row.Url = newUrl;
        row.AllowPrivateNetwork = effectivePrivate;
        if (dto.DefaultBranch is { } b && b.Trim().Length > 0) row.DefaultBranch = b.Trim();
        if (credentialChange) row.AuthCredentialId = newCredential;
        if (dto.Description is not null) row.Description = dto.Description;
        row.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        return ToResponse(row);
    }

    public async Task<GitRepositoryResponse> DeleteAsync(Guid id, CancellationToken ct)
    {
        var row = await Require(id, ct);
        row.IsActive = false;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);

        // Free the per-repo semaphore so it doesn't accumulate for the process
        // lifetime. The on-disk checkout is deliberately left in place so an
        // accidental deregistration is cheap to restore.
        if (Locks.TryRemove(id, out var sem))
        {
            try { sem.Dispose(); } catch { /* concurrent waiters; harmless */ }
        }
        return ToResponse(row);
    }

    // ─── Operations ─────────────────────────────────────────────────

    public Task<GitOpResult> PullAsync(Guid id, string? branch, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            var targetBranch = string.IsNullOrWhiteSpace(branch) ? row.DefaultBranch : branch!;

            await using var call = await remote.PrepareAsync(ct);
            using var repo = new Repository(repoPath);
            RequireOriginOnly(repo, call, targetBranch);
            // Fetched explicitly through origin, then the fetched origin branch is merged. Commands.Pull is
            // not used: it fetches again from whatever remote the branch's upstream names.
            Commands.Fetch(repo, "origin", Array.Empty<string>(), call.FetchOptions(), "fetch from nashira");
            CheckoutOrCreate(repo, targetBranch);

            var mergeResult = MergeFetched(repo, targetBranch, BuildSignature(null, null));

            row.LastFetchedAt = DateTime.UtcNow;
            row.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);

            var status = mergeResult?.Status ?? MergeStatus.UpToDate;
            return new GitOpResult
            {
                Ok = status != MergeStatus.Conflicts,
                Message = status.ToString(),
                CommitSha = mergeResult?.Commit?.Sha,
                Branch = targetBranch,
            };
        });

    public Task<GitOpResult> PushAsync(Guid id, string? branch, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            await using var call = await remote.PrepareAsync(ct);
            using var repo = new Repository(repoPath);
            var targetBranch = string.IsNullOrWhiteSpace(branch)
                ? (repo.Head?.FriendlyName ?? row.DefaultBranch)
                : branch!;
            RequireOriginOnly(repo, call, targetBranch);
            var localBranch = repo.Branches[targetBranch];
            if (localBranch is null)
                return new GitOpResult { Ok = false, Message = $"branch '{targetBranch}' not found locally", Branch = targetBranch };
            try
            {
                var published = PushBranch(repo, localBranch, call.PushOptions());
                return new GitOpResult
                {
                    Ok = true,
                    Message = published ? "pushed and set upstream" : "pushed",
                    Branch = targetBranch,
                    CommitSha = localBranch.Tip.Sha,
                };
            }
            catch (LibGit2SharpException ex)
            {
                _logger.LogWarning(ex, "git.push.failed repo_id={RepoId} branch={Branch}", row.GitRepositoryId, targetBranch);
                return new GitOpResult { Ok = false, Message = $"push failed: {ex.Message}", Branch = targetBranch };
            }
        });

    public Task<GitBranchesResponse> ListBranchesAsync(Guid id, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            await TryFetchAsync(row, repoPath, remote, ct); // best-effort so remote branches show up
            using var repo = new Repository(repoPath);

            var current = repo.Head?.FriendlyName ?? row.DefaultBranch;
            var local = repo.Branches.Where(b => !b.IsRemote).Select(b => b.FriendlyName);
            var remoteBranches = repo.Branches
                .Where(b => b.IsRemote && !b.FriendlyName.EndsWith("/HEAD", StringComparison.Ordinal))
                .Select(b => b.FriendlyName.StartsWith("origin/", StringComparison.Ordinal)
                    ? b.FriendlyName["origin/".Length..]
                    : b.FriendlyName);
            var all = local.Concat(remoteBranches)
                .Where(n => !string.IsNullOrEmpty(n))
                .Distinct(StringComparer.Ordinal)
                .OrderBy(n => n, StringComparer.Ordinal)
                .ToList();
            return new GitBranchesResponse { Current = current, Branches = all };
        });

    public Task<GitOpResult> CheckoutAsync(Guid id, string branch, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            if (string.IsNullOrWhiteSpace(branch))
                throw new ValidationException("branch is required");
            await EnsureClonedAsync(row, repoPath, remote, ct);
            await TryFetchAsync(row, repoPath, remote, ct);
            using var repo = new Repository(repoPath);
            CheckoutOrCreate(repo, branch);
            return new GitOpResult { Ok = true, Message = "checked out", Branch = branch };
        });

    public Task<GitStatusResponse> StatusAsync(Guid id, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            using var repo = new Repository(repoPath);

            // Ignored files are deliberately excluded: they are noise for an agent
            // deciding whether there is anything worth committing.
            var status = repo.RetrieveStatus(new StatusOptions
            {
                IncludeIgnored = false,
                IncludeUntracked = true,
                RecurseUntrackedDirs = true,
            });

            var result = new GitStatusResponse
            {
                Branch = repo.Head?.FriendlyName ?? row.DefaultBranch,
                Staged = status.Where(e => e.State.HasFlag(FileStatus.NewInIndex)
                                        || e.State.HasFlag(FileStatus.ModifiedInIndex)
                                        || e.State.HasFlag(FileStatus.DeletedFromIndex)
                                        || e.State.HasFlag(FileStatus.RenamedInIndex))
                                .Select(e => e.FilePath).OrderBy(p => p).ToList(),
                Modified = status.Where(e => e.State.HasFlag(FileStatus.ModifiedInWorkdir))
                                 .Select(e => e.FilePath).OrderBy(p => p).ToList(),
                Untracked = status.Where(e => e.State.HasFlag(FileStatus.NewInWorkdir))
                                  .Select(e => e.FilePath).OrderBy(p => p).ToList(),
                Missing = status.Where(e => e.State.HasFlag(FileStatus.DeletedFromWorkdir))
                                .Select(e => e.FilePath).OrderBy(p => p).ToList(),
            };
            result.Clean = result.Staged.Count == 0 && result.Modified.Count == 0
                        && result.Untracked.Count == 0 && result.Missing.Count == 0;

            var tracking = repo.Head?.TrackingDetails;
            result.Ahead = tracking?.AheadBy;
            result.Behind = tracking?.BehindBy;

            return result;
        });

    public Task<GitListFilesResponse> ListFilesAsync(Guid id, string? path, string? @ref, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            using var repo = new Repository(repoPath);
            var refName = string.IsNullOrWhiteSpace(@ref) ? (repo.Head?.FriendlyName ?? row.DefaultBranch) : @ref!;
            var commit = ResolveCommit(repo, refName) ?? repo.Head?.Tip;
            if (commit is null)
                return new GitListFilesResponse { Ref = refName, Path = path ?? string.Empty };

            var rel = NormalizePath(path);
            var tree = commit.Tree;
            if (!string.IsNullOrEmpty(rel))
            {
                var node = tree[rel];
                if (node is null || node.TargetType != TreeEntryTargetType.Tree)
                    return new GitListFilesResponse { Ref = refName, Path = rel };
                tree = (Tree)node.Target;
            }

            var entries = tree
                .Where(t => t.TargetType is TreeEntryTargetType.Blob or TreeEntryTargetType.Tree)
                .Select(t => new GitFileEntry
                {
                    Path = string.IsNullOrEmpty(rel) ? t.Name : $"{rel}/{t.Name}",
                    Type = t.TargetType == TreeEntryTargetType.Tree ? "tree" : "blob",
                    Size = t.TargetType == TreeEntryTargetType.Blob ? ((Blob)t.Target).Size : 0,
                })
                .OrderBy(e => e.Type != "tree") // dirs first
                .ThenBy(e => e.Path, StringComparer.Ordinal)
                .ToList();

            return new GitListFilesResponse { Ref = refName, Path = rel, Entries = entries };
        });

    public Task<GitReadFileResponse> ReadFileAsync(Guid id, string path, string? @ref, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            using var repo = new Repository(repoPath);
            var rel = NormalizePath(path);
            if (string.IsNullOrEmpty(rel))
                throw new ValidationException("path is required");

            var refName = string.IsNullOrWhiteSpace(@ref) ? (repo.Head?.FriendlyName ?? row.DefaultBranch) : @ref!;
            var commit = ResolveCommit(repo, refName) ?? repo.Head?.Tip
                ?? throw new ValidationException($"ref '{refName}' not found");
            var entry = commit[rel] ?? throw new NotFoundException($"path '{rel}' not in tree");
            if (entry.TargetType != TreeEntryTargetType.Blob)
                throw new ValidationException($"path '{rel}' is not a file");
            // Read from the object store, never the working tree, so a link cannot redirect the read;
            // a link entry is still refused rather than returned as if it were the file it names.
            if (entry.Mode == Mode.SymbolicLink)
                throw new ValidationException(SymlinkRefusedMessage, SymlinkRefusedCode);

            var blob = (Blob)entry.Target;
            if (blob.Size > _maxFileBytes)
                throw new ValidationException($"file exceeds max size ({_maxFileBytes} bytes)");
            var isBinary = blob.IsBinary;
            string content;
            if (isBinary)
            {
                await using var stream = blob.GetContentStream();
                using var ms = new MemoryStream();
                await stream.CopyToAsync(ms, ct);
                content = Convert.ToBase64String(ms.ToArray());
            }
            else
            {
                content = blob.GetContentText();
            }
            return new GitReadFileResponse
            {
                Path = rel,
                Ref = refName,
                Content = content,
                Size = blob.Size,
                IsBinary = isBinary,
            };
        });

    public Task<GitOpResult> WriteFileAsync(Guid id, GitWriteFileRequest req, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            var rel = NormalizePath(req.Path);
            if (string.IsNullOrEmpty(rel))
                return new GitOpResult { Ok = false, Message = "path is required" };
            if (PathRefusal(rel) is { } pathRefusal)
                return new GitOpResult { Ok = false, Message = pathRefusal, Code = PathRefusedCode };
            if (string.IsNullOrWhiteSpace(req.CommitMessage))
                return new GitOpResult { Ok = false, Message = "commit_message is required" };
            var bytes = Encoding.UTF8.GetByteCount(req.Content ?? string.Empty);
            if (bytes > _maxFileBytes)
                return new GitOpResult { Ok = false, Message = $"content exceeds max size ({_maxFileBytes} bytes)" };

            await EnsureClonedAsync(row, repoPath, remote, ct);
            string commitSha;
            string? branchName;
            using (var repo = new Repository(repoPath))
            {
                if (!string.IsNullOrWhiteSpace(req.Branch))
                    CheckoutOrCreate(repo, req.Branch!);

                var absolute = Path.GetFullPath(Path.Combine(repoPath, rel));
                if (!absolute.StartsWith(Path.GetFullPath(repoPath) + Path.DirectorySeparatorChar, StringComparison.Ordinal)
                    && absolute != Path.GetFullPath(repoPath))
                    return new GitOpResult { Ok = false, Message = "path escapes repository root" };
                // Checked after the branch checkout above, on the tree that will be written to: no segment,
                // the last one included, may be a link or reparse point (fail closed).
                if (WorkingTreeRefusal(repoPath, rel) is { } refusal)
                {
                    _logger.LogWarning("git.write.refused repo_id={RepoId} reason=link_in_path", row.GitRepositoryId);
                    return new GitOpResult { Ok = false, Message = refusal, Code = SymlinkRefusedCode };
                }
                BeforeWorkingTreeWrite?.Invoke(rel);
                // No-follow, root-relative creation and write: a link put in place after the inspection above
                // is refused here instead of followed (NoFollowFile).
                var written = NoFollowFile.Write(repoPath, rel, Encoding.UTF8.GetBytes(req.Content ?? string.Empty));
                if (written != NoFollowFile.Outcome.Written)
                {
                    _logger.LogWarning("git.write.refused repo_id={RepoId} reason={Reason}", row.GitRepositoryId, written);
                    return new GitOpResult
                    {
                        Ok = false,
                        Message = written switch
                        {
                            NoFollowFile.Outcome.Link => SymlinkRefusedMessage,
                            NoFollowFile.Outcome.NotADirectory => PathThroughFileMessage,
                            _ => "the file could not be written",
                        },
                        Code = written is NoFollowFile.Outcome.Link or NoFollowFile.Outcome.NotADirectory ? SymlinkRefusedCode : null,
                    };
                }

                Commands.Stage(repo, rel, new StageOptions { ExplicitPathsOptions = new ExplicitPathsOptions() });
                var status = repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true });
                if (!status.IsDirty)
                    return new GitOpResult { Ok = true, Message = "no changes", Branch = repo.Head?.FriendlyName };

                var sig = BuildSignature(req.AuthorName, req.AuthorEmail);
                var commit = repo.Commit(req.CommitMessage, sig, sig);
                commitSha = commit.Sha;
                branchName = repo.Head?.FriendlyName;
            }

            return req.Push
                ? await PushAfterCommitAsync(row, repoPath, remote, commitSha, branchName, ct)
                : new GitOpResult { Ok = true, Message = "committed", CommitSha = commitSha, Branch = branchName };
        });

    public Task<GitOpResult> CommitAsync(Guid id, GitCommitRequest req, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            if (string.IsNullOrWhiteSpace(req.CommitMessage))
                return new GitOpResult { Ok = false, Message = "commit_message is required" };
            await EnsureClonedAsync(row, repoPath, remote, ct);

            string commitSha;
            string? branchName;
            using (var repo = new Repository(repoPath))
            {
                // The entries staging would actually read (a named file, everything under a named directory,
                // or every change when no paths are named) are listed first and each one is checked; a
                // refusal stages nothing. They are then staged as explicit paths, never as pathspecs.
                List<string>? named = null;
                if (req.Paths is { Count: > 0 })
                {
                    named = req.Paths.Select(NormalizePath).Where(r => !string.IsNullOrEmpty(r)).ToList();
                    foreach (var rel in named)
                        if (PathRefusal(rel) is { } pathRefusal)
                            return new GitOpResult { Ok = false, Message = pathRefusal, Code = PathRefusedCode };
                }
                var (selected, selectionRefusal, selectionCode) = SelectWorkingEntries(repo, repoPath, named);
                if (selectionRefusal is not null)
                    return new GitOpResult { Ok = false, Message = selectionRefusal, Code = selectionCode };
                if (selected.Count > 0)
                    Commands.Stage(repo, selected, new StageOptions { ExplicitPathsOptions = new ExplicitPathsOptions() });

                var status = repo.RetrieveStatus(new StatusOptions { IncludeUntracked = true });
                if (!status.IsDirty)
                    return new GitOpResult { Ok = true, Message = "no changes", Branch = repo.Head?.FriendlyName };

                var sig = BuildSignature(req.AuthorName, req.AuthorEmail);
                var commit = repo.Commit(req.CommitMessage, sig, sig);
                commitSha = commit.Sha;
                branchName = repo.Head?.FriendlyName;
            }

            return req.Push
                ? await PushAfterCommitAsync(row, repoPath, remote, commitSha, branchName, ct)
                : new GitOpResult { Ok = true, Message = "committed", CommitSha = commitSha, Branch = branchName };
        });

    public Task<GitDiffResponse> DiffAsync(Guid id, string? @from, string? to, string? path, CancellationToken ct) =>
        WithRepoAsync(id, ct, async (row, repoPath, remote) =>
        {
            await EnsureClonedAsync(row, repoPath, remote, ct);
            using var repo = new Repository(repoPath);
            Patch? patch;
            string fromRef, toRef;
            if (string.IsNullOrWhiteSpace(@from) && string.IsNullOrWhiteSpace(to))
            {
                fromRef = "HEAD";
                toRef = "WORKING";
                // A working-tree diff reads files: every entry it would read is checked first, as for staging.
                List<string>? named = null;
                if (!string.IsNullOrEmpty(path))
                {
                    var rel = NormalizePath(path);
                    if (string.IsNullOrEmpty(rel)) throw new ValidationException("path is not valid");
                    if (PathRefusal(rel) is { } pathRefusal) throw new ValidationException(pathRefusal, PathRefusedCode);
                    named = [rel];
                }
                var (selected, refusal, refusalCode) = SelectWorkingEntries(repo, repoPath, named);
                if (refusal is not null) throw new ValidationException(refusal, refusalCode!);
                patch = selected.Count == 0
                    ? null
                    : repo.Diff.Compare<Patch>(repo.Head?.Tip?.Tree, DiffTargets.WorkingDirectory, selected, new ExplicitPathsOptions());
            }
            else
            {
                fromRef = string.IsNullOrWhiteSpace(@from) ? "HEAD" : @from!;
                toRef = string.IsNullOrWhiteSpace(to) ? (repo.Head?.FriendlyName ?? row.DefaultBranch) : to!;
                var fromCommit = ResolveCommit(repo, fromRef) ?? throw new ValidationException($"ref '{fromRef}' not found");
                var toCommit = ResolveCommit(repo, toRef) ?? throw new ValidationException($"ref '{toRef}' not found");
                var paths = string.IsNullOrEmpty(path) ? null : new[] { NormalizePath(path) };
                patch = repo.Diff.Compare<Patch>(fromCommit.Tree, toCommit.Tree, paths);
            }
            return await Task.FromResult(new GitDiffResponse
            {
                From = fromRef,
                To = toRef,
                Path = path,
                Patch = patch?.Content ?? string.Empty,
            });
        });

    // ─── helpers ────────────────────────────────────────────────────

    private Task<GitRepoEntity?> Find(Guid id, CancellationToken ct) =>
        _db.GitRepositories.FirstOrDefaultAsync(
            r => r.GitRepositoryId == id && r.IsActive, ct);

    private async Task<GitRepoEntity> Require(Guid id, CancellationToken ct) =>
        await Find(id, ct) ?? throw new NotFoundException("git repository not found");

    private async Task<T> WithRepoAsync<T>(
        Guid id, CancellationToken ct, Func<GitRepoEntity, string, RemoteAccess, Task<T>> body)
    {
        var row = await Require(id, ct);

        var localPath = ComputeLocalPath(row);
        if (row.LocalPath != localPath)
        {
            row.LocalPath = localPath;
            await _db.SaveChangesAsync(ct);
        }

        // Nothing about the remote is resolved here: an operation that only reads the local copy
        // needs neither the network nor the credential. Each network call prepares the remote itself.
        var remote = new RemoteAccess(this, row);
        var sem = Locks.GetOrAdd(row.GitRepositoryId, _ => new SemaphoreSlim(1, 1));
        if (WhileWaitingForLock is { } waiting) await waiting();
        await sem.WaitAsync(ct);
        try
        {
            // Removed while this operation waited its turn: nothing more happens. (The settings each network call
            // uses are read again right before it goes out, see PrepareRemoteAsync.)
            if (!await _db.GitRepositories.AnyAsync(r => r.GitRepositoryId == row.GitRepositoryId && r.IsActive, ct))
                throw new NotFoundException("git repository not found");
            // Older clones were made before the hardened settings existed.
            if (Directory.Exists(Path.Combine(localPath, ".git")))
            {
                using var existing = new Repository(localPath);
                HardenConfig(existing);
            }
            return await body(row, localPath, remote);
        }
        catch (LibGit2SharpException ex)
        {
            _logger.LogWarning(ex, "git.op.failed repo_id={RepoId}", row.GitRepositoryId);
            throw new ValidationException($"git operation failed: {ex.Message}");
        }
        finally
        {
            sem.Release();
        }
    }

    // ─── remote access ──────────────────────────────────────────────

    public const string CredentialUnavailableCode = "git_credential_unavailable";
    public const string CredentialUnavailableMessage =
        "the credential linked to this repository is missing, inactive, unreadable or not usable for Git; "
        + "nothing was sent (a repository with a linked credential never falls back to anonymous access)";
    public const string SymlinkRefusedCode = "git_path_symlink";
    // A path naming the .git directory (or an alias of it) or using pathspec syntax.
    public const string PathRefusedCode = "git_path_refused";
    public const string SymlinkRefusedMessage =
        "path passes through or ends at a symbolic link (or another reparse point) in the working tree; refused";
    public const string PathUnreadableMessage = "path could not be inspected safely in the working tree; refused";
    public const string PathThroughFileMessage = "path passes through a file in the working tree; refused";
    public const string GitDirectoryRefusedMessage = "path may not name the .git directory";
    public const string PathspecRefusedMessage = "path may not contain pathspec characters (* ? [ ] :)";
    public const string RedirectedCredentialMessage =
        "credentials withheld: the remote asked for them on a different host than the repository URL";
    public const string RedirectedHostMessage =
        "connection refused: the remote redirected to a different host than the repository URL";
    public const string RemoteRefusedCode = "git_remote_refused";
    public const string RemoteRefusedMessage =
        "this repository's remote configuration does not match its registered URL (another remote, a rewritten "
        + "URL or a branch that tracks a remote other than origin); nothing was sent";

    // Tests only: called between the working-tree inspection and the write, so a test can swap a path
    // segment for a link in exactly that window.
    internal Action<string>? BeforeWorkingTreeWrite { get; set; }

    // Tests only: called after the operation loaded the repository and before it waits for the per-repository
    // lock, so a test can change the repository's settings while the operation is queued.
    internal Func<Task>? WhileWaitingForLock { get; set; }

    // The way to the remote for one operation. Each network call asks for it right before it goes out,
    // so the URL guard and the credential checks run for every clone, fetch, pull and push.
    private sealed class RemoteAccess(GitService owner, GitRepoEntity row)
    {
        public Task<RemoteCall> PrepareAsync(CancellationToken ct) => owner.PrepareRemoteAsync(row, ct);
    }

    // What one network call carries: the canonical URL, its host, the credentials provider (null for a
    // public repository, which then runs anonymously), and the egress proxy that is libgit2's only way out.
    //
    // Redirects and the destination address: LibGit2Sharp sets libgit2's follow_redirects itself (to
    // "initial"; the managed API cannot change it, and http.followRedirects is then never consulted), so
    // every connection goes through GitEgressProxy instead. The proxy opens a tunnel only to the
    // repository's own host and port, to an address it resolved and judged itself: a redirect to another
    // host is refused at the proxy before any connection to it, and libgit2 never resolves the destination,
    // so a DNS answer that changes after the check cannot redirect the connection. As further layers, the
    // TLS certificate callback refuses any host but the repository's own, and the credentials callback
    // refuses any other host or scheme. http.followRedirects=false is still set (HardenConfig) for any
    // other Git client used on the same working copy.
    internal sealed record RemoteCall(string Url, string Host, CredentialsHandler? Credentials, GitEgressProxy? Proxy)
        : IAsyncDisposable
    {
        public FetchOptions FetchOptions()
        {
            var options = new FetchOptions
            {
                CredentialsProvider = Credentials,
                CertificateCheck = SameHostOnly(Host),
            };
            if (Proxy is not null)
            {
                options.ProxyOptions.ProxyType = ProxyType.Specified;
                options.ProxyOptions.Url = Proxy.Url;
            }
            return options;
        }

        public PushOptions PushOptions()
        {
            var options = new PushOptions
            {
                CredentialsProvider = Credentials,
                CertificateCheck = SameHostOnly(Host),
            };
            if (Proxy is not null)
            {
                options.ProxyOptions.ProxyType = ProxyType.Specified;
                options.ProxyOptions.Url = Proxy.Url;
            }
            return options;
        }

        public ValueTask DisposeAsync() => Proxy?.DisposeAsync() ?? ValueTask.CompletedTask;
    }

    // The certificate decision libgit2 would have made (valid) is kept as it is; a connection to any host
    // but the repository's own is refused on top of it. Returning true would accept an invalid
    // certificate, so true is returned only when libgit2 found it valid.
    internal static CertificateCheckHandler SameHostOnly(string expectedHost) => (_, valid, host) =>
    {
        if (!string.Equals((host ?? string.Empty).Trim('[', ']'), expectedHost, StringComparison.OrdinalIgnoreCase))
            throw new LibGit2SharpException(RedirectedHostMessage);
        return valid;
    };

    // The credential is handed over only for an https URL on the repository's own host.
    internal static CredentialsHandler HostBoundCredentials(string host, string username, string token) => (url, _, _) =>
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
            || !string.Equals(uri.IdnHost.Trim('[', ']'), host, StringComparison.OrdinalIgnoreCase))
            throw new LibGit2SharpException(RedirectedCredentialMessage);
        return new UsernamePasswordCredentials { Username = username, Password = token };
    };

    private async Task<RemoteCall> PrepareRemoteAsync(GitRepoEntity row, CancellationToken ct)
    {
        // The settings a network call goes out with are read from the database right here, not taken from the row
        // the operation loaded: an operation may have waited behind another one on this repository (or run a
        // network call earlier), and an Admin may have withdrawn private-network access, changed the URL or the
        // linked credential, or removed the repository meanwhile. A projection, so the operation's tracked row
        // (and any change it has not saved yet) is left alone.
        var live = await _db.GitRepositories
            .Where(r => r.GitRepositoryId == row.GitRepositoryId && r.IsActive)
            .Select(r => new { r.Url, r.AllowPrivateNetwork, r.AuthCredentialId })
            .FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("git repository not found");

        // A row stored before URLs were canonicalized (user information, another scheme) is refused until
        // an Admin corrects it; a merely non-canonical spelling is used in its canonical form.
        if (!GitUrl.TryCanonicalize(live.Url, out var url, out var host))
        {
            _logger.LogWarning("git.url.refused repo_id={RepoId} reason=not_canonical", row.GitRepositoryId);
            throw new ValidationException(GitUrl.StoredInvalidMessage, GitUrl.InvalidCode);
        }
        await EnsureUrlAllowedAsync(url, host, live.AllowPrivateNetwork, row.GitRepositoryId, ct);
        var credentials = await ResolveCredentialsAsync(row.GitRepositoryId, live.AuthCredentialId, host, ct);
        var proxy = GitEgressProxy.Start(host, new Uri(url).Port, live.AllowPrivateNetwork, _resolver);
        return new RemoteCall(url, host, credentials, proxy);
    }

    // The URL guard on a repository URL, then the destinations that are never allowed, checked here as
    // well so the guard's development bypass (Security:AllowInternalUrls) cannot open them: loopback,
    // link-local, the metadata addresses and the other always-refused ranges (EgressAddressPolicy with
    // private allowed, since the guard already decided private). Fixed text and the egress code on
    // refusal; the reason category in the log with the repository id, never the URL, the host or what it
    // resolved to.
    private async Task EnsureUrlAllowedAsync(string url, string host, bool allowPrivate, Guid? repoId, CancellationToken ct)
    {
        try
        {
            await _urlGuard.EnsureSafeAsync(url, allowPrivate, ct);
        }
        catch (InvalidOperationException ex)
        {
            var refused = EgressRefusedException.FromGuardDenial(ex);
            _logger.LogWarning("git.url.refused repo_id={RepoId} reason={Reason}", repoId, refused.Reason);
            throw new ValidationException($"repository URL rejected: {refused.PublicMessage}", EgressRefusedException.Code);
        }

        string? reason = null;
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            reason = EgressRefusedException.BlockedHostnameReason;
        else
        {
            IPAddress[] answers;
            try
            {
                answers = IPAddress.TryParse(host, out var literal) ? [literal] : await _resolver.ResolveAsync(host, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { answers = []; reason = EgressRefusedException.DnsResolutionFailedReason; }
            if (reason is null && answers.Length == 0) reason = EgressRefusedException.DnsNoAnswerReason;
            foreach (var answer in answers)
            {
                reason ??= EgressAddressPolicy.DenyReason(answer, allowPrivate: true, out _);
                if (reason is not null) break;
            }
        }
        if (reason is not null)
        {
            var refused = new EgressRefusedException(reason);
            _logger.LogWarning("git.url.refused repo_id={RepoId} reason={Reason} check=always_denied", repoId, UrlGuard.Category(reason));
            throw new ValidationException($"repository URL rejected: {refused.PublicMessage}", EgressRefusedException.Code);
        }
    }

    // HTTPS+token. No credential linked: null, and the operation runs anonymously (public repository).
    // A linked credential must exist, be active, cover the repository's host (CredentialScope, checked
    // before anything is decrypted), be a token or password credential and decrypt to something; any
    // other outcome fails closed with fixed text. It never falls back to anonymous or to the process's
    // default credentials.
    private async Task<CredentialsHandler?> ResolveCredentialsAsync(Guid repoId, Guid? credentialId, string host, CancellationToken ct)
    {
        if (credentialId is not { } credId) return null;

        var cred = await _db.Credentials.AsNoTracking().FirstOrDefaultAsync(
            c => c.CredentialId == credId && c.IsActive, ct);
        if (cred is null)
        {
            _logger.LogWarning("git.credential.unavailable repo_id={RepoId} reason=missing", repoId);
            throw new ValidationException(CredentialUnavailableMessage, CredentialUnavailableCode);
        }
        if (!CredentialScope.Permits(cred, host))
        {
            _logger.LogWarning("git.credential.out_of_scope repo_id={RepoId} credential={Credential}",
                repoId, cred.CredentialId);
            throw new ValidationException(
                $"credential '{cred.Name}' may not be sent to this repository: its host is outside the hosts "
                + "an Admin allowed for this credential; nothing was sent",
                CredentialScope.OutOfScopeCode);
        }
        if (cred.AuthMethod is not (Data.Models.Credential.AuthMethodToken or Data.Models.Credential.AuthMethodPassword))
        {
            _logger.LogWarning("git.credential.unavailable repo_id={RepoId} reason=auth_method", repoId);
            throw new ValidationException(CredentialUnavailableMessage, CredentialUnavailableCode);
        }

        // PATs live in EncryptedToken since auth_method 'token' became first-class;
        // fall back to EncryptedPassword for rows created before the migration.
        string? token;
        try
        {
            token = _crypto.Decrypt(cred.EncryptedToken);
            if (string.IsNullOrEmpty(token)) token = _crypto.Decrypt(cred.EncryptedPassword);
        }
        catch (Exception)
        {
            token = null;
        }
        if (string.IsNullOrEmpty(token))
        {
            _logger.LogWarning("git.credential.unavailable repo_id={RepoId} reason=undecryptable", repoId);
            throw new ValidationException(CredentialUnavailableMessage, CredentialUnavailableCode);
        }

        var username = string.IsNullOrWhiteSpace(cred.Username) ? "git" : cred.Username!;
        return HostBoundCredentials(host, username, token);
    }

    // The host a scope is matched against: the canonical host, or null when the URL is not acceptable.
    internal static string? RemoteHost(string? url) =>
        GitUrl.TryCanonicalize(url, out _, out var host) ? host : null;

    // libgit2 connects to the URL of the remote in .git/config, not to the repository row, so the remote is
    // pinned to the canonical URL before every network call (an earlier URL change, or a pushurl, would
    // otherwise send the operation somewhere the guard never looked at).
    internal static void PinOrigin(Repository repo, string url)
    {
        var origin = repo.Network.Remotes["origin"];
        if (origin is null)
        {
            repo.Network.Remotes.Add("origin", url);
            return;
        }
        if (!string.Equals(origin.Url, url, StringComparison.Ordinal)
            || !string.Equals(origin.PushUrl, url, StringComparison.Ordinal))
            repo.Network.Remotes.Update("origin", r =>
            {
                r.Url = url;
                r.PushUrl = url;
            });
    }

    /// <summary>
    /// Pins origin, then verifies the configuration libgit2 will actually use: origin's effective fetch and
    /// push URLs (after any url.*.insteadOf rewriting) equal the canonical URL, redirects are off, and the
    /// branch to be pulled or pushed tracks nothing, or tracks origin. Anything else refuses before a
    /// connection is made.
    /// </summary>
    internal static void RequireOriginOnly(Repository repo, RemoteCall call, string? branchName) =>
        RequireOriginOnly(repo, call.Url, branchName);

    internal static void RequireOriginOnly(Repository repo, string url, string? branchName)
    {
        HardenConfig(repo);
        PinOrigin(repo, url);
        var origin = repo.Network.Remotes["origin"];
        if (origin is null
            || !string.Equals(origin.Url, url, StringComparison.Ordinal)
            || !string.Equals(origin.PushUrl, url, StringComparison.Ordinal))
            throw new ValidationException(RemoteRefusedMessage, RemoteRefusedCode);
        if (repo.Config.Get<string>("http.followRedirects")?.Value is { } follow
            && !string.Equals(follow, "false", StringComparison.OrdinalIgnoreCase))
            throw new ValidationException(RemoteRefusedMessage, RemoteRefusedCode);
        // URL rewriting (url.<base>.insteadOf / pushInsteadOf) at any configuration level would send the
        // operation somewhere other than the URL just checked.
        if (repo.Config.Any(e => e.Key.StartsWith("url.", StringComparison.OrdinalIgnoreCase)
                && (e.Key.EndsWith(".insteadof", StringComparison.OrdinalIgnoreCase)
                    || e.Key.EndsWith(".pushinsteadof", StringComparison.OrdinalIgnoreCase))))
            throw new ValidationException(RemoteRefusedMessage, RemoteRefusedCode);
        if (branchName is not null && repo.Branches[branchName] is { } branch
            && !string.IsNullOrEmpty(branch.RemoteName) && branch.RemoteName != "origin")
            throw new ValidationException(RemoteRefusedMessage, RemoteRefusedCode);
    }

    // Merges what was fetched from origin for this branch into the checked-out branch (fast-forward when
    // possible). Null when origin has no such branch. Only origin's remote-tracking ref is merged, never
    // whatever the branch's own upstream configuration names.
    internal static MergeResult? MergeFetched(Repository repo, string branchName, Signature signature)
    {
        var fetched = repo.Branches[$"origin/{branchName}"];
        return fetched?.Tip is null
            ? null
            : repo.Merge(fetched, signature, new MergeOptions { FastForwardStrategy = FastForwardStrategy.Default });
    }

    // core.symlinks=false: a checkout writes a link in the tree as a plain file holding the link text,
    // so no link appears in the working tree from a branch someone pushed. core.hooksPath=/dev/null:
    // libgit2 runs no hooks, and this keeps a git CLI pointed at the same copy from running any.
    // http.followRedirects=false: libgit2 opens no connection to a redirect target.
    internal static void HardenConfig(Repository repo)
    {
        var cfg = repo.Config;
        if (cfg.Get<bool>("core.symlinks", ConfigurationLevel.Local)?.Value != false)
            cfg.Set("core.symlinks", false, ConfigurationLevel.Local);
        if (cfg.Get<string>("core.hooksPath", ConfigurationLevel.Local)?.Value != "/dev/null")
            cfg.Set("core.hooksPath", "/dev/null", ConfigurationLevel.Local);
        if (cfg.Get<string>("http.followRedirects", ConfigurationLevel.Local)?.Value != "false")
            cfg.Set("http.followRedirects", "false", ConfigurationLevel.Local);
    }

    /// <summary>
    /// A clone in which no network call happens before the hardened settings are in place: the
    /// repository is initialized, configured (HardenConfig), given origin, checked like every later fetch
    /// (RequireOriginOnly: origin's effective URL is the canonical one, and no url.*.insteadOf rewrite
    /// inherited from the system, global or XDG configuration applies), fetched, and the default branch
    /// is then created from origin and checked out. Repository.Clone would fetch before any of the
    /// repository's own settings could be written. <paramref name="beforeOriginCheck"/> is for tests only:
    /// it runs on the new repository right before the check.
    ///
    /// The clone is made in a new staging directory next to <paramref name="path"/>, created by this call
    /// and used by nothing else, and moved into place only once it is complete. On failure only that
    /// staging directory is removed, so the next operation clones again and nothing that was already on
    /// disk is touched. A destination that already holds anything (a working copy whose Git metadata is
    /// missing, say) is never cloned over or deleted: the clone is refused and the files stay as they are.
    /// </summary>
    internal static void CloneHardened(string url, string path, string branch, FetchOptions fetchOptions,
        Action<Repository>? beforeOriginCheck = null)
    {
        var destination = Path.GetFullPath(path);
        if (Directory.Exists(destination) && Directory.EnumerateFileSystemEntries(destination).Any())
            throw new ValidationException(WorkspaceNotEmptyMessage);
        if (File.Exists(destination) || new FileInfo(destination).LinkTarget is not null)
            throw new ValidationException(WorkspaceNotEmptyMessage);

        var parent = Path.GetDirectoryName(destination)!;
        Directory.CreateDirectory(parent);
        var staging = Path.Combine(parent, $".{Path.GetFileName(destination)}.clone-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            Repository.Init(staging);
            using (var repo = new Repository(staging))
            {
                HardenConfig(repo);
                repo.Network.Remotes.Add("origin", url);
                beforeOriginCheck?.Invoke(repo);
                RequireOriginOnly(repo, url, null);
                Commands.Fetch(repo, "origin", Array.Empty<string>(), fetchOptions, "clone from nashira");
                var fetched = repo.Branches[$"origin/{branch}"]
                    ?? throw new ValidationException($"branch '{branch}' was not found on the remote");
                var local = repo.CreateBranch(branch, fetched.Tip);
                repo.Branches.Update(local, b => b.Remote = "origin", b => b.UpstreamBranch = $"refs/heads/{branch}");
                Commands.Checkout(repo, local, new CheckoutOptions { CheckoutModifiers = CheckoutModifiers.Force });
            }

            // An empty destination directory is replaced; a non-recursive delete fails if anything appeared in
            // it meanwhile, and then the clone is refused instead.
            if (Directory.Exists(destination))
            {
                try { Directory.Delete(destination, recursive: false); }
                catch (IOException) { throw new ValidationException(WorkspaceNotEmptyMessage); }
            }
            Directory.Move(staging, destination);
        }
        catch
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { /* best effort */ }
            throw;
        }
    }

    public const string WorkspaceNotEmptyMessage =
        "the repository's working copy directory already holds files but no Git metadata; nothing was cloned or "
        + "deleted. An administrator has to move those files away (or restore the .git directory) first";

    // Unicode format characters that file systems such as HFS+ ignore in names (".g‌it" is .git there).
    private static string WithoutIgnorables(string segment) =>
        new(segment.Where(c => char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray());

    // True when any segment names the .git directory: case-insensitive (case-insensitive file systems),
    // with trailing dots and spaces trimmed and ignorable characters removed (Windows and HFS+ resolve
    // those to .git), or as the NTFS short name GIT~1.
    internal static bool NamesGitDirectory(string rel) =>
        rel.Split('/').Select(seg => WithoutIgnorables(seg).TrimEnd('.', ' ')).Any(seg =>
            seg.Equals(".git", StringComparison.OrdinalIgnoreCase) || seg.Equals("git~1", StringComparison.OrdinalIgnoreCase));

    // The checks every operator-supplied working-tree path gets before it is used: no .git (or alias), no
    // pathspec syntax (a wildcard or magic could select entries nobody inspected).
    internal static string? PathRefusal(string rel)
    {
        if (NamesGitDirectory(rel)) return GitDirectoryRefusedMessage;
        if (rel.IndexOfAny(['*', '?', '[', ']', ':', '\0']) >= 0) return PathspecRefusedMessage;
        return null;
    }

    /// <summary>
    /// The changed working-tree entries an operation would read: all of them, or only those equal to or
    /// under one of <paramref name="named"/>. Every one is checked (no .git, no link anywhere on its path);
    /// one refusal refuses the whole selection, with its code: <see cref="PathRefusedCode"/> for a path naming
    /// .git or using pathspec syntax, <see cref="SymlinkRefusedCode"/> for a path the working tree refuses.
    /// </summary>
    internal static (List<string> Paths, string? Refusal, string? Code) SelectWorkingEntries(Repository repo, string repoPath, IReadOnlyList<string>? named)
    {
        var status = repo.RetrieveStatus(new StatusOptions
        {
            IncludeUntracked = true,
            RecurseUntrackedDirs = true,
            IncludeIgnored = false,
            DisablePathSpecMatch = true,
        });
        var selected = status
            .Where(e => e.State != FileStatus.Unaltered && e.State != FileStatus.Ignored)
            .Select(e => e.FilePath)
            .Where(p => named is null || named.Any(n => p == n || p.StartsWith(n + "/", StringComparison.Ordinal)))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        // A named file that is not a change (or does not exist) still gets its path checked.
        if (named is not null)
            foreach (var n in named)
            {
                if (PathRefusal(n) is { } namedPathRefusal) return ([], namedPathRefusal, PathRefusedCode);
                if (WorkingTreeRefusal(repoPath, n) is { } namedRefusal) return ([], namedRefusal, SymlinkRefusedCode);
            }
        foreach (var p in selected)
        {
            if (PathRefusal(p) is { } refusal) return ([], refusal, PathRefusedCode);
            if (WorkingTreeRefusal(repoPath, p) is { } linkRefusal) return ([], linkRefusal, SymlinkRefusedCode);
        }
        return (selected, null, null);
    }

    /// <summary>
    /// Why <paramref name="rel"/> (already normalized) may not be used in the working tree at
    /// <paramref name="repoPath"/>, or null. Walks every segment from the repository root: a segment that
    /// is a symbolic link or reparse point (a dangling one included, and the last segment included) refuses
    /// the path; a segment that does not exist ends the walk, since everything below it will be created
    /// fresh. Anything that cannot be inspected refuses (fail closed). The repository root itself is not
    /// judged: it is the deployment's directory, not something a commit can create. This is the early,
    /// readable check; the write itself is race-resistant on its own (NoFollowFile).
    /// </summary>
    internal static string? WorkingTreeRefusal(string repoPath, string rel)
    {
        var current = Path.GetFullPath(repoPath);
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);

            string? linkTarget;
            try { linkTarget = new FileInfo(current).LinkTarget; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { linkTarget = null; }
            catch (Exception) { return PathUnreadableMessage; }
            if (linkTarget is not null) return SymlinkRefusedMessage;

            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception) { return PathUnreadableMessage; }
            if ((attributes & FileAttributes.ReparsePoint) != 0) return SymlinkRefusedMessage;
            // A segment before the last must be a directory; anything else cannot be written through.
            if (i < segments.Length - 1 && (attributes & FileAttributes.Directory) == 0) return PathThroughFileMessage;
        }
        return null;
    }

    private async Task EnsureClonedAsync(GitRepoEntity row, string repoPath, RemoteAccess remote, CancellationToken ct)
    {
        if (Directory.Exists(Path.Combine(repoPath, ".git"))) return;

        // Before anything is created on disk: a refused URL or credential leaves no directory behind.
        await using var call = await remote.PrepareAsync(ct);

        _logger.LogInformation("git.clone.start repo_id={RepoId}", row.GitRepositoryId);
        await Task.Run(() => CloneHardened(call.Url, repoPath, row.DefaultBranch, call.FetchOptions()), ct);
        row.LastFetchedAt = DateTime.UtcNow;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
    }

    private static void CheckoutOrCreate(Repository repo, string branchName)
    {
        var local = repo.Branches[branchName];
        if (local is not null)
        {
            Commands.Checkout(repo, local);
            return;
        }
        var remote = repo.Branches[$"origin/{branchName}"];
        if (remote is not null)
        {
            var tracking = repo.CreateBranch(branchName, remote.Tip);
            repo.Branches.Update(tracking,
                b => b.Remote = "origin",
                b => b.UpstreamBranch = $"refs/heads/{branchName}");
            Commands.Checkout(repo, tracking);
            return;
        }
        var fresh = repo.CreateBranch(branchName);
        Commands.Checkout(repo, fresh);
    }

    private static Commit? ResolveCommit(Repository repo, string refName)
    {
        var local = repo.Branches[refName];
        if (local is not null) return local.Tip;
        var remote = repo.Branches[$"origin/{refName}"];
        if (remote is not null) return remote.Tip;
        return repo.Lookup<Commit>(refName); // sha or tag
    }

    private Signature BuildSignature(string? name, string? email)
    {
        var who = string.IsNullOrWhiteSpace(name)
            ? (string.IsNullOrWhiteSpace(_user.Username) ? _defaultAuthorName : _user.Username!)
            : name!;
        var mail = string.IsNullOrWhiteSpace(email) ? _defaultAuthorEmail : email!;
        return new Signature(who, mail, DateTimeOffset.UtcNow);
    }

    private string ComputeLocalPath(GitRepoEntity row) =>
        Path.Combine(_gitRoot, row.GitRepositoryId.ToString("N"));

    /// <summary>
    /// Pushes a local branch, publishing it and recording its upstream the first
    /// time. Returns true when the branch had no upstream and now has one.
    /// </summary>
    /// <remarks>
    /// <c>Network.Push(Branch, …)</c> requires the branch to ALREADY track a
    /// remote one and otherwise throws
    /// <c>"The branch 'x' that you are trying to push does not track an upstream
    /// branch."</c> — so a branch created here could be checked out, written to
    /// and committed, and then never published. Every write to <c>main</c>
    /// worked, which is what made it look like pushing worked at all.
    ///
    /// Pushing by refspec is what <c>git push -u origin &lt;branch&gt;</c> does:
    /// send <c>refs/heads/x:refs/heads/x</c>, then record the upstream so the
    /// next push, the ahead/behind counts and a pull all resolve against it.
    /// </remarks>
    internal static bool PushBranch(Repository repo, Branch localBranch, PushOptions options)
    {
        // Always through origin by refspec: the tracking-branch overload of Network.Push resolves the
        // branch's own remote, which could be one the URL guard never judged.
        var remote = repo.Network.Remotes["origin"]
            ?? throw new ValidationException(
                "this repository has no origin remote configured, so a branch cannot be published");
        if (localBranch.IsTracking)
        {
            if (localBranch.RemoteName != "origin" || string.IsNullOrEmpty(localBranch.UpstreamBranchCanonicalName))
                throw new ValidationException(RemoteRefusedMessage, RemoteRefusedCode);
            repo.Network.Push(remote, $"{localBranch.CanonicalName}:{localBranch.UpstreamBranchCanonicalName}", options);
            return false;
        }

        repo.Network.Push(remote, $"{localBranch.CanonicalName}:{localBranch.CanonicalName}", options);

        // Recorded only after the push succeeds. Writing the upstream first would
        // leave a branch claiming to track something the remote does not have.
        repo.Branches.Update(localBranch,
            b => b.Remote = remote.Name,
            b => b.UpstreamBranch = localBranch.CanonicalName);
        return true;
    }

    // Best-effort fetch for branch listing / checkout. A refusal (URL guard, credential) or a transport
    // failure is logged and skipped, never thrown: the local copy still answers.
    private async Task TryFetchAsync(GitRepoEntity row, string repoPath, RemoteAccess remote, CancellationToken ct)
    {
        try
        {
            await using var call = await remote.PrepareAsync(ct);
            using var repo = new Repository(repoPath);
            RequireOriginOnly(repo, call, null);
            Commands.Fetch(repo, "origin", Array.Empty<string>(), call.FetchOptions(), null);
        }
        catch (DomainException ex)
        {
            _logger.LogDebug("git.fetch.skipped repo_id={RepoId} code={Code}", row.GitRepositoryId, ex.Code);
        }
        catch (LibGit2SharpException ex)
        {
            _logger.LogDebug(ex, "git.fetch.skipped repo_id={RepoId}", row.GitRepositoryId);
        }
    }

    private async Task<GitOpResult> PushCurrentBranchAsync(
        GitRepoEntity row, string repoPath, RemoteAccess remote, CancellationToken ct)
    {
        RemoteCall prepared;
        try
        {
            prepared = await remote.PrepareAsync(ct);
        }
        catch (DomainException ex)
        {
            // The commit stands; only the push was refused, and its reason is fixed text. Its code goes with it.
            return new GitOpResult { Ok = false, Message = ex.Message, Code = ex.Code };
        }
        await using var call = prepared;

        using var repo = new Repository(repoPath);
        var branchName = repo.Head?.FriendlyName ?? string.Empty;
        if (string.IsNullOrEmpty(branchName))
            return new GitOpResult { Ok = false, Message = "no current branch" };
        try
        {
            RequireOriginOnly(repo, call, branchName);
            var localBranch = repo.Branches[branchName] ?? repo.Head;
            // Same rule as PushAsync: a branch created here has no upstream until
            // its first push, and this is the path a write-and-push takes, which
            // is where the failure was actually met.
            var published = PushBranch(repo, localBranch!, call.PushOptions());
            return new GitOpResult { Ok = true, Message = published ? "pushed and set upstream" : "pushed" };
        }
        catch (DomainException ex)
        {
            return new GitOpResult { Ok = false, Message = ex.Message, Code = ex.Code };
        }
        catch (LibGit2SharpException ex)
        {
            // libgit2's own text can carry the remote's URL, host or diagnostics: it is logged, and the result
            // gets the same fixed text and code as any other unexpected failure of this push.
            _logger.LogWarning(ex, "git.push.failed repo_id={RepoId} branch={Branch}", row.GitRepositoryId, branchName);
            return new GitOpResult { Ok = false, Message = PushErrorMessage, Code = PushErrorCode };
        }
    }

    public const string PushErrorCode = "git_error";
    public const string PushErrorMessage = "the push could not be prepared or sent";

    // The push a write or commit asked for, once its commit exists. Whatever goes wrong from here on (the push
    // preparation's database read or egress proxy, the libgit2 push itself) leaves that commit in the repository,
    // so the result keeps its SHA instead of letting the exception erase it: a caller that records changes (a
    // workflow step) must still see that one was made. Only the caller's own cancellation propagates. A policy
    // refusal keeps its own fixed text and code; any other failure (an exception that escapes here, or a libgit2
    // failure PushCurrentBranchAsync caught) returns PushErrorMessage and PushErrorCode, and its exception
    // message is logged, never returned.
    private async Task<GitOpResult> PushAfterCommitAsync(
        GitRepoEntity row, string repoPath, RemoteAccess remote, string commitSha, string? branch, CancellationToken ct)
    {
        GitOpResult push;
        try
        {
            push = await PushCurrentBranchAsync(row, repoPath, remote, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "git.push.failed_after_commit repo_id={RepoId}", row.GitRepositoryId);
            push = new GitOpResult { Ok = false, Message = PushErrorMessage, Code = PushErrorCode };
        }
        return CommittedThenPushed(push, commitSha, branch);
    }

    // A commit that was asked to be pushed. The commit stands either way and its SHA is reported; a refused or
    // failed push makes the whole result a failure (with the refusal's code), since the caller asked for both.
    private static GitOpResult CommittedThenPushed(GitOpResult push, string commitSha, string? branch) => push.Ok
        ? new GitOpResult { Ok = true, Message = "committed · pushed", CommitSha = commitSha, Branch = branch }
        : new GitOpResult
        {
            Ok = false,
            Message = $"committed, but the push failed: {push.Message}",
            CommitSha = commitSha,
            Branch = branch,
            Code = push.Code,
        };

    internal static string NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var p = path.Replace('\\', '/').Trim('/');
        // Reject absolute and traversal fragments outright.
        if (p.Split('/').Any(seg => seg is ".." or "."))
            return string.Empty;
        return p;
    }

    // HTTPS only in v1 — http:// would send the PAT in cleartext; ssh/git:// deferred.
    internal static bool IsAllowedUrl(string url) => GitUrl.TryCanonicalize(url, out _, out _);

    private static GitRepositoryResponse ToResponse(GitRepoEntity r) => new()
    {
        GitRepositoryId = r.GitRepositoryId,
        Name = r.Name,
        // Canonical rows carry no user information; older rows have it removed on the way out.
        Url = GitUrl.WithoutUserInfo(r.Url),
        DefaultBranch = r.DefaultBranch,
        AuthCredentialId = r.AuthCredentialId,
        Description = r.Description,
        AllowPrivateNetwork = r.AllowPrivateNetwork,
        LocalPath = r.LocalPath,
        LastFetchedAt = r.LastFetchedAt,
        CreatedAt = r.CreatedAt,
        UpdatedAt = r.UpdatedAt,
    };
}
