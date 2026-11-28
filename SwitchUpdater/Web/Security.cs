using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace SwitchUpdater.Web;

/// <summary>
/// Access control for the web UI.
/// - No UiPassword configured: only requests from this machine (loopback, Host = localhost) are allowed.
/// - UiPassword configured: everyone must log in; a session cookie is issued.
/// State-changing requests must carry the X-Requested-With header, which a cross-site form cannot send.
/// </summary>
public static class Security
{
    public static void AddUiAuthentication(WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "switchupdater";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.ExpireTimeSpan = TimeSpan.FromHours(12);
                o.SlidingExpiration = true;
            });
    }

    private static string UiPassword(IConfiguration config) => config["UiPassword"] ?? "";

    private static readonly HashSet<string> LocalHosts = new(StringComparer.OrdinalIgnoreCase) { "localhost", "127.0.0.1", "[::1]" };

    public static Func<HttpContext, Func<Task>, Task> Gate(IConfiguration config) => async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? "/";
        bool isApi = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && ctx.Request.Headers["X-Requested-With"] != "SwitchUpdater")
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsync("Missing X-Requested-With header");
            return;
        }

        var password = UiPassword(config);
        if (password.Length == 0)
        {
            var ip = ctx.Connection.RemoteIpAddress;
            bool local = ip is not null && IPAddress.IsLoopback(ip) && LocalHosts.Contains(ctx.Request.Host.Host);
            if (!local)
            {
                ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                ctx.Response.ContentType = "text/plain";
                await ctx.Response.WriteAsync(
                    "Switch Updater only accepts connections from this computer until a UI password is set.\n" +
                    "Set \"UiPassword\" in appsettings.json (or start with --UiPassword=...) to allow access from other machines.");
                return;
            }
            await next();
            return;
        }

        bool open = path is "/login.html" or "/app.css" or "/api/login";
        if (open || ctx.User.Identity?.IsAuthenticated == true)
        {
            await next();
            return;
        }
        if (isApi) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        else ctx.Response.Redirect("/login.html");
    };

    public static bool PasswordRequired(IConfiguration config) => UiPassword(config).Length > 0;

    public static async Task<IResult> LoginAsync(HttpContext ctx, IConfiguration config, string? password)
    {
        var expected = UiPassword(config);
        if (expected.Length == 0) return Results.Ok();
        var a = SHA256.HashData(Encoding.UTF8.GetBytes(password ?? ""));
        var b = SHA256.HashData(Encoding.UTF8.GetBytes(expected));
        if (!CryptographicOperations.FixedTimeEquals(a, b))
        {
            await Task.Delay(1000); // slow down guessing
            return Results.Unauthorized();
        }
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "operator")], CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        return Results.Ok();
    }
}
