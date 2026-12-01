using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;
using Renci.SshNet.Common;
using SwitchUpdater.Models;

namespace SwitchUpdater.Services;

public enum WaitResult { Prompt, Disconnected, Timeout }

/// <summary>Credentials were rejected; retrying would only risk locking the account.</summary>
public class LoginFailedException(string message) : Exception(message);

/// <summary>The switch requires a new password (expired) and none is set, or it rejected the new one.</summary>
public sealed class PasswordChangeException(string message) : LoginFailedException(message);

/// <summary>
/// Interactive SSH shell to a switch. All output is cleaned of terminal escape codes and copied
/// into the switch's transcript. Paging prompts and (y/n) confirmations are answered automatically.
/// </summary>
public sealed partial class SshSession : IDisposable
{
    private static readonly TimeSpan IdleBeforeMatch = TimeSpan.FromMilliseconds(400);

    [GeneratedRegex(@"^[\w.\-@()/: ]{1,80}[#>]\s?$")]
    private static partial Regex GenericPromptRegex();

    [GeneratedRegex(@"(--\s?More\s?--|More: <space>)", RegexOptions.IgnoreCase)]
    private static partial Regex MoreRegex();

    [GeneratedRegex(@"\((yes/no)\)\s*\??\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex YesNoRegex();

    [GeneratedRegex(@"(\(y/n\)|\[y/n\])(\[[yn]\])?\s*[?:]?\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex ConfirmRegex();

    [GeneratedRegex(@"(User ?Name|Login|Username)\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex UserPromptRegex();

    [GeneratedRegex(@"Password\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordPromptRegex();

    /// <summary>Asked for after an expired password: "Enter new password :", "Confirm new password :", "Retype password:" …</summary>
    [GeneratedRegex(@"(\bnew\b|confirm|re-?type|re-?enter|repeat|verify).{0,30}password\s*:\s*$|password.{0,20}\b(again|confirm\w*)\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex NewPasswordPromptRegex();

    [GeneratedRegex(@"(\bold\b|current).{0,20}password\s*:\s*$", RegexOptions.IgnoreCase)]
    private static partial Regex OldPasswordPromptRegex();

    [GeneratedRegex(@"Press 'a' to accept", RegexOptions.IgnoreCase)]
    private static partial Regex AcceptBannerRegex();

    private readonly SwitchEntry _entry;
    private TypeProfile _profile;
    private List<TypeProfile.PromptAnswer> _answers = [];
    private readonly string _host;
    private readonly int _port;
    /// <summary>The password this session logs in with: the type's password, or its new password on the retry.</summary>
    private string _loginPassword;
    /// <summary>How often the user name/password are given before the login counts as rejected (1 when another password follows).</summary>
    private int _loginTries = 2;
    private SshClient? _client;
    private ShellStream? _shell;

    private readonly StringBuilder _screen = new();
    private readonly object _lock = new();
    private readonly SemaphoreSlim _signal = new(0);
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private DateTime _lastDataUtc = DateTime.UtcNow;
    private volatile bool _closed;
    private Regex _prompt = GenericPromptRegex();
    private EscState _esc = EscState.None;

    private enum EscState { None, Esc, Csi, Charset, Osc }

    private readonly TimeSpan _connectTimeout;

    private SshSession(SwitchEntry entry, TypeProfile profile, TimeSpan connectTimeout)
    {
        _connectTimeout = connectTimeout;
        _entry = entry;
        _profile = profile;
        _loginPassword = profile.Password;
        UseProfile(profile);
        _host = entry.Host;
        _port = entry.Port;
    }

    /// <summary>Switches to another type's settings (e.g. its (y/n) answer) once a detected type is known.</summary>
    public void UseProfile(TypeProfile profile)
    {
        _profile = profile;
        try { _answers = profile.ParsePromptAnswers(); }
        catch (FormatException ex) { _entry.Info($"Ignoring prompt answers: {ex.Message}"); _answers = []; }
    }

    /// <summary>Hostname taken from the CLI prompt at login (may be truncated by some switches).</summary>
    public string PromptHostname { get; private set; } = "";

    public bool IsClosed => _closed || _client is not { IsConnected: true };

    /// <summary>True when the switch made us change its (expired) password during this login.</summary>
    public bool PasswordChanged { get; private set; }

    /// <summary>True when the login used the type's new password (the switch had already been changed).</summary>
    public bool UsedNewPassword => _profile.NewPassword.Length > 0 && _loginPassword == _profile.NewPassword;

    private string? _hidden;
    private readonly StringBuilder _held = new();

    /// <summary>
    /// Until disposed, the switch's output is held back from the transcript and released with <paramref name="secret"/>
    /// replaced by ********, so a password in a command's echo never reaches the log.
    /// </summary>
    public IDisposable HideInTranscript(string secret)
    {
        lock (_lock) _hidden = secret;
        return new Releaser(this);
    }

    private sealed class Releaser(SshSession s) : IDisposable
    {
        public void Dispose()
        {
            string text;
            lock (s._lock)
            {
                text = s._hidden is { Length: > 0 } h ? s._held.ToString().Replace(h, "********") : s._held.ToString();
                s._held.Clear();
                s._hidden = null;
            }
            if (text.Length > 0) s._entry.AppendTerminal(text);
        }
    }

    /// <summary>Connects, logs in (including the CBS in-shell "User Name:" login) and waits for the CLI prompt.</summary>
    public static async Task<SshSession> OpenAsync(SwitchEntry entry, TypeProfile profile, TimeSpan connectTimeout, CancellationToken ct)
    {
        // With a new password set, it is tried first (switches already changed); then the current one.
        if (profile.NewPassword.Length == 0 || profile.NewPassword == profile.Password || profile.Password.Length == 0)
            return await OpenWithAsync(entry, profile, profile.NewPassword.Length > 0 && profile.Password.Length == 0 ? profile.NewPassword : profile.Password,
                connectTimeout, ct);
        try
        {
            return await OpenWithAsync(entry, profile, profile.NewPassword, connectTimeout, ct, tries: 1);
        }
        catch (LoginFailedException ex) when (ex is not PasswordChangeException)
        {
            entry.Info($"{ex.Message}; trying the current password");
            return await OpenWithAsync(entry, profile, profile.Password, connectTimeout, ct);
        }
    }

    /// <summary>A second login with the new password only (to check a password change), without the fallback.</summary>
    public static Task<SshSession> OpenWithNewPasswordAsync(SwitchEntry entry, TypeProfile profile, TimeSpan connectTimeout, CancellationToken ct) =>
        OpenWithAsync(entry, profile, profile.NewPassword, connectTimeout, ct);

    private static async Task<SshSession> OpenWithAsync(SwitchEntry entry, TypeProfile profile, string password,
        TimeSpan connectTimeout, CancellationToken ct, int tries = 2)
    {
        var s = new SshSession(entry, profile, connectTimeout) { _loginPassword = password, _loginTries = tries };
        try
        {
            await s.ConnectAsync(ct);
            return s;
        }
        catch
        {
            s.Dispose();
            throw;
        }
    }

    private string NewPasswordOrThrow()
    {
        if (_profile.NewPassword.Length == 0)
            throw new PasswordChangeException($"The switch says the password of '{_profile.Username}' has expired and asks for a new one. " +
                                              $"Set a new password for {_profile.Name} (Switch types → General → New password) and run it again.");
        return _profile.NewPassword;
    }

    private async Task ConnectAsync(CancellationToken ct)
    {
        Exception? changeError = null;
        var kbd = new KeyboardInteractiveAuthenticationMethod(_profile.Username);
        kbd.AuthenticationPrompt += (_, e) =>
        {
            foreach (var p in e.Prompts)
            {
                if (NewPasswordPromptRegex().IsMatch(p.Request.TrimEnd() + (p.Request.TrimEnd().EndsWith(':') ? "" : ":")))
                {
                    try { p.Response = NewPasswordOrThrow(); PasswordChanged = true; }
                    catch (PasswordChangeException ex) { changeError = ex; p.Response = ""; }
                }
                else p.Response = _loginPassword;
            }
        };
        var pwAuth = new PasswordAuthenticationMethod(_profile.Username, _loginPassword);
        pwAuth.PasswordExpired += (_, e) =>
        {
            // SSH-level "password change required" (SSH_MSG_USERAUTH_PASSWD_CHANGEREQ).
            try { e.NewPassword = System.Text.Encoding.UTF8.GetBytes(NewPasswordOrThrow()); PasswordChanged = true; }
            catch (PasswordChangeException ex) { changeError = ex; }
        };
        var info = new Renci.SshNet.ConnectionInfo(_host, _port, _profile.Username, pwAuth, kbd)
        {
            Timeout = _connectTimeout,
        };

        _entry.Info($"Connecting to {_host}:{_port} as '{_profile.Username}'");
        _client = new SshClient(info) { KeepAliveInterval = TimeSpan.FromSeconds(20) };
        _client.HostKeyReceived += (_, e) =>
        {
            e.CanTrust = true; // switches normally have self-generated keys; fingerprint is logged instead
            var fp = $"{e.HostKeyName} SHA256:{e.FingerPrintSHA256}";
            _entry.Info($"Host key {fp}");
            _entry.SshHostKey = fp;
        };
        _client.ErrorOccurred += (_, e) =>
        {
            _entry.Info($"SSH error: {e.Exception.Message}");
            MarkClosed();
        };

        try
        {
            await _client.ConnectAsync(ct);
        }
        catch (SshAuthenticationException ex)
        {
            if (changeError is not null) throw changeError;
            if (PasswordChanged) throw new PasswordChangeException($"The switch did not accept the new password: {ex.Message}");
            throw new LoginFailedException($"SSH authentication failed: {ex.Message}");
        }
        var serverVersion = _client.ConnectionInfo.ServerVersion ?? "";
        _entry.Info($"SSH connected ({serverVersion})");
        _entry.SshConnected = true;
        _entry.SshServerVersion = serverVersion;
        _entry.SshUser = _profile.Username;

        _shell = _client.CreateShellStream("vt100", 250, 60, 0, 0, 1 << 16);
        _shell.Closed += (_, _) => MarkClosed();
        _ = Task.Run(ReadLoop);

        // Scan from the very start of the session; press Enter if nothing shows up for a few seconds.
        const int start = 0;
        var loginWait = TimeSpan.FromSeconds(Math.Max(45, _connectTimeout.TotalSeconds * 2));
        var r = await WaitCoreAsync(start, loginWait, login: true, probeWhenSilent: false, ct, pokeAfter: TimeSpan.FromSeconds(4), busy: null);
        if (r == WaitResult.Disconnected)
            throw PasswordChanged
                ? new PasswordChangeException("Connection closed after the new password was sent (the switch didn't accept it?)")
                : new LoginFailedException("Connection closed during login (wrong credentials?)");
        if (r == WaitResult.Timeout)
            throw new TimeoutException($"No CLI prompt within {loginWait.TotalSeconds:0}s after login (Settings → SSH connect timeout)");

        // Lock the prompt regex to this device's hostname so command output can't be mistaken for a prompt.
        var promptLine = LastLine(TextFrom(start));
        var m = Regex.Match(promptLine, @"^([^\s#>(]+)");
        if (m.Success)
            PromptHostname = m.Groups[1].Value;
        if (m.Success)
            _prompt = new Regex("^" + Regex.Escape(m.Groups[1].Value) + @"[^\n]{0,60}?[#>]\s?$");
        _entry.Info($"Logged in, prompt '{promptLine.Trim()}'");
        if (PasswordChanged) _entry.Info($"The password of '{_profile.Username}' was changed to the new password on this switch");
        else if (UsedNewPassword && _profile.NewPassword != _profile.Password) _entry.Info("Logged in with the new password");
    }

    // ---------------- reading ----------------

    private void ReadLoop()
    {
        var buf = new byte[16384];
        var chars = new char[16384 + 16];
        try
        {
            while (_shell is { } shell)
            {
                int n = shell.Read(buf, 0, buf.Length);
                if (n <= 0) break;
                int cn = _decoder.GetChars(buf, 0, n, chars, 0);
                var cleaned = Clean(chars.AsSpan(0, cn));
                if (cleaned.Length > 0)
                {
                    bool held = false;
                    lock (_lock)
                    {
                        if (_hidden is not null) { _held.Append(cleaned); held = true; }
                        foreach (var c in cleaned)
                        {
                            if (c == '\b')
                            {
                                if (_screen.Length > 0 && _screen[^1] != '\n') _screen.Length--;
                            }
                            else _screen.Append(c);
                        }
                        _lastDataUtc = DateTime.UtcNow;
                    }
                    if (!held) _entry.AppendTerminal(cleaned);
                }
                _signal.Release();
            }
        }
        catch
        {
            // fall through: treat as closed
        }
        MarkClosed();
    }

    /// <summary>Strips ANSI/VT100 escape sequences and control characters (keeps \n, \t, \b).</summary>
    private string Clean(ReadOnlySpan<char> input)
    {
        var sb = new StringBuilder(input.Length);
        foreach (var c in input)
        {
            switch (_esc)
            {
                case EscState.Esc:
                    _esc = c switch
                    {
                        '[' => EscState.Csi,
                        '(' or ')' or '#' => EscState.Charset,
                        ']' => EscState.Osc,
                        _ => EscState.None,
                    };
                    continue;
                case EscState.Csi:
                    if (c >= '@' && c <= '~') _esc = EscState.None;
                    continue;
                case EscState.Charset:
                    _esc = EscState.None;
                    continue;
                case EscState.Osc:
                    if (c == '\a' || c == '\x1b') _esc = EscState.None;
                    continue;
            }

            if (c == '\x1b') { _esc = EscState.Esc; continue; }
            if (c == '\n' || c == '\t' || c == '\b' || c >= ' ') sb.Append(c);
            // everything else (\r, \0, BEL, ...) is dropped
        }
        return sb.ToString();
    }

    private void MarkClosed()
    {
        if (_closed) return;
        _closed = true;
        _signal.Release();
        _entry.SshConnected = false;
    }

    public int Length
    {
        get { lock (_lock) return _screen.Length; }
    }

    public string TextFrom(int start)
    {
        lock (_lock)
        {
            start = Math.Min(start, _screen.Length);
            return _screen.ToString(start, _screen.Length - start);
        }
    }

    private static string LastLine(string text)
    {
        int i = text.LastIndexOf('\n');
        return i < 0 ? text : text[(i + 1)..];
    }

    // ---------------- writing / waiting ----------------

    private void Write(string text)
    {
        if (_shell is null || _closed) throw new InvalidOperationException("SSH session is closed");
        _shell.Write(text);
    }

    /// <summary>Sends a command line and returns the transcript position to wait from.</summary>
    public int Send(string command)
    {
        int start = Length;
        Write(command + "\r");
        return start;
    }

    /// <summary>Runs a command and returns its output (without the echo and the trailing prompt).</summary>
    public async Task<string> RunAsync(string command, TimeSpan timeout, CancellationToken ct,
        Func<bool>? busy = null, string timeoutSetting = "Command timeout")
    {
        int start = Send(command);
        var r = await WaitAsync(start, timeout, probeWhenSilent: false, ct, busy);
        if (r == WaitResult.Disconnected) throw new InvalidOperationException($"Connection lost while running '{command}'");
        if (r == WaitResult.Timeout) throw new TimeoutException($"Timed out after {FormatSpan(timeout)} waiting for '{command}' (Settings → {timeoutSetting})");
        return StripEchoAndPrompt(TextFrom(start));
    }

    public static string FormatSpan(TimeSpan t) => t.TotalSeconds < 120 ? $"{t.TotalSeconds:0}s" : $"{t.TotalMinutes:0} min";

    private static string StripEchoAndPrompt(string text)
    {
        var lines = text.Split('\n').ToList();
        if (lines.Count > 0) lines.RemoveAt(0);
        if (lines.Count > 0) lines.RemoveAt(lines.Count - 1);
        return string.Join('\n', lines);
    }

    /// <summary>
    /// Waits until the prompt reappears after <paramref name="start"/>, the connection closes, or the timeout hits.
    /// With <paramref name="probeWhenSilent"/>, long silences are checked with TCP connects to the SSH port,
    /// so a switch that rebooted without closing the TCP session is still detected.
    /// While <paramref name="busy"/> returns true (e.g. the TFTP download is moving data), the timeout clock is
    /// paused and no probes are made, so slow links only fail when they actually stall.
    /// </summary>
    public Task<WaitResult> WaitAsync(int start, TimeSpan timeout, bool probeWhenSilent, CancellationToken ct, Func<bool>? busy = null)
        => WaitCoreAsync(start, timeout, login: false, probeWhenSilent, ct, pokeAfter: null, busy);

    private async Task<WaitResult> WaitCoreAsync(int start, TimeSpan timeout, bool login, bool probeWhenSilent,
        CancellationToken ct, TimeSpan? pokeAfter, Func<bool>? busy)
    {
        var lastTick = DateTime.UtcNow;
        var deadline = DateTime.UtcNow + timeout;
        var began = DateTime.UtcNow;
        int scanFrom = start;
        int userAnswers = 0, passAnswers = 0, newAnswers = 0;
        bool poked = false;
        // After an answer sent without Enter: where it was sent, so a switch that waits for Enter gets one.
        int? answeredAt = null;
        var answeredTime = DateTime.MinValue;
        var lastProbe = DateTime.UtcNow;
        int failedProbes = 0;

        while (true)
        {
            ct.ThrowIfCancellationRequested();

            string tail;
            DateTime lastData;
            int len;
            lock (_lock)
            {
                len = _screen.Length;
                scanFrom = Math.Min(scanFrom, len);
                tail = _screen.ToString(scanFrom, len - scanFrom);
                lastData = _lastDataUtc;
            }
            var now = DateTime.UtcNow;
            bool idle = now - lastData >= IdleBeforeMatch;
            var line = LastLine(tail);

            if (line.Length > 0 && !_closed)
            {
                if (MoreRegex().IsMatch(line))
                {
                    // Take the "--More--" out of the captured output: the switch erases it with \r and spaces (or
                    // backspaces), and since \r is dropped it would otherwise stay glued to the front of the next
                    // row, which a table regex anchored at the line start then misses (one row per page).
                    lock (_lock)
                    {
                        int ls = _screen.Length;
                        while (ls > 0 && _screen[ls - 1] != '\n') ls--;
                        if (MoreRegex().Match(_screen.ToString(ls, _screen.Length - ls)) is { Success: true } mm)
                            _screen.Length = ls + mm.Index;
                        len = _screen.Length;
                        _lastDataUtc = DateTime.UtcNow;
                    }
                    Write(" ");
                    scanFrom = len;
                    continue;
                }
                // Type-specific answers first: e.g. "reboot now? (y/n)" must be answered "n" while staging.
                if (idle && _answers.FirstOrDefault(a => a.Prompt.IsMatch(line)) is { } custom)
                {
                    _entry.Info($"Answering '{custom.Answer.Replace("\r", "{enter}")}' to '{line.Trim()}'");
                    Write(custom.Answer);
                    if (!custom.Answer.EndsWith('\r')) (answeredAt, answeredTime) = (len, now);
                    scanFrom = len;
                    continue;
                }
                if (idle && YesNoRegex().IsMatch(line))
                {
                    _entry.Info("Answering 'yes' to confirmation");
                    Write("yes\r");
                    scanFrom = len;
                    continue;
                }
                if (idle && ConfirmRegex().IsMatch(line))
                {
                    var answer = _profile.ConfirmResponse.Replace("{enter}", "\r", StringComparison.OrdinalIgnoreCase);
                    _entry.Info($"Answering '{_profile.ConfirmResponse}' to confirmation");
                    Write(answer);
                    if (!answer.EndsWith('\r')) (answeredAt, answeredTime) = (len, now);
                    scanFrom = len;
                    continue;
                }
                if (login && idle)
                {
                    if (UserPromptRegex().IsMatch(line))
                    {
                        if (++userAnswers > _loginTries) throw new LoginFailedException("Login rejected (asked for user name again)");
                        Write(_profile.Username + "\r");
                        scanFrom = len;
                        continue;
                    }
                    // Expired password: the switch asks for a new one (and to confirm it, maybe for the old one).
                    if (OldPasswordPromptRegex().IsMatch(line))
                    {
                        _entry.Info("The switch asks for the current password (password change)");
                        Write(_loginPassword + "\r");
                        scanFrom = len;
                        continue;
                    }
                    if (NewPasswordPromptRegex().IsMatch(line))
                    {
                        var pw = NewPasswordOrThrow();
                        if (++newAnswers > 4)
                            throw new PasswordChangeException("The switch keeps asking for a new password: it doesn't accept the one set " +
                                                              "(see its message in the log: length, complexity or reuse rules?)");
                        if (newAnswers == 1) _entry.Info("The password has expired; answering with the new password");
                        Write(pw + "\r");
                        PasswordChanged = true;
                        scanFrom = len;
                        continue;
                    }
                    if (PasswordPromptRegex().IsMatch(line))
                    {
                        if (++passAnswers > _loginTries)
                            throw PasswordChanged
                                ? new PasswordChangeException("The switch didn't accept the new password (asked for the password again)")
                                : new LoginFailedException("Login rejected (asked for password again)");
                        Write((PasswordChanged ? _profile.NewPassword : _loginPassword) + "\r"); // some log in again after a change
                        scanFrom = len;
                        continue;
                    }
                    if (AcceptBannerRegex().IsMatch(tail))
                    {
                        _entry.Info("Accepting login banner");
                        Write("a");
                        scanFrom = len;
                        continue;
                    }
                }
                if (idle && _prompt.IsMatch(line))
                    return WaitResult.Prompt;
                // The hostname changed (e.g. a script ran "hostname X"): after a few quiet seconds, accept a prompt
                // with the new name and follow it, instead of waiting for the old one until the command times out.
                if (!login && now - lastData >= TimeSpan.FromSeconds(3) && GenericPromptRegex().IsMatch(line)
                    && Regex.Match(line, @"^([^\s#>(]+)") is { Success: true } pm && pm.Groups[1].Value != PromptHostname)
                {
                    _entry.Info($"Prompt changed to '{line.Trim()}' (new hostname?)");
                    PromptHostname = pm.Groups[1].Value;
                    _prompt = new Regex("^" + Regex.Escape(PromptHostname) + @"[^\n]{0,60}?[#>]\s?$");
                    return WaitResult.Prompt;
                }
            }

            // Some switches take a one-key answer, others (e.g. the CBS220) wait for Enter after it. If the switch
            // hasn't moved on to a new line a few quiet seconds after the answer, press Enter.
            if (answeredAt is { } from && !_closed)
            {
                if (TextFrom(from).Contains('\n')) answeredAt = null;
                else if (now - answeredTime >= TimeSpan.FromSeconds(3) && now - lastData >= TimeSpan.FromSeconds(2))
                {
                    _entry.Info("No reaction to the answer; pressing Enter");
                    Write("\r");
                    answeredAt = null;
                }
            }

            if (_closed) return WaitResult.Disconnected;
            bool isBusy = busy?.Invoke() == true;
            if (isBusy) deadline += now - lastTick; // pause the clock while there is progress
            lastTick = now;
            if (now >= deadline) return WaitResult.Timeout;

            if (pokeAfter is { } p && !poked && now - began >= p && now - lastData >= p)
            {
                poked = true;
                Write("\r");
            }

            if (probeWhenSilent && !isBusy && now - lastData > TimeSpan.FromSeconds(45) && now - lastProbe > TimeSpan.FromSeconds(30))
            {
                lastProbe = now;
                if (await TcpProbeAsync(_host, _port, ct)) failedProbes = 0;
                else if (++failedProbes >= 3) // a congested link can drop a probe or two
                {
                    _entry.Info("SSH port no longer answering; assuming the switch is rebooting");
                    return WaitResult.Disconnected;
                }
            }

            await _signal.WaitAsync(TimeSpan.FromMilliseconds(250), ct);
        }
    }

    public static async Task<bool> TcpProbeAsync(string host, int port, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(10));
            await tcp.ConnectAsync(host, port, cts.Token);
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        _closed = true;
        try { _shell?.Dispose(); } catch { /* ignore */ }
        try { if (_client?.IsConnected == true) _client.Disconnect(); } catch { /* ignore */ }
        try { _client?.Dispose(); } catch { /* ignore */ }
        _shell = null;
        _client = null;
        _entry.SshConnected = false;
    }
}
