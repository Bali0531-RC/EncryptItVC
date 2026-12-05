using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace EncryptItVC.Server;

public sealed class ServerConfig
{
    public ServerSettings Server { get; set; } = new();
    public SecuritySettings Security { get; set; } = new();
    public AdminSettings Admin { get; set; } = new();
    public DatabaseSettings Database { get; set; } = new();
    public ChannelSettings Channels { get; set; } = new();
    public LoggingSettings Logging { get; set; } = new();

    /// <summary>Directory of the config file; relative paths inside the config resolve against it.</summary>
    [YamlIgnore] public string BaseDirectory { get; set; } = Directory.GetCurrentDirectory();

    public string Resolve(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(BaseDirectory, path));

    public static ServerConfig Load(string path)
    {
        var yaml = File.ReadAllText(path);
        var deserializer = new DeserializerBuilder()
            .WithNamingConvention(UnderscoredNamingConvention.Instance)
            .IgnoreUnmatchedProperties()
            .Build();
        var cfg = deserializer.Deserialize<ServerConfig>(yaml) ?? new ServerConfig();
        cfg.BaseDirectory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return cfg;
    }
}

public sealed class ServerSettings
{
    public string Host { get; set; } = "0.0.0.0";
    public int Port { get; set; } = 7777;
    public int Voice_Port { get; set; } = 7778;
    public string Name { get; set; } = "EncryptItVC Server";
}

public sealed class SecuritySettings
{
    public int Max_Connections { get; set; } = 100;
    public string Tls_Cert_Path { get; set; } = "";
    public string Tls_Cert_Password { get; set; } = "";
}

public sealed class AdminSettings
{
    public string Username { get; set; } = "admin";
    public string Password { get; set; } = "change-me-please";
}

public sealed class DatabaseSettings
{
    public string Type { get; set; } = "sqlite";
    public string Path { get; set; } = "data/server_data.db";
}

public sealed class ChannelSettings
{
    public string Default_Channel { get; set; } = "Lobby";
    public int Max_Channels { get; set; } = 50;
}

public sealed class LoggingSettings
{
    public string Level { get; set; } = "INFO";
    public string File { get; set; } = "data/server.log";
}
