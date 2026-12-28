using System.Net;
using System.Text;
using System.Text.Json;
using LibGit2Sharp;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.Db;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Exceptions;
using nashira_backend.Services.Git;
using nashira_backend.Services.Net;
using nashira_backend.Services.Security;
using nashira_backend.Services.Settings;
using CredentialEntity = nashira_backend.Data.Models.Credential;
using GitRepoEntity = nashira_backend.Data.Models.GitRepository;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// GitService egress, credential scope and working-tree hardening.
//
//   - The URL guard runs on create, update and before every network operation (clone, fetch/pull, push):
//     loopback, link-local and metadata destinations are always refused, private ones only without the
//     repository's allow_private_network opt-in.
//   - A linked credential is checked against its scope before it is decrypted, and a missing, inactive,
//     unreadable or out-of-scope credential fails closed instead of falling back to anonymous access.
//   - A path that passes through or ends at a symbolic link, or names .git, is refused before anything
//     is written, and a checkout no longer materializes links from the tree.
//
// Nothing here reaches a real remote: refusals happen before libgit2 is called, and the paths that do
// reach libgit2 use a .test host name that libgit2 cannot resolve (the guard's resolver is a fake).
public sealed partial class GitServiceHardeningTests : IDisposable
{
    private const string PublicHost = "git.example.test";
    private const string IntranetHost = "intranet.example.test";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "nashira-git-hardening-" + Guid.NewGuid().ToString("N"));
    private readonly string _gitRoot;
    private readonly string _outside;
    private readonly AppDbContext _db;
    private readonly string _dbName = $"git-hardening-{Guid.NewGuid()}";
    private readonly RecordingGuard _guard;
    private readonly CountingProtector _protector = new();

    public GitServiceHardeningTests()
    {
        _gitRoot = Path.Combine(_root, "checkouts");
        _outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(_gitRoot);
        Directory.CreateDirectory(_outside);
        _db = OtherDb();
        _guard = new RecordingGuard(new UrlGuard(new ConfigurationBuilder().Build(), NullLogger<UrlGuard>.Instance, Resolve));
    }

    // Another context on the same database: what a concurrent request (an Admin's edit) would use.
    private AppDbContext OtherDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_dbName).Options);

    public void Dispose()
    {
        _db.Dispose();
        try
        {
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetAttributes(f, FileAttributes.Normal);
            Directory.Delete(_root, recursive: true);
        }
        catch { /* best effort */ }
    }

    // Any other *.example.test name is public; anything else does not resolve.
    private static IPAddress[] Resolve(string host) => host switch
    {
        IntranetHost => [IPAddress.Parse("10.0.0.5")],
        _ when host.EndsWith(".example.test", StringComparison.OrdinalIgnoreCase) => [IPAddress.Parse("203.0.113.10")],
        _ => throw new System.Net.Sockets.SocketException(11001),
    };

    private GitService Service(IUrlGuard? guard = null, IEgressResolver? resolver = null,
        Microsoft.Extensions.Logging.ILogger<GitService>? logger = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Git:Root"] = _gitRoot })
            .Build();
        var settings = new AppSettingsProvider(
            new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
            config, NullLogger<AppSettingsProvider>.Instance);
        return new GitService(_db, new HardeningTestUser(), _protector, guard ?? _guard, config, settings,
            new TestEnv(_root), logger ?? NullLogger<GitService>.Instance, resolver ?? new FakeResolver());
    }

    // The resolver the always-denied check uses: the same answers as the guard's.
    private sealed class FakeResolver : IEgressResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct) => Task.FromResult(Resolve(host));
    }

    private GitRepoEntity AddRow(string url, bool allowPrivate = false, Guid? credentialId = null, string branch = "master")
    {
        var row = new GitRepoEntity
        {
            GitRepositoryId = Guid.NewGuid(),
            Name = "repo-" + Guid.NewGuid().ToString("N")[..8],
            Url = url,
            DefaultBranch = branch,
            AllowPrivateNetwork = allowPrivate,
            AuthCredentialId = credentialId,
            IsActive = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        _db.GitRepositories.Add(row);
        _db.SaveChanges();
        return row;
    }

    private string LocalPath(GitRepoEntity row) => Path.Combine(_gitRoot, row.GitRepositoryId.ToString("N"));

    private CredentialEntity AddCredential(string? allowedHosts, string authMethod = CredentialEntity.AuthMethodToken,
        bool active = true, string? token = "ghp-not-a-real-token")
    {
        var cred = new CredentialEntity
        {
            CredentialId = Guid.NewGuid(),
            Name = "git-cred",
            Type = "git_token",
            AuthMethod = authMethod,
            EncryptedToken = token is null ? null : Encoding.UTF8.GetBytes(token),
            AllowedHosts = allowedHosts,
            IsActive = active,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        _db.Credentials.Add(cred);
        _db.SaveChanges();
        return cred;
    }

    // A bare "remote" on disk with one commit on master, and the working copy GitService would have cloned,
    // placed where GitService looks for it, so no clone over the network is needed.
    private string PreClone(GitRepoEntity row, Action<Repository>? seedExtra = null)
    {
        var bare = Path.Combine(_root, "remote-" + row.GitRepositoryId.ToString("N") + ".git");
        Repository.Init(bare, isBare: true);
        var seed = Path.Combine(_root, "seed-" + row.GitRepositoryId.ToString("N"));
        Repository.Init(seed);
        using (var repo = new Repository(seed))
        {
            repo.Network.Remotes.Add("origin", "file://" + bare);
            Commit(repo, "README.md", "base");
            seedExtra?.Invoke(repo);
            foreach (var b in repo.Branches.Where(b => !b.IsRemote).ToList())
                repo.Network.Push(repo.Network.Remotes["origin"], $"{b.CanonicalName}:{b.CanonicalName}");
        }
        Repository.Clone("file://" + bare, LocalPath(row));
        return LocalPath(row);
    }

    private static void Commit(Repository repo, string file, string content)
    {
        var path = Path.Combine(repo.Info.WorkingDirectory, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        Commands.Stage(repo, file);
        var who = new LibGit2Sharp.Signature("QA", "qa@example.test", DateTimeOffset.UtcNow);
        repo.Commit($"write {file}", who, who);
    }

    private static bool IsLink(string path) => new FileInfo(path).LinkTarget is not null;

    private string OutsideFile(string name = "target.txt", string content = "original")
    {
        var p = Path.Combine(_outside, name);
        File.WriteAllText(p, content);
        return p;
    }

    // ── create / update ────────────────────────────────────────────────────

    [Theory]
    [InlineData("https://127.0.0.1/r.git")]
    [InlineData("https://localhost/r.git")]
    [InlineData("https://[::1]/r.git")]
    [InlineData("https://169.254.169.254/r.git")]
    [InlineData("https://[fe80::1]/r.git")]
    [InlineData("https://100.100.100.200/r.git")]
    [InlineData("https://10.0.0.5/r.git")]
    [InlineData("https://192.168.1.20/r.git")]
    [InlineData("https://[fd00::5]/r.git")]
    [InlineData("https://" + IntranetHost + "/r.git")]
    public async Task Create_refuses_loopback_metadata_and_private_urls_without_the_opt_in(string url)
    {
        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().CreateAsync(new CreateGitRepository { Name = "r", Url = url }, default));

        Assert.Equal(EgressRefusedException.Code, ex.Code);
        Assert.DoesNotContain("10.0.0.5", ex.Message);
        Assert.DoesNotContain("169.254", ex.Message);
        Assert.Empty(_db.GitRepositories);
    }

    [Theory]
    [InlineData("https://10.0.0.5/r.git")]
    [InlineData("https://" + IntranetHost + "/r.git")]
    public async Task Create_allows_a_private_url_only_with_the_opt_in(string url)
    {
        var res = await Service().CreateAsync(
            new CreateGitRepository { Name = "r", Url = url, AllowPrivateNetwork = true }, default);

        Assert.True(res.AllowPrivateNetwork);
        Assert.True(_db.GitRepositories.Single().AllowPrivateNetwork);
        Assert.Contains(_guard.Calls, c => c.Url == url && c.AllowPrivate);
    }

    [Theory]
    [InlineData("https://127.0.0.1/r.git")]
    [InlineData("https://localhost/r.git")]
    [InlineData("https://[::1]/r.git")]
    [InlineData("https://169.254.169.254/r.git")]
    [InlineData("https://[fe80::1]/r.git")]
    [InlineData("https://100.100.100.200/r.git")]
    [InlineData("https://[fd00::5]/r.git")]      // IPv6 unique-local is always refused, opt-in or not
    [InlineData("https://0x7f.1/r.git")]         // alternate spelling of loopback
    [InlineData("https://2130706433/r.git")]     // and another
    public async Task Create_with_the_opt_in_still_refuses_loopback_link_local_and_metadata(string url)
    {
        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().CreateAsync(
            new CreateGitRepository { Name = "r", Url = url, AllowPrivateNetwork = true }, default));
        Assert.Equal(EgressRefusedException.Code, ex.Code);
        Assert.Empty(_db.GitRepositories);
    }

    [Fact]
    public async Task Create_defaults_to_no_private_network_and_accepts_a_public_url()
    {
        var res = await Service().CreateAsync(
            new CreateGitRepository { Name = "r", Url = $"https://{PublicHost}/r.git" }, default);
        Assert.False(res.AllowPrivateNetwork);
        Assert.Contains(_guard.Calls, c => !c.AllowPrivate);
    }

    [Fact]
    public async Task Update_to_a_metadata_url_is_refused_and_leaves_the_row_as_it_was()
    {
        var row = AddRow($"https://{PublicHost}/r.git");

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().UpdateAsync(row.GitRepositoryId,
            new UpdateGitRepository { Url = "https://169.254.169.254/latest/meta-data", AllowPrivateNetwork = true }, default));

        Assert.Equal(EgressRefusedException.Code, ex.Code);
        var stored = await _db.GitRepositories.AsNoTracking().SingleAsync();
        Assert.Equal($"https://{PublicHost}/r.git", stored.Url);
        Assert.False(stored.AllowPrivateNetwork);
    }

    [Fact]
    public async Task Update_judges_the_url_with_the_new_opt_in()
    {
        var row = AddRow("https://10.0.0.5/r.git", allowPrivate: true);

        // Withdrawing the opt-in is always allowed, even while the URL is private; the next network
        // operation is then refused.
        var withdrawn = await Service().UpdateAsync(row.GitRepositoryId,
            new UpdateGitRepository { AllowPrivateNetwork = false }, default);
        Assert.False(withdrawn.AllowPrivateNetwork);
        Assert.False((await _db.GitRepositories.AsNoTracking().SingleAsync(r => r.GitRepositoryId == row.GitRepositoryId)).AllowPrivateNetwork);
        var pull = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));
        Assert.Equal(EgressRefusedException.Code, pull.Code);

        // A private URL without the opt-in is refused; with it, accepted.
        var other = AddRow($"https://{PublicHost}/r.git");
        await Assert.ThrowsAsync<ValidationException>(() => Service().UpdateAsync(other.GitRepositoryId,
            new UpdateGitRepository { Url = $"https://{IntranetHost}/r.git" }, default));
        var ok = await Service().UpdateAsync(other.GitRepositoryId,
            new UpdateGitRepository { Url = $"https://{IntranetHost}/r.git", AllowPrivateNetwork = true }, default);
        Assert.True(ok.AllowPrivateNetwork);
    }

    [Fact]
    public async Task Update_refuses_a_credential_that_does_not_exist()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        await Assert.ThrowsAsync<ValidationException>(() => Service().UpdateAsync(row.GitRepositoryId,
            new UpdateGitRepository { AuthCredentialId = JsonSerializer.SerializeToElement(Guid.NewGuid()) }, default));
        Assert.Null((await _db.GitRepositories.AsNoTracking().SingleAsync()).AuthCredentialId);
    }

    [Fact]
    public async Task Update_can_detach_a_credential_and_leaves_it_alone_when_absent()
    {
        var cred = AddCredential(PublicHost, active: false);
        var row = AddRow($"https://{PublicHost}/r.git", credentialId: cred.CredentialId);

        // Absent: unchanged (even though the credential is inactive and would not be accepted anew).
        await Service().UpdateAsync(row.GitRepositoryId, new UpdateGitRepository { Description = "x" }, default);
        Assert.Equal(cred.CredentialId, (await _db.GitRepositories.AsNoTracking().SingleAsync()).AuthCredentialId);

        // Explicit null: detached; the repository is public and runs anonymously.
        var detached = await Service().UpdateAsync(row.GitRepositoryId, JsonSerializer.Deserialize<UpdateGitRepository>(
            """{"auth_credential_id":null}""")!, default);
        Assert.Null(detached.AuthCredentialId);
        Assert.Null((await _db.GitRepositories.AsNoTracking().SingleAsync()).AuthCredentialId);

        await Assert.ThrowsAsync<ValidationException>(() => Service().UpdateAsync(row.GitRepositoryId,
            JsonSerializer.Deserialize<UpdateGitRepository>("""{"auth_credential_id":"not-a-guid"}""")!, default));
    }

    // ── network operations ─────────────────────────────────────────────────

    [Theory]
    [InlineData("https://10.0.0.5/r.git", false)]
    [InlineData("https://" + IntranetHost + "/r.git", false)]
    [InlineData("https://127.0.0.1/r.git", true)]
    [InlineData("https://169.254.169.254/r.git", true)]
    public async Task Clone_is_refused_before_anything_is_created_on_disk(string url, bool allowPrivate)
    {
        // A row stored before the guard existed (or edited in the database) is judged again at use.
        var row = AddRow(url, allowPrivate);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));

        Assert.Equal(EgressRefusedException.Code, ex.Code);
        Assert.False(Directory.Exists(LocalPath(row)));
        Assert.Contains(_guard.Calls, c => c.Url == url && c.AllowPrivate == allowPrivate);
    }

    [Fact]
    public async Task Fetch_and_push_on_an_existing_clone_are_refused_for_a_private_url_without_the_opt_in()
    {
        var row = AddRow("https://10.0.0.5/r.git", branch: "master");
        var local = PreClone(row);
        var svc = Service();

        var pull = await Assert.ThrowsAsync<ValidationException>(() => svc.PullAsync(row.GitRepositoryId, null, default));
        Assert.Equal(EgressRefusedException.Code, pull.Code);
        var push = await Assert.ThrowsAsync<ValidationException>(() => svc.PushAsync(row.GitRepositoryId, null, default));
        Assert.Equal(EgressRefusedException.Code, push.Code);

        // A write that asks to push commits locally, keeps the commit, and fails with the refused push's code and
        // fixed text: the caller asked for both.
        var write = await svc.WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "notes.txt", Content = "x", CommitMessage = "add", Push = true }, default);
        Assert.False(write.Ok);
        Assert.NotNull(write.CommitSha);
        Assert.Equal(EgressRefusedException.Code, write.Code);
        Assert.Contains("push failed: repository URL rejected", write.Message);
        Assert.DoesNotContain("10.0.0.5", write.Message);
        using (var committed = new Repository(local))
            Assert.Equal(write.CommitSha, committed.Head.Tip.Sha);

        // Listing branches still answers from the local copy; the best-effort fetch was skipped.
        var branches = await svc.ListBranchesAsync(row.GitRepositoryId, default);
        Assert.Contains("master", branches.Branches);

        // The remote was never re-pointed at the refused URL.
        using var repo = new Repository(local);
        Assert.StartsWith("file://", repo.Network.Remotes["origin"].Url);
    }

    [Fact]
    public async Task Private_url_with_the_opt_in_passes_the_guard_and_then_meets_the_credential_check()
    {
        // The linked credential does not exist: the guard passed (allowPrivate=true), and the operation then
        // fails closed on the credential, without trying anonymous access.
        var row = AddRow("https://10.0.0.5/r.git", allowPrivate: true, credentialId: Guid.NewGuid());

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));

        Assert.Equal(GitService.CredentialUnavailableCode, ex.Code);
        Assert.Contains(_guard.Calls, c => c.AllowPrivate);
        Assert.False(Directory.Exists(LocalPath(row)));
    }

    [Fact]
    public async Task Metadata_url_with_the_opt_in_is_refused_on_push_of_an_existing_clone()
    {
        var row = AddRow("https://169.254.169.254/r.git", allowPrivate: true);
        PreClone(row);
        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PushAsync(row.GitRepositoryId, null, default));
        Assert.Equal(EgressRefusedException.Code, ex.Code);
    }

    // ── credential scope, no anonymous fallback ────────────────────────────

    [Fact]
    public async Task A_credential_out_of_scope_is_refused_before_it_is_decrypted()
    {
        var cred = AddCredential(allowedHosts: "other.example.test");
        var row = AddRow($"https://{PublicHost}/r.git", credentialId: cred.CredentialId);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));

        Assert.Equal(CredentialScope.OutOfScopeCode, ex.Code);
        Assert.Equal(0, _protector.Decrypts);
        Assert.False(Directory.Exists(LocalPath(row)));
    }

    [Fact]
    public async Task An_unscoped_credential_is_refused_like_an_out_of_scope_one()
    {
        var cred = AddCredential(allowedHosts: null);
        var row = AddRow($"https://{PublicHost}/r.git", credentialId: cred.CredentialId);
        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));
        Assert.Equal(CredentialScope.OutOfScopeCode, ex.Code);
        Assert.Equal(0, _protector.Decrypts);
    }

    [Fact]
    public async Task Missing_inactive_unreadable_and_non_git_credentials_fail_closed_with_no_anonymous_fallback()
    {
        var inactive = AddCredential(PublicHost, active: false);
        var empty = AddCredential(PublicHost, token: null);
        var key = AddCredential(PublicHost, authMethod: CredentialEntity.AuthMethodKey);
        foreach (var credId in new Guid?[] { Guid.NewGuid(), inactive.CredentialId, empty.CredentialId, key.CredentialId })
        {
            var row = AddRow($"https://{PublicHost}/r.git", credentialId: credId);
            var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));
            Assert.Equal(GitService.CredentialUnavailableCode, ex.Code);
            Assert.False(Directory.Exists(LocalPath(row)));
        }
    }

    [Fact]
    public async Task A_credential_that_throws_on_decrypt_fails_closed()
    {
        var cred = AddCredential(PublicHost);
        var row = AddRow($"https://{PublicHost}/r.git", credentialId: cred.CredentialId);
        _protector.Throw = true;

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));

        Assert.Equal(GitService.CredentialUnavailableCode, ex.Code);
        Assert.False(Directory.Exists(LocalPath(row)));
    }

    [Fact]
    public async Task A_credential_in_scope_and_a_public_repository_both_get_past_the_checks_to_the_transport()
    {
        // Both reach libgit2, which cannot resolve the .test host: the failure is the transport's, not a
        // refusal by the guard or the credential checks.
        var cred = AddCredential(PublicHost);
        var scoped = AddRow($"https://{PublicHost}/r.git", credentialId: cred.CredentialId);
        var ex1 = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(scoped.GitRepositoryId, null, default));
        Assert.Equal("validation_error", ex1.Code);
        Assert.StartsWith("git operation failed", ex1.Message);
        Assert.Equal(1, _protector.Decrypts);

        var anonymous = AddRow($"https://{PublicHost}/r.git");
        var ex2 = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(anonymous.GitRepositoryId, null, default));
        Assert.Equal("validation_error", ex2.Code);
    }

    // ── redirects ──────────────────────────────────────────────────────────

    [Fact]
    public void The_certificate_callback_refuses_any_host_but_the_repository_host_and_keeps_libgit2s_verdict()
    {
        var check = GitService.SameHostOnly(PublicHost);
        Assert.True(check(null!, true, PublicHost));
        Assert.True(check(null!, true, "GIT.EXAMPLE.TEST"));
        Assert.False(check(null!, false, PublicHost));   // an invalid certificate stays invalid
        var ex = Assert.Throws<LibGit2SharpException>(() => check(null!, true, "elsewhere.example.test"));
        Assert.Equal(GitService.RedirectedHostMessage, ex.Message);
        Assert.Throws<LibGit2SharpException>(() => check(null!, true, "10.0.0.5"));

        var v6 = GitService.SameHostOnly(GitService.RemoteHost("https://[2001:db8::5]/r.git")!);
        Assert.True(v6(null!, true, "[2001:db8::5]"));
    }

    [Fact]
    public void Pin_origin_points_the_remote_and_its_push_url_at_the_repository_url()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        using var repo = new Repository(local);
        repo.Network.Remotes.Update("origin", r => r.PushUrl = "https://elsewhere.example.test/x.git");

        GitService.PinOrigin(repo, row.Url);

        Assert.Equal(row.Url, repo.Network.Remotes["origin"].Url);
        Assert.Equal(row.Url, repo.Network.Remotes["origin"].PushUrl);
    }

    // ── working tree: links and .git ───────────────────────────────────────

    [Fact]
    public async Task A_symlinked_file_is_refused_and_its_target_outside_is_unchanged()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var target = OutsideFile();
        File.CreateSymbolicLink(Path.Combine(local, "link.txt"), target);

        var res = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "link.txt", Content = "overwritten", CommitMessage = "m" }, default);

        Assert.False(res.Ok);
        Assert.Equal(GitService.SymlinkRefusedMessage, res.Message);
        Assert.Equal("original", File.ReadAllText(target));
    }

    [Fact]
    public async Task A_symlinked_directory_is_refused_for_existing_and_new_files()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var target = OutsideFile();
        Directory.CreateSymbolicLink(Path.Combine(local, "dir"), _outside);
        var svc = Service();

        var existing = await svc.WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "dir/target.txt", Content = "overwritten", CommitMessage = "m" }, default);
        var fresh = await svc.WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "dir/sub/new.txt", Content = "planted", CommitMessage = "m" }, default);

        Assert.False(existing.Ok);
        Assert.False(fresh.Ok);
        Assert.Equal("original", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(_outside, "sub", "new.txt")));
        Assert.False(Directory.Exists(Path.Combine(_outside, "sub")));
    }

    [Fact]
    public async Task A_dangling_symlink_is_refused_and_creates_nothing_outside()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var wouldBe = Path.Combine(_outside, "planted.txt");
        File.CreateSymbolicLink(Path.Combine(local, "dangling.txt"), wouldBe);

        var res = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "dangling.txt", Content = "planted", CommitMessage = "m" }, default);

        Assert.False(res.Ok);
        Assert.False(File.Exists(wouldBe));
    }

    [Theory]
    [InlineData(".git/config")]
    [InlineData(".GIT/config")]
    [InlineData("sub/.git/hooks/pre-commit")]
    [InlineData(".git")]
    public async Task Paths_into_the_git_directory_are_refused(string path)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        const string Planted = "[remote \"origin\"]\n\turl = https://planted.example.test/x.git";

        var res = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = path, Content = Planted, CommitMessage = "m" }, default);

        Assert.False(res.Ok);
        Assert.Equal(GitService.GitDirectoryRefusedMessage, res.Message);
        Assert.DoesNotContain("planted.example.test", File.ReadAllText(Path.Combine(local, ".git", "config")));
        Assert.False(File.Exists(Path.Combine(local, "sub", ".git", "hooks", "pre-commit")));
    }

    [Fact]
    public async Task Commit_refuses_named_paths_through_a_link_and_stages_nothing()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        OutsideFile();
        Directory.CreateSymbolicLink(Path.Combine(local, "dir"), _outside);
        File.WriteAllText(Path.Combine(local, "ok.txt"), "fine");

        var res = await Service().CommitAsync(row.GitRepositoryId,
            new GitCommitRequest { CommitMessage = "m", Paths = ["ok.txt", "dir/target.txt"] }, default);

        Assert.False(res.Ok);
        using var repo = new Repository(local);
        Assert.DoesNotContain(repo.RetrieveStatus(), e => e.State.HasFlag(FileStatus.NewInIndex));
    }

    [Fact]
    public async Task Reading_a_committed_link_is_refused()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row, seed =>
        {
            var link = Path.Combine(seed.Info.WorkingDirectory, "link");
            File.CreateSymbolicLink(link, OutsideFile("link-target.txt"));
            Commands.Stage(seed, "link");
            var who = new LibGit2Sharp.Signature("QA", "qa@example.test", DateTimeOffset.UtcNow);
            seed.Commit("add link", who, who);
        });

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().ReadFileAsync(row.GitRepositoryId, "link", null, default));
        Assert.Equal(GitService.SymlinkRefusedCode, ex.Code);
    }

    [Fact]
    public async Task Checking_out_a_branch_with_a_link_writes_a_plain_file_and_hooks_are_disabled()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row, seed =>
        {
            var master = seed.Head;
            var branch = seed.CreateBranch("links");
            Commands.Checkout(seed, branch);
            File.CreateSymbolicLink(Path.Combine(seed.Info.WorkingDirectory, "evil"), _outside);
            Commands.Stage(seed, "evil");
            var who = new LibGit2Sharp.Signature("QA", "qa@example.test", DateTimeOffset.UtcNow);
            seed.Commit("add link", who, who);
            Commands.Checkout(seed, master);
        });

        var res = await Service().CheckoutAsync(row.GitRepositoryId, "links", default);

        Assert.True(res.Ok);
        var evil = Path.Combine(local, "evil");
        Assert.True(File.Exists(evil));
        Assert.False(IsLink(evil));
        using var repo = new Repository(local);
        Assert.False(repo.Config.Get<bool>("core.symlinks", ConfigurationLevel.Local)!.Value);
        Assert.Equal("/dev/null", repo.Config.Get<string>("core.hooksPath", ConfigurationLevel.Local)!.Value);

        // And writing through it is still refused: it is a file now, but a write under it is not a path.
        var write = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "evil/x.txt", Content = "x", CommitMessage = "m" }, default);
        Assert.False(write.Ok);
        Assert.False(File.Exists(Path.Combine(_outside, "x.txt")));
    }

    [Fact]
    public void Working_tree_refusal_walks_every_segment()
    {
        var repo = Path.Combine(_root, "plain");
        Directory.CreateDirectory(Path.Combine(repo, "a", "b"));
        Directory.CreateSymbolicLink(Path.Combine(repo, "a", "b", "c"), _outside);

        Assert.Null(GitService.WorkingTreeRefusal(repo, "a/b/new.txt"));
        Assert.Null(GitService.WorkingTreeRefusal(repo, "x/y/z.txt"));
        Assert.Equal(GitService.SymlinkRefusedMessage, GitService.WorkingTreeRefusal(repo, "a/b/c"));
        Assert.Equal(GitService.SymlinkRefusedMessage, GitService.WorkingTreeRefusal(repo, "a/b/c/d/e.txt"));
        Assert.True(GitService.NamesGitDirectory(".git/config"));
        Assert.True(GitService.NamesGitDirectory("x/.Git/HEAD"));
        Assert.False(GitService.NamesGitDirectory(".github/workflows/ci.yml"));
        Assert.False(GitService.NamesGitDirectory("docs/.gitignore"));
    }

    // ── doubles ────────────────────────────────────────────────────────────

    private sealed record GuardCall(string Url, bool AllowPrivate);

    private sealed class RecordingGuard(IUrlGuard inner) : IUrlGuard
    {
        public List<GuardCall> Calls { get; } = [];

        public void EnsureSafe(string url, bool allowPrivate = false)
        {
            Calls.Add(new GuardCall(url, allowPrivate));
            inner.EnsureSafe(url, allowPrivate);
        }

        public Task EnsureSafeAsync(string url, bool allowPrivate, CancellationToken ct)
        {
            EnsureSafe(url, allowPrivate);
            return Task.CompletedTask;
        }
    }

    private sealed class CountingProtector : ISecretProtector
    {
        public int Decrypts { get; private set; }
        public bool Throw { get; set; }
        public byte[]? Encrypt(string? value) => value is null ? null : Encoding.UTF8.GetBytes(value);

        public string? Decrypt(byte[]? value)
        {
            Decrypts++;
            if (Throw) throw new System.Security.Cryptography.CryptographicException("bad key ring");
            return value is null ? null : Encoding.UTF8.GetString(value);
        }
    }

    private sealed class TestEnv(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "nashira-tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
