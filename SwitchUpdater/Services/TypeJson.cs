using System.Text.Json;
using System.Text.Json.Nodes;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Switch types as JSON files, for sharing and for writing new types by hand.
/// A file holds one type object, an array of them, or { "types": [ ... ] }. Field names are as exported (camelCase, any case accepted).
/// - "basedOn": "cbs" starts from that type (an existing one, else the built-in), so a file only needs what differs.
///   Without it, fields that are left out are empty, except a few generic defaults (port 22, user admin, ...).
/// - Command fields and "aliases" may be a string or an array of lines/names.
/// - Passwords are never exported, and are ignored on import.
/// </summary>
public static class TypeJson
{
    // Relaxed escaping keeps regexes readable ("+" instead of "\u002B"); the file is downloaded, never embedded in HTML.
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Fields written one command per line; exported as arrays.</summary>
    private static readonly HashSet<string> MultiLine = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(TypeProfile.SessionInitCommands), nameof(TypeProfile.BackupCommands), nameof(TypeProfile.PreUpdateCommands),
        nameof(TypeProfile.UpgradeCommands), nameof(TypeProfile.PostUpdateCommands),
        nameof(TypeProfile.StageCommands), nameof(TypeProfile.ActivateCommands),
        nameof(TypeProfile.ChangePasswordCommands), nameof(TypeProfile.AfterPasswordChangeCommands),
        nameof(TypeProfile.PromptAnswers), nameof(TypeProfile.SwitchVariables),
    };

    public static string Export(IEnumerable<TypeProfile> types, bool single)
    {
        var list = types.Select(ToJson).ToList();
        JsonNode root = single && list.Count == 1 ? list[0] : new JsonArray([.. list]);
        return root.ToJsonString(Options);
    }

    private static JsonObject ToJson(TypeProfile t)
    {
        var o = JsonSerializer.SerializeToNode(t, Options)!.AsObject();
        foreach (var (name, value) in o.ToList())
        {
            if (!MultiLine.Contains(name) || value?.GetValue<string>() is not { } text) continue;
            var lines = text.Replace("\r", "").Split('\n').Select(l => l.TrimEnd()).Where(l => l.Length > 0).ToArray();
            o[name] = new JsonArray([.. lines.Select(l => (JsonNode)JsonValue.Create(l))]);
        }
        return o;
    }

    /// <summary>Reads a file's types. Throws <see cref="FormatException"/> with a message for the user.</summary>
    /// <param name="findBase">Resolves a "basedOn" name to the type to start from (null if unknown).</param>
    public static (List<TypeProfile> Types, List<string> Notes) Import(string json, Func<string, TypeProfile?> findBase)
    {
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Not valid JSON: {ex.Message}");
        }

        var items = root switch
        {
            JsonArray a => a.ToList(),
            JsonObject o when Get(o, "types") is JsonArray a => a.ToList(),
            JsonObject o => [o],
            _ => throw new FormatException("Expected a switch type object, an array of them, or { \"types\": [...] }"),
        };
        if (items.Count == 0) throw new FormatException("The file contains no switch types");

        var known = typeof(TypeProfile).GetProperties()
            .Where(p => p.CanWrite && p.Name != nameof(TypeProfile.Password))
            .ToDictionary(p => p.Name, p => p, StringComparer.OrdinalIgnoreCase);
        var notes = new List<string>();
        var result = new List<TypeProfile>();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] is not JsonObject o) throw new FormatException($"Item {i + 1} is not an object");
            var where = Get(o, "key")?.ToString() is { Length: > 0 } k ? $"'{k}'" : $"item {i + 1}";

            TypeProfile t;
            if (Get(o, "basedOn")?.ToString() is { Length: > 0 } basedOn)
            {
                var b = findBase(basedOn)
                        ?? throw new FormatException($"{where}: basedOn '{basedOn}' is not an existing or built-in type");
                t = b.Clone();
                t.Password = "";
                t.Aliases = ""; // aliases must be unique, so they are never inherited
            }
            else t = TypeProfile.Blank("", "");

            foreach (var (name, value) in o)
            {
                if (name.Equals("basedOn", StringComparison.OrdinalIgnoreCase) || name.StartsWith('$')) continue;
                if (name.Equals("password", StringComparison.OrdinalIgnoreCase))
                {
                    notes.Add($"{where}: the password in the file was ignored (passwords are only kept in memory)");
                    continue;
                }
                if (!known.TryGetValue(name, out var prop)) throw new FormatException($"{where}: unknown field '{name}'");
                try
                {
                    object? v = prop.PropertyType == typeof(int)
                        ? value!.GetValue<int>()
                        : value is JsonArray arr
                            ? string.Join(prop.Name == nameof(TypeProfile.Aliases) ? ", " : "\n", arr.Select(x => x!.GetValue<string>()))
                            : value?.GetValue<string>() ?? "";
                    prop.SetValue(t, v);
                }
                catch (Exception ex) when (ex is InvalidOperationException or FormatException or NullReferenceException)
                {
                    throw new FormatException($"{where}: '{name}' should be {(prop.PropertyType == typeof(int) ? "a number" : "text or an array of text")}");
                }
            }
            t.Key = t.Key.Trim().ToLowerInvariant();
            if (t.Key.Length == 0) throw new FormatException($"Item {i + 1} has no \"key\"");
            if (t.DisplayName.Trim().Length == 0) t.DisplayName = t.Key;
            if (result.Any(r => r.Key == t.Key)) throw new FormatException($"The key '{t.Key}' appears twice in the file");
            result.Add(t);
        }
        return (result, notes);
    }

    private static JsonNode? Get(JsonObject o, string name) =>
        o.FirstOrDefault(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
}
