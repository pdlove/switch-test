using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services.Tftp;

public enum TransferDirection { Download, Upload }
public enum TransferState { Active, Completed, Failed }

/// <summary>One TFTP transfer, as shown in the UI. Download = a switch reading a file from us.</summary>
public sealed class TransferInfo
{
    public required int Id { get; init; }
    public required string Client { get; init; }
    public required IPAddress ClientAddress { get; init; }
    public required string File { get; init; }
    public required TransferDirection Direction { get; init; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public long Bytes { get; set; }
    public long? Total { get; set; }
    public DateTime? FinishedAt { get; set; }
    public TransferState State { get; set; } = TransferState.Active;
    public string? Error { get; set; }
    public string? SwitchName { get; set; }
    public string? SavedPath { get; set; }
    /// <summary>Packets sent again because no acknowledgement came back in time (a sign of packet loss).</summary>
    public int Retransmits { get; set; }
    /// <summary>Smoothed round-trip time to the client, in milliseconds.</summary>
    public int? RttMs { get; set; }
    public double? Percent => Total is > 0 ? Math.Min(100.0, Bytes * 100.0 / Total.Value) : null;
}

/// <summary>
/// Registered by a worker so transfers from its switch are reported back to it.
/// Matched by the switch's IP address, or failing that by file name.
/// </summary>
public sealed class TftpExpectation : IDisposable
{
    private readonly TftpServer _server;
    private readonly HashSet<string> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<TransferInfo> _completed = [];

    internal TftpExpectation(TftpServer server, string switchName, IReadOnlyCollection<IPAddress> addresses)
    {
        _server = server;
        SwitchName = switchName;
        Addresses = addresses;
    }

    public string SwitchName { get; set; }
    public IReadOnlyCollection<IPAddress> Addresses { get; }

    public event Action<TransferInfo>? Progress;
    public event Action<TransferInfo>? Finished;

    public void AddFile(string file)
    {
        lock (_files) _files.Add(Normalize(file));
    }

    public bool HasFile(string file)
    {
        lock (_files) return _files.Contains(Normalize(file));
    }

    /// <summary>Completed (successful) transfers seen for this switch.</summary>
    public IReadOnlyList<TransferInfo> Completed
    {
        get { lock (_completed) return _completed.ToList(); }
    }

    internal static string Normalize(string file) => file.Replace('\\', '/').TrimStart('/');

    internal void RaiseProgress(TransferInfo t) => Progress?.Invoke(t);

    internal void RaiseFinished(TransferInfo t)
    {
        if (t.State == TransferState.Completed)
            lock (_completed) _completed.Add(t);
        Finished?.Invoke(t);
    }

    public void Dispose() => _server.Remove(this);
}

/// <summary>
/// Minimal TFTP server (RFC 1350) with the blksize / tsize / timeout options (RFC 2347-2349)
/// and block-number rollover, so images larger than 32 MB work.
/// Read requests are served from the root folder; write requests are stored in the backup folder.
/// </summary>
public sealed partial class TftpServer(ILogger<TftpServer> log) : IHostedService, IDisposable
{
    private const ushort OpRrq = 1, OpWrq = 2, OpData = 3, OpAck = 4, OpError = 5, OpOack = 6;
    private const int MaxBlockSize = 1468;           // stay within an Ethernet MTU
    private const long MaxUploadBytes = 64L << 20;   // config backups are small

    private readonly ConcurrentDictionary<int, TransferInfo> _transfers = new();
    private readonly List<TftpExpectation> _expectations = [];
    private int _nextId;

    private UdpClient? _listener;
    private CancellationTokenSource? _cts;
    private AppSettings? _settings;

    public bool Enabled { get; private set; }
    public bool IsListening { get; private set; }
    public int Port { get; private set; }
    public string? Error { get; private set; }
    public string RootFolder { get; private set; } = "";
    public string BackupFolder { get; private set; } = "";

    [GeneratedRegex(@"^[A-Za-z0-9._\-]{1,128}$")]
    private static partial Regex SafeUploadName();

    public IReadOnlyList<TransferInfo> Transfers =>
        _transfers.Values.OrderByDescending(t => t.Id).Take(30).ToList();

    // ---------------- lifecycle ----------------

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask; // started by Configure

    public Task StopAsync(CancellationToken cancellationToken)
    {
        StopListener();
        return Task.CompletedTask;
    }

    /// <summary>(Re)starts the listener with the given settings.</summary>
    public void Configure(AppSettings settings)
    {
        StopListener();
        _settings = settings;
        Enabled = settings.TftpEnabled;
        Port = settings.TftpPort;
        RootFolder = Path.GetFullPath(settings.TftpRootFolder);
        BackupFolder = Path.GetFullPath(settings.TftpBackupFolder);
        Error = null;
        ChangeTracker.Bump();
        if (!Enabled) return;

        try
        {
            Directory.CreateDirectory(RootFolder);
            Directory.CreateDirectory(BackupFolder);
            var udp = new UdpClient(AddressFamily.InterNetwork);
            DisableConnReset(udp);
            udp.Client.Bind(new IPEndPoint(IPAddress.Any, Port));
            _listener = udp;
            _cts = new CancellationTokenSource();
            IsListening = true;
            _ = Task.Run(() => ListenLoop(udp, _cts.Token));
            log.LogInformation("TFTP server listening on UDP {Port}, root {Root}, backups {Backups}", Port, RootFolder, BackupFolder);
        }
        catch (Exception ex)
        {
            IsListening = false;
            Error = ex is SocketException { SocketErrorCode: SocketError.AccessDenied }
                ? $"Permission denied binding UDP port {Port} (ports below 1024 need admin/root or CAP_NET_BIND_SERVICE)"
                : $"Cannot listen on UDP port {Port}: {ex.Message}";
            log.LogError("{Error}", Error);
        }
        ChangeTracker.Bump();
    }

    private void StopListener()
    {
        _cts?.Cancel();
        _listener?.Dispose();
        _listener = null;
        _cts = null;
        IsListening = false;
    }

    public void Dispose() => StopListener();

    /// <summary>Takes new settings that don't need the listener restarted (timing, block size).</summary>
    public void UseSettings(AppSettings settings) => _settings = settings;

    private int Retries => Math.Clamp(_settings?.TftpRetries ?? 10, 1, 100);

    // ---------------- expectations ----------------

    public TftpExpectation Expect(string switchName, IReadOnlyCollection<IPAddress> addresses)
    {
        var e = new TftpExpectation(this, switchName, addresses);
        lock (_expectations) _expectations.Add(e);
        return e;
    }

    internal void Remove(TftpExpectation e)
    {
        lock (_expectations) _expectations.Remove(e);
    }

    private TftpExpectation? Match(IPAddress client, string file)
    {
        lock (_expectations)
        {
            var byIp = _expectations.Where(e => e.Addresses.Contains(client)).ToList();
            if (byIp.Count == 1) return byIp[0];
            var byFile = (byIp.Count > 1 ? byIp : _expectations).Where(e => e.HasFile(file)).ToList();
            return byFile.Count == 1 ? byFile[0] : null;
        }
    }

    // ---------------- request handling ----------------

    private async Task ListenLoop(UdpClient udp, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult r;
            try
            {
                r = await udp.ReceiveAsync(ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { continue; }

            _ = Task.Run(() => HandleRequestAsync(r.Buffer, r.RemoteEndPoint, ct), ct);
        }
    }

    private async Task HandleRequestAsync(byte[] packet, IPEndPoint remote, CancellationToken ct)
    {
        using var sock = new UdpClient(new IPEndPoint(IPAddress.Any, 0));
        DisableConnReset(sock);
        sock.Connect(remote);

        if (!TryParseRequest(packet, out var op, out var file, out var options))
        {
            await SendErrorAsync(sock, 4, "Illegal TFTP operation");
            return;
        }

        var expectation = Match(remote.Address, file);
        var t = new TransferInfo
        {
            Id = Interlocked.Increment(ref _nextId),
            Client = remote.ToString(),
            ClientAddress = remote.Address,
            File = file,
            Direction = op == OpRrq ? TransferDirection.Download : TransferDirection.Upload,
            SwitchName = expectation?.SwitchName,
        };
        _transfers[t.Id] = t;
        Prune();
        log.LogInformation("TFTP {Dir} '{File}' from {Client}", t.Direction, file, t.Client);

        try
        {
            if (op == OpRrq) await SendFileAsync(sock, t, options, expectation, ct);
            else await ReceiveFileAsync(sock, t, options, expectation, ct);
            t.State = TransferState.Completed;
        }
        catch (Exception ex) when (ex is TftpFailure or IOException or SocketException or OperationCanceledException or UnauthorizedAccessException)
        {
            t.State = TransferState.Failed;
            t.Error = ex is OperationCanceledException ? "Server stopped" : ex.Message;
            if (ex is TftpFailure { Code: { } code, SendToClient: true })
                await SendErrorAsync(sock, code, ex.Message);
            else if (ex is IOException or UnauthorizedAccessException)
                await SendErrorAsync(sock, 0, ex.Message);
            log.LogWarning("TFTP {Dir} '{File}' from {Client} failed: {Error}", t.Direction, file, t.Client, t.Error);
        }
        finally
        {
            t.FinishedAt = DateTime.Now;
            ChangeTracker.Bump();
            expectation?.RaiseFinished(t);
        }
    }

    private sealed class TftpFailure(string message, ushort? code = null, bool sendToClient = true) : Exception(message)
    {
        public ushort? Code { get; } = code;
        public bool SendToClient { get; } = sendToClient;
    }

    private record struct Negotiated(int BlockSize, TimeSpan Timeout, List<KeyValuePair<string, string>> Oack);

    private Negotiated Negotiate(Dictionary<string, string> options, Func<long?> tsizeForReply, Action<long>? tsizeFromClient)
    {
        int blk = 512;
        var timeout = TimeSpan.FromSeconds(Math.Clamp(_settings?.TftpRetransmitSeconds ?? 5, 1, 255));
        int maxBlk = Math.Clamp(_settings?.TftpMaxBlockSize ?? MaxBlockSize, 512, MaxBlockSize);
        var oack = new List<KeyValuePair<string, string>>();
        if (options.TryGetValue("blksize", out var b) && int.TryParse(b, out var bs) && bs >= 8)
        {
            blk = Math.Min(bs, maxBlk);
            oack.Add(new("blksize", blk.ToString()));
        }
        if (options.TryGetValue("timeout", out var to) && int.TryParse(to, out var ts) && ts is >= 1 and <= 255)
        {
            timeout = TimeSpan.FromSeconds(ts);
            oack.Add(new("timeout", ts.ToString()));
        }
        if (options.TryGetValue("tsize", out var tz) && long.TryParse(tz, out var tsize))
        {
            tsizeFromClient?.Invoke(tsize);
            var reply = tsizeForReply() ?? tsize;
            oack.Add(new("tsize", reply.ToString()));
        }
        return new Negotiated(blk, timeout, oack);
    }

    // ---- RRQ: switch downloads a file from us ----

    private async Task SendFileAsync(UdpClient sock, TransferInfo t, Dictionary<string, string> options,
        TftpExpectation? exp, CancellationToken ct)
    {
        var rel = TftpExpectation.Normalize(t.File);
        var path = Path.GetFullPath(Path.Combine(RootFolder, rel));
        if (!IsUnder(path, RootFolder) || IsUnder(path, BackupFolder))
            throw new TftpFailure("Access violation", 2);
        if (!File.Exists(path))
            throw new TftpFailure("File not found", 1);

        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, useAsync: true);
        t.Total = fs.Length;
        var n = Negotiate(options, () => fs.Length, null);

        var rto = new RetransmitTimer(n.Timeout);
        if (n.Oack.Count > 0)
        {
            var oack = BuildOack(n.Oack);
            if (!await SendAndWaitAckAsync(sock, oack, oack.Length, 0, rto, t, ct))
                throw new TftpFailure("Timed out waiting for option acknowledgement", sendToClient: false);
        }

        var buf = new byte[4 + n.BlockSize];
        ushort block = 1;
        var lastReport = DateTime.MinValue;
        while (true)
        {
            int len = await ReadFullAsync(fs, buf.AsMemory(4, n.BlockSize), ct);
            BinaryPrimitives.WriteUInt16BigEndian(buf, OpData);
            BinaryPrimitives.WriteUInt16BigEndian(buf.AsSpan(2), block);
            if (!await SendAndWaitAckAsync(sock, buf, 4 + len, block, rto, t, ct))
                throw new TftpFailure($"No acknowledgement for block {block} after {Retries} retransmissions ({t.Bytes:N0} bytes sent)", sendToClient: false);

            t.Bytes += len;
            ChangeTracker.Bump();
            if (DateTime.UtcNow - lastReport > TimeSpan.FromMilliseconds(250) || len < n.BlockSize)
            {
                lastReport = DateTime.UtcNow;
                exp?.RaiseProgress(t);
            }
            if (len < n.BlockSize) break;
            block = unchecked((ushort)(block + 1)); // rolls over to 0 after 65535
        }
    }

    // ---- WRQ: switch uploads a file (config backup) to us ----

    private async Task ReceiveFileAsync(UdpClient sock, TransferInfo t, Dictionary<string, string> options,
        TftpExpectation? exp, CancellationToken ct)
    {
        var name = TftpExpectation.Normalize(t.File);
        if (!SafeUploadName().IsMatch(name) || name.StartsWith('.'))
            throw new TftpFailure("Access violation: upload names may only contain letters, digits, '.', '_' and '-'", 2);
        bool allowed = exp is not null || _settings?.TftpAllowUploadsFromAnyHost == true;
        if (!allowed)
            throw new TftpFailure("Access violation: uploads are only accepted from switches in the current run", 2);

        var final = Path.Combine(BackupFolder, name);
        if (File.Exists(final)) throw new TftpFailure("File already exists", 6);

        var n = Negotiate(options, () => null, size =>
        {
            if (size > MaxUploadBytes) throw new TftpFailure("File too large", 3);
            t.Total = size > 0 ? size : null;
        });

        var temp = final + ".part";
        try
        {
            await using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, useAsync: true))
            {
                byte[] lastAck = n.Oack.Count > 0 ? BuildOack(n.Oack) : BuildAck(0);
                await sock.SendAsync(lastAck, ct);

                ushort expected = 1;
                int retries = 0;
                while (true)
                {
                    var pkt = await ReceiveAsync(sock, n.Timeout, ct);
                    if (pkt is null)
                    {
                        if (++retries > Retries) throw new TftpFailure("Timed out waiting for data", sendToClient: false);
                        await sock.SendAsync(lastAck, ct);
                        continue;
                    }
                    if (pkt.Length < 4) continue;
                    var op = BinaryPrimitives.ReadUInt16BigEndian(pkt);
                    if (op == OpError) throw new TftpFailure("Client aborted: " + ErrorText(pkt), sendToClient: false);
                    if (op != OpData) continue;

                    var blk = BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(2));
                    if (blk == expected)
                    {
                        int len = pkt.Length - 4;
                        if (t.Bytes + len > MaxUploadBytes) throw new TftpFailure("File too large", 3);
                        await fs.WriteAsync(pkt.AsMemory(4, len), ct);
                        t.Bytes += len;
                        ChangeTracker.Bump();
                        lastAck = BuildAck(blk);
                        await sock.SendAsync(lastAck, ct);
                        retries = 0;
                        if (len < n.BlockSize) break;
                        expected = unchecked((ushort)(expected + 1));
                    }
                    else if (blk == unchecked((ushort)(expected - 1)))
                    {
                        await sock.SendAsync(lastAck, ct); // our ACK was lost; resend
                    }
                }

                // Dally briefly in case our final ACK was lost and the client retransmits.
                var extra = await ReceiveAsync(sock, TimeSpan.FromMilliseconds(500), ct);
                if (extra is not null) await sock.SendAsync(lastAck, ct);
            }
            File.Move(temp, final);
            t.SavedPath = final;
            t.Total ??= t.Bytes;
        }
        finally
        {
            if (File.Exists(temp)) try { File.Delete(temp); } catch { /* ignore */ }
        }
    }

    // ---------------- packet helpers ----------------

    private static bool TryParseRequest(byte[] p, out ushort op, out string file, out Dictionary<string, string> options)
    {
        op = 0;
        file = "";
        options = new(StringComparer.OrdinalIgnoreCase);
        if (p.Length < 4) return false;
        op = BinaryPrimitives.ReadUInt16BigEndian(p);
        if (op is not (OpRrq or OpWrq)) return false;

        var fields = Encoding.ASCII.GetString(p, 2, p.Length - 2).Split('\0');
        if (fields.Length < 2 || fields[0].Length == 0) return false;
        file = fields[0];
        var mode = fields[1].ToLowerInvariant();
        if (mode is not ("octet" or "netascii")) return false; // netascii is served as binary, as most servers do
        for (int i = 2; i + 1 < fields.Length; i += 2)
            if (fields[i].Length > 0) options[fields[i].ToLowerInvariant()] = fields[i + 1];
        return true;
    }

    private static byte[] BuildAck(ushort block)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(b, OpAck);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), block);
        return b;
    }

    private static byte[] BuildOack(List<KeyValuePair<string, string>> opts)
    {
        var ms = new MemoryStream();
        ms.Write([0, (byte)OpOack]);
        foreach (var (k, v) in opts)
        {
            ms.Write(Encoding.ASCII.GetBytes(k)); ms.WriteByte(0);
            ms.Write(Encoding.ASCII.GetBytes(v)); ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    private static string ErrorText(byte[] pkt) =>
        pkt.Length > 4 ? Encoding.ASCII.GetString(pkt, 4, pkt.Length - 4).TrimEnd('\0') : "";

    private static async Task SendErrorAsync(UdpClient sock, ushort code, string message)
    {
        try
        {
            var msg = Encoding.ASCII.GetBytes(message.Length > 200 ? message[..200] : message);
            var b = new byte[5 + msg.Length];
            BinaryPrimitives.WriteUInt16BigEndian(b, OpError);
            BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2), code);
            msg.CopyTo(b, 4);
            await sock.SendAsync(b);
        }
        catch
        {
            // best effort
        }
    }

    /// <summary>
    /// Sends a packet and waits for the ACK of <paramref name="block"/>, resending it when the ACK is late.
    /// The wait adapts to the measured round-trip time, so a lost packet on a slow link costs about two
    /// round trips instead of the full retransmit time; each further resend of the same block waits twice
    /// as long, up to the configured/negotiated retransmit time.
    /// Duplicate (older) ACKs are ignored, avoiding the Sorcerer's Apprentice problem.
    /// </summary>
    private async Task<bool> SendAndWaitAckAsync(UdpClient sock, byte[] buf, int len, ushort block,
        RetransmitTimer rto, TransferInfo t, CancellationToken ct)
    {
        int retries = Retries;
        var wait = rto.Current;
        for (int attempt = 0; attempt <= retries; attempt++)
        {
            if (attempt > 0)
            {
                t.Retransmits++;
                wait = rto.Backoff(wait);
            }
            await sock.SendAsync(buf.AsMemory(0, len), ct);
            var sent = DateTime.UtcNow;
            var deadline = sent + wait;
            while (true)
            {
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero) break;
                var pkt = await ReceiveAsync(sock, remaining, ct);
                if (pkt is null) break;
                if (pkt.Length < 4) continue;
                var op = BinaryPrimitives.ReadUInt16BigEndian(pkt);
                if (op == OpError) throw new TftpFailure("Client aborted: " + ErrorText(pkt), sendToClient: false);
                if (op == OpAck && BinaryPrimitives.ReadUInt16BigEndian(pkt.AsSpan(2)) == block)
                {
                    if (attempt == 0) // Karn's rule: only time packets that weren't resent
                    {
                        rto.Sample(DateTime.UtcNow - sent);
                        t.RttMs = rto.SmoothedMs;
                    }
                    return true;
                }
            }
        }
        return false;
    }

    /// <summary>Retransmission timeout in the style of TCP (RFC 6298): smoothed RTT + 4 × variation,
    /// between 300 ms and the configured/negotiated maximum.</summary>
    private sealed class RetransmitTimer(TimeSpan max)
    {
        private static readonly TimeSpan Min = TimeSpan.FromMilliseconds(300);
        private double _srtt = -1, _rttvar;

        public int? SmoothedMs => _srtt < 0 ? null : (int)Math.Round(_srtt);

        /// <summary>Wait before the first resend of a packet.</summary>
        public TimeSpan Current => _srtt < 0
            ? Clamp(TimeSpan.FromSeconds(1))                       // nothing measured yet
            : Clamp(TimeSpan.FromMilliseconds(_srtt + Math.Max(4 * _rttvar, 100)));

        public TimeSpan Backoff(TimeSpan previous) => Clamp(previous * 2);

        public void Sample(TimeSpan rtt)
        {
            double r = rtt.TotalMilliseconds;
            if (_srtt < 0) { _srtt = r; _rttvar = r / 2; return; }
            _rttvar = 0.75 * _rttvar + 0.25 * Math.Abs(_srtt - r);
            _srtt = 0.875 * _srtt + 0.125 * r;
        }

        private TimeSpan Clamp(TimeSpan t) => t < Min ? (max < Min ? max : Min) : t > max ? max : t;
    }

    private static async Task<byte[]?> ReceiveAsync(UdpClient sock, TimeSpan timeout, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(timeout);
        try
        {
            return (await sock.ReceiveAsync(cts.Token)).Buffer;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
        catch (SocketException)
        {
            return null; // e.g. ICMP port unreachable
        }
    }

    private static async Task<int> ReadFullAsync(Stream s, Memory<byte> buf, CancellationToken ct)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf[total..], ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    internal static bool IsUnder(string path, string folder)
    {
        var f = folder.EndsWith(Path.DirectorySeparatorChar) ? folder : folder + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return path.StartsWith(f, cmp);
    }

    private static void DisableConnReset(UdpClient udp)
    {
        // On Windows an ICMP "port unreachable" otherwise breaks the socket's next receive.
        if (OperatingSystem.IsWindows())
            udp.Client.IOControl(unchecked((int)0x9800000C), [0, 0, 0, 0], null);
    }

    private void Prune()
    {
        if (_transfers.Count <= 60) return;
        foreach (var old in _transfers.Values.Where(t => t.State != TransferState.Active).OrderBy(t => t.Id).Take(_transfers.Count - 50))
            _transfers.TryRemove(old.Id, out _);
    }

    /// <summary>Firmware files available in the root folder (relative paths), for the settings page.</summary>
    public IReadOnlyList<string> ListFiles()
    {
        try
        {
            if (!Directory.Exists(RootFolder)) return [];
            return Directory.EnumerateFiles(RootFolder, "*", SearchOption.AllDirectories)
                .Where(f => !IsUnder(f, BackupFolder) && !Path.GetFileName(f).StartsWith(FirmwareStore.TempPrefix))
                .Select(f => Path.GetRelativePath(RootFolder, f).Replace('\\', '/'))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .Take(500)
                .ToList();
        }
        catch
        {
            return [];
        }
    }

    public bool FileExists(string rel)
    {
        var path = Path.GetFullPath(Path.Combine(RootFolder, TftpExpectation.Normalize(rel)));
        return IsUnder(path, RootFolder) && File.Exists(path);
    }
}
