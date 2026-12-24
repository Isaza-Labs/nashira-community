using System.Text;
using System.Text.RegularExpressions;

namespace nashira_backend.Services.Worker;

/// <summary>Bounded capture of a child's output, and the fixed classification of a failure that may be stored or shown.</summary>
/// <remarks>All limits here count UTF-16 characters (string length), not bytes.</remarks>
internal static partial class ChildProcessOutput
{
    /// <summary>What a bounded read kept, and whether anything was dropped.</summary>
    internal sealed record Captured(string Text, bool Truncated);

    /// <summary>
    /// Reads <paramref name="reader"/> to its end, keeping at most <paramref name="maxChars"/> characters: the first
    /// ones, or with <paramref name="keepTail"/> the last ones (a failure is explained at the end of pip's and uv's
    /// output). The rest is read and dropped, so the child never blocks on a full pipe.
    /// </summary>
    public static async Task<Captured> ReadBoundedAsync(
        TextReader reader, int maxChars, bool keepTail, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxChars);
        var buffer = new char[8192];
        var kept = new StringBuilder();
        var truncated = false;
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), ct)) > 0)
        {
            if (keepTail)
            {
                kept.Append(buffer, 0, read);
                if (kept.Length > maxChars)
                {
                    kept.Remove(0, kept.Length - maxChars);
                    truncated = true;
                }
            }
            else if (kept.Length < maxChars)
            {
                var take = Math.Min(read, maxChars - kept.Length);
                kept.Append(buffer, 0, take);
                if (take < read) truncated = true;
            }
            else
            {
                truncated = true;
            }
        }
        return new Captured(kept.ToString(), truncated);
    }

    /// <summary>Why a pip or uv run failed, as a fixed phrase. Nothing of the child's output is ever part of it.</summary>
    internal enum Failure
    {
        Unrecognized,
        TimedOut,
        CouldNotStart,
        CleanupUnconfirmed,
        HashMismatch,
        NoMatchingDistribution,
        ResolutionFailed,
        InterpreterNotFound,
        TlsVerificationFailed,
        NetworkOrIndexUnreachable,
        BuildFailed,
        PermissionDenied,
        DiskFull,
        OutputLimitExceeded,
    }

    /// <summary>The fixed phrase stored and shown for <paramref name="failure"/>.</summary>
    public static string Describe(Failure failure) => failure switch
    {
        Failure.TimedOut => "timed out",
        Failure.CouldNotStart => "could not start",
        Failure.CleanupUnconfirmed => "could not confirm that the process and everything it started stopped",
        Failure.HashMismatch => "hash mismatch",
        Failure.NoMatchingDistribution => "no matching distribution",
        Failure.ResolutionFailed => "dependency resolution failed",
        Failure.InterpreterNotFound => "Python interpreter not found",
        Failure.TlsVerificationFailed => "TLS certificate verification failed",
        Failure.NetworkOrIndexUnreachable => "network or package index unreachable",
        Failure.BuildFailed => "package build failed",
        Failure.PermissionDenied => "permission denied",
        Failure.DiskFull => "no space left on device",
        Failure.OutputLimitExceeded => "output exceeded the limit",
        _ => "unrecognized failure",
    };

    // Markers the backend itself writes into a failed run's stderr (ToResult in the pip and uv services).
    internal const string TimedOutMarker = "timed out after ";
    internal const string CouldNotStartMarker = "could not start ";
    internal const string CleanupUnconfirmedMarker = "could not confirm ";
    internal const string OutputLimitMarker = "the package list exceeded";

    /// <summary>
    /// The fixed classification of a failed pip or uv run from its output. Only which known phrase occurs is read;
    /// the text itself never leaves this method. The first matching class in a fixed order wins: the backend's own
    /// markers, then the most specific pip/uv failures, then <see cref="Failure.Unrecognized"/>.
    /// </summary>
    public static Failure Classify(string? output)
    {
        if (string.IsNullOrWhiteSpace(output)) return Failure.Unrecognized;
        var t = StripControl(output);
        if (t.StartsWith(CleanupUnconfirmedMarker, StringComparison.Ordinal)) return Failure.CleanupUnconfirmed;
        if (t.StartsWith(TimedOutMarker, StringComparison.Ordinal)) return Failure.TimedOut;
        if (t.StartsWith(CouldNotStartMarker, StringComparison.Ordinal)) return Failure.CouldNotStart;
        if (t.StartsWith(OutputLimitMarker, StringComparison.Ordinal)) return Failure.OutputLimitExceeded;
        foreach (var (failure, phrases) in Phrases)
            if (phrases.Any(p => t.Contains(p, StringComparison.OrdinalIgnoreCase)))
                return failure;
        return Failure.Unrecognized;
    }

    // Phrases pip and uv print for each failure, checked in this order. TLS and network failures come before the
    // resolution ones: pip follows a failed index fetch with "Could not find a version that satisfies" and "No matching
    // distribution found", which would otherwise hide the cause.
    private static readonly (Failure Failure, string[] Phrases)[] Phrases =
    [
        (Failure.HashMismatch, ["DO NOT MATCH THE HASHES", "hash mismatch"]),
        (Failure.TlsVerificationFailed, ["CERTIFICATE_VERIFY_FAILED", "certificate verify failed", "invalid peer certificate"]),
        (Failure.NetworkOrIndexUnreachable,
        [
            "Failed to fetch", "Max retries exceeded", "Connection refused", "Name or service not known",
            "Temporary failure in name resolution", "NewConnectionError", "ConnectTimeout", "ReadTimeout",
            "dns error", "error sending request", "Network is unreachable", "ProxyError", "HTTP status client error",
            "HTTP status server error", "401 Client Error", "403 Client Error", "404 Client Error",
        ]),
        (Failure.NoMatchingDistribution,
        [
            "No matching distribution found", "Could not find a version that satisfies",
            "not found in the package registry", "was not found in the provided package locations",
        ]),
        (Failure.ResolutionFailed,
            ["No solution found when resolving", "ResolutionImpossible", "conflicting dependencies", "Cannot install"]),
        (Failure.InterpreterNotFound,
            ["No interpreter found", "No Python at", "Failed to find Python", "No download found for request"]),
        (Failure.BuildFailed,
            ["Failed to build", "Failed building wheel", "subprocess-exited-with-error", "Build backend failed"]),
        (Failure.PermissionDenied, ["Permission denied", "PermissionError"]),
        (Failure.DiskFull, ["No space left on device"]),
    ];

    /// <summary>
    /// Why an import failed, as a fixed phrase: the Python exception type when it is one of a few known import
    /// failures, else "import failed". Nothing else of the output is used.
    /// </summary>
    public static string ClassifyImport(string? stderr)
    {
        if (string.IsNullOrWhiteSpace(stderr)) return "import failed";
        var last = StripTracebacks(StripControl(stderr)).Split('\n')
            .Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? string.Empty;
        foreach (var type in KnownImportFailures)
            if (last.StartsWith(type + ":", StringComparison.Ordinal) || last == type)
                return $"import failed ({type})";
        return Classify(stderr) is var f and not Failure.Unrecognized ? $"import failed ({Describe(f)})" : "import failed";
    }

    private static readonly string[] KnownImportFailures =
        ["ModuleNotFoundError", "ImportError", "SyntaxError", "AttributeError", "NameError", "OSError"];

    /// <summary>Escape sequences and control characters removed (tab and newline kept; CR read as a line break), so a
    /// value split by an escape code reads whole before it is masked.</summary>
    public static string StripControl(string text) =>
        ControlRegex().Replace(AnsiRegex().Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n'),
            string.Empty), string.Empty);

    /// <summary>
    /// Every <c>Traceback (most recent call last):</c> block replaced by its final line (the exception and message):
    /// the frames name backend paths and source lines and help no one reading the failure.
    /// </summary>
    internal static string StripTracebacks(string text)
    {
        if (!text.Contains("Traceback (most recent call last):", StringComparison.Ordinal)) return text;
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var output = new List<string>(lines.Length);
        var i = 0;
        while (i < lines.Length)
        {
            if (!lines[i].TrimStart().StartsWith("Traceback (most recent call last):", StringComparison.Ordinal))
            {
                output.Add(lines[i++]);
                continue;
            }
            // Frames are indented; the block ends at the first unindented, non-empty line: the exception line.
            i++;
            while (i < lines.Length && (lines[i].Length == 0 || char.IsWhiteSpace(lines[i][0]))) i++;
            if (i < lines.Length) output.Add(lines[i++]);
        }
        return string.Join('\n', output);
    }

    // ANSI CSI and OSC sequences, and lone ESC + one character.
    [GeneratedRegex(@"\x1B\[[0-9;?]*[ -/]*[@-~]|\x1B\][^\x07\x1B]*(?:\x07|\x1B\\)?|\x1B[@-Z\\-_]")]
    private static partial Regex AnsiRegex();

    // C0 controls other than tab and newline, DEL and C1 controls.
    [GeneratedRegex(@"[\x00-\x08\x0B-\x1F\x7F-\x9F]")]
    private static partial Regex ControlRegex();
}
