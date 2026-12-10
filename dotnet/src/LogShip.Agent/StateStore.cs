using System.Text.Json;

namespace LogShip.Agent;

/// <summary>Offsets per file, saved as JSON and written atomically (temp file, then rename).</summary>
internal sealed class StateStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    private readonly string path;
    private readonly Dictionary<string, FileState> files;

    public StateStore(string path)
    {
        this.path = path;
        files = File.Exists(path)
            ? JsonSerializer.Deserialize<Dictionary<string, FileState>>(File.ReadAllText(path), Json) ?? []
            : [];
    }

    public FileState Get(string key)
    {
        if (!files.TryGetValue(key, out var state))
        {
            state = new FileState();
            files[key] = state;
        }

        return state;
    }

    public void Save()
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(files, Json));
        File.Move(tmp, path, overwrite: true);
    }
}
