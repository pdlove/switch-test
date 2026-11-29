using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace SwitchUpdater.Web;

/// <summary>
/// Access control for the web UI: everyone logs in with the UI password (see <see cref="UiPassword"/>)
/// and gets a session cookie. Changing the password invalidates every existing session.
/// State-changing requests must carry the X-Requested-With header, which a cross-site form cannot send.
/// </summary>
public static class Security
{
    private const string StampClaim = "pwstamp";

    public static void AddUiAuthentication(WebApplicationBuilder builder)
    {
        builder.Services.AddSingleton<UiPassword>();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.Cookie.Name = "switchupdater";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.ExpireTimeSpan = TimeSpan.FromHours(12);
                o.SlidingExpiration = true;
                o.Events.OnValidatePrincipal = ctx =>
                {
                    var pw = ctx.HttpContext.RequestServices.GetRequiredService<UiPassword>();
                    if (ctx.Principal?.FindFirst(StampClaim)?.Value != pw.Stamp())
                        ctx.RejectPrincipal();
                    return Task.CompletedTask;
                };
            });
    }

    public static Func<HttpContext, Func<Task>, Task> Gate() => async (ctx, next) =>
    {
        var path = ctx.Request.Path.Value ?? "/";

        if (!HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && ctx.Request.Headers["X-Requested-With"] != "SwitchUpdater")
        {
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsync("Missing X-Requested-With header");
            return;
        }

        bool open = path is "/login.html" or "/app.css" or "/api/login";
        if (open || ctx.User.Identity?.IsAuthenticated == true)
        {
            await next();
            return;
        }
        if (path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)) ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        else ctx.Response.Redirect("/login.html");
    };

    public static async Task<IResult> LoginAsync(HttpContext ctx, UiPassword pw, string? password)
    {
        if (!pw.Verify(password))
        {
            await Task.Delay(1000); // slow down guessing
            return Results.Unauthorized();
        }
        await SignInAsync(ctx, pw);
        return Results.Ok();
    }

    public record ChangeRequest(string? Current, string? NewPassword);

    public static async Task<IResult> ChangeAsync(HttpContext ctx, UiPassword pw, ChangeRequest req)
    {
        if (pw.FromConfig)
            return Results.Json(new { error = "The UI password is set in the configuration (UiPassword). Change it there." }, statusCode: 409);
        if (!pw.Verify(req.Current))
        {
            await Task.Delay(1000);
            return Results.Json(new { error = "The current password is wrong." }, statusCode: 400);
        }
        var np = req.NewPassword ?? "";
        if (np.Length < 8)
            return Results.Json(new { error = "The new password must be at least 8 characters." }, statusCode: 400);
        pw.Set(np);
        await SignInAsync(ctx, pw); // keep this session; all others are logged out
        return Results.Ok();
    }

    private static Task SignInAsync(HttpContext ctx, UiPassword pw)
    {
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "operator"), new Claim(StampClaim, pw.Stamp())],
            CookieAuthenticationDefaults.AuthenticationScheme);
        return ctx.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
    }
}
