// Copyright 2026 Simon Annetts/Jak Daniels
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Osctl.Cli;
using Osctl.Instances;
using Osctl.Settings;

namespace Osctl.Web;

/// <summary>
/// What the web server needs: where osctl's files are, its settings, and how to make the environment the commands it
/// runs get (tests give a fake one). <see cref="Configure"/> lets tests put the app on an in-memory server.
/// </summary>
public sealed record WebServerOptions(
    OsctlPaths Paths,
    OsctlSettings Settings,
    Func<TextWriter, TextWriter, CliEnvironment> Environment,
    TimeProvider Time,
    string? Listen = null,
    int? Port = null,
    Action<WebApplicationBuilder>? Configure = null);

/// <summary>
/// 'osctl web' (PLAN.md "Web UI, add-on catalog and stats"): the web interface's HTTP server. Reads run the
/// matching osctl command in-process with --json, so they return exactly what the command does; the page is static
/// HTML/JS embedded in the binary. Every API call except the login needs a session.
/// </summary>
public static class WebServer
{
    public const string CookieName = "osctl_session";
    public const string FingerprintClaim = "osctl:password";

    /// <summary>The header every change (POST) must carry: a page on another site cannot send it without CORS, which this server never allows.</summary>
    public const string CsrfHeader = "X-Osctl";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private static readonly FileExtensionContentTypeProvider ContentTypes = new();

    public static WebApplication Build(WebServerOptions options)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole(o => o.SingleLine = true);
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Osctl", LogLevel.Information);
        // Keys are kept unencrypted in a directory only osctl's group reaches: the usual set-up on Linux, not worth a
        // warning at every start.
        builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);

        var web = options.Settings.Web;
        var listen = options.Listen ?? web.Listen;
        var port = options.Port ?? web.Port;
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            if (listen is "localhost")
                k.ListenLocalhost(port);
            else
                k.Listen(IPAddress.Parse(listen), port);
        });

        var services = builder.Services;
        services.AddSingleton(options);
        services.AddSingleton(new WebUsers(options.Paths));
        services.AddSingleton(new LoginThrottle(options.Time));
        services.AddSingleton(sp => new WebJobs(options, sp.GetRequiredService<ILoggerFactory>().CreateLogger("Osctl.Web.Jobs")));
        // The session cookie's keys: kept with osctl's data (group opensim, as the rest of it), so logins survive a
        // restart of the service, and a run by hand ('osctl web' as a group member) shares them.
        var keysDir = Path.Combine(options.Paths.Lib, "web", "keys");
        var keys = Directory.Exists(keysDir)
            ? new DirectoryInfo(keysDir)
            : Directory.CreateDirectory(keysDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute);
        services.AddDataProtection().SetApplicationName("osctl-web").PersistKeysToFileSystem(keys);

        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            // Only the proxies named in [Web] TrustedProxies (not even localhost by default).
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var proxy in web.Proxies)
                o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(proxy.Contains('/') ? proxy : $"{proxy}/{(proxy.Contains(':') ? 128 : 32)}"));
        });

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(cookie =>
        {
            cookie.Cookie.Name = CookieName;
            cookie.Cookie.HttpOnly = true;
            cookie.Cookie.SameSite = SameSiteMode.Strict;
            cookie.Cookie.SecurePolicy = web.RequireHttps ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;
            cookie.ExpireTimeSpan = TimeSpan.FromHours(web.SessionHours);
            cookie.SlidingExpiration = true;
            cookie.Events.OnValidatePrincipal = context =>
            {
                // A session made with an older password, or for a user since removed, ends.
                var users = context.HttpContext.RequestServices.GetRequiredService<WebUsers>();
                var name = context.Principal?.Identity?.Name;
                if (name is null || users.Find(name)?.Fingerprint != context.Principal!.FindFirst(FingerprintClaim)?.Value)
                {
                    context.RejectPrincipal();
                    return context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
                }
                return Task.CompletedTask;
            };
            cookie.Events.OnRedirectToLogin = context =>
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return Task.CompletedTask;
            };
            cookie.Events.OnRedirectToAccessDenied = context =>
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        services.AddAuthorization();

        options.Configure?.Invoke(builder);
        var app = builder.Build();

        app.UseForwardedHeaders();
        app.Use(SecurityHeaders);
        app.UseAuthentication();
        app.UseAuthorization();

        var jobs = app.Services.GetRequiredService<WebJobs>();
        app.Lifetime.ApplicationStopping.Register(jobs.CancelAll);

        MapSession(app);
        var api = app.MapGroup("/api").RequireAuthorization();
        WebApi.Map(api);
        WebApi.MapJobs(api);
        app.MapGet("/{**path}", ServeStatic);
        return app;
    }

    private static Task SecurityHeaders(HttpContext context, Func<Task> next)
    {
        var h = context.Response.Headers;
        h["Content-Security-Policy"] =
            "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; connect-src 'self'; " +
            "frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        if (context.Request.Path.StartsWithSegments("/api"))
            h.CacheControl = "no-store";
        // Changes need the CSRF header (and the cookie is SameSite=Strict as well).
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)
            && context.Request.Headers[CsrfHeader] != "1")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return context.Response.WriteAsJsonAsync(new { error = $"Missing the {CsrfHeader} header" }, Json);
        }
        return next();
    }

    internal sealed record LoginRequest(string? User, string? Password);

    private static void MapSession(WebApplication app)
    {
        app.MapGet("/api/session", (HttpContext context, WebUsers users) => Results.Json(new
        {
            loggedIn = context.User.Identity?.IsAuthenticated == true,
            user = context.User.Identity?.Name,
            usersExist = users.All().Count > 0,
            version = Version,
        }, Json));

        app.MapPost("/api/login", async (HttpContext context, WebUsers users, LoginThrottle throttle) =>
        {
            var address = context.Connection.RemoteIpAddress?.ToString() ?? "unknown";
            if (throttle.Blocked(address))
                return Results.Json(new { error = "Too many failed logins: wait a minute" }, Json, statusCode: StatusCodes.Status429TooManyRequests);
            LoginRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<LoginRequest>(Json);
            }
            catch (JsonException)
            {
                return Results.Json(new { error = "Expected JSON: {\"user\": …, \"password\": …}" }, Json, statusCode: StatusCodes.Status400BadRequest);
            }
            var name = string.IsNullOrWhiteSpace(request?.User) ? WebUsers.DefaultUser : request.User.Trim();
            if (request?.Password is not { Length: > 0 and <= 1024 } password || users.Verify(name, password) is not { } user)
            {
                throttle.Failed(address);
                app.Logger.LogWarning("Failed web login for '{User}' from {Address}", name, address);
                return Results.Json(new { error = "Wrong user name or password" }, Json, statusCode: StatusCodes.Status401Unauthorized);
            }
            throttle.Succeeded(address);
            var identity = new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, user.Name), new Claim(FingerprintClaim, user.Fingerprint)],
                CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
            app.Logger.LogInformation("Web login for '{User}' from {Address}", user.Name, address);
            return Results.NoContent();
        });

        app.MapPost("/api/logout", async (HttpContext context) =>
        {
            await context.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Results.NoContent();
        });
    }

    public static string Version =>
        typeof(WebServer).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ?? "?";

    private const string ResourcePrefix = "Osctl.Web.wwwroot.";

    private static IResult ServeStatic(HttpContext context, string? path)
    {
        path = string.IsNullOrEmpty(path) ? "index.html" : path;
        if (path.Contains("..", StringComparison.Ordinal) || path.StartsWith("api/", StringComparison.Ordinal))
            return Results.NotFound();
        var stream = typeof(WebServer).Assembly.GetManifestResourceStream(ResourcePrefix + path);
        if (stream is null)
            return Results.NotFound();
        var etag = $"\"{Version}\"";
        if (context.Request.Headers.IfNoneMatch == etag)
        {
            stream.Dispose();
            return Results.StatusCode(StatusCodes.Status304NotModified);
        }
        context.Response.Headers.ETag = etag;
        context.Response.Headers.CacheControl = "no-cache";
        return Results.Stream(stream, ContentTypes.TryGetContentType(path, out var type) ? type : "application/octet-stream");
    }

    /// <summary>Runs osctl with these arguments in-process, as the given root, and returns its exit code and output.</summary>
    internal static async Task<(int Exit, string Out, string Error)> RunAsync(WebServerOptions options, IEnumerable<string> args,
        CancellationToken ct)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await CliApp.RunAsync([.. args, "--root", options.Paths.Root], options.Environment(output, error), ct);
        return (exit, output.ToString(), error.ToString());
    }

    internal static InstanceStore Instances(WebServerOptions options) => new(options.Paths);
}
