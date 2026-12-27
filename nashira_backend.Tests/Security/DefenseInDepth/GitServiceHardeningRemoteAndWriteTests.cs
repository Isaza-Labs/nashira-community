using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using LibGit2Sharp;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Exceptions;
using nashira_backend.Services.Git;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// Origin-only fetch and push (the first fetch of a clone included), redirects not followed at all, one canonical
// URL form, race-resistant writes and full coverage of staging and working-tree diffs, Git refusals reported as
// failed tool calls, and the guard's development bypass.
public sealed partial class GitServiceHardeningTests
{
    // ── origin only (pull, push) ────────────────────────────────────────────

    private string AddMirrorRemote(string local)
    {
        var mirror = Path.Combine(_root, "mirror-" + Guid.NewGuid().ToString("N") + ".git");
        Repository.Init(mirror, isBare: true);
        using var repo = new Repository(local);
        repo.Network.Remotes.Add("mirror", "file://" + mirror);
        return mirror;
    }

    [Fact]
    public async Task A_branch_that_tracks_another_remote_is_refused_for_pull_and_push()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        AddMirrorRemote(local);
        using (var repo = new Repository(local))
            repo.Branches.Update(repo.Branches["master"], b => b.Remote = "mirror", b => b.UpstreamBranch = "refs/heads/master");

        var pull = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, "master", default));
        var push = await Assert.ThrowsAsync<ValidationException>(() => Service().PushAsync(row.GitRepositoryId, "master", default));

        Assert.Equal(GitService.RemoteRefusedCode, pull.Code);
        Assert.Equal(GitService.RemoteRefusedCode, push.Code);
    }

    [Fact]
    public async Task A_url_rewrite_in_the_configuration_is_refused()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        using (var repo = new Repository(local))
            repo.Config.Set($"url.https://elsewhere.example.test/.insteadOf", $"https://{PublicHost}/", ConfigurationLevel.Local);

        var pull = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));
        Assert.Equal(GitService.RemoteRefusedCode, pull.Code);

        var write = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "a.txt", Content = "x", CommitMessage = "m", Push = true }, default);
        Assert.False(write.Ok);
        Assert.NotNull(write.CommitSha);
        Assert.Equal(GitService.RemoteRefusedCode, write.Code);
        Assert.Contains("push failed", write.Message);

        // A commit that asks to push: the same.
        File.WriteAllText(Path.Combine(local, "b.txt"), "y");
        var commit = await Service().CommitAsync(row.GitRepositoryId,
            new GitCommitRequest { CommitMessage = "m2", Push = true }, default);
        Assert.False(commit.Ok);
        Assert.NotNull(commit.CommitSha);
        Assert.NotEqual(write.CommitSha, commit.CommitSha);
        Assert.Equal(GitService.RemoteRefusedCode, commit.Code);
        Assert.Equal(GitToolSupportFinal(commit), GitService.RemoteRefusedCode);
    }

    private static string? GitToolSupportFinal(GitOpResult result)
    {
        var tool = nashira_backend.Services.Ai.Tools.Handlers.Git.GitToolSupport.Op(result);
        Assert.True(tool.TryGetProperty("error", out _));
        Assert.Equal(result.CommitSha, tool.GetProperty("commit_sha").GetString());
        return tool.TryGetProperty("error_code", out var code) ? code.GetString() : null;
    }

    [Fact]
    public void Push_goes_through_origin_by_refspec_even_for_a_tracking_branch()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        using var repo = new Repository(local);
        Commit(repo, "more.txt", "more");

        Assert.False(GitService.PushBranch(repo, repo.Branches["master"], new PushOptions()));
        var bare = new Repository(repo.Network.Remotes["origin"].Url.Replace("file://", string.Empty));
        Assert.Equal(repo.Head.Tip.Sha, bare.Branches["master"].Tip.Sha);

        // Tracking a remote other than origin: refused, nothing pushed there.
        var mirror = AddMirrorRemote(local);
        using var repo2 = new Repository(local);
        repo2.Branches.Update(repo2.Branches["master"], b => b.Remote = "mirror", b => b.UpstreamBranch = "refs/heads/master");
        var ex = Assert.Throws<ValidationException>(() => GitService.PushBranch(repo2, repo2.Branches["master"], new PushOptions()));
        Assert.Equal(GitService.RemoteRefusedCode, ex.Code);
        using var mirrorRepo = new Repository(mirror);
        Assert.Empty(mirrorRepo.Branches);
    }

    [Fact]
    public void Pull_merges_only_the_fetched_origin_branch()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        using var repo = new Repository(local);
        var bare = repo.Network.Remotes["origin"].Url;

        // Someone else pushes to origin.
        var other = Path.Combine(_root, "other-" + Guid.NewGuid().ToString("N"));
        Repository.Clone(bare, other);
        using (var o = new Repository(other))
        {
            Commit(o, "upstream.txt", "from origin");
            o.Network.Push(o.Network.Remotes["origin"], "refs/heads/master:refs/heads/master");
        }

        Commands.Fetch(repo, "origin", Array.Empty<string>(), new FetchOptions(), null);
        var who = new LibGit2Sharp.Signature("QA", "qa@example.test", DateTimeOffset.UtcNow);
        var result = GitService.MergeFetched(repo, "master", who);

        Assert.NotNull(result);
        Assert.Equal(MergeStatus.FastForward, result!.Status);
        Assert.True(File.Exists(Path.Combine(local, "upstream.txt")));
        Assert.Null(GitService.MergeFetched(repo, "no-such-branch", who));
    }

    // ── redirects ───────────────────────────────────────────────────────────

    // Evidence for the design: LibGit2Sharp sets libgit2's follow_redirects itself, so a redirect is followed
    // even with http.followRedirects=false in the repository configuration. That is why every Git connection
    // goes through GitEgressProxy (see GitEgressProxyTests for the refusal at the proxy).
    [Fact]
    public async Task LibGit2_follows_a_redirect_even_with_the_redirect_setting_off()
    {
        var target = new TcpListener(IPAddress.Loopback, 0);
        target.Start();
        var accepted = 0;
        var acceptLoop = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var client = await target.AcceptTcpClientAsync();
                    Interlocked.Increment(ref accepted);
                }
                catch
                {
                    break;
                }
            }
        });
        var targetPort = ((IPEndPoint)target.LocalEndpoint).Port;

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        app.Run(ctx =>
        {
            ctx.Response.StatusCode = 302;
            ctx.Response.Headers.Location = $"http://127.0.0.1:{targetPort}{ctx.Request.Path}{ctx.Request.QueryString}";
            return Task.CompletedTask;
        });
        await app.StartAsync();
        try
        {
            var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
            var existing = Path.Combine(_root, "redirect-fetch");
            Repository.Init(existing);
            using (var repo = new Repository(existing))
            {
                GitService.HardenConfig(repo);
                Assert.Equal("false", repo.Config.Get<string>("http.followRedirects")!.Value);
                repo.Network.Remotes.Add("origin", $"{address}/repo.git");
                Assert.ThrowsAny<LibGit2SharpException>(() =>
                    Commands.Fetch(repo, "origin", Array.Empty<string>(), new FetchOptions(), null));
            }
            await Task.Delay(300);
            Assert.True(Volatile.Read(ref accepted) >= 1, "libgit2 was expected to follow the redirect regardless of the setting");
        }
        finally
        {
            await app.DisposeAsync();
            target.Stop();
            await acceptLoop;
        }
    }

    [Fact]
    public void The_credential_callback_hands_the_token_only_to_https_on_the_repository_host()
    {
        var handler = GitService.HostBoundCredentials(PublicHost, "git", "the-token");

        var creds = Assert.IsType<UsernamePasswordCredentials>(handler($"https://{PublicHost}/r.git", null, SupportedCredentialTypes.UsernamePassword));
        Assert.Equal("the-token", creds.Password);
        Assert.IsType<UsernamePasswordCredentials>(handler($"https://{PublicHost.ToUpperInvariant()}/other/path", null, SupportedCredentialTypes.UsernamePassword));
        Assert.Throws<LibGit2SharpException>(() => handler("https://elsewhere.example.test/r.git", null, SupportedCredentialTypes.UsernamePassword));
        Assert.Throws<LibGit2SharpException>(() => handler($"http://{PublicHost}/r.git", null, SupportedCredentialTypes.UsernamePassword));
        Assert.Throws<LibGit2SharpException>(() => handler("not a url", null, SupportedCredentialTypes.UsernamePassword));
    }

    // ── one canonical URL ───────────────────────────────────────────────────

    [Theory]
    [InlineData("https://user:secret@git.example.test/r.git")]
    [InlineData("https://token@git.example.test/r.git")]
    [InlineData("https://git.example.test%2f@elsewhere.example.test/r.git")]
    [InlineData("https://git.example.test\\r.git")]
    [InlineData("https://git.example.test/r .git")]
    [InlineData("http://git.example.test/r.git")]
    [InlineData("ssh://git.example.test/r.git")]
    [InlineData("https:///r.git")]
    [InlineData("https://[fe80::1%25eth0]/r.git")]
    [InlineData("https://git.example.test/r.git#frag")]
    public async Task Create_refuses_urls_outside_the_canonical_https_form(string url)
    {
        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().CreateAsync(new CreateGitRepository { Name = "r", Url = url }, default));
        Assert.Equal(GitUrl.InvalidCode, ex.Code);
        Assert.DoesNotContain("secret", ex.Message);
        Assert.Empty(_db.GitRepositories);
    }

    [Theory]
    [InlineData("HTTPS://Git.Example.TEST:443/r.git", "https://git.example.test/r.git")]
    [InlineData("https://git.example.test:8443/a/b.git?x=1", "https://git.example.test:8443/a/b.git?x=1")]
    [InlineData("https://bücher.example.test/r.git", "https://xn--bcher-kva.example.test/r.git")]
    [InlineData("https://[2001:DB8:0:0::5]/r.git", "https://[2001:db8::5]/r.git")]
    public async Task Create_stores_the_canonical_url(string url, string expected)
    {
        var res = await Service().CreateAsync(new CreateGitRepository { Name = "r", Url = url }, default);
        Assert.Equal(expected, res.Url);
        Assert.Equal(expected, (await _db.GitRepositories.AsNoTracking().SingleAsync()).Url);
    }

    [Fact]
    public async Task A_stored_url_with_user_information_is_refused_and_never_returned()
    {
        var row = AddRow("https://user:s3cret@git.example.test/r.git");

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().PullAsync(row.GitRepositoryId, null, default));
        Assert.Equal(GitUrl.InvalidCode, ex.Code);
        Assert.False(Directory.Exists(LocalPath(row)));

        var shown = await Service().GetAsync(row.GitRepositoryId, default);
        Assert.Equal("https://git.example.test/r.git", shown.Url);
        var listed = await Service().ListAsync(10, 0, default);
        Assert.DoesNotContain("s3cret", JsonSerializer.Serialize(listed));
        Assert.Equal("https://git.example.test/r.git", GitUrl.WithoutUserInfo("https://a:b@c@git.example.test/r.git"));
    }

    // ── the development bypass of the guard ─────────────────────────────────

    [Theory]
    [InlineData("https://127.0.0.1/r.git")]
    [InlineData("https://localhost/r.git")]
    [InlineData("https://169.254.169.254/r.git")]
    [InlineData("https://100.100.100.200/r.git")]
    [InlineData("https://[fd00::5]/r.git")]
    public async Task Always_denied_destinations_stay_refused_with_the_guards_development_bypass(string url)
    {
        var bypassing = new UrlGuard(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [EgressStartupCheck.AllowInternalUrlsKey] = "true" })
            .Build(), NullLogger<UrlGuard>.Instance);

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service(bypassing).CreateAsync(
            new CreateGitRepository { Name = "r", Url = url, AllowPrivateNetwork = true }, default));
        Assert.Equal(EgressRefusedException.Code, ex.Code);
    }

    [Fact]
    public async Task The_development_bypass_relaxes_private_destinations_only()
    {
        var bypassing = new UrlGuard(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [EgressStartupCheck.AllowInternalUrlsKey] = "true" })
            .Build(), NullLogger<UrlGuard>.Instance);
        var res = await Service(bypassing).CreateAsync(new CreateGitRepository { Name = "r", Url = "https://10.0.0.5/r.git" }, default);
        Assert.Equal("https://10.0.0.5/r.git", res.Url);
    }

    // ── working tree: races, staging, diffs, aliases ────────────────────────

    // The race-resistant write is the Linux no-follow path (openat with O_NOFOLLOW); elsewhere these are skipped.
    internal sealed class LinuxNoFollowFactAttribute : FactAttribute
    {
        public LinuxNoFollowFactAttribute()
        {
            if (!OperatingSystem.IsLinux())
                Skip = "The race-resistant no-follow write exists on Linux only; this host is not Linux.";
        }
    }

    [LinuxNoFollowFact]
    public async Task A_directory_swapped_for_a_link_after_the_check_is_refused_at_the_write()
    {
        Assert.True(NoFollowFile.RaceResistant, "the test host should support no-follow writes");
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var dir = Path.Combine(local, "dir");
        Directory.CreateDirectory(dir);
        var svc = Service();
        svc.BeforeWorkingTreeWrite = _ =>
        {
            Directory.Delete(dir, recursive: true);
            Directory.CreateSymbolicLink(dir, _outside);
        };

        var res = await svc.WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "dir/planted.txt", Content = "planted", CommitMessage = "m" }, default);

        Assert.False(res.Ok);
        Assert.Equal(GitService.SymlinkRefusedMessage, res.Message);
        Assert.False(File.Exists(Path.Combine(_outside, "planted.txt")));
    }

    [LinuxNoFollowFact]
    public async Task A_file_swapped_for_a_link_after_the_check_is_refused_at_the_write()
    {
        Assert.True(NoFollowFile.RaceResistant, "the test host should support no-follow writes");
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        var target = OutsideFile();
        var file = Path.Combine(local, "a.txt");
        File.WriteAllText(file, "inside");
        var svc = Service();
        svc.BeforeWorkingTreeWrite = _ =>
        {
            File.Delete(file);
            File.CreateSymbolicLink(file, target);
        };

        var res = await svc.WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = "a.txt", Content = "overwritten", CommitMessage = "m" }, default);

        Assert.False(res.Ok);
        Assert.Equal("original", File.ReadAllText(target));
    }

    [LinuxNoFollowFact]
    public void No_follow_writes_refuse_links_anywhere_and_create_what_is_missing()
    {
        Assert.True(NoFollowFile.RaceResistant, "the test host should support no-follow writes");
        var root = Path.Combine(_root, "nofollow");
        Directory.CreateDirectory(root);
        var target = OutsideFile();
        File.CreateSymbolicLink(Path.Combine(root, "file-link"), target);
        Directory.CreateSymbolicLink(Path.Combine(root, "dir-link"), _outside);

        Assert.Equal(NoFollowFile.Outcome.Link, NoFollowFile.Write(root, "file-link", "x"u8.ToArray()));
        Assert.Equal(NoFollowFile.Outcome.Link, NoFollowFile.Write(root, "dir-link/new.txt", "x"u8.ToArray()));
        Assert.Equal("original", File.ReadAllText(target));
        Assert.False(File.Exists(Path.Combine(_outside, "new.txt")));

        Assert.Equal(NoFollowFile.Outcome.Written, NoFollowFile.Write(root, "a/b/c.txt", "hello"u8.ToArray()));
        Assert.Equal("hello", File.ReadAllText(Path.Combine(root, "a", "b", "c.txt")));
        Assert.Equal(NoFollowFile.Outcome.Written, NoFollowFile.Write(root, "a/b/c.txt", "hi"u8.ToArray()));
        Assert.Equal("hi", File.ReadAllText(Path.Combine(root, "a", "b", "c.txt")));
        File.WriteAllText(Path.Combine(root, "plain"), "f");
        Assert.Equal(NoFollowFile.Outcome.NotADirectory, NoFollowFile.Write(root, "plain/x.txt", "x"u8.ToArray()));
    }

    [Fact]
    public async Task Staging_a_named_directory_checks_every_entry_under_it()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        Directory.CreateDirectory(Path.Combine(local, "dir"));
        File.WriteAllText(Path.Combine(local, "dir", "ok.txt"), "fine");
        File.CreateSymbolicLink(Path.Combine(local, "dir", "link"), OutsideFile());

        var res = await Service().CommitAsync(row.GitRepositoryId,
            new GitCommitRequest { CommitMessage = "m", Paths = ["dir"] }, default);

        Assert.False(res.Ok);
        using var repo = new Repository(local);
        Assert.DoesNotContain(repo.RetrieveStatus(), e => e.State.HasFlag(FileStatus.NewInIndex));
    }

    [Fact]
    public async Task Staging_everything_checks_every_changed_entry()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        File.WriteAllText(Path.Combine(local, "ok.txt"), "fine");
        File.CreateSymbolicLink(Path.Combine(local, "link"), OutsideFile());

        var refused = await Service().CommitAsync(row.GitRepositoryId, new GitCommitRequest { CommitMessage = "m" }, default);
        Assert.False(refused.Ok);

        File.Delete(Path.Combine(local, "link"));
        var ok = await Service().CommitAsync(row.GitRepositoryId, new GitCommitRequest { CommitMessage = "m" }, default);
        Assert.True(ok.Ok);
        Assert.NotNull(ok.CommitSha);
    }

    [Theory]
    [InlineData("*.txt")]
    [InlineData("a?.txt")]
    [InlineData("[ab].txt")]
    [InlineData(":(glob)**")]
    public async Task Pathspec_syntax_is_refused(string path)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row);
        var commit = await Service().CommitAsync(row.GitRepositoryId, new GitCommitRequest { CommitMessage = "m", Paths = [path] }, default);
        var write = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = path, Content = "x", CommitMessage = "m" }, default);
        Assert.False(commit.Ok);
        Assert.False(write.Ok);
        Assert.Equal(GitService.PathspecRefusedMessage, commit.Message);
    }

    [Theory]
    [InlineData("git~1/config")]
    [InlineData("GIT~1/HEAD")]
    [InlineData(".g‌it/config")]
    [InlineData(".git​/config")]
    public async Task Platform_aliases_of_the_git_directory_are_refused(string path)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row);
        var write = await Service().WriteFileAsync(row.GitRepositoryId,
            new GitWriteFileRequest { Path = path, Content = "x", CommitMessage = "m" }, default);
        Assert.False(write.Ok);
        Assert.Equal(GitService.GitDirectoryRefusedMessage, write.Message);
    }

    [Fact]
    public async Task A_working_tree_diff_refuses_entries_behind_a_link()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        File.WriteAllText(Path.Combine(local, "README.md"), "changed");
        File.CreateSymbolicLink(Path.Combine(local, "link"), OutsideFile());

        var ex = await Assert.ThrowsAsync<ValidationException>(() => Service().DiffAsync(row.GitRepositoryId, null, null, null, default));
        Assert.Equal(GitService.SymlinkRefusedCode, ex.Code);

        File.Delete(Path.Combine(local, "link"));
        var diff = await Service().DiffAsync(row.GitRepositoryId, null, null, "README.md", default);
        Assert.Contains("changed", diff.Patch);
        var none = await Service().DiffAsync(row.GitRepositoryId, null, null, "untouched.txt", default);
        Assert.Equal(string.Empty, none.Patch);
    }
}
