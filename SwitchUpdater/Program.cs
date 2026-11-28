using SwitchUpdater.Services;
using SwitchUpdater.Services.Tftp;
using SwitchUpdater.Web;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddSingleton<TftpServer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<TftpServer>());
builder.Services.AddSingleton<AppState>();
builder.Services.ConfigureHttpJsonOptions(o =>
    o.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));
Security.AddUiAuthentication(builder);

var app = builder.Build();

app.Services.GetRequiredService<AppState>(); // load settings and start TFTP at startup
app.UseAuthentication();
app.Use(Security.Gate(app.Configuration));
app.UseDefaultFiles();
app.UseStaticFiles();
app.MapApi();

app.Run();
