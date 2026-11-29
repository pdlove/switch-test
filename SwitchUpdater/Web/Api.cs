using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using SwitchUpdater.Models;
using SwitchUpdater.Services;
using SwitchUpdater.Services.Tftp;

namespace SwitchUpdater.Web;

public static class Api
{
    public record LoginRequest(string? Password);
    public record ListRequest(string Text);
    public record Credential(SwitchType Type, string? Username, string Password);
    public record StartRequest(List<Credential>? Credentials);
    public record ScriptRequest(List<int>? Ids, string? Script, bool WaitForReboot, List<Credential>? Credentials);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    public static void MapApi(this WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapPost("/login", (HttpContext ctx, UiPassword pw, LoginRequest req) => Security.LoginAsync(ctx, pw, req.Password));
        api.MapPost("/ui-password", (HttpContext ctx, UiPassword pw, Security.ChangeRequest req) => Security.ChangeAsync(ctx, pw, req));
        api.MapPost("/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.Ok();
        });

        api.MapGet("/state", (AppState st, TftpServer tftp, IConfiguration cfg) => Results.Json(Snapshot(st, tftp, cfg), Json));

        // Server-sent events: a full snapshot whenever something changes (at most every 500 ms),
        // and at least once a second while a run is going so elapsed times tick.
        api.MapGet("/events", async (HttpContext ctx, AppState st, TftpServer tftp, IConfiguration cfg, CancellationToken ct) =>
        {
            ctx.Response.Headers.ContentType = "text/event-stream";
            ctx.Response.Headers.CacheControl = "no-cache";
            ctx.Response.Headers["X-Accel-Buffering"] = "no";
            long last = -1;
            var lastSent = DateTime.MinValue;
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    var v = ChangeTracker.Version;
                    var now = DateTime.UtcNow;
                    if (v != last || (st.IsRunning && now - lastSent > TimeSpan.FromSeconds(1)) || now - lastSent > TimeSpan.FromSeconds(15))
                    {
                        last = v;
                        lastSent = now;
                        var json = JsonSerializer.Serialize(Snapshot(st, tftp, cfg), Json);
                        await ctx.Response.WriteAsync($"data: {json}\n\n", ct);
                        await ctx.Response.Body.FlushAsync(ct);
                    }
                    await Task.Delay(500, ct);
                }
            }
            catch (OperationCanceledException)
            {
                // client went away
            }
        });

        api.MapGet("/switches/{id:int}/log", (int id, int? gen, int? from, AppState st) =>
        {
            var e = st.Switches.FirstOrDefault(s => s.Id == id);
            if (e is null) return Results.NotFound();
            var (g, committed, next, partial) = e.ReadLog(gen ?? -1, from ?? 0);
            return Results.Json(new { gen = g, committed, next, partial, reset = g != gen || (from ?? 0) > next }, Json);
        });

        api.MapGet("/settings", (AppState st) => Results.Json(st.Settings, Json));
        api.MapPut("/settings", async (HttpContext ctx, AppState st) =>
        {
            AppSettings? incoming;
            try
            {
                incoming = await JsonSerializer.DeserializeAsync<AppSettings>(ctx.Request.Body, Json);
            }
            catch (JsonException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
            if (incoming is null) return Results.BadRequest(new { error = "No settings" });
            var err = Validate(incoming) ?? st.UpdateSettings(incoming);
            return err is null ? Results.Json(st.Settings, Json) : Results.BadRequest(new { error = err });
        });
        api.MapPost("/profiles/{type}/defaults", (SwitchType type, AppState st) =>
            st.RestoreDefaults(type) is { } err ? Results.BadRequest(new { error = err }) : Results.Json(st.Settings, Json));

        api.MapPost("/credentials", (List<Credential> creds, AppState st) =>
        {
            foreach (var c in creds) st.SetCredentials(c.Type, c.Username, c.Password);
            return Results.Ok();
        });

        api.MapPut("/list", (ListRequest req, AppState st) =>
            st.ApplyList(req.Text) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok(new { st.ListErrors }));

        api.MapPost("/start", (StartRequest? req, AppState st) =>
        {
            foreach (var c in req?.Credentials ?? [])
                if (!string.IsNullOrEmpty(c.Password)) st.SetCredentials(c.Type, c.Username, c.Password);
            return st.Start() switch
            {
                AppState.StartResult.Started => Results.Ok(),
                AppState.StartResult.PasswordsMissing => Results.Json(new
                {
                    error = "Passwords required",
                    missing = st.MissingPasswords().Select(t => new { type = t, name = t.Text(), username = st.Settings.Profile(t).Username }),
                }, Json, statusCode: StatusCodes.Status409Conflict),
                AppState.StartResult.NothingPending => Results.BadRequest(new { error = "Nothing pending. Use Reset all or Retry failed first." }),
                _ => Results.BadRequest(new { error = "A run is already in progress." }),
            };
        });
        api.MapPost("/script", (ScriptRequest req, AppState st) =>
        {
            foreach (var c in req.Credentials ?? [])
                if (!string.IsNullOrEmpty(c.Password)) st.SetCredentials(c.Type, c.Username, c.Password);
            var ids = req.Ids ?? [];
            return st.StartScript(ids, req.Script ?? "", req.WaitForReboot) switch
            {
                AppState.StartResult.Started => Results.Ok(),
                AppState.StartResult.PasswordsMissing => Results.Json(new
                {
                    error = "Passwords required",
                    missing = st.MissingPasswords(st.ByIds(ids)).Select(t => new { type = t, name = t.Text(), username = st.Settings.Profile(t).Username }),
                }, Json, statusCode: StatusCodes.Status409Conflict),
                AppState.StartResult.NoSelection => Results.BadRequest(new { error = "No switches selected." }),
                AppState.StartResult.NoCommands => Results.BadRequest(new { error = "The script has no commands." }),
                _ => Results.BadRequest(new { error = "A run is already in progress." }),
            };
        });
        api.MapPost("/stop", (AppState st) => { st.StopAfterCurrent(); return Results.Ok(); });
        api.MapPost("/abort", (AppState st) => { st.Abort(); return Results.Ok(); });
        api.MapPost("/reset", (AppState st) => st.ResetAll() is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());
        api.MapPost("/retry", (AppState st) => st.RetryFailed() is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());

        api.MapGet("/tftp/files", (TftpServer tftp) => Results.Json(tftp.ListFiles(), Json));
    }

    private static string? Validate(AppSettings s)
    {
        if (s.TftpPort is < 1 or > 65535) return "TFTP port must be 1-65535";
        if (s.MaxConcurrentSubnets is < 1 or > 256) return "Subnets at a time must be 1-256";
        if (s.SubnetPrefixLength is < 0 or > 32) return "Prefix length must be 0-32";
        if (s.TftpMaxBlockSize is < 512 or > 1468) return "TFTP maximum block size must be 512-1468";
        if (s.TftpRetransmitSeconds is < 1 or > 255) return "TFTP retransmit time must be 1-255 seconds";
        if (s.TftpRetries is < 1 or > 100) return "TFTP retransmissions must be 1-100";
        if (s.SshConnectTimeoutSeconds is < 5 or > 600) return "SSH connect timeout must be 5-600 seconds";
        if (s.ConnectAttempts is < 1 or > 20) return "Connect attempts must be 1-20";
        if (s.CommandTimeoutSeconds < 10) return "Command timeout must be at least 10 seconds";
        if (string.IsNullOrWhiteSpace(s.TftpRootFolder) || string.IsNullOrWhiteSpace(s.TftpBackupFolder)) return "TFTP folders are required";
        if (s.FortiSwitch is null || s.CiscoCbs is null) return "Profiles missing";
        foreach (var p in new[] { s.FortiSwitch, s.CiscoCbs })
            foreach (var rx in new[] { p.IdentifyPattern, p.HostnamePattern, p.VersionPattern, p.ErrorPattern })
            {
                if (string.IsNullOrWhiteSpace(rx)) continue;
                try { _ = new System.Text.RegularExpressions.Regex(rx); }
                catch (ArgumentException ex) { return $"Invalid regex '{rx}': {ex.Message}"; }
            }
        return null;
    }

    private static object Snapshot(AppState st, TftpServer tftp, IConfiguration cfg)
    {
        var list = st.Switches;
        int Count(params SwitchStatus[] s) => list.Count(e => s.Contains(e.Status));
        return new
        {
            version = ChangeTracker.Version,
            isRunning = st.IsRunning,
            isStopping = st.IsStopping && st.IsRunning,
            lastRunFolder = st.LastRunFolder,
            lastError = st.LastError,
            listErrors = st.ListErrors,
            uiPasswordFromConfig = cfg["UiPassword"] is { Length: > 0 },
            passwordsSet = new
            {
                fortiSwitch = st.Settings.FortiSwitch.Password.Length > 0,
                ciscoCbs = st.Settings.CiscoCbs.Password.Length > 0,
            },
            counts = new
            {
                total = list.Count,
                running = Count(SwitchStatus.Running),
                queued = Count(SwitchStatus.Queued),
                success = Count(SwitchStatus.Success),
                warning = Count(SwitchStatus.Warning),
                failed = Count(SwitchStatus.Failed),
                cancelled = Count(SwitchStatus.Cancelled),
                pending = Count(SwitchStatus.Pending),
            },
            tftp = new
            {
                enabled = tftp.Enabled,
                listening = tftp.IsListening,
                port = tftp.Port,
                error = tftp.Error,
                root = tftp.RootFolder,
                backups = tftp.BackupFolder,
                transfers = tftp.Transfers.Select(t => new
                {
                    t.Id, t.Client, t.File, t.Direction, t.Bytes, t.Total, t.Percent, t.State, t.Error, t.SwitchName, t.Retransmits, t.RttMs,
                    started = t.StartedAt,
                    seconds = ((t.FinishedAt ?? DateTime.Now) - t.StartedAt).TotalSeconds,
                }),
            },
            switches = list.Select(e => new
            {
                e.Id, e.Name, e.Hostname, host = e.HostText, type = e.Type, typeText = e.Type.Text(), e.Subnet,
                e.Status, e.Stage, stageText = e.Stage.Text(), e.Message, e.Progress, e.TransferBytes, e.TransferTotal,
                e.VersionBefore, e.VersionAfter, e.Model, e.Elapsed, e.SshUser, e.SshServerVersion, e.SshHostKey,
                e.SshConnected, e.BackupFile, firmware = e.FirmwareUsed,
            }),
        };
    }
}
