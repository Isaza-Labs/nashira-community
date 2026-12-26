using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using nashira_backend.Exceptions;

namespace nashira_backend.Services.Worker.Python;

// The pure rules of a PythonEnvironment row: what a name may be, what a requirements
// file may contain, how credentials in it are hidden, and the hash a build is keyed by.
// Static and side-effect free so the API, the builder and the tests agree by
// construction rather than by copy.
public static partial class PythonEnvironmentRules
{
    // A slug, and also a directory name under <PackagesDir>/envs — which is why no dot,
    // slash or leading dash can get through: the name is joined into a path.
    [GeneratedRegex(@"^[a-z0-9][a-z0-9-]{1,48}[a-z0-9]\z")]
    public static partial Regex NameRegex();

    // What `uv venv --python` is handed: a version ("3.12", "3.11.9") optionally prefixed
    // by an implementation ("cpython3.12", "cpython@3.12", "pypy3.10"). Deliberately not a
    // path — a path would let the field pick an arbitrary binary on the host.
    [GeneratedRegex(@"^(?:[a-z]+[@-]?)?\d+(?:\.\d+){0,2}\z", RegexOptions.IgnoreCase)]
    private static partial Regex PythonVersionRegex();

    // scheme://userinfo@ — the userinfo part is what gets masked. `[^\s/@]` keeps the
    // match inside one URL authority, so `a@b` in a comment or an `@` in a path is left
    // alone. A backslash-newline continuation inside the userinfo is matched too: a row
    // stored before continued option lines were refused may hold `user:pass\` + newline +
    // `@host`, which pip reads as one URL, and its password must not be shown in clear.
    [GeneratedRegex(@"(?<scheme>[A-Za-z][A-Za-z0-9+.\-]*://)(?<userinfo>(?:\\\r?\n[ \t]*|[^\s/@])+)@(?<host>[^\s/]*)")]
    private static partial Regex UrlCredentialRegex();

    public const string MaskedUserInfo = "***";

    public const int MaxRequirementsLength = 20_000;
    public const int MaxDescriptionLength = 2_000;

    // Lines that would make uv read ANOTHER file on the server. The requirements text is
    // the whole definition of the environment; letting it include a path on the host
    // would make the build depend on — and disclose the existence of — files nobody
    // reviewing this row can see.
    private static readonly string[] ForbiddenOptions =
    [
        "-r", "--requirement", "-c", "--constraint", "-e", "--editable",
    ];

    public static string RequireName(string? raw)
    {
        var name = (raw ?? string.Empty).Trim();
        if (name.Length == 0) throw new ValidationException("name is required", "python_env_name_invalid");
        if (!NameRegex().IsMatch(name))
            throw new ValidationException(
                "name must be 3–50 characters of lowercase letters, digits and dashes, starting and "
                + "ending with a letter or digit (for example `ssh-legacy`)",
                "python_env_name_invalid");
        return name;
    }

    public static bool IsValidName(string? name) => name is not null && NameRegex().IsMatch(name);

    // Null for "the image's python3". Blank counts as null so a cleared form field means
    // what it looks like it means.
    public static string? NormalizePythonVersion(string? raw)
    {
        var v = (raw ?? string.Empty).Trim();
        if (v.Length == 0) return null;
        if (v.Length > 32 || !PythonVersionRegex().IsMatch(v))
            throw new ValidationException(
                "python_version must be a version such as `3.12` or `cpython@3.11.9`, or empty for the "
                + "image's python3",
                "python_env_version_invalid");
        return v;
    }

    /// <summary>
    /// The requirements text, trimmed and with line endings normalised, after checking it is
    /// what an environment may install: comments, blank lines, exact <c>name==version</c> pins
    /// (each optionally followed by <c>--hash=sha256:</c> options) and index options whose
    /// https host is in <paramref name="allowedIndexHosts"/>. See <see cref="RequirementsProblem"/>.
    /// </summary>
    public static string NormalizeRequirements(string? raw, IReadOnlyCollection<string>? allowedIndexHosts = null)
    {
        var text = (raw ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (text.Length == 0)
            throw new ValidationException("requirements must list at least one package", "python_env_requirements_invalid");
        if (text.Length > MaxRequirementsLength)
            throw new ValidationException(
                $"requirements are limited to {MaxRequirementsLength} characters", "python_env_requirements_invalid");
        if (text.Contains('\0'))
            throw new ValidationException("requirements contain a NUL character", "python_env_requirements_invalid");

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var option = line.Split([' ', '\t', '='], 2)[0];
            // The message names the forbidden option from the list, never the text that matched it: `-r` may be
            // written glued to a URL whose credentials the split above can cut in half.
            var forbidden = ForbiddenOptions.FirstOrDefault(o => string.Equals(o, option, StringComparison.Ordinal))
                ?? ForbiddenOptions.FirstOrDefault(o => o.Length == 2 && line.StartsWith(o, StringComparison.Ordinal)
                                                        && line.Length > 2 && line[2] != '-');
            if (forbidden is not null)
                throw new ValidationException(
                    $"`{forbidden}` is not allowed in an environment's requirements: it would read another file "
                    + "on the server. List the packages here instead.",
                    "python_env_requirements_invalid");
        }
        if (RequirementsProblem(text, allowedIndexHosts ?? []) is { } problem)
            throw new ValidationException(problem, "python_env_requirements_invalid");
        return text;
    }

    // ── what may be installed ───────────────────────────────────────────────
    //
    // Runtime installs take exact pins only. A range or an unpinned name installs whatever
    // the index serves on the day of the build, so two builds of one definition can differ
    // and a newly published release reaches the server without anyone approving it.
    //
    // Allowed requirement line forms, read the way pip reads a requirements file (backslash
    // continuations joined, then a comment after whitespace cut off):
    //
    //   # a comment            blank lines
    //   name==version          name[extra,other]==version
    //   name==version --hash=sha256:<64 hex> [--hash=sha256:<64 hex> ...]
    //   --index-url https://<allowed host>/...      (also -i, --extra-index-url)
    //
    // Everything else is refused: ranges, wildcards (==1.*), arbitrary equality (===),
    // environment markers, direct URLs (name @ https://...), VCS (git+...), local paths,
    // file:// URLs, every other pip option (--find-links, --trusted-host, --no-index,
    // -r, -e, ...), http:// indexes and indexes on a host the deployment did not list in
    // Python:AllowedIndexHosts, index URLs with a query, fragment, percent-encoding or
    // backslash, `$` anywhere (uv and pip expand ${VAR} before parsing), characters
    // outside printable ASCII, and any continuation or comment form pip and uv could read
    // differently (see RequirementsProblem). With no index option the default index is used.

    public const string AllowedIndexHostsKey = "Python:AllowedIndexHosts";

    private const string NamePattern = "[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?";

    // PEP 440: optional epoch, release, pre, post and dev parts (with the spellings PEP 440
    // normalises), optional local version. No wildcard.
    private const string VersionPattern =
        @"(?:[0-9]+!)?[0-9]+(?:\.[0-9]+)*"
        + @"(?:[-_.]?(?:a|b|c|rc|alpha|beta|pre|preview)[-_.]?[0-9]*)?"
        + @"(?:-[0-9]+|[-_.]?(?:post|rev|r)[-_.]?[0-9]*)?"
        + @"(?:[-_.]?dev[-_.]?[0-9]*)?"
        + @"(?:\+[A-Za-z0-9]+(?:[-_.][A-Za-z0-9]+)*)?";

    [GeneratedRegex("^" + NamePattern + @"(?:\[" + NamePattern + "(?:," + NamePattern + @")*\])?==" + VersionPattern + @"\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ExactPinRegex();

    [GeneratedRegex(@"^--hash=sha256:[0-9a-fA-F]{64}\z")]
    private static partial Regex HashOptionRegex();

    [GeneratedRegex(@"(^|\s+)#.*$")]
    private static partial Regex InlineCommentRegex();

    [GeneratedRegex(@"^[a-z0-9](?:[a-z0-9.-]*[a-z0-9])?\z")]
    private static partial Regex HostRegex();

    private const int MaxEchoedChars = 120;

    /// <summary>Whether <paramref name="spec"/> is one exact pin: <c>name==version</c> or <c>name[extras]==version</c>.</summary>
    public static bool IsExactPin(string? spec) => spec is not null && ExactPinRegex().IsMatch(spec);

    /// <summary>
    /// Why <paramref name="spec"/> is not a single exact pin, or null when it is. The message
    /// names the spec with any URL credentials masked.
    /// </summary>
    public static string? ExactPinProblem(string? spec)
    {
        var s = (spec ?? string.Empty).Trim();
        if (s.Length == 0)
            return "a package must pin one exact version, for example `netmiko==4.8.0`";
        if (IsExactPin(s)) return null;
        if (LooksLikeUrlOrPath(s))
            return $"`{Echo(s)}` is a direct URL, VCS or local path requirement; only exact pins from the "
                   + "package index are allowed (name==version)";
        return $"`{Echo(s)}` must pin one exact version (name==version or name[extra]==version); "
               + "unpinned names, ranges and wildcards are refused";
    }

    /// <summary>
    /// The hosts an index option may name: <c>Python:AllowedIndexHosts</c>, comma-separated, lowercased. Entries that
    /// are not plain host names (a scheme, a path, a port) are ignored. Empty by default.
    /// </summary>
    public static IReadOnlyCollection<string> AllowedIndexHosts(IConfiguration? config)
    {
        var raw = config?[AllowedIndexHostsKey] ?? string.Empty;
        return raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(h => h.ToLowerInvariant())
            .Where(h => h.Length <= 253 && HostRegex().IsMatch(h))
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Why <paramref name="requirements"/> may not be installed, naming the first offending line (1-based), or null
    /// when every line is an allowed form (see the grammar above). Echoed text has URL credentials masked.
    /// </summary>
    /// <remarks>
    /// Every physical line is either validated or refused; none can hide behind another. pip and uv do not read
    /// a requirements file identically (pip joins a continuation into an inline comment and so drops the next
    /// line, uv ends the comment at the newline and reads the next line on its own; uv does not join a
    /// continuation that starts on an option line, so it reads the next line as a separate option or
    /// requirement; both expand <c>${VAR}</c> before parsing), so any form on which they could disagree is
    /// refused rather than interpreted: characters outside printable ASCII, tab and newline; a <c>$</c> anywhere;
    /// a backslash anywhere but as the last character of a continued line; a comment line ending in a
    /// backslash; a continued option line; a continuation line holding anything but <c>--hash=sha256:</c>
    /// options; a continued line whose text carries a comment or runs into a comment or blank line; whitespace
    /// after a continuation backslash; and a file ending in a continuation. The builder does not hand uv the
    /// text itself either, but <see cref="CanonicalRequirements"/>: the validated logical lines, one per line,
    /// with no continuation and no comment.
    /// </remarks>
    public static string? RequirementsProblem(string? requirements, IReadOnlyCollection<string> allowedIndexHosts) =>
        Parse(requirements, allowedIndexHosts, canonical: null);

    /// <summary>
    /// The file a build hands uv: every validated logical line of <paramref name="requirements"/> on a line of its
    /// own, its tokens separated by one space, with no continuation, comment or blank line, so the bytes uv reads
    /// are exactly what was validated. Null, with <paramref name="problem"/> set, when
    /// <see cref="RequirementsProblem"/> refuses the text.
    /// </summary>
    public static string? CanonicalRequirements(
        string? requirements, IReadOnlyCollection<string> allowedIndexHosts, out string? problem)
    {
        var lines = new List<string>();
        problem = Parse(requirements, allowedIndexHosts, lines);
        return problem is null ? string.Join('\n', lines) : null;
    }

    private static string? Parse(string? requirements, IReadOnlyCollection<string> allowedIndexHosts, List<string>? canonical)
    {
        var lines = (requirements ?? string.Empty).Replace("\r\n", "\n").Split('\n');
        var joined = new StringBuilder();
        var joining = false;
        var start = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var raw = lines[i];
            if (raw.Any(c => c != '\t' && (c < ' ' || c > '~')))
                return $"line {i + 1}: only printable ASCII characters, spaces and tabs are allowed";
            // uv and pip expand ${VAR} before parsing a line, which can change a pin or an index host after it
            // was checked. Nothing a requirement may contain needs a `$`.
            if (raw.Contains('$'))
                return $"line {i + 1}: `$` (an environment variable reference) is not allowed";
            var isComment = raw.TrimStart().StartsWith('#');
            if (isComment)
            {
                if (joining)
                    return $"line {i + 1}: a continued line runs into a comment line";
                if (raw.TrimEnd().EndsWith('\\'))
                    return $"line {i + 1}: a comment line ends in a backslash";
                continue;
            }
            var continued = raw.TrimEnd().EndsWith('\\');
            // pip continues a line only when the backslash is its last character.
            if (continued && !raw.EndsWith('\\'))
                return $"line {i + 1}: whitespace after a line-continuation backslash";
            var body = continued ? raw[..^1] : raw;
            // Nothing an allowed line holds needs a backslash; one anywhere else is read differently by pip and uv.
            if (body.Contains('\\'))
                return $"line {i + 1}: a backslash is only allowed as the last character of a continued line";
            // The last physical line of a continued pin may end in a comment, cut off as on any other line.
            if (joining && !IsHashOnly(continued ? body : InlineCommentRegex().Replace(body, string.Empty)))
                return $"line {i + 1}: a continuation line may hold only --hash=sha256:<64 hex> options";
            if (continued)
            {
                // pip would join the next line into this comment and drop it; uv ends the comment at the newline
                // and reads the next line on its own. Refused, so no line is read differently by the two.
                if (InlineCommentRegex().IsMatch(body))
                    return $"line {i + 1}: a comment cannot be continued onto the next line";
                if (!joining)
                {
                    // uv does not join a continuation that starts on an option line: it reads the next line as an
                    // option or requirement of its own. Only a pin (followed by its hashes) may be continued.
                    var first = body.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                    if (first is null || first.StartsWith('-'))
                        return $"line {i + 1}: only a pin line (name==version) may be continued onto the next line; "
                               + "write each option on one line";
                    start = i;
                }
                joining = true;
                joined.Append(body);
                continue;
            }
            joined.Append(body);
            var lineNumber = joining ? start + 1 : i + 1;
            joining = false;
            var logical = joined.ToString();
            joined.Clear();
            if (LineProblem(logical, allowedIndexHosts, out var tokens) is { } problem)
                return $"line {lineNumber}: {problem}";
            if (tokens is not null) canonical?.Add(string.Join(' ', tokens));
        }
        return joining ? $"line {start + 1}: the last line ends in a line-continuation backslash" : null;
    }

    private static bool IsHashOnly(string text)
    {
        var tokens = text.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        return tokens.Length > 0 && tokens.All(t => HashOptionRegex().IsMatch(t));
    }

    private static readonly string[] IndexOptions = ["--index-url", "--extra-index-url", "-i"];

    // Null when the logical line is allowed; tokens is then its tokens (null for a line that is empty once its
    // comment is cut off).
    private static string? LineProblem(string logical, IReadOnlyCollection<string> allowedIndexHosts, out string[]? tokens)
    {
        tokens = null;
        var line = InlineCommentRegex().Replace(logical, string.Empty).Trim();
        if (line.Length == 0) return null;
        var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var first = parts[0];

        if (first.StartsWith('-'))
        {
            // An index option, spelled exactly: `--index-url URL`, `--index-url=URL`, `-i URL`.
            var eq = first.IndexOf('=');
            var option = first.StartsWith("--", StringComparison.Ordinal) && eq > 0 ? first[..eq] : first;
            if (!IndexOptions.Contains(option, StringComparer.Ordinal))
                return $"{OptionLabel(first)} is not allowed; a requirements file may only list exact pins and "
                       + "--index-url / --extra-index-url for an allowed https host";
            string? url = option != first ? first[(eq + 1)..] : parts.Length > 1 ? parts[1] : null;
            var expected = option != first ? 1 : 2;
            if (url is null || url.Length == 0 || parts.Length != expected)
                return $"`{option}` takes exactly one URL";
            if (IndexUrlProblem(option, url, allowedIndexHosts) is { } urlProblem) return urlProblem;
            tokens = parts;
            return null;
        }

        if (!IsExactPin(first) || parts.Skip(1).Any(t => t == "@" || t.Contains("://", StringComparison.Ordinal)))
            return ExactPinProblem(LooksLikeUrlOrPath(line) ? line : first);
        foreach (var token in parts.Skip(1))
            if (!HashOptionRegex().IsMatch(token))
                return $"`{Echo(token)}` after `{Echo(first)}` is not allowed; only --hash=sha256:<64 hex> may follow a pin";
        tokens = parts;
        return null;
    }

    // https://[user[:password]@]host[:port][/path]. Userinfo and password are plain characters only (unreserved
    // and sub-delims): no `@`, `%` encoding, backslash or whitespace, so where userinfo ends and the host begins
    // cannot be read two ways. The host is a plain DNS name, compared with the allowlist as written.
    private const string UserInfoChars = "[A-Za-z0-9._~!&'()*+,;=-]";

    [GeneratedRegex("^https://(?:(?<user>" + UserInfoChars + "+)(?::" + UserInfoChars + "*)?@)?"
        + "(?<host>[A-Za-z0-9](?:[A-Za-z0-9.-]*[A-Za-z0-9])?)(?::(?<port>[0-9]{1,5}))?(?<path>/[A-Za-z0-9._~!&'()*+,;=:@/-]*)?\\z")]
    private static partial Regex StrictIndexUrlRegex();

    private static string? IndexUrlProblem(string option, string url, IReadOnlyCollection<string> allowedIndexHosts)
    {
        var m = StrictIndexUrlRegex().Match(url);
        if (!m.Success || (m.Groups["port"].Success && int.Parse(m.Groups["port"].Value) is < 1 or > 65535))
            return $"`{option}` must be a plain https URL (https://host/path, optionally with user:password@ "
                   + "of unencoded letters, digits and ._~!&'()*+,;=- and a port; no query, fragment, "
                   + "percent-encoding or backslash)";
        var host = m.Groups["host"].Value.ToLowerInvariant();
        // Defence in depth: the platform's own URL parser must find the same host.
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps
            || !string.Equals(uri.Host, host, StringComparison.OrdinalIgnoreCase))
            return $"`{option}` must be a plain https URL";
        if (!allowedIndexHosts.Contains(host))
            return $"`{option}` names host `{host}`, which is not in {AllowedIndexHostsKey}";
        return null;
    }

    // A direct reference (name @ url), a VCS or file URL, or a path to a local file or directory.
    private static bool LooksLikeUrlOrPath(string s) =>
        s.Contains('@') || s.Contains("://", StringComparison.Ordinal) || s.Contains('/') || s.Contains('\\')
        || s.StartsWith('.') || s.StartsWith('~')
        || Regex.IsMatch(s, @"^(?:git|hg|svn|bzr)\+", RegexOptions.IgnoreCase);

    [GeneratedRegex(@"^--?[A-Za-z0-9][A-Za-z0-9-]*\z")]
    private static partial Regex PlainOptionNameRegex();

    // How a refused option is named in a message. The whole token is masked first and only then cut at its `=`:
    // cutting first can end the text inside a password (`https://user:abc=@host`), before the `@` masking needs to
    // find it. The result is shown only when it is a plain option name (`--find-links`); any other spelling
    // (`--index-url:https://...`, `--https://...`) gets a fixed description instead of an echo, so no part of a
    // URL written in an option position reaches the message, whatever its form.
    private static string OptionLabel(string token)
    {
        var masked = MaskCredentials(token) ?? string.Empty;
        var eq = masked.IndexOf('=');
        var name = eq > 0 ? masked[..eq] : masked;
        return PlainOptionNameRegex().IsMatch(name) && name.Length <= 64
            ? $"`{name}`"
            : "the option at the start of the line";
    }

    private static string Echo(string s)
    {
        var masked = MaskCredentials(s) ?? string.Empty;
        return masked.Length <= MaxEchoedChars ? masked : masked[..MaxEchoedChars] + "...";
    }

    public static string? NormalizeDescription(string? raw)
    {
        var d = raw?.Trim();
        if (string.IsNullOrEmpty(d)) return null;
        return d.Length <= MaxDescriptionLength ? d : d[..MaxDescriptionLength];
    }

    /// <summary>
    /// Replaces the <c>user:pass@</c> part of every URL with <c>***@</c>.
    /// </summary>
    /// <remarks>
    /// A private index is usually written with its credentials inline
    /// (<c>--extra-index-url https://user:token@pypi.example/simple</c>). The row has to keep
    /// them to build, but nothing that READS the row needs them: responses, audit entries
    /// and the build error (uv echoes the URL it failed to reach) all go through here.
    /// </remarks>
    public static string? MaskCredentials(string? text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        return UrlCredentialRegex().Replace(text, m =>
            $"{m.Groups["scheme"].Value}{MaskedUserInfo}@{m.Groups["host"].Value}");
    }

    /// <summary>
    /// Puts the stored credentials back into requirements an editor submitted masked.
    /// </summary>
    /// <remarks>
    /// The edit form is filled from a masked response, so saving it unchanged sends
    /// <c>https://***@host</c> back. Without this, every edit of an environment with a
    /// private index would silently replace its credentials with three asterisks. A masked
    /// URL is matched to the stored one by scheme and host; a URL whose credentials the
    /// editor actually retyped is not masked and passes through as written.
    /// </remarks>
    public static string RestoreMaskedCredentials(string submitted, string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !submitted.Contains(MaskedUserInfo + "@", StringComparison.Ordinal))
            return submitted;

        var originals = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in UrlCredentialRegex().Matches(stored))
        {
            var masked = $"{m.Groups["scheme"].Value}{MaskedUserInfo}@{m.Groups["host"].Value}";
            originals.TryAdd(masked, m.Value);
        }

        return UrlCredentialRegex().Replace(submitted, m =>
            m.Groups["userinfo"].Value == MaskedUserInfo && originals.TryGetValue(m.Value, out var original)
                ? original
                : m.Value);
    }

    // The comment line that separates an environment's own requirements from what the
    // Python packages allowlist adds to them in the effective requirements.
    public const string IncludedHeader = "# Included from the Python packages allowlist";

    /// <summary>
    /// The pip specs allowlist rows contribute to an environment, cleaned up:
    /// trimmed, blanks dropped, deduplicated and sorted.
    /// </summary>
    /// <remarks>
    /// Sorted so the effective requirements — and therefore the build hash — do not
    /// depend on the order a query happened to return the rows in. Deduplicated on
    /// <see cref="RequirementKey"/>, so <c>Netmiko==4.3.0</c> and <c>netmiko==4.3.0</c> are
    /// one line.
    /// </remarks>
    public static IReadOnlyList<string> NormalizeIncluded(IEnumerable<string?> specs) =>
        specs
            .Select(s => s?.Trim())
            .Where(s => !string.IsNullOrEmpty(s))
            .Select(s => s!)
            .DistinctBy(RequirementKey)
            .OrderBy(RequirementKey, StringComparer.Ordinal)
            .ToList();

    /// <summary>
    /// What a build of an environment installs: its own <c>Requirements</c>, then every
    /// spec the allowlist contributes that the environment does not already list.
    /// </summary>
    /// <remarks>
    /// With nothing to add the result is the environment's own requirements exactly, so
    /// an environment no allowlist row targets keeps the hash it was built with before
    /// install targets existed. A contributed spec that only overlaps an own line by
    /// package name (<c>netmiko&gt;=4,&lt;5</c> here, <c>netmiko==4.3.0</c> from the allowlist)
    /// is kept: uv intersects the two, and a contradiction fails the build visibly
    /// instead of one side silently winning.
    /// </remarks>
    public static string EffectiveRequirements(string? own, IEnumerable<string?> included)
    {
        var ownText = (own ?? string.Empty).Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        var ownKeys = ownText.Split('\n')
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith('#'))
            .Select(RequirementKey)
            .ToHashSet(StringComparer.Ordinal);

        var extra = NormalizeIncluded(included).Where(s => !ownKeys.Contains(RequirementKey(s))).ToList();
        if (extra.Count == 0) return ownText;

        var sb = new StringBuilder(ownText);
        if (sb.Length > 0) sb.Append('\n');
        sb.Append(IncludedHeader);
        foreach (var spec in extra) sb.Append('\n').Append(spec);
        return sb.ToString();
    }

    // The hash of a build of the effective requirements — what RequirementsHash holds.
    public static string EffectiveHash(string? pythonVersion, string? own, IEnumerable<string?> included) =>
        Hash(pythonVersion, EffectiveRequirements(own, included));

    // Two requirement lines are the same line when they differ only in case and
    // whitespace: `netmiko == 4.3.0` and `Netmiko==4.3.0` ask pip for the same thing.
    private static string RequirementKey(string line) =>
        new string(line.Where(c => !char.IsWhiteSpace(c)).ToArray()).ToLowerInvariant();

    // What a build is keyed by. Line endings are normalised first, so the same file
    // saved from Windows and from Linux is the same environment.
    public static string Hash(string? pythonVersion, string requirements)
    {
        var canonical = $"python={pythonVersion ?? string.Empty}\n{requirements.Replace("\r\n", "\n").Trim()}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    // Build output is long and the useful part is at the end.
    public static string Tail(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        s = s.Trim();
        return s.Length <= max ? s : "…" + s[^max..];
    }
}
