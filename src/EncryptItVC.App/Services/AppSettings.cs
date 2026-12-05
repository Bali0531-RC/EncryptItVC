using System.Text.Json;
using EncryptItVC.Core.Voice;

namespace EncryptItVC.App.Services;

public sealed class AppSettings
{
    public string LastHost { get; set; } = "127.0.0.1";
    public int LastPort { get; set; } = 7777;
    public string LastUsername { get; set; } = "";
    public VoiceSettings Voice { get; set; } = new();
}

public sealed class SettingsStore
{
    private readonly string _path;
    public AppSettings Settings { get; private set; }

    public SettingsStore(string dataDirectory)
    {
        Directory.CreateDirectory(dataDirectory);
        _path = Path.Combine(dataDirectory, "settings.json");
        try { Settings = File.Exists(_path) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_path)) ?? new() : new(); }
        catch { Settings = new(); }
    }

    public void Save()
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Settings, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(tmp, _path, overwrite: true);
        }
        catch { /* settings are best-effort */ }
    }
}
