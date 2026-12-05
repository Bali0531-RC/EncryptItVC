using Microsoft.Data.Sqlite;

namespace EncryptItVC.Server;

public sealed class UserRecord
{
    public string Username { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    public bool CanCreateChannels { get; set; }
}

public sealed class ChannelRecord
{
    public string Name { get; set; } = "";
    public string Owner { get; set; } = "";
    public bool IsPrivate { get; set; }
    public string PasswordHash { get; set; } = "";
}

/// <summary>SQLite persistence for accounts and channels.</summary>
public sealed class Database : IDisposable
{
    private readonly SqliteConnection _db;
    private readonly object _lock = new();

    public Database(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        _db = new SqliteConnection($"Data Source={path}");
        _db.Open();
        Exec("PRAGMA journal_mode=WAL;");
        Exec("""
            CREATE TABLE IF NOT EXISTS users (
              username TEXT PRIMARY KEY COLLATE NOCASE,
              password_hash TEXT NOT NULL,
              is_admin INTEGER NOT NULL DEFAULT 0,
              can_create_channels INTEGER NOT NULL DEFAULT 0,
              last_login TEXT);
            CREATE TABLE IF NOT EXISTS channels (
              name TEXT PRIMARY KEY COLLATE NOCASE,
              owner TEXT NOT NULL,
              is_private INTEGER NOT NULL DEFAULT 0,
              password_hash TEXT NOT NULL DEFAULT '',
              created TEXT NOT NULL);
            """);
    }

    private void Exec(string sql, params (string, object?)[] args)
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = sql;
            foreach (var (k, v) in args) cmd.Parameters.AddWithValue(k, v ?? DBNull.Value);
            cmd.ExecuteNonQuery();
        }
    }

    public List<UserRecord> LoadUsers()
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT username, password_hash, is_admin, can_create_channels FROM users";
            using var r = cmd.ExecuteReader();
            var list = new List<UserRecord>();
            while (r.Read())
                list.Add(new UserRecord { Username = r.GetString(0), PasswordHash = r.GetString(1), IsAdmin = r.GetInt32(2) != 0, CanCreateChannels = r.GetInt32(3) != 0 });
            return list;
        }
    }

    public void SaveUser(UserRecord u) => Exec("""
        INSERT INTO users (username, password_hash, is_admin, can_create_channels) VALUES ($u, $p, $a, $c)
        ON CONFLICT(username) DO UPDATE SET password_hash=$p, is_admin=$a, can_create_channels=$c
        """, ("$u", u.Username), ("$p", u.PasswordHash), ("$a", u.IsAdmin ? 1 : 0), ("$c", u.CanCreateChannels ? 1 : 0));

    public void TouchLogin(string username) =>
        Exec("UPDATE users SET last_login=$t WHERE username=$u", ("$t", DateTime.UtcNow.ToString("o")), ("$u", username));

    public List<ChannelRecord> LoadChannels()
    {
        lock (_lock)
        {
            using var cmd = _db.CreateCommand();
            cmd.CommandText = "SELECT name, owner, is_private, password_hash FROM channels ORDER BY created";
            using var r = cmd.ExecuteReader();
            var list = new List<ChannelRecord>();
            while (r.Read())
                list.Add(new ChannelRecord { Name = r.GetString(0), Owner = r.GetString(1), IsPrivate = r.GetInt32(2) != 0, PasswordHash = r.GetString(3) });
            return list;
        }
    }

    public void SaveChannel(ChannelRecord c) => Exec("""
        INSERT OR REPLACE INTO channels (name, owner, is_private, password_hash, created) VALUES ($n, $o, $p, $h, $t)
        """, ("$n", c.Name), ("$o", c.Owner), ("$p", c.IsPrivate ? 1 : 0), ("$h", c.PasswordHash), ("$t", DateTime.UtcNow.ToString("o")));

    public void DeleteChannel(string name) => Exec("DELETE FROM channels WHERE name=$n", ("$n", name));

    public void Dispose() { lock (_lock) _db.Dispose(); }
}
