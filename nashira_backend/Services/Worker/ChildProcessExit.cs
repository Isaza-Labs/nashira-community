using System.Diagnostics;
using System.IO.Pipes;

namespace nashira_backend.Services.Worker;

// Running a child process the backend started (ansible-playbook, the host-key scanner's python) under one deadline.
// The deadline covers the child's exit AND the end of its stdout/stderr: a child can exit while something it spawned
// still holds an inherited output pipe open, and a reader waiting for that pipe's end would otherwise wait for as long
// as the descendant lives. When the caller stops waiting — a timeout or a cancellation alike — the whole tree is
// killed, then any process still holding the child's output pipes, and every wait after that is bounded. Disposing a
// Process only releases the handle: the child, and whatever it spawned, would keep running in the files the caller is
// about to remove.
internal static class ChildProcessExit
{
    // Long enough for SIGKILL to be delivered and the child reaped; a process that is still there after this is
    // stuck in the kernel and reported as such rather than awaited forever.
    private static readonly TimeSpan ExitWait = TimeSpan.FromSeconds(10);

    // Once the child has exited its output ends at once, unless a descendant inherited the pipes: that descendant
    // gets this long (within the same deadline) before it is killed so the output can end.
    internal static readonly TimeSpan DefaultOutputGrace = TimeSpan.FromSeconds(2);

    // How long the readers get to finish once every holder of the pipes has been killed.
    private static readonly TimeSpan DrainWait = TimeSpan.FromSeconds(5);

    /// <summary>How a child run ended.</summary>
    /// <param name="Finished">The child exited and its whole output was read, before the deadline — a deadline (or
    /// cancellation) that passed while stopping a descendant that held the output is not finished either.</param>
    /// <param name="Gone">Nothing it started is left: the child exited, no process holds its output pipes any more,
    /// and every kill on the way was delivered. False when a kill did not take or could not be confirmed (even if the
    /// child itself exited and its output ended) — the caller must then not remove files the child may still use.</param>
    /// <param name="StdoutTruncated">More stdout was produced than <see cref="OutputLimit"/> kept.</param>
    /// <param name="StderrTruncated">More stderr was produced than <see cref="OutputLimit"/> kept.</param>
    internal sealed record Outcome(bool Finished, bool Gone, string Stdout, string Stderr,
        bool StdoutTruncated = false, bool StderrTruncated = false);

    /// <summary>At most <paramref name="MaxChars"/> characters of each stream are kept: the first ones, or with
    /// <paramref name="KeepTail"/> the last ones. The rest is read and dropped.</summary>
    internal sealed record OutputLimit(int MaxChars, bool KeepTail);

    /// <summary>
    /// How processes are signalled: the process tree, and whoever else holds the child's output pipes. Each returns
    /// false when a process it found could not be signalled — part of the tree survived. Overridable so tests can
    /// stand in a kill that fails (a process the backend may not signal) deterministically.
    /// </summary>
    internal class Killer
    {
        public static readonly Killer Default = new();

        /// <summary>SIGKILL to <paramref name="process"/> and its descendants. False when any of them could not be
        /// signalled.</summary>
        public virtual bool KillTree(Process process)
        {
            try
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                return true;
            }
            catch (InvalidOperationException)
            {
                return true; // exited (or never started) between the check and the kill: nothing to signal
            }
            catch (Exception)
            {
                // Could not be signalled (Win32Exception), or only part of the tree was terminated (AggregateException;
                // a process that had already exited is not an error, so every entry is one that may still run).
                return false;
            }
        }

        /// <summary>SIGKILL to every other process holding one of <paramref name="pipes"/> open: only a descendant of
        /// the child can (it inherited the write end), and once its parent has exited it is no longer reachable
        /// through the process tree. False when a holder could not be signalled, or the holders could not be
        /// listed at all.</summary>
        public virtual bool KillPipeHolders(string[] pipes)
        {
            if (pipes.Length == 0) return true;
            IEnumerable<string> processes;
            try
            {
                processes = Directory.EnumerateDirectories("/proc").ToList();
            }
            catch (Exception)
            {
                return false;
            }

            var allKilled = true;
            foreach (var dir in processes)
            {
                if (!int.TryParse(Path.GetFileName(dir), out var pid) || pid == Environment.ProcessId) continue;
                bool holds;
                try
                {
                    holds = Directory.EnumerateFileSystemEntries(Path.Combine(dir, "fd"))
                        .Any(fd => new FileInfo(fd).LinkTarget is { } target && pipes.Contains(target, StringComparer.Ordinal));
                }
                catch (Exception)
                {
                    // Exited meanwhile, or not this process's to inspect: a process the backend may not inspect was
                    // not started by it either (the child runs as the backend's own user).
                    continue;
                }
                if (!holds) continue;
                try
                {
                    using var holder = Process.GetProcessById(pid);
                    holder.Kill(entireProcessTree: true);
                }
                catch (ArgumentException)
                {
                    // exited meanwhile
                }
                catch (InvalidOperationException)
                {
                    // exited meanwhile
                }
                catch (Exception)
                {
                    allKilled = false; // holds the output and could not be signalled
                }
            }
            return allKilled;
        }
    }

    /// <summary>
    /// Waits for <paramref name="process"/> (already started, stdout and stderr redirected) to exit and for its output
    /// to end, all under <paramref name="deadline"/>. Never throws for the deadline: an unfinished run comes back
    /// with <see cref="Outcome.Finished"/> false once everything it started has been stopped (or found unstoppable),
    /// and the caller decides between a timeout and its own cancellation. <paramref name="outputGrace"/> (default
    /// <see cref="DefaultOutputGrace"/>) is how long output may stay open after the child exited;
    /// <paramref name="killer"/> (default <see cref="Killer.Default"/>) signals the processes.
    /// </summary>
    public static async Task<Outcome> RunAsync(Process process, CancellationToken deadline, TimeSpan? outputGrace = null,
        Killer? killer = null, OutputLimit? limit = null)
    {
        killer ??= Killer.Default;
        // The pipes are identified while this process still holds their read ends.
        var pipes = OutputPipes(process);
        // Read to the end of the pipes, not until a token: the readers are bounded by the waits below instead. With a
        // limit, only that much of each is kept (the rest is still read, so the child never blocks on a full pipe).
        var stdout = Read(process.StandardOutput, limit);
        var stderr = Read(process.StandardError, limit);
        var output = Task.WhenAll(stdout, stderr);

        try
        {
            await process.WaitForExitAsync(deadline);
        }
        catch (OperationCanceledException)
        {
            return new Outcome(false, await StopAsync(process, pipes, output, killer), string.Empty, string.Empty);
        }

        // Whether every kill below was delivered; the child itself has exited.
        var gone = true;
        try
        {
            await output.WaitAsync(outputGrace ?? DefaultOutputGrace, deadline);
        }
        catch (TimeoutException)
        {
            // The child is gone but a descendant still holds its output open: that descendant is stopped, and the
            // output read so far completes with the pipes' end.
            gone = killer.KillPipeHolders(pipes);
            if (!await CompletesAsync(output, DrainWait))
                return new Outcome(false, false, string.Empty, string.Empty);
        }
        catch (OperationCanceledException)
        {
            return new Outcome(false, await StopAsync(process, pipes, output, killer), string.Empty, string.Empty);
        }

        // The cleanup wait above is bounded but not by the deadline: a deadline or cancellation that passed during it
        // still means the run did not finish in time — the caller reports its timeout or rethrows its cancellation,
        // never a success.
        if (deadline.IsCancellationRequested) return new Outcome(false, gone, string.Empty, string.Empty);

        var (outText, outCut) = await stdout;
        var (errText, errCut) = await stderr;
        return new Outcome(true, gone, outText, errText, outCut, errCut);
    }

    private static async Task<(string Text, bool Truncated)> Read(StreamReader reader, OutputLimit? limit)
    {
        if (limit is null) return (await reader.ReadToEndAsync(CancellationToken.None), false);
        var captured = await ChildProcessOutput.ReadBoundedAsync(reader, limit.MaxChars, limit.KeepTail, CancellationToken.None);
        return (captured.Text, captured.Truncated);
    }

    /// <summary>
    /// Whether every process a caller started through
    /// <see cref="RunAsync(ChildProcessStart, TimeSpan, OutputLimit, CancellationToken, Killer?, CleanupState?)"/> is
    /// confirmed stopped. Starts confirmed; any run whose processes were not all confirmed stopped clears it, on every
    /// path, the caller's cancellation included. It never becomes confirmed again.
    /// </summary>
    internal sealed class CleanupState
    {
        public bool Confirmed { get; private set; } = true;
        public void Unconfirmed() => Confirmed = false;
    }

    /// <summary>How a <see cref="RunAsync(ChildProcessStart, TimeSpan, OutputLimit, CancellationToken, Killer?, CleanupState?)"/> ended.</summary>
    /// <param name="Started">False when the process could not be started (nothing else is set then).</param>
    /// <param name="TimedOut">The timeout passed before the child exited and its output ended; it was stopped.</param>
    internal sealed record Run(bool Started, bool TimedOut, int ExitCode, string Stdout, string Stderr,
        bool StdoutTruncated, bool StderrTruncated, bool Gone);

    /// <summary>
    /// Starts <paramref name="launch"/> and waits for it under one deadline (<paramref name="timeout"/>, or the
    /// caller's cancellation) covering the child's exit AND the end of its output, keeping at most
    /// <paramref name="limit"/> of each stream. On the timeout the whole tree, and anything still holding its output,
    /// is stopped and a timed-out run is returned; on the caller's cancellation the same happens and the cancellation
    /// is rethrown. Every wait during the stop is bounded. <paramref name="timeout"/> is brought into the range a
    /// deadline accepts (<see cref="BoundedTimeout"/>) before anything starts. Any other exception once the child has
    /// started stops the tree and clears <paramref name="cleanup"/> before it propagates.
    /// </summary>
    public static async Task<Run> RunAsync(
        ChildProcessStart launch, TimeSpan timeout, OutputLimit limit, CancellationToken ct, Killer? killer = null,
        CleanupState? cleanup = null)
    {
        killer ??= Killer.Default;
        var bounded = BoundedTimeout(timeout);
        Process process;
        try
        {
            process = launch.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new Run(false, false, -1, string.Empty, string.Empty, false, false, true);
        }

        using (process)
        {
            Outcome outcome;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
                deadline.CancelAfter(bounded);
                outcome = await RunAsync(process, deadline.Token, killer: killer, limit: limit);
            }
            catch (Exception)
            {
                // Not a deadline or a cancellation (those come back as an unfinished outcome): whatever the child
                // started may still be running, so the caller must not remove files it may use.
                cleanup?.Unconfirmed();
                await StopAfterFaultAsync(process, killer);
                throw;
            }
            // Recorded before anything below can throw: a caller's cancellation is rethrown, and the caller must
            // still know that something it started may be running.
            if (!outcome.Gone) cleanup?.Unconfirmed();
            if (!outcome.Finished)
            {
                ct.ThrowIfCancellationRequested();
                return new Run(true, true, -1, string.Empty, string.Empty, false, false, outcome.Gone);
            }
            return new Run(true, false, process.ExitCode, outcome.Stdout, outcome.Stderr,
                outcome.StdoutTruncated, outcome.StderrTruncated, outcome.Gone);
        }
    }

    // The longest deadline CancelAfter accepts (int.MaxValue - 1 milliseconds, about 24.8 days).
    internal static readonly TimeSpan MaxTimeout = TimeSpan.FromMilliseconds(int.MaxValue - 1);

    /// <summary><paramref name="timeout"/> within what a deadline accepts: a negative one is zero (the run times out at
    /// once) and one above <see cref="MaxTimeout"/> is that. Never throws, so a launch never fails after its child
    /// started because of its timeout.</summary>
    internal static TimeSpan BoundedTimeout(TimeSpan timeout) =>
        timeout < TimeSpan.Zero ? TimeSpan.Zero : timeout > MaxTimeout ? MaxTimeout : timeout;

    // An unexpected exception after the child started: the tree is killed (bounded wait) so the exception does not
    // leave it running unattended. Never throws over the original exception.
    private static async Task StopAfterFaultAsync(Process process, Killer killer)
    {
        try
        {
            await KillTreeAndWaitAsync(process, killer);
        }
        catch (Exception)
        {
            // best effort; the cleanup state is already unconfirmed
        }
    }

    /// <summary>Kills <paramref name="process"/> and its descendants; true once it has exited and the whole tree was
    /// signalled.</summary>
    private static async Task<bool> KillTreeAndWaitAsync(Process process, Killer killer)
    {
        // A tree only partly signalled is not gone, even when the immediate child exits: a surviving descendant need
        // not hold the output pipes, so neither the child's exit nor the end of its output can vouch for it.
        var signalled = killer.KillTree(process);

        try
        {
            using var wait = new CancellationTokenSource(ExitWait);
            await process.WaitForExitAsync(wait.Token);
            return signalled;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return signalled; // no process associated: nothing left running of the child itself
        }
    }

    // The deadline passed: the tree is killed, then whatever still holds the output pipes (a descendant that outlived
    // its parent is no longer in the tree), and the readers get a bounded wait. True when nothing is left running: the
    // child exited, every kill was delivered and the output ended.
    private static async Task<bool> StopAsync(Process process, string[] pipes, Task output, Killer killer)
    {
        var exited = await KillTreeAndWaitAsync(process, killer);
        if (await CompletesAsync(output, TimeSpan.Zero)) return exited;
        var holdersKilled = killer.KillPipeHolders(pipes);
        return await CompletesAsync(output, DrainWait) && exited && holdersKilled;
    }

    // Whether the readers end within `wait`. A reader that failed has ended too: the output of a stopped run is
    // discarded anyway.
    private static async Task<bool> CompletesAsync(Task output, TimeSpan wait)
    {
        try
        {
            await output.WaitAsync(wait);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch
        {
            // ended with an error
        }
        return true;
    }

    // The kernel's ids ("pipe:[inode]") of the child's stdout and stderr pipes, Linux only (elsewhere nothing is
    // found and only the process tree is killed).
    private static string[] OutputPipes(Process process)
    {
        if (!OperatingSystem.IsLinux()) return [];
        var ids = new List<string>(2);
        foreach (var reader in new[] { process.StandardOutput, process.StandardError })
        {
            try
            {
                if (reader.BaseStream is PipeStream pipe
                    && new FileInfo($"/proc/self/fd/{pipe.SafePipeHandle.DangerousGetHandle()}").LinkTarget is { } id
                    && id.StartsWith("pipe:", StringComparison.Ordinal))
                    ids.Add(id);
            }
            catch (Exception)
            {
                // Not identifiable: only the process tree is killed.
            }
        }
        return [.. ids];
    }
}
