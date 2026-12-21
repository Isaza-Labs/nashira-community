using System.Collections.Frozen;
using System.Text;
using YamlDotNet.RepresentationModel;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>
/// The write-only secret fields of the built-in self-API's write operations, derived from the shipped
/// <c>Specs/na_*.yaml</c> request-body schemas (NOCA Phase 0). Secret authoring is human-only: a person enters a
/// secret value, a credential's password, private key or key passphrase, a channel's password or webhook URL in the
/// UI or through the REST API directly. The model-facing route to the same controllers (<c>execute_operation</c> →
/// <see cref="ArgScreening.CheckOperation"/>) refuses a call that carries a value in any such field. Generic names
/// (<c>value</c>, <c>webhook_url</c>) are only secret where a schema says so, which is why the list is per operation
/// rather than one more global name.
/// <para>
/// A property is write-only material when its schema says <c>writeOnly: true</c>, <c>format: password</c> or
/// <c>x-secret: true</c>, or its description begins with "Write-only" (the shipped specs' convention). Operations are
/// keyed by method and normalized path template (<c>{…}</c> segments compared as one placeholder), so a renamed
/// operationId, a renamed path parameter or a copied spec cannot drop the rule. A built-in floor keeps the secret-store
/// writes covered if the shipped files cannot be read, and adds the material a controller stores that its schema does not
/// declare (an email channel's <c>imap_password</c>).
/// </para>
/// </summary>
public static class WriteOnlyFields
{
    private static readonly FrozenSet<string> None = FrozenSet<string>.Empty;

    // The governance secret store's value: covered even when Specs/ is missing from the deployment. An email channel's
    // IMAP password: EmailChannelController binds, encrypts and stores imap_password on create and update, but the
    // shipped WriteEmailChannel schema declares only the SMTP password, so the derivation alone would miss it.
    private static readonly (string Method, string Path, string Field)[] Floor =
    [
        ("POST", "/api/secrets", "value"),
        ("PUT", "/api/secrets/{}", "value"),
        ("POST", "/api/email/channels", "imap_password"),
        ("PUT", "/api/email/channels/{}", "imap_password"),
    ];

    private static readonly Lazy<FrozenDictionary<string, FrozenSet<string>>> Shipped =
        new(() => Build(Path.Combine(AppContext.BaseDirectory, "Specs")), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>The operation's write-only field names (normalized: ASCII letters and digits, lower case).</summary>
    public static IReadOnlySet<string> For(string? method, string? pathTemplate) => For(Shipped.Value, method, pathTemplate);

    internal static IReadOnlySet<string> For(IReadOnlyDictionary<string, FrozenSet<string>> table, string? method, string? pathTemplate)
    {
        if (string.IsNullOrWhiteSpace(method) || string.IsNullOrWhiteSpace(pathTemplate)) return None;
        var path = NormalizePath(pathTemplate);
        if (table.TryGetValue(Key(method, path), out var set)) return set;
        // A copied spec whose base URL carries the /api segment (stripped on a self-call) writes its paths without it.
        if (!path.StartsWith("/api/", StringComparison.Ordinal) && path != "/api"
            && table.TryGetValue(Key(method, "/api" + path), out set)) return set;
        return None;
    }

    /// <summary>
    /// Every write-only field name of every shipped operation (normalized), the floor's included. Conversation
    /// records redact an argument under any of these names (<c>ToolTelemetry.SecretArgumentNames</c>), so a value the
    /// executor refuses as write-only material is never written back out under the same name either.
    /// </summary>
    public static IReadOnlySet<string> AllFieldNames => AllNames.Value;

    private static readonly Lazy<FrozenSet<string>> AllNames =
        new(() => Shipped.Value.Values.SelectMany(f => f).ToFrozenSet(StringComparer.Ordinal), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Compared without case, separators or punctuation, as <see cref="SecretRedaction.SensitiveName"/> compares.</summary>
    public static string NormalizeName(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var c in ResultScreening.Strip(name))
            if (char.IsAsciiLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }

    internal static FrozenDictionary<string, FrozenSet<string>> Build(string specsDir)
    {
        var table = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (method, path, field) in Floor) Add(table, Key(method, path), field);
        try
        {
            if (Directory.Exists(specsDir))
                foreach (var file in Directory.GetFiles(specsDir, "na_*.y*ml", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal))
                    foreach (var (key, fields) in FromYaml(File.ReadAllText(file)))
                        foreach (var f in fields) Add(table, key, f);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or YamlDotNet.Core.YamlException)
        {
            // The floor stands; the generic secret names are screened regardless.
        }
        return table.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToFrozenSet(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    /// <summary>Every write operation in one OpenAPI document with the write-only fields of its request body.</summary>
    internal static IEnumerable<(string Key, IReadOnlyCollection<string> Fields)> FromYaml(string yaml)
    {
        var stream = new YamlStream();
        using (var reader = new StringReader(yaml)) stream.Load(reader);
        if (stream.Documents.Count == 0 || stream.Documents[0].RootNode is not YamlMappingNode root) yield break;
        if (!root.Children.TryGetValue(new YamlScalarNode("paths"), out var pathsNode) || pathsNode is not YamlMappingNode paths) yield break;
        var components = root.Children.TryGetValue(new YamlScalarNode("components"), out var c) && c is YamlMappingNode cm ? cm : null;

        foreach (var (pathKey, pathValue) in paths.Children)
        {
            if (pathKey is not YamlScalarNode { Value: { } path } || pathValue is not YamlMappingNode methods) continue;
            foreach (var (methodKey, opValue) in methods.Children)
            {
                if (methodKey is not YamlScalarNode { Value: { } method } || opValue is not YamlMappingNode op) continue;
                if (!op.Children.TryGetValue(new YamlScalarNode("requestBody"), out var rb) || rb is not YamlMappingNode body) continue;
                var fields = new HashSet<string>(StringComparer.Ordinal);
                var resolved = Resolve(body, components, new HashSet<YamlMappingNode>(ReferenceEqualityComparer.Instance));
                if (resolved is not null
                    && resolved.Children.TryGetValue(new YamlScalarNode("content"), out var content) && content is YamlMappingNode media)
                    foreach (var (_, mediaValue) in media.Children)
                        if (mediaValue is YamlMappingNode m && m.Children.TryGetValue(new YamlScalarNode("schema"), out var schema))
                            Collect(schema, components, fields, new HashSet<YamlMappingNode>(ReferenceEqualityComparer.Instance), 0);
                if (fields.Count > 0) yield return (Key(method, NormalizePath(path)), fields);
            }
        }
    }

    private static void Collect(YamlNode node, YamlMappingNode? components, HashSet<string> into, HashSet<YamlMappingNode> seen, int depth)
    {
        if (depth > 32 || node is not YamlMappingNode raw) return;
        var schema = Resolve(raw, components, seen);
        if (schema is null || !seen.Add(schema)) return;

        if (schema.Children.TryGetValue(new YamlScalarNode("properties"), out var props) && props is YamlMappingNode properties)
            foreach (var (nameNode, propNode) in properties.Children)
            {
                if (nameNode is not YamlScalarNode { Value: { } name }) continue;
                if (propNode is YamlMappingNode p && Resolve(p, components, new HashSet<YamlMappingNode>(ReferenceEqualityComparer.Instance)) is { } prop
                    && IsWriteOnly(prop))
                    into.Add(NormalizeName(name));
                Collect(propNode, components, into, seen, depth + 1);
            }
        foreach (var k in new[] { "items", "additionalProperties", "not" })
            if (schema.Children.TryGetValue(new YamlScalarNode(k), out var child)) Collect(child, components, into, seen, depth + 1);
        foreach (var k in new[] { "allOf", "anyOf", "oneOf" })
            if (schema.Children.TryGetValue(new YamlScalarNode(k), out var list) && list is YamlSequenceNode seq)
                foreach (var item in seq) Collect(item, components, into, seen, depth + 1);
    }

    private static bool IsWriteOnly(YamlMappingNode prop) =>
        Scalar(prop, "writeOnly") is { } w && w.Equals("true", StringComparison.OrdinalIgnoreCase)
        || Scalar(prop, "x-secret") is { } x && x.Equals("true", StringComparison.OrdinalIgnoreCase)
        || Scalar(prop, "format") is { } f && f.Equals("password", StringComparison.OrdinalIgnoreCase)
        || Scalar(prop, "description") is { } d && d.TrimStart().StartsWith("Write-only", StringComparison.OrdinalIgnoreCase);

    // Follows "#/components/<section>/<name>" references (bounded; a cycle stops).
    private static YamlMappingNode? Resolve(YamlMappingNode node, YamlMappingNode? components, HashSet<YamlMappingNode> seen)
    {
        for (var i = 0; i < 16 && Scalar(node, "$ref") is { } reference; i++)
        {
            const string prefix = "#/components/";
            if (components is null || !reference.StartsWith(prefix, StringComparison.Ordinal)) return null;
            var parts = reference[prefix.Length..].Split('/');
            if (parts.Length != 2
                || !components.Children.TryGetValue(new YamlScalarNode(parts[0]), out var section) || section is not YamlMappingNode sec
                || !sec.Children.TryGetValue(new YamlScalarNode(parts[1].Replace("~1", "/").Replace("~0", "~")), out var target)
                || target is not YamlMappingNode next
                || seen.Contains(next))
                return null;
            node = next;
        }
        return node;
    }

    private static string? Scalar(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var v) && v is YamlScalarNode s ? s.Value : null;

    private static void Add(Dictionary<string, HashSet<string>> table, string key, string field)
    {
        if (!table.TryGetValue(key, out var set)) table[key] = set = new HashSet<string>(StringComparer.Ordinal);
        set.Add(NormalizeName(field));
    }

    private static string Key(string method, string normalizedPath) => method.ToUpperInvariant() + " " + normalizedPath;

    // Lower case, no trailing slash, every {parameter} segment as {}.
    internal static string NormalizePath(string path)
    {
        var p = path.Trim();
        var q = p.IndexOfAny(['?', '#']);
        if (q >= 0) p = p[..q];
        var segments = p.Trim('/').Split('/');
        for (var i = 0; i < segments.Length; i++)
            segments[i] = segments[i].StartsWith('{') && segments[i].EndsWith('}') ? "{}" : segments[i].ToLowerInvariant();
        return "/" + string.Join('/', segments);
    }
}
