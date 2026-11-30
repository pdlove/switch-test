using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using SwitchUpdater.Services.Tftp;

namespace SwitchUpdater.Services;

/// <summary>
/// Manages the firmware files the built-in TFTP server serves (its root folder, never the backup folder):
/// list, upload, delete, rename, checksums. Paths are relative to the root folder with '/' separators.
/// Uploads go to a temporary ".upload-*.part" file first and are renamed into place only when complete.
/// </summary>
public sealed partial class FirmwareStore(TftpServer tftp)
{
    public sealed record FileEntry(string Path, long Size, DateTime Modified, bool Downloading);
    public sealed record Checksums(string Md5, string Sha256);

    /// <summary>Raised when the caller should report a problem to the user (bad name, file busy, ...).</summary>
    public sealed class FirmwareException(string message, int status = StatusCodes.Status400BadRequest) : Exception(message)
    {
        public int Status { get; } = status;
    }

    public const string TempPrefix = ".upload-";
    private readonly ConcurrentDictionary<string, (long Size, DateTime Modified, Checksums Sums)> _sums = new();

    public string Root => tftp.RootFolder;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._\-]{0,127}$")]
    private static partial Regex NameRegex();

    /// <summary>Names allowed for uploads and renames: letters, digits, '.', '_' and '-', no folders.</summary>
    public static string? CheckName(string name) =>
        NameRegex().IsMatch(name) ? null : "Use 1-128 letters, digits, '.', '_' or '-' (starting with a letter or digit), without folders";

    public IReadOnlyList<FileEntry> List()
    {
        if (!Directory.Exists(Root)) return [];
        var active = ActiveDownloads();
        return Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories)
            .Where(f => !TftpServer.IsUnder(f, tftp.BackupFolder) && !System.IO.Path.GetFileName(f).StartsWith(TempPrefix))
            .Select(f => new FileInfo(f))
            .Select(fi => new FileEntry(Rel(fi.FullName), fi.Length, fi.LastWriteTime, active.Contains(Rel(fi.FullName))))
            .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
            .Take(2000)
            .ToList();
    }

    /// <summary>Free space on the drive holding the firmware folder (null if unknown).</summary>
    public long? FreeBytes()
    {
        try { return new DriveInfo(System.IO.Path.GetPathRoot(Root)!).AvailableFreeSpace; }
        catch { return null; }
    }

    /// <summary>Full path of an existing file under the root folder. Throws for anything else.</summary>
    public string Resolve(string rel)
    {
        var path = System.IO.Path.GetFullPath(System.IO.Path.Combine(Root, TftpExpectation.Normalize(rel)));
        if (!TftpServer.IsUnder(path, Root) || TftpServer.IsUnder(path, tftp.BackupFolder))
            throw new FirmwareException("Not a file in the firmware folder");
        if (!File.Exists(path)) throw new FirmwareException($"'{rel}' does not exist", StatusCodes.Status404NotFound);
        return path;
    }

    /// <summary>Files a switch is downloading right now (normalised relative paths).</summary>
    private HashSet<string> ActiveDownloads() =>
        tftp.Transfers.Where(t => t.State == TransferState.Active && t.Direction == TransferDirection.Download)
            .Select(t => TftpExpectation.Normalize(t.File)).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public void EnsureNotDownloading(string rel)
    {
        if (ActiveDownloads().Contains(TftpExpectation.Normalize(rel)))
            throw new FirmwareException($"'{rel}' is being downloaded by a switch right now", StatusCodes.Status409Conflict);
    }

    /// <summary>Streams an upload to a temporary file, then moves it into place.</summary>
    public async Task<FileEntry> UploadAsync(string name, Stream body, long? length, bool overwrite, CancellationToken ct)
    {
        if (CheckName(name) is { } bad) throw new FirmwareException(bad);
        Directory.CreateDirectory(Root);
        var target = System.IO.Path.Combine(Root, name);
        if (File.Exists(target))
        {
            if (!overwrite) throw new FirmwareException($"'{name}' already exists", StatusCodes.Status409Conflict);
            EnsureNotDownloading(name);
        }
        if (length is { } len && FreeBytes() is { } free && len > free)
            throw new FirmwareException($"Not enough disk space: {len:N0} bytes needed, {free:N0} free", StatusCodes.Status507InsufficientStorage);

        var temp = System.IO.Path.Combine(Root, $"{TempPrefix}{Guid.NewGuid():N}.part");
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
                await body.CopyToAsync(fs, 1 << 16, ct);
            var size = new FileInfo(temp).Length;
            if (length is { } expected && size != expected)
                throw new FirmwareException($"Upload incomplete: received {size:N0} of {expected:N0} bytes");
            if (overwrite) EnsureNotDownloading(name); // could have started while uploading
            File.Move(temp, target, overwrite);
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch { /* best effort */ }
        }
        var fi = new FileInfo(target);
        return new FileEntry(name, fi.Length, fi.LastWriteTime, false);
    }

    public void Delete(string rel)
    {
        var path = Resolve(rel);
        EnsureNotDownloading(rel);
        File.Delete(path);
    }

    /// <summary>Renames a file (it stays in its folder). Returns the new relative path.</summary>
    public string Rename(string rel, string newName)
    {
        if (CheckName(newName) is { } bad) throw new FirmwareException(bad);
        var path = Resolve(rel);
        EnsureNotDownloading(rel);
        var target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, newName);
        if (File.Exists(target)) throw new FirmwareException($"'{newName}' already exists", StatusCodes.Status409Conflict);
        File.Move(path, target);
        return Rel(target);
    }

    /// <summary>MD5 and SHA-256, cached until the file changes.</summary>
    public async Task<Checksums> ChecksumsAsync(string rel, CancellationToken ct)
    {
        var path = Resolve(rel);
        var fi = new FileInfo(path);
        if (_sums.TryGetValue(path, out var c) && c.Size == fi.Length && c.Modified == fi.LastWriteTimeUtc) return c.Sums;

        using var md5 = IncrementalHash.CreateHash(HashAlgorithmName.MD5);
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true))
        {
            var buf = new byte[1 << 16];
            int n;
            while ((n = await fs.ReadAsync(buf, ct)) > 0)
            {
                md5.AppendData(buf, 0, n);
                sha.AppendData(buf, 0, n);
            }
        }
        var sums = new Checksums(Convert.ToHexStringLower(md5.GetHashAndReset()), Convert.ToHexStringLower(sha.GetHashAndReset()));
        _sums[path] = (fi.Length, fi.LastWriteTimeUtc, sums);
        return sums;
    }

    private string Rel(string full) => System.IO.Path.GetRelativePath(Root, full).Replace('\\', '/');
}
