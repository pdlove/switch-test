using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;

namespace SwitchUpdater.Web;

/// <summary>
/// The web UI password. Only a salted PBKDF2 hash is stored, in the settings database (table ui_auth).
/// On first launch a random password is generated and printed to the console.
/// "UiPassword" in the configuration (appsettings.json, --UiPassword=..., environment) overrides the stored one.
/// </summary>
public sealed class UiPassword(IConfiguration config)
{
    private const int Iterations = 210_000;
    private const string Alphabet = "abcdefghjkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789"; // no 0/O, 1/l/I

    private readonly string _dbPath = AppSettings.DatabasePath;
    private readonly object _lock = new();
    private Stored? _cached;
    private DateTime _cachedAt;

    private sealed record Stored(byte[] Hash, byte[] Salt, int Iterations);

    /// <summary>True when the password comes from the configuration and can't be changed here.</summary>
    public bool FromConfig => ConfigPassword.Length > 0;
    private string ConfigPassword => config["UiPassword"] ?? "";

    /// <summary>Generates and stores a password if none exists yet. Returns the new password, or null.</summary>
    public string? EnsureExists()
    {
        if (FromConfig || Load(force: true) is not null) return null;
        var pw = Generate();
        Set(pw);
        return pw;
    }

    public static string Generate()
    {
        var sb = new StringBuilder();
        for (int i = 0; i < 16; i++)
        {
            if (i > 0 && i % 4 == 0) sb.Append('-');
            sb.Append(Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]);
        }
        return sb.ToString();
    }

    public void Set(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Derive(password, salt, Iterations);
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO ui_auth (id, hash, salt, iterations, changed) VALUES (1, $h, $s, $i, $c)";
        cmd.Parameters.AddWithValue("$h", hash);
        cmd.Parameters.AddWithValue("$s", salt);
        cmd.Parameters.AddWithValue("$i", Iterations);
        cmd.Parameters.AddWithValue("$c", DateTime.UtcNow.ToString("O"));
        cmd.ExecuteNonQuery();
        lock (_lock) _cached = null;
    }

    public bool Verify(string? password)
    {
        password ??= "";
        if (FromConfig)
        {
            return CryptographicOperations.FixedTimeEquals(
                SHA256.HashData(Encoding.UTF8.GetBytes(password)),
                SHA256.HashData(Encoding.UTF8.GetBytes(ConfigPassword)));
        }
        var s = Load(force: true); // always fresh, so a password set from the console works immediately
        if (s is null) return false;
        return CryptographicOperations.FixedTimeEquals(Derive(password, s.Salt, s.Iterations), s.Hash);
    }

    /// <summary>
    /// Changes whenever the password changes. Stored in the login cookie, so changing the password logs out every
    /// other session (including after "set-password" on the console, within a few seconds).
    /// </summary>
    public string Stamp()
    {
        byte[] basis = FromConfig
            ? SHA256.HashData(Encoding.UTF8.GetBytes("cfg:" + ConfigPassword))
            : Load(force: false)?.Hash ?? [];
        return Convert.ToHexString(SHA256.HashData(basis), 0, 8);
    }

    private Stored? Load(bool force)
    {
        lock (_lock)
        {
            if (!force && _cached is not null && DateTime.UtcNow - _cachedAt < TimeSpan.FromSeconds(5)) return _cached;
        }
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT hash, salt, iterations FROM ui_auth WHERE id = 1";
        using var r = cmd.ExecuteReader();
        Stored? s = r.Read() ? new Stored((byte[])r[0], (byte[])r[1], r.GetInt32(2)) : null;
        lock (_lock) { _cached = s; _cachedAt = DateTime.UtcNow; }
        return s;
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    private SqliteConnection Open()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(_dbPath)!);
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS ui_auth (
                id         INTEGER PRIMARY KEY CHECK (id = 1),
                hash       BLOB NOT NULL,
                salt       BLOB NOT NULL,
                iterations INTEGER NOT NULL,
                changed    TEXT
            );
            """;
        cmd.ExecuteNonQuery();
        return conn;
    }
}
