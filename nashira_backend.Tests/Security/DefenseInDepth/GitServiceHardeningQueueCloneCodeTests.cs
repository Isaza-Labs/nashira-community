using LibGit2Sharp;
using Microsoft.EntityFrameworkCore;
using nashira_backend.Data.DTos.Git;
using nashira_backend.Exceptions;
using nashira_backend.Services.Ai.Tools;
using nashira_backend.Services.Git;
using nashira_backend.Services.Net;

namespace nashira_backend.Tests.Security.DefenseInDepth;

// An operation queued behind another one on the same repository, a clone that fails or meets existing files, and
// the codes of path refusals on the diff and commit paths.
public sealed partial class GitServiceHardeningTests
{
    // ── an operation that waited for the repository lock ────────────────────

    [Fact]
    public async Task An_operation_queued_while_private_network_access_is_withdrawn_goes_out_with_the_withdrawn_setting()
    {
        var row = AddRow($"https://{IntranetHost}/r.git", allowPrivate: true);
        var svc = Service();
        // The operation has loaded the repository; while it waits for the lock an Admin withdraws the opt-in.
        svc.WhileWaitingForLock = async () =>
        {
            await using var other = OtherDb();
            var stored = await other.GitRepositories.SingleAsync(r => r.GitRepositoryId == row.GitRepositoryId);
            stored.AllowPrivateNetwork = false;
            await other.SaveChangesAsync();
        };

        var pull = await Assert.ThrowsAsync<ValidationException>(() => svc.PullAsync(row.GitRepositoryId, null, default));

        Assert.Equal(EgressRefusedException.Code, pull.Code);
        Assert.NotEmpty(_guard.Calls);
        Assert.DoesNotContain(_guard.Calls, c => c.AllowPrivate);
        Assert.False(Directory.Exists(LocalPath(row)));
    }

    [Fact]
    public async Task An_operation_queued_while_the_repository_is_removed_does_nothing()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row);
        var svc = Service();
        svc.WhileWaitingForLock = async () =>
        {
            await using var other = OtherDb();
            var stored = await other.GitRepositories.SingleAsync(r => r.GitRepositoryId == row.GitRepositoryId);
            stored.IsActive = false;
            await other.SaveChangesAsync();
        };

        await Assert.ThrowsAsync<nashira_backend.Exceptions.NotFoundException>(() => svc.PullAsync(row.GitRepositoryId, null, default));
        Assert.Empty(_guard.Calls);
    }

    // ── a clone never deletes what was already there ────────────────────────

    private string BareWithMaster()
    {
        var bare = Path.Combine(_root, "clone-src-" + Guid.NewGuid().ToString("N") + ".git");
        Repository.Init(bare, isBare: true);
        var seed = Path.Combine(_root, "clone-seed-" + Guid.NewGuid().ToString("N"));
        Repository.Init(seed);
        using var repo = new Repository(seed);
        repo.Network.Remotes.Add("origin", "file://" + bare);
        Commit(repo, "README.md", "base");
        repo.Network.Push(repo.Network.Remotes["origin"], "refs/heads/master:refs/heads/master");
        return bare;
    }

    private IEnumerable<string> StagingDirectories(string target) =>
        Directory.EnumerateDirectories(Path.GetDirectoryName(target)!, $".{Path.GetFileName(target)}.clone-*");

    [Fact]
    public void A_failed_clone_into_a_workspace_without_git_metadata_keeps_its_files()
    {
        var bare = BareWithMaster();
        var target = Path.Combine(_gitRoot, "clone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(target, "configs"));
        File.WriteAllText(Path.Combine(target, "configs", "router.cfg"), "precious");

        Assert.Throws<ValidationException>(() =>
            GitService.CloneHardened("file://" + bare, target, "no-such-branch", new FetchOptions()));

        Assert.Equal("precious", File.ReadAllText(Path.Combine(target, "configs", "router.cfg")));
        Assert.False(Directory.Exists(Path.Combine(target, ".git")));
        Assert.Empty(StagingDirectories(target));
    }

    [Fact]
    public void A_clone_into_a_workspace_that_holds_files_is_refused_and_leaves_them()
    {
        var bare = BareWithMaster();
        var target = Path.Combine(_gitRoot, "clone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "notes.txt"), "keep me");

        var ex = Assert.Throws<ValidationException>(() =>
            GitService.CloneHardened("file://" + bare, target, "master", new FetchOptions()));

        Assert.Equal(GitService.WorkspaceNotEmptyMessage, ex.Message);
        Assert.Equal("keep me", File.ReadAllText(Path.Combine(target, "notes.txt")));
        Assert.False(Directory.Exists(Path.Combine(target, ".git")));
        Assert.Empty(StagingDirectories(target));
    }

    [Fact]
    public void A_failed_clone_into_a_new_destination_leaves_nothing_behind_and_an_empty_one_is_cloned_into()
    {
        var bare = BareWithMaster();
        var missing = Path.Combine(_gitRoot, "clone-" + Guid.NewGuid().ToString("N"));
        Assert.Throws<ValidationException>(() =>
            GitService.CloneHardened("file://" + bare, missing, "no-such-branch", new FetchOptions()));
        Assert.False(Directory.Exists(missing));
        Assert.Empty(StagingDirectories(missing));

        var empty = Path.Combine(_gitRoot, "clone-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        GitService.CloneHardened("file://" + bare, empty, "master", new FetchOptions());
        using var cloned = new Repository(empty);
        Assert.Equal("master", cloned.Head.FriendlyName);
        Assert.True(File.Exists(Path.Combine(empty, "README.md")));
        Assert.Empty(StagingDirectories(empty));
    }

    // ── path refusal codes on diff and commit ───────────────────────────────

    [Theory]
    [InlineData(".git/config")]
    [InlineData("GIT~1/config")]
    [InlineData("*.txt")]
    [InlineData("conf:igs")]
    public async Task A_working_tree_diff_of_a_refused_path_carries_the_final_path_code(string path)
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        PreClone(row);

        var ex = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().DiffAsync(row.GitRepositoryId, null, null, path, default));

        Assert.Equal(GitService.PathRefusedCode, ex.Code);
        Assert.True(ToolFailure.IsFinal(ex));
    }

    [Fact]
    public async Task A_changed_entry_with_pathspec_characters_is_refused_with_the_path_code_not_the_link_code()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        File.WriteAllText(Path.Combine(local, "weird[1].txt"), "x");

        var diff = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().DiffAsync(row.GitRepositoryId, null, null, null, default));
        Assert.Equal(GitService.PathRefusedCode, diff.Code);

        var commit = await Service().CommitAsync(row.GitRepositoryId, new GitCommitRequest { CommitMessage = "m" }, default);
        Assert.False(commit.Ok);
        Assert.Equal(GitService.PathRefusedCode, commit.Code);
        Assert.Null(commit.CommitSha);
    }

    [Fact]
    public async Task A_changed_entry_through_a_link_is_still_refused_with_the_link_code()
    {
        var row = AddRow($"https://{PublicHost}/r.git");
        var local = PreClone(row);
        Directory.CreateSymbolicLink(Path.Combine(local, "linked"), _outside);

        var diff = await Assert.ThrowsAsync<ValidationException>(() =>
            Service().DiffAsync(row.GitRepositoryId, null, null, "linked", default));
        Assert.Equal(GitService.SymlinkRefusedCode, diff.Code);

        var commit = await Service().CommitAsync(row.GitRepositoryId,
            new GitCommitRequest { CommitMessage = "m", Paths = ["linked"] }, default);
        Assert.False(commit.Ok);
        Assert.Equal(GitService.SymlinkRefusedCode, commit.Code);
    }
}
