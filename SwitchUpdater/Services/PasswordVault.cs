using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

/// <summary>
/// Switch passwords the user chose to save ("Remember"). They are encrypted with ASP.NET Core Data Protection
/// and stored in settings.db (table saved_passwords, one row per switch type). The encryption keys live in
/// the data folder's "keys" directory (a type's new password, for expired passwords, is stored as "{type}:new"): protected with DPAPI on Windows, owner-only file permissions elsewhere.
/// Anyone who can read both settings.db and the keys folder as this user can recover the passwords.
/// </summary>
public sealed class PasswordVault(IDataProtectionProvider provider, ILogger<PasswordVault> log)
{
    private readonly IDataProtector _protector = provider.CreateProtector("SwitchUpdater.SwitchPasswords.v1");
    private readonly string _dbPath = AppSettings.DatabasePath;

    /// <summary>Configures where Data Protection keeps its keys (also used for the login cookie).</summary>
    public static void AddKeyStorage(IServiceCollection services)
    {
        var dir = new DirectoryInfo(Path.Combine(AppSettings.DataFolder, "keys"));
        if (!dir.Exists)
        {
            if (OperatingSystem.IsWindows()) dir.Create();
            else Directory.CreateDirectory(dir.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        var dp = services.AddDataProtection().SetApplicationName("SwitchUpdater").PersistKeysToFileSystem(dir);
        if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();
    }

    private SqliteConnection Open()
    {
        var conn = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = _dbPath, Pooling = false }.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "CREATE TABLE IF NOT EXISTS saved_passwords (type TEXT PRIMARY KEY, secret TEXT NOT NULL)";
        cmd.ExecuteNonQuery();
        return conn;
    }

    public const string NewSuffix = ":new";

    /// <summary>Fills in the saved passwords of the given types. Returns the keys that had one ("{type}:new" for new passwords).</summary>
    public HashSet<string> LoadInto(IEnumerable<TypeProfile> types)
    {
        var saved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var byKey = types.ToDictionary(t => t.Key, StringComparer.OrdinalIgnoreCase);
            using var conn = Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT type, secret FROM saved_passwords";
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                var key = r.GetString(0);
                bool isNew = key.EndsWith(NewSuffix, StringComparison.Ordinal);
                if (!byKey.TryGetValue(isNew ? key[..^NewSuffix.Length] : key, out var t)) continue;
                try
                {
                    var pw = _protector.Unprotect(r.GetString(1));
                    if (isNew) t.NewPassword = pw; else t.Password = pw;
                    saved.Add(isNew ? t.Key + NewSuffix : t.Key);
                }
                catch (System.Security.Cryptography.CryptographicException ex)
                {
                    // Keys lost or from another machine/user: the password will be asked for again.
                    log.LogWarning("Saved password for switch type {Type} can't be decrypted ({Message}); it will be asked for again", t.Key, ex.Message);
                }
            }
        }
        catch (SqliteException ex)
        {
            log.LogError(ex, "Could not read saved passwords");
        }
        return saved;
    }

    public void Save(string type, string password)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "INSERT OR REPLACE INTO saved_passwords (type, secret) VALUES ($t, $s)";
        cmd.Parameters.AddWithValue("$t", type);
        cmd.Parameters.AddWithValue("$s", _protector.Protect(password));
        cmd.ExecuteNonQuery();
    }

    public void Forget(string type)
    {
        using var conn = Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "DELETE FROM saved_passwords WHERE type = $t";
        cmd.Parameters.AddWithValue("$t", type);
        cmd.ExecuteNonQuery();
    }

    /// <summary>Removes saved passwords of types that no longer exist.</summary>
    public void Retain(IEnumerable<string> keys)
    {
        var keep = keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        using var conn = Open();
        var gone = new List<string>();
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT type FROM saved_passwords";
            using var r = cmd.ExecuteReader();
            while (r.Read())
                if (r.GetString(0) is var k && !keep.Contains(k.EndsWith(NewSuffix, StringComparison.Ordinal) ? k[..^NewSuffix.Length] : k)) gone.Add(k);
        }
        foreach (var k in gone) Forget(k);
    }
}
