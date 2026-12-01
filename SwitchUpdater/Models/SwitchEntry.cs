using System.Text;

namespace SwitchUpdater.Models;

/// <summary>
/// One switch in the run list. Properties are written by the worker / TFTP threads and read by the web API;
/// every setter bumps <see cref="ChangeTracker"/>.
/// </summary>
public sealed class SwitchEntry
{
    public required int Id { get; init; }
    public required string Host { get; init; }
    /// <summary>True when the list gave a port; otherwise the type's SSH port is used.</summary>
    public bool PortFromList { get; init; }
    /// <summary>Type key from the list, or "" for "auto" (detected on connection).</summary>
    public required string ListedType { get; init; }
    public bool AutoDetect => ListedType.Length == 0;
    public required string Subnet { get; init; }
    /// <summary>Per-switch firmware file, overrides the type default when set.</summary>
    public string? Firmware { get; init; }
    /// <summary>Config template (of the switch's type) this switch is checked against; empty = the type's default.</summary>
    public string Template { get; init; } = "";
    /// <summary>True when the list gave a name; otherwise the switch's hostname replaces it on first connection.</summary>
    public bool NameFromList { get; init; }

    public string HostText => Port == 22 ? Host : $"{Host}:{Port}";

    /// <summary>Identifies the switch across list edits and restarts (used for the staged-firmware record).</summary>
    public string HostKey => $"{Host}:{Port}".ToLowerInvariant();

    private T Set<T>(ref T field, T value)
    {
        field = value;
        ChangeTracker.Bump();
        return value;
    }

    private string _name = "", _hostname = "", _message = "", _versionBefore = "", _versionAfter = "", _model = "";
    private string _sshUser = "", _sshServerVersion = "", _sshHostKey = "", _backupFile = "", _firmwareUsed = "";
    private string _type = "", _stagedFirmware = "";
    private int _port;
    private DateTime? _stagedAt;
    private string _configChange = "", _templateResult = "";
    private string _knownVersion = "", _lastAction = "", _lastMessage = "";
    private SwitchStatus? _lastStatus;
    private DateTime? _lastActivityAt;
    private long? _configVersionId;
    private SwitchStatus _status = SwitchStatus.Pending;
    private Stage _stage = Stage.None;
    private bool _sshConnected;
    private double? _progress;
    private long _transferBytes;
    private long? _transferTotal;
    private DateTime? _startedAt, _finishedAt;

    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>Type key in use: the listed type, or the detected one for "auto" entries ("" until detected).</summary>
    public string Type { get => _type; set => Set(ref _type, value); }
    public required int Port { get => _port; set => Set(ref _port, value); }
    /// <summary>Firmware file installed by a "stage only" run and not yet activated (kept across resets and restarts).</summary>
    public string StagedFirmware { get => _stagedFirmware; set => Set(ref _stagedFirmware, value); }
    public DateTime? StagedAt { get => _stagedAt; set => Set(ref _stagedAt, value); }
    /// <summary>This run's backup compared with the previous one in the config archive: "+3 −1", "unchanged" or "first backup".</summary>
    public string ConfigChange { get => _configChange; set => Set(ref _configChange, value); }
    public long? ConfigVersionId { get => _configVersionId; set => Set(ref _configVersionId, value); }
    /// <summary>This run's backup checked against the switch type's template: "matches the template", "3 missing, 2 extra"; "" without a template.</summary>
    public string TemplateResult { get => _templateResult; set => Set(ref _templateResult, value); }

    // Remembered across resets, list edits and restarts (settings.db, switch_state):
    /// <summary>Firmware version last seen on the switch.</summary>
    public string KnownVersion { get => _knownVersion; set => Set(ref _knownVersion, value); }
    /// <summary>What was last done to the switch: Update, Stage, Activate, Backup, Run or Script.</summary>
    public string LastAction { get => _lastAction; set => Set(ref _lastAction, value); }
    public SwitchStatus? LastStatus { get => _lastStatus; set => Set(ref _lastStatus, value); }
    public string LastMessage { get => _lastMessage; set => Set(ref _lastMessage, value); }
    public DateTime? LastActivityAt { get => _lastActivityAt; set => Set(ref _lastActivityAt, value); }
    /// <summary>Hostname reported by the switch, read on every connection (kept across resets and restarts).</summary>
    public string Hostname { get => _hostname; set => Set(ref _hostname, value); }
    public SwitchStatus Status { get => _status; set => Set(ref _status, value); }
    public Stage Stage { get => _stage; set => Set(ref _stage, value); }
    /// <summary>Extra detail: result text, error, or note about the current stage.</summary>
    public string Message { get => _message; set => Set(ref _message, value); }
    public string VersionBefore { get => _versionBefore; set => Set(ref _versionBefore, value); }
    public string VersionAfter { get => _versionAfter; set => Set(ref _versionAfter, value); }
    public string Model { get => _model; set => Set(ref _model, value); }
    public string SshUser { get => _sshUser; set => Set(ref _sshUser, value); }
    public string SshServerVersion { get => _sshServerVersion; set => Set(ref _sshServerVersion, value); }
    public string SshHostKey { get => _sshHostKey; set => Set(ref _sshHostKey, value); }
    public bool SshConnected { get => _sshConnected; set => Set(ref _sshConnected, value); }
    public string BackupFile { get => _backupFile; set => Set(ref _backupFile, value); }
    public string FirmwareUsed { get => _firmwareUsed; set => Set(ref _firmwareUsed, value); }
    /// <summary>Firmware download progress 0-100 (only when the built-in TFTP server sees the transfer).</summary>
    public double? Progress { get => _progress; set => Set(ref _progress, value); }
    public long TransferBytes { get => _transferBytes; set => Set(ref _transferBytes, value); }
    private long _lastTransferTicks;
    /// <summary>When the built-in TFTP server last moved data for this switch's firmware download.</summary>
    public DateTime LastTransferActivityUtc
    {
        get => new(Interlocked.Read(ref _lastTransferTicks), DateTimeKind.Utc);
        set => Interlocked.Exchange(ref _lastTransferTicks, value.Ticks);
    }
    /// <summary>True while a firmware download is moving data (activity within the last minute).</summary>
    public bool TransferActive => DateTime.UtcNow - LastTransferActivityUtc < TimeSpan.FromSeconds(60);
    public long? TransferTotal { get => _transferTotal; set => Set(ref _transferTotal, value); }
    public DateTime? StartedAt { get => _startedAt; set => Set(ref _startedAt, value); }
    public DateTime? FinishedAt { get => _finishedAt; set => Set(ref _finishedAt, value); }

    public string Elapsed
    {
        get
        {
            if (StartedAt is not { } start) return "";
            var span = (FinishedAt ?? DateTime.Now) - start;
            return span.ToString(span.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss");
        }
    }

    // ---------------- workflow helpers ----------------

    public void EnterStage(Stage stage, string message = "")
    {
        Info($"--- {stage.Text()} ---");
        Stage = stage;
        Message = message;
        if (stage != Stage.DownloadingFile && stage != Stage.ValidatingFile) Progress = null;
    }

    public void Finish(SwitchStatus status, string message)
    {
        Info($"{status}: {message}");
        if (status is SwitchStatus.Success or SwitchStatus.Warning) Stage = Stage.Done;
        Message = message;
        Status = status;
    }

    public void Reset()
    {
        Status = SwitchStatus.Pending;
        Stage = Stage.None;
        Message = VersionBefore = VersionAfter = ""; // Hostname, Model and the Last*/Known* values describe the switch: kept
        SshServerVersion = SshHostKey = BackupFile = FirmwareUsed = ConfigChange = TemplateResult = "";
        ConfigVersionId = null;
        SshConnected = false;
        Progress = null;
        TransferBytes = 0;
        TransferTotal = null;
        LastTransferActivityUtc = default;
        StartedAt = FinishedAt = null;
        ClearLog();
    }

    // ---------------- transcript ----------------
    // Text before the last '\n' never changes ('\b' only erases within the current line),
    // so the web UI can fetch it incrementally by offset.

    private readonly StringBuilder _log = new();
    private readonly object _logLock = new();
    private int _logGeneration;

    public string LogText
    {
        get { lock (_logLock) return _log.ToString(); }
    }

    /// <summary>Returns complete lines from <paramref name="from"/> plus the unfinished last line.</summary>
    public (int Generation, string Committed, int Next, string Partial) ReadLog(int generation, int from)
    {
        lock (_logLock)
        {
            if (generation != _logGeneration || from > _log.Length) from = 0;
            int lastNl = -1;
            for (int i = _log.Length - 1; i >= 0; i--)
                if (_log[i] == '\n') { lastNl = i; break; }
            int committedEnd = lastNl + 1;
            if (from > committedEnd) from = committedEnd;
            return (_logGeneration,
                _log.ToString(from, committedEnd - from),
                committedEnd,
                _log.ToString(committedEnd, _log.Length - committedEnd));
        }
    }

    /// <summary>Appends cleaned terminal text. A '\b' removes the previous character on the current line.</summary>
    public void AppendTerminal(string text)
    {
        lock (_logLock)
        {
            foreach (var c in text)
            {
                if (c == '\b')
                {
                    if (_log.Length > 0 && _log[^1] != '\n') _log.Length--;
                }
                else _log.Append(c);
            }
        }
        ChangeTracker.Bump();
    }

    /// <summary>Adds a tool message on its own line.</summary>
    public void Info(string message)
    {
        lock (_logLock)
        {
            if (_log.Length > 0 && _log[^1] != '\n') _log.Append('\n');
            _log.Append($"=== [{DateTime.Now:HH:mm:ss}] {message}\n");
        }
        ChangeTracker.Bump();
    }

    public void ClearLog()
    {
        lock (_logLock) { _log.Clear(); _logGeneration++; }
        ChangeTracker.Bump();
    }
}
