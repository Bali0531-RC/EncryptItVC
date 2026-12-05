namespace EncryptItVC.Server;

public enum LogLevel { Debug, Info, Warn, Error }

public static class Log
{
    private static readonly object Gate = new();
    private static StreamWriter? _file;
    private static LogLevel _min = LogLevel.Info;

    public static void Configure(string level, string? filePath)
    {
        _min = level.ToUpperInvariant() switch { "DEBUG" => LogLevel.Debug, "WARN" or "WARNING" => LogLevel.Warn, "ERROR" => LogLevel.Error, _ => LogLevel.Info };
        if (!string.IsNullOrWhiteSpace(filePath))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);
            _file = new StreamWriter(new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        }
    }

    public static void Debug(string m) => Write(LogLevel.Debug, m);
    public static void Info(string m) => Write(LogLevel.Info, m);
    public static void Warn(string m) => Write(LogLevel.Warn, m);
    public static void Error(string m) => Write(LogLevel.Error, m);

    private static void Write(LogLevel level, string message)
    {
        if (level < _min) return;
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} [{level.ToString().ToUpperInvariant(),-5}] {message}";
        lock (Gate)
        {
            Console.WriteLine(line);
            _file?.WriteLine(line);
        }
    }
}
