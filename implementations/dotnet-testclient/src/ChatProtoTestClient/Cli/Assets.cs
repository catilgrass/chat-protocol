using System.Reflection;
using System.Text;
using System.Text.Json.Nodes;

namespace ChatProto.Cli;

/// <summary>Loads JSON assets embedded in the executable so the tool works as a single file.</summary>
public static class Assets
{
    private static readonly Assembly Asm = typeof(Assets).Assembly;

    private static readonly Dictionary<string, string> NameMap = BuildNameMap();

    private static Dictionary<string, string> BuildNameMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in Asm.GetManifestResourceNames())
        {
            // "ChatProto.Assets.type-hashes.json" -> "type-hashes.json"
            var index = name.LastIndexOf(".Assets.", StringComparison.Ordinal);
            if (index < 0) continue;
            map[name[(index + ".Assets.".Length)..]] = name;
        }
        return map;
    }

    public static IEnumerable<string> Available => NameMap.Keys;

    public static string ReadText(string fileName)
    {
        if (!NameMap.TryGetValue(fileName, out var resource))
            throw new FileNotFoundException(
                $"embedded asset '{fileName}' not found. Available: {string.Join(", ", NameMap.Keys)}");

        using var stream = Asm.GetManifestResourceStream(resource)
            ?? throw new FileNotFoundException($"embedded resource '{resource}' could not be opened");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static JsonObject ReadJson(string fileName) =>
        JsonNode.Parse(ReadText(fileName)) as JsonObject
        ?? throw new InvalidDataException($"embedded asset '{fileName}' is not a JSON object");

    /// <summary>Resolves a user-supplied path, falling back to the embedded asset of that name.</summary>
    public static JsonObject LoadJson(string? pathOrAssetName, string embeddedFallback)
    {
        if (!string.IsNullOrWhiteSpace(pathOrAssetName) && File.Exists(pathOrAssetName))
            return JsonNode.Parse(File.ReadAllText(pathOrAssetName)) as JsonObject
                   ?? throw new InvalidDataException($"{pathOrAssetName} is not a JSON object");
        return ReadJson(embeddedFallback);
    }
}
