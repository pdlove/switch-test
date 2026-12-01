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
    /// <summary><see cref="Remember"/>: also save the password (encrypted) so it survives restarts.</summary>
    public record Credential(string Type, string? Username, string Password, bool Remember = false);
    public record NewPasswordRequest(string Type, string? Password, bool Remember = false);
    public record TypeRequest(string Type);
    public record RenameRequest(string Path, string NewName);
    public record VersionRequest(string Path, string? Version);
    /// <summary>A config to compare: an archived backup (VersionId) or a file's text (Text, with Name as its label).</summary>
    public record CompareSource(long? VersionId, string? Text, string? Name);
    public record CompareRequest(CompareSource? Baseline, List<CompareSource>? Targets, string? Ignore, bool Full);
    /// <summary>Content null keeps the current template text (to change only the options); NewName renames it.</summary>
    public record TemplateRequest(string? FileName, string? Content, string? Ignore, bool ExtraOk, bool IsDefault, string? NewName);
    /// <summary><see cref="Ids"/> null = all switches; otherwise only the selected ones.</summary>
    public record StartRequest(List<Credential>? Credentials, List<int>? Ids);
    public record IdsRequest(List<int>? Ids);
    public record TypeTestRequest(TypeProfile? Profile, string? Host, string? Password);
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
        api.MapPost("/types/{type}/defaults", (string type, AppState st) =>
            st.RestoreDefaults(type) is { } err ? Results.BadRequest(new { error = err }) : Results.Json(st.Settings, Json));
        api.MapGet("/types/templates", () => Results.Json(TypeProfile.BuiltIns(), Json));

        // Export: one type (?key=cbs) or all of them, as a JSON file without passwords.
        api.MapGet("/types/export", (string? key, AppState st) =>
        {
            var types = key is null ? st.Settings.Types : st.Settings.Types.Where(t => t.Key == key).ToList();
            if (types.Count == 0) return Results.NotFound(new { error = $"Unknown type '{key}'" });
            var name = key is null ? "switch-types.json" : $"switch-type-{key}.json";
            return Results.File(System.Text.Encoding.UTF8.GetBytes(TypeJson.Export(types, single: key is not null)), "application/json", name);
        });

        // Import: body is the file's text. Existing keys are only overwritten with ?replace=true;
        // otherwise the answer is 409 with the conflicting types, so the UI can ask first.
        api.MapPost("/types/import", async (HttpContext ctx, bool? replace, AppState st) =>
        {
            using var reader = new StreamReader(ctx.Request.Body);
            var text = await reader.ReadToEndAsync();
            List<TypeProfile> imported;
            List<string> notes;
            try
            {
                (imported, notes) = TypeJson.Import(text, n => st.Settings.FindType(n) ?? TypeProfile.BuiltIn(n));
            }
            catch (FormatException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var existing = imported.Where(t => st.Settings.Profile(t.Key) is not null).ToList();
            if (existing.Count > 0 && replace != true)
                return Results.Json(new
                {
                    error = "These types already exist",
                    conflicts = existing.Select(t => st.Settings.Profile(t.Key)!.Name),
                }, Json, statusCode: StatusCodes.Status409Conflict);

            // Work on a copy, so a file that fails validation changes nothing.
            var copy = JsonSerializer.Deserialize<AppSettings>(JsonSerializer.Serialize(st.Settings, Json), Json)!;
            foreach (var t in imported)
            {
                int i = copy.Types.FindIndex(x => x.Key == t.Key);
                if (i >= 0) copy.Types[i] = t;
                else copy.Types.Add(t);
            }
            var err = Validate(copy) ?? st.UpdateSettings(copy);
            if (err is not null) return Results.BadRequest(new { error = err });
            return Results.Json(new
            {
                added = imported.Except(existing).Select(t => t.Name),
                replaced = existing.Select(t => t.Name),
                notes,
                settings = st.Settings,
            }, Json);
        });
        api.MapPost("/types/test", async (TypeTestRequest req, AppState st, CancellationToken ct) =>
        {
            if (req.Profile is null || string.IsNullOrWhiteSpace(req.Host)) return Results.BadRequest(new { error = "Enter a switch address" });
            var p = req.Profile;
            p.Password = !string.IsNullOrEmpty(req.Password) ? req.Password : st.Settings.Profile(p.Key)?.Password ?? "";
            if (p.Password.Length == 0) return Results.BadRequest(new { error = $"Enter the password for '{p.Username}'" });
            return Results.Json(await TypeTester.RunAsync(st.Settings, p, req.Host, ct), Json);
        });

        api.MapPost("/credentials", (List<Credential> creds, AppState st) =>
        {
            var errors = creds.Select(c => st.SetCredentials(c.Type, c.Username, c.Password, c.Remember)).OfType<string>().ToList();
            return errors.Count == 0 ? Results.Ok() : Results.BadRequest(new { error = string.Join("; ", errors) });
        });
        api.MapPost("/credentials/forget", (TypeRequest req, AppState st) => { st.ForgetPassword(req.Type); return Results.Ok(); });
        // The password given to switches whose password has expired (empty clears it); promote makes it the current one.
        api.MapPost("/credentials/new-password", (NewPasswordRequest req, AppState st) =>
            st.SetNewPassword(req.Type, req.Password ?? "", req.Remember) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());
        api.MapPost("/credentials/promote", (TypeRequest req, AppState st) =>
            st.PromoteNewPassword(req.Type) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());

        api.MapPut("/list", (ListRequest req, AppState st) =>
            st.ApplyList(req.Text) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok(new { st.ListErrors }));

        api.MapPost("/start", (StartRequest? req, AppState st) =>
        {
            foreach (var c in req?.Credentials ?? [])
                if (!string.IsNullOrEmpty(c.Password)) st.SetCredentials(c.Type, c.Username, c.Password, c.Remember);
            var ids = req?.Ids;
            var count = st.PendingTargets(ids).Count;
            return st.Start(ids) switch
            {
                AppState.StartResult.Started => Results.Ok(new { count }),
                AppState.StartResult.PasswordsMissing => MissingPasswords(st, st.PendingTargets(ids)),
                AppState.StartResult.NothingPending => Results.BadRequest(new
                {
                    error = ids is null
                        ? "Nothing pending. Use Reset or Retry failed first."
                        : "None of the selected switches is pending. Use Reset selected or Retry failed first.",
                }),
                AppState.StartResult.NoSelection => Results.BadRequest(new { error = "No switches selected." }),
                _ => Results.BadRequest(new { error = "A run is already in progress." }),
            };
        });
        api.MapPost("/script", (ScriptRequest req, AppState st) =>
        {
            foreach (var c in req.Credentials ?? [])
                if (!string.IsNullOrEmpty(c.Password)) st.SetCredentials(c.Type, c.Username, c.Password, c.Remember);
            var ids = req.Ids ?? [];
            return st.StartScript(ids, req.Script ?? "", req.WaitForReboot) switch
            {
                AppState.StartResult.Started => Results.Ok(),
                AppState.StartResult.PasswordsMissing => MissingPasswords(st, st.ByIds(ids)),
                AppState.StartResult.NoSelection => Results.BadRequest(new { error = "No switches selected." }),
                AppState.StartResult.NoCommands => Results.BadRequest(new { error = "The script has no commands." }),
                _ => Results.BadRequest(new { error = "A run is already in progress." }),
            };
        });
        api.MapPost("/stop", (AppState st) => { st.StopAfterCurrent(); return Results.Ok(); });
        api.MapPost("/abort", (AppState st) => { st.Abort(); return Results.Ok(); });
        // Without a body (or with "ids": null) these act on all switches.
        api.MapPost("/reset", (IdsRequest? req, AppState st) => st.Reset(req?.Ids) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());
        api.MapPost("/retry", (IdsRequest? req, AppState st) => st.RetryFailed(req?.Ids) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());
        api.MapPost("/forget-staged", (IdsRequest? req, AppState st) => st.ForgetStaged(req?.Ids) is { } err ? Results.BadRequest(new { error = err }) : Results.Ok());

        api.MapGet("/tftp/files", (TftpServer tftp) => Results.Json(tftp.ListFiles(), Json));
        MapFirmware(api);
        MapConfigs(api);
        MapTables(api);
    }

    // ---------------- firmware files (the built-in TFTP server's folder) ----------------

    private static void MapFirmware(RouteGroupBuilder api)
    {
        api.MapGet("/firmware", (FirmwareStore fw, AppState st, TftpServer tftp) =>
        {
            var files = fw.List();
            var refs = st.FirmwareReferences().ToList();
            List<string> UsedBy(string file)
            {
                var r = refs.Where(x => string.Equals(x.File, file, StringComparison.OrdinalIgnoreCase)).ToList();
                var used = r.Where(x => x.Type is not null).Select(x => $"{x.Type!.Name} default").ToList();
                var switches = r.Where(x => x.Switch is not null).Select(x => x.Switch!.Name).ToList();
                if (switches.Count > 0)
                    used.Add(switches.Count <= 3 ? string.Join(", ", switches) : $"{switches.Count} switches in the list");
                return used;
            }
            var existing = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
            return Results.Json(new
            {
                root = fw.Root,
                freeBytes = fw.FreeBytes(),
                tftpEnabled = tftp.Enabled,
                files = files.Select(f => new
                {
                    f.Path, f.Size, f.Modified, f.Downloading, usedBy = UsedBy(f.Path),
                    version = st.FirmwareVersion(f.Path),
                    // When no version is set: what a type that uses the file as its default falls back to.
                    fallback = refs.Where(r => r.Type is { TargetVersion.Length: > 0 } && string.Equals(r.File, f.Path, StringComparison.OrdinalIgnoreCase))
                        .Select(r => $"{r.Type!.TargetVersion} ({r.Type.Name} target version)").FirstOrDefault(),
                    suggested = System.Text.RegularExpressions.Regex.Match(System.IO.Path.GetFileName(f.Path), @"\d+\.\d+(?:\.\d+)+") is { Success: true } m ? m.Value : null,
                }),
                missing = refs.Select(r => r.File).Distinct(StringComparer.OrdinalIgnoreCase).Where(f => !existing.Contains(f))
                    .Select(f => new { file = f, usedBy = UsedBy(f) }),
            }, Json);
        });

        // Upload: the request body is the file itself (streamed to disk), so large images work.
        api.MapPut("/firmware/{name}", async (string name, bool? overwrite, HttpContext ctx, FirmwareStore fw, AppState st) =>
            await FirmwareCall(async () =>
            {
                if (overwrite == true && st.FirmwareNeededByRun(name) is { } sw)
                    throw new FirmwareStore.FirmwareException($"'{name}' is needed by {sw} in the current run", StatusCodes.Status409Conflict);
                var f = await fw.UploadAsync(name, ctx.Request.Body, ctx.Request.ContentLength, overwrite == true, ctx.RequestAborted);
                st.MoveFirmwareVersion(name, null); // new contents: the old version no longer applies
                ChangeTracker.Bump();
                return Results.Json(f, Json);
            }))
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(4L << 30));

        api.MapDelete("/firmware", (string path, FirmwareStore fw, AppState st) => FirmwareCall(() =>
        {
            if (st.FirmwareNeededByRun(path) is { } sw)
                throw new FirmwareStore.FirmwareException($"'{path}' is needed by {sw} in the current run", StatusCodes.Status409Conflict);
            fw.Delete(path);
            st.MoveFirmwareVersion(path, null);
            ChangeTracker.Bump();
            return Task.FromResult(Results.Ok());
        }));

        api.MapPost("/firmware/rename", (RenameRequest req, FirmwareStore fw, AppState st) => FirmwareCall(() =>
        {
            if (st.FirmwareNeededByRun(req.Path) is { } sw)
                throw new FirmwareStore.FirmwareException($"'{req.Path}' is needed by {sw} in the current run", StatusCodes.Status409Conflict);
            var newPath = fw.Rename(req.Path, req.NewName.Trim());
            var types = st.RenameFirmwareDefaults(TftpExpectation.Normalize(req.Path), newPath);
            st.MoveFirmwareVersion(req.Path, newPath);
            ChangeTracker.Bump();
            return Task.FromResult(Results.Json(new { path = newPath, updatedTypes = types }, Json));
        }));

        api.MapPut("/firmware/version", (VersionRequest req, FirmwareStore fw, AppState st) => FirmwareCall(() =>
        {
            fw.Resolve(req.Path); // must be an existing file in the firmware folder
            return Task.FromResult(st.SetFirmwareVersion(req.Path, req.Version) is { } err
                ? Results.BadRequest(new { error = err })
                : Results.Ok());
        }));

        api.MapGet("/firmware/checksum", (string path, FirmwareStore fw, CancellationToken ct) =>
            FirmwareCall(async () => Results.Json(await fw.ChecksumsAsync(path, ct), Json)));
    }

    // ---------------- config archive ----------------

    private static void MapConfigs(RouteGroupBuilder api)
    {
        api.MapGet("/configs", (ConfigArchive ar, ConfigTemplates tpl, AppState st) =>
        {
            return Results.Json(ar.Switches().Select(s =>
            {
                object? template = null;
                var t = tpl.For(s.Type, Assigned(st, s.Switch), out var missingName);
                if (missingName is not null)
                    template = new { name = missingName, missing = 0, extra = 0, compliant = false, summary = $"template '{missingName}' not found" };
                else if (t is not null && ar.Get(s.LastId) is { } last)
                {
                    var r = ConfigTemplates.Check(t, last.Content, Values(st, last.Version), st.Settings.Profile(s.Type)?.ConfigIgnorePattern);
                    template = new { name = t.Name, r.Missing, r.Extra, r.Compliant, summary = ConfigTemplates.Summary(r, t.ExtraOk) };
                }
                return new
                {
                    s.Switch, s.Name, s.Hostname, s.Host, s.Type, s.Versions, s.LastAt, s.LastAdded, s.LastRemoved, s.LastPreviousId,
                    s.LastChangedAt, s.LastId, template,
                };
            }), Json);
        });

        MapTemplates(api);
        api.MapGet("/configs/versions", (string @switch, ConfigArchive ar) => Results.Json(ar.Versions(@switch), Json));

        // Diff of version "to" against "from" (default: the version before it). full=true returns every line, not just hunks.
        api.MapGet("/configs/diff", (long to, long? from, bool? full, bool? template, string? templateName, ConfigArchive ar, ConfigTemplates tpl, AppState st) =>
        {
            if (ar.Get(to) is not { } newer) return Results.NotFound(new { error = "No such version" });
            if (template == true || templateName is not null)
            {
                var t = templateName is not null ? tpl.Get(newer.Version.Type, templateName) : tpl.For(newer.Version.Type, Assigned(st, newer.Version.Switch), out _);
                if (t is null) return Results.NotFound(new { error = "No such template for this switch type" });
                var r = ConfigTemplates.Check(t, newer.Content, Values(st, newer.Version), st.Settings.Profile(newer.Version.Type)?.ConfigIgnorePattern);
                return Results.Json(new
                {
                    from = (object?)null, to = newer.Version, template = new { t.Name, t.FileName, t.ExtraOk, t.IsDefault, t.UpdatedAt },
                    added = r.Extra, removed = r.Missing, r.Compliant, summary = ConfigTemplates.Summary(r, t.ExtraOk),
                    ignoredLines = r.Ignored, ignorePattern = string.Join(" | ", new[] { st.Settings.Profile(newer.Version.Type)?.ConfigIgnorePattern, t.Ignore }.Where(x => !string.IsNullOrWhiteSpace(x))),
                    hunks = full == true ? [new LineDiff.Hunk(1, 1, r.Lines)] : LineDiff.Hunks(r.Lines),
                }, Json);
            }
            var fromId = from ?? newer.Version.PreviousId;
            (ConfigArchive.Version Version, string Content)? older = fromId is { } f ? ar.Get(f) : null;
            if (fromId is not null && older is null) return Results.NotFound(new { error = "No such version" });
            var ignore = st.Settings.Profile(newer.Version.Type)?.ConfigIgnorePattern ?? "";
            var diff = LineDiff.Compare(ConfigArchive.Lines(older?.Content ?? "", ignore), ConfigArchive.Lines(newer.Content, ignore));
            int ignored = ConfigArchive.Lines(newer.Content, null).Count - ConfigArchive.Lines(newer.Content, ignore).Count;
            return Results.Json(new
            {
                from = older?.Version,
                to = newer.Version,
                added = diff.Count(l => l.Kind == LineDiff.Kind.Added),
                removed = diff.Count(l => l.Kind == LineDiff.Kind.Removed),
                ignoredLines = ignored,
                ignorePattern = ignore,
                hunks = full == true ? [new LineDiff.Hunk(1, 1, diff)] : LineDiff.Hunks(diff),
            }, Json);
        });

        // One baseline against one or more other configs (archived backups of any switch, or uploaded files).
        api.MapPost("/configs/compare", (CompareRequest req, ConfigArchive ar, AppState st) =>
        {
            if (req.Baseline is null || req.Targets is not { Count: > 0 }) return Results.BadRequest(new { error = "Choose a baseline and at least one config to compare with it" });
            if (req.Targets.Count > 200) return Results.BadRequest(new { error = "Compare at most 200 configs at once" });
            System.Text.RegularExpressions.Regex? extra = null;
            if (!string.IsNullOrWhiteSpace(req.Ignore))
            {
                try { extra = new System.Text.RegularExpressions.Regex(req.Ignore, System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1)); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = $"Invalid ignore regex: {ex.Message}" }); }
            }

            (string Label, List<string> Lines, int Ignored)? Load(CompareSource s)
            {
                string content, label, typeIgnore = "";
                if (s.VersionId is { } id)
                {
                    if (ar.Get(id) is not { } v) return null;
                    content = v.Content;
                    label = $"{v.Version.Name} ({v.Version.Host}), {v.Version.ReceivedAt:g}";
                    typeIgnore = st.Settings.Profile(v.Version.Type)?.ConfigIgnorePattern ?? "";
                }
                else if (s.Text is not null)
                {
                    if (s.Text.Length > 16 << 20) return null;
                    content = s.Text;
                    label = string.IsNullOrWhiteSpace(s.Name) ? "uploaded file" : s.Name.Trim();
                }
                else return null;
                var all = ConfigArchive.Lines(content, null);
                var kept = ConfigArchive.Lines(content, typeIgnore);
                if (extra is not null) kept = kept.Where(l => !extra.IsMatch(l)).ToList();
                return (label, kept, all.Count - kept.Count);
            }

            if (Load(req.Baseline) is not { } baseline) return Results.BadRequest(new { error = "The baseline could not be read" });
            var results = new List<object>();
            foreach (var t in req.Targets)
            {
                if (Load(t) is not { } target)
                {
                    results.Add(new { label = t.Name ?? $"version {t.VersionId}", error = "Could not be read" });
                    continue;
                }
                var diff = LineDiff.Compare(baseline.Lines, target.Lines);
                int added = diff.Count(l => l.Kind == LineDiff.Kind.Added), removed = diff.Count(l => l.Kind == LineDiff.Kind.Removed);
                results.Add(new
                {
                    label = target.Label, added, removed, identical = added + removed == 0, ignoredLines = target.Ignored,
                    hunks = req.Full ? [new LineDiff.Hunk(1, 1, diff)] : LineDiff.Hunks(diff),
                });
            }
            return Results.Json(new { baseline = new { label = baseline.Label, ignoredLines = baseline.Ignored }, results }, Json);
        });

        api.MapGet("/configs/raw/{id:long}", (long id, ConfigArchive ar) =>
            ar.Get(id) is { } v
                ? Results.File(System.Text.Encoding.UTF8.GetBytes(v.Content), "text/plain; charset=utf-8", v.Version.File)
                : Results.NotFound());
    }

    // ---------------- LLDP neighbor, ARP and MAC tables (net-loom records) ----------------

    private static void MapTables(RouteGroupBuilder api)
    {
        // Each switch's newest collection with counts.
        api.MapGet("/tables", (NeighborTables t) => Results.Json(t.Switches(), Json));

        api.MapGet("/tables/history", (string @switch, NeighborTables t) =>
            Results.Json(t.History(@switch).Select(h => new { h.Id, h.CollectedUtc, h.Errors }), Json));

        // One collection (default: the switch's newest), as stored.
        api.MapGet("/tables/collection", (string? @switch, long? id, NeighborTables t) =>
            (id is { } i ? t.Get(i) : @switch is not null ? t.Latest(@switch) : null) is { } snap
                ? Results.Json(snap, Json)
                : Results.NotFound(new { error = "No tables collected for this switch yet" }));

        // For net-loom: each switch's newest collection; "inventory" reads as net-loom's InventoryResult
        // (camelCase, enums as strings, like net-loom's API).
        api.MapGet("/tables/export", (string? @switch, NeighborTables t) =>
        {
            var snaps = (@switch is not null ? [t.Latest(@switch)] : t.Switches().Select(x => t.Get(x.Id)))
                .OfType<NeighborTables.Snapshot>().ToList();
            if (snaps.Count == 0) return Results.NotFound(new { error = "No tables collected yet" });
            var doc = new
            {
                format = "net-loom-inventory-tables",
                version = 1,
                generatedUtc = DateTime.UtcNow,
                source = "SwitchUpdater",
                // One location and one network: every device below is in both.
                location = new { name = Models.NetLoom.NetLoomDefaults.LocationName, isDefault = true },
                network = new { name = Models.NetLoom.NetLoomDefaults.NetworkName, cidrV4 = Models.NetLoom.NetLoomDefaults.NetworkCidrV4 },
                devices = snaps.Select(x => new
                {
                    location = Models.NetLoom.NetLoomDefaults.LocationName,
                    network = Models.NetLoom.NetLoomDefaults.NetworkName,
                    managementIp = SwitchListParser.SplitHostPort(x.Host, 22).Host,
                    name = x.Name,
                    switchType = x.Type,
                    collectedUtc = x.CollectedUtc,
                    errors = x.Errors.Length > 0 ? x.Errors : null,
                    ifIndexes = x.IfIndexes,
                    inventory = new
                    {
                        isSuccess = true,
                        error = (string?)null,
                        hostname = x.Hostname.Length > 0 ? x.Hostname : null,
                        model = x.Model.Length > 0 ? x.Model : null,
                        arpEntries = x.Arp,
                        connectionObservations = x.Connections,
                        macTableEntries = x.MacTable,
                    },
                }),
            };
            var name = snaps.Count == 1 ? $"tables_{SafeName(snaps[0].Name)}.json" : $"tables_{DateTime.Now:yyyyMMdd_HHmm}.json";
            return Results.File(JsonSerializer.SerializeToUtf8Bytes(doc, new JsonSerializerOptions(Json) { WriteIndented = true }),
                "application/json", name);
        });

        api.MapDelete("/tables", (string @switch, NeighborTables t) => { t.Forget(@switch); return Results.Ok(); });
    }

    private static string SafeName(string s) => new(s.Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());

    /// <summary>What a template's {hostname}, {name}, {host} and {model} become for the switch a backup came from.</summary>
    private static ConfigTemplates.SwitchValues Values(AppState st, ConfigArchive.Version v) =>
        new(v.Hostname, v.Name, v.Host, st.Switches.FirstOrDefault(e => string.Equals(e.HostKey, v.Switch, StringComparison.OrdinalIgnoreCase))?.Model ?? "");

    /// <summary>The template named for a switch in the switch list (null: its type's default).</summary>
    private static string? Assigned(AppState st, string switchKey) =>
        st.Switches.FirstOrDefault(e => string.Equals(e.HostKey, switchKey, StringComparison.OrdinalIgnoreCase))?.Template is { Length: > 0 } n ? n : null;

    // ---------------- config templates (named, per switch type, one default) ----------------

    private static void MapTemplates(RouteGroupBuilder api)
    {
        // A type's templates, each with how many switches use it and how many of those match.
        api.MapGet("/templates/{type}", (string type, ConfigTemplates tpl, ConfigArchive ar, AppState st) =>
        {
            if (st.Settings.Profile(type) is not { } p) return Results.NotFound(new { error = $"Unknown switch type '{type}'" });
            var templates = tpl.List(p.Key);
            var usage = templates.ToDictionary(t => t.Name, _ => (Checked: 0, Compliant: 0), StringComparer.OrdinalIgnoreCase);
            foreach (var s in ar.Switches().Where(s => string.Equals(s.Type, p.Key, StringComparison.OrdinalIgnoreCase)))
                if (tpl.For(p.Key, Assigned(st, s.Switch), out _) is { } t && ar.Get(s.LastId) is { } last)
                {
                    var u = usage[t.Name];
                    usage[t.Name] = (u.Checked + 1, u.Compliant + (ConfigTemplates.Check(t, last.Content, Values(st, last.Version), p.ConfigIgnorePattern).Compliant ? 1 : 0));
                }
            var assignedInList = st.Switches.Where(e => e.Type == p.Key && e.Template.Length > 0).GroupBy(e => e.Template, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
            return Results.Json(templates.Select(t => new
            {
                t.Name, t.FileName, lines = t.LineCount, t.Ignore, t.ExtraOk, t.IsDefault, t.UpdatedAt,
                @checked = usage[t.Name].Checked, compliant = usage[t.Name].Compliant,
                listed = assignedInList.GetValueOrDefault(t.Name),
            }), Json);
        });

        api.MapPut("/templates/{type}/{name}", (string type, string name, TemplateRequest req, ConfigTemplates tpl, AppState st) =>
        {
            if (st.Settings.Profile(type) is not { } p) return Results.NotFound(new { error = $"Unknown switch type '{type}'" });
            name = name.Trim();
            var newName = string.IsNullOrWhiteSpace(req.NewName) ? name : req.NewName.Trim();
            if (ConfigTemplates.CheckName(newName) is { } badName) return Results.BadRequest(new { error = badName });
            var current = tpl.Get(p.Key, name);
            if (!string.Equals(newName, name, StringComparison.OrdinalIgnoreCase) && tpl.Get(p.Key, newName) is not null)
                return Results.Conflict(new { error = $"{p.Name} already has a template named '{newName}'" });
            var content = req.Content ?? current?.Content;
            if (content is null) return Results.BadRequest(new { error = "Upload a template file first" });
            if (content.Length > 4 << 20) return Results.BadRequest(new { error = "The template is over 4 MB" });
            var ignore = req.Ignore?.Trim() ?? "";
            if (ignore.Length > 0)
                try { _ = new System.Text.RegularExpressions.Regex(ignore); }
                catch (ArgumentException ex) { return Results.BadRequest(new { error = $"Invalid ignore regex: {ex.Message}" }); }
            var fileName = req.Content is null ? current!.FileName : string.IsNullOrWhiteSpace(req.FileName) ? $"{newName}.cfg" : req.FileName.Trim();
            tpl.Save(new ConfigTemplates.Template(p.Key, newName, fileName, content.Replace("\r\n", "\n"), ignore, req.ExtraOk,
                req.IsDefault, req.Content is null ? current!.UpdatedAt : DateTime.Now), current is null ? null : name);
            return Results.Ok();
        });

        api.MapDelete("/templates/{type}/{name}", (string type, string name, ConfigTemplates tpl) => { tpl.Delete(type, name); return Results.Ok(); });

        api.MapGet("/templates/{type}/{name}/raw", (string type, string name, ConfigTemplates tpl) =>
            tpl.Get(type, name) is { } t
                ? Results.File(System.Text.Encoding.UTF8.GetBytes(t.Content), "text/plain; charset=utf-8", t.FileName)
                : Results.NotFound());
    }

    private static async Task<IResult> FirmwareCall(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (FirmwareStore.FirmwareException ex) { return Results.Json(new { error = ex.Message }, Json, statusCode: ex.Status); }
        catch (IOException ex) { return Results.Json(new { error = ex.Message }, Json, statusCode: StatusCodes.Status500InternalServerError); }
        catch (UnauthorizedAccessException ex) { return Results.Json(new { error = ex.Message }, Json, statusCode: StatusCodes.Status500InternalServerError); }
    }

    private static IResult MissingPasswords(AppState st, IEnumerable<SwitchEntry> entries) => Results.Json(new
    {
        error = "Passwords required",
        missing = st.MissingPasswords(entries).Select(t => new { type = t.Key, name = t.Name, username = t.Username }),
    }, Json, statusCode: StatusCodes.Status409Conflict);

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
        if (s.Types is not { Count: > 0 }) return "At least one switch type is required";
        var names = new Dictionary<string, string>();
        foreach (var p in s.Types)
        {
            p.Key = p.Key.Trim().ToLowerInvariant();
            p.DisplayName = p.DisplayName.Trim();
            if (!System.Text.RegularExpressions.Regex.IsMatch(p.Key, "^[a-z0-9][a-z0-9_-]{0,31}$"))
                return $"Type key '{p.Key}' must be 1-32 lower-case letters, digits, '-' or '_'";
            if (p.Port is < 1 or > 65535) return $"{p.Name}: SSH port must be 1-65535";
            foreach (var n in p.Names())
            {
                if (n == TypeProfile.AutoKey) return $"{p.Name}: 'auto' is reserved for type detection";
                if (names.TryGetValue(n, out var other) && other != p.Key) return $"The name '{n}' is used by both {other} and {p.Key}";
                names[n] = p.Key;
            }
            if (s.Types.Count(t => t.Key == p.Key) > 1) return $"Type key '{p.Key}' is used twice";
            foreach (var rx in new[] { p.IdentifyPattern, p.HostnamePattern, p.VersionPattern, p.ErrorPattern, p.ConfigIgnorePattern })
            {
                if (string.IsNullOrWhiteSpace(rx)) continue;
                try { _ = new System.Text.RegularExpressions.Regex(rx); }
                catch (ArgumentException ex) { return $"{p.Name}: invalid regex '{rx}': {ex.Message}"; }
            }
            try
            {
                p.ParsePromptAnswers();
                p.ParseSwitchVariables();
            }
            catch (FormatException ex) { return ex.Message; }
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
            listVersion = st.ListVersion,
            types = st.Settings.Types.Select(t => new { t.Key, name = t.Name, passwordSet = t.Password.Length > 0, passwordSaved = st.IsPasswordSaved(t.Key),
                newPasswordSet = t.NewPassword.Length > 0, newPasswordSaved = st.IsNewPasswordSaved(t.Key), t.CanStage, t.CanIdentify }),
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
                e.Id, e.Name, e.Hostname, host = e.HostText, type = e.Type, typeText = st.Settings.TypeText(e), e.AutoDetect, e.Subnet,
                e.StagedFirmware, e.StagedAt, e.ConfigChange, e.ConfigVersionId, hostKey = e.HostKey, e.TemplateResult,
                e.KnownVersion, e.LastAction, e.LastStatus, e.LastMessage, e.LastActivityAt,
                e.Status, e.Stage, stageText = e.Stage.Text(), e.Message, e.Progress, e.TransferBytes, e.TransferTotal,
                e.VersionBefore, e.VersionAfter, e.Model, e.Elapsed, e.SshUser, e.SshServerVersion, e.SshHostKey,
                e.SshConnected, e.BackupFile, firmware = e.FirmwareUsed,
            }),
        };
    }
}
