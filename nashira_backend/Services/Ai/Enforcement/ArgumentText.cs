using System.Text.Json;

namespace nashira_backend.Services.Ai.Enforcement;

/// <summary>
/// Whether call arguments can be read at all: every member name and string decodes (an unpaired
/// surrogate does not: the reader refuses it) and the nesting stays within <see cref="MaxDepth"/> levels,
/// the serializer's own limit, so exactly the arguments that cannot be written again fail. Arguments that
/// fail are refused before anything about the call is resolved, the same way whatever it would reach:
/// resolving a hub connection re-writes the arguments, which such text cannot survive, while a connection
/// that does not exist is never resolved.
/// </summary>
public static class ArgumentText
{
    public const int MaxDepth = 64;

    /// <summary>
    /// Whether a node at <paramref name="depth"/> (the arguments' root object at 0, each member or item one deeper) is
    /// past the depth budget: at <see cref="MaxDepth"/> or deeper. The one predicate shared by this check, argument
    /// screening (<c>ArgScreening</c>, which continues the count into a JSON document sent as a string) and the
    /// conversation records (<c>ToolTelemetry</c>), so a node exactly at the budget, a populated object or a leaf, is
    /// read the same way by all three.
    /// </summary>
    public static bool PastDepth(int depth) => depth >= MaxDepth;

    /// <summary>
    /// Whether the named string fields of an object decode (a field that is absent or not a string is
    /// fine). For handlers that read selector fields before the whole input is checked: an unpaired
    /// surrogate there is answered as bad input, the same for every target, instead of throwing.
    /// </summary>
    public static bool FieldsReadable(JsonElement obj, params string[] names)
    {
        if (obj.ValueKind != JsonValueKind.Object) return true;
        try
        {
            foreach (var name in names)
                if (obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String) _ = v.GetString();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }

    public static bool Readable(JsonElement e)
    {
        try
        {
            return Readable(e, 0);
        }
        catch (InvalidOperationException)
        {
            // A name or string the reader cannot decode (an unpaired surrogate, escaped or not).
            return false;
        }
    }

    private static bool Readable(JsonElement e, int depth)
    {
        if (PastDepth(depth)) return false;
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in e.EnumerateObject())
                {
                    _ = p.Name;
                    if (!Readable(p.Value, depth + 1)) return false;
                }
                return true;
            case JsonValueKind.Array:
                foreach (var v in e.EnumerateArray())
                    if (!Readable(v, depth + 1)) return false;
                return true;
            case JsonValueKind.String:
                _ = e.GetString();
                return true;
            default:
                return true;
        }
    }
}
