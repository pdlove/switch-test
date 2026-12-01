using System.Net.NetworkInformation;
using System.Net.Sockets;
using SwitchUpdater.Services;
using SwitchUpdater.Services.Tftp;
using SwitchUpdater.Web;

// Console commands that manage the UI password without starting the server:
//   SwitchUpdater set-password      prompt for a new password
//   SwitchUpdater reset-password    generate a new random password and print it
if (args.Length > 0 && args[0] is "set-password" or "reset-password")
    return PasswordCommand(args[0]);

// Use the program's folder as content root when wwwroot is there (published builds), so the
// binary can be started from any working directory, e.g. over SSH.
var contentRoot = Directory.Exists(Path.Combine(AppContext.BaseDirectory, "wwwroot")) ? AppContext.BaseDirectory : null;
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = contentRoot });

builder.Services.AddSingleton<TftpServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TftpServer>());
builder.Services.AddSingleton<AppState>();
builder.Services.AddSingleton<PasswordVault>();
builder.Services.AddSingleton<FirmwareStore>();
builder.Services.AddSingleton<ConfigArchive>();
builder.Services.AddSingleton<ConfigTemplates>();
builder.Services.AddSingleton<NeighborTables>();
PasswordVault.AddKeyStorage(builder.Services); // persistent encryption keys: saved switch passwords and login cookies
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
Security.AddUiAuthentication(builder);

var app = builder.Build();

app.Services.GetRequiredService<AppState>(); // load settings and start TFTP at startup
var uiPassword = app.Services.GetRequiredService<UiPassword>();
var generated = uiPassword.EnsureExists();

app.UseAuthentication();
app.Use(Security.Gate());
app.UseDefaultFiles();
// no-cache: the browser revalidates (ETag) on every load, so an updated app.js/index.html is used right away
// instead of a cached older copy that doesn't match (e.g. a new tab showing nothing).
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});
app.MapApi();

app.Lifetime.ApplicationStarted.Register(() => PrintBanner(app.Urls, generated, uiPassword.FromConfig));
app.Run();
return 0;

static void PrintBanner(ICollection<string> urls, string? generated, bool fromConfig)
{
    var lines = new List<string> { "Switch Updater is running. Open one of:" };
    foreach (var url in urls)
    {
        var uri = new Uri(url.Replace("://*", "://0.0.0.0").Replace("://+", "://0.0.0.0"));
        bool any = uri.Host is "0.0.0.0" or "[::]" or "::";
        if (!any) { lines.Add("  " + url); continue; }
        foreach (var ip in LocalAddresses())
            lines.Add($"  {uri.Scheme}://{(ip.Contains(':') ? $"[{ip}]" : ip)}:{uri.Port}");
    }
    lines.Add("");
    if (generated is not null)
    {
        lines.Add("A UI password was generated for this installation:");
        lines.Add("");
        lines.Add("    " + generated);
        lines.Add("");
        lines.Add("It is shown only once. Change it in the UI (Settings tab) or with 'SwitchUpdater set-password'.");
    }
    else if (fromConfig) lines.Add("UI password: taken from the configuration (UiPassword).");
    else lines.Add("UI password: unchanged. Forgot it? Run 'SwitchUpdater reset-password'.");

    var rule = new string('=', 72);
    Console.WriteLine();
    Console.WriteLine(rule);
    foreach (var l in lines) Console.WriteLine(l);
    Console.WriteLine(rule);
    Console.WriteLine();
}

static IEnumerable<string> LocalAddresses()
{
    string[] VirtualPrefixes = ["docker", "br-", "veth", "virbr", "cni", "flannel", "podman", "vEthernet (WSL"];
    var list = new List<string>();
    try
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            if (VirtualPrefixes.Any(p => nic.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase))) continue; // container bridges
            foreach (var a in nic.GetIPProperties().UnicastAddresses)
                if (a.Address.AddressFamily == AddressFamily.InterNetwork)
                    list.Add(a.Address.ToString());
        }
    }
    catch { /* best effort */ }
    list.Add("localhost");
    return list.Distinct();
}

static int PasswordCommand(string command)
{
    var config = new ConfigurationBuilder()
        .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true).AddEnvironmentVariables().Build();
    var store = new UiPassword(config);
    if (store.FromConfig)
        Console.WriteLine("Note: UiPassword is set in the configuration and takes precedence over the stored password.");

    if (command == "reset-password")
    {
        var pw = UiPassword.Generate();
        store.Set(pw);
        Console.WriteLine("New UI password:");
        Console.WriteLine();
        Console.WriteLine("    " + pw);
        Console.WriteLine();
        Console.WriteLine("Existing browser sessions are logged out within a few seconds.");
        return 0;
    }

    var first = ReadSecret("New UI password: ");
    if (first.Length < 8) { Console.Error.WriteLine("The password must be at least 8 characters."); return 1; }
    if (!Console.IsInputRedirected && ReadSecret("Repeat it: ") != first)
    {
        Console.Error.WriteLine("The passwords don't match.");
        return 1;
    }
    store.Set(first);
    Console.WriteLine("UI password saved. Existing browser sessions are logged out within a few seconds.");
    return 0;
}

static string ReadSecret(string prompt)
{
    if (Console.IsInputRedirected) return Console.ReadLine() ?? ""; // e.g. echo pw | SwitchUpdater set-password
    Console.Write(prompt);
    var sb = new System.Text.StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}
