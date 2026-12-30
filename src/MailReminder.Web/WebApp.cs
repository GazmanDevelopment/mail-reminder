using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MailReminder.Web;

/// <summary>
/// The whole web surface: GET /, GET and POST /login, POST /logout, and GET /favicon.ico (one fixed image built into the assembly). Nothing else exists (every other path is a 404), nothing is
/// written, and there is no script, no static file and no API. Pages are served only to a signed-in browser.
/// </summary>
public static class WebApp
{
    public const string CookieName = "mr_session";
    public const long MaxBodyBytes = 2048;

    public static void Map(WebApplication app, WebAppServices s)
    {
        app.Use(async (ctx, next) =>
        {
            ApplyHeaders(ctx);
            if (ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } sizeLimit)
                sizeLimit.MaxRequestBodySize = MaxBodyBytes;
            await next();
        });

        // An unexpected fault is logged (type and message, by the framework) and the browser sees one plain line, never a stack trace.
        app.UseExceptionHandler(errors => errors.Run(async ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status500InternalServerError;
            ApplyHeaders(ctx);   // the framework clears the response before it gets here
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync("Something went wrong. The details are in the app log.");
        }));

        app.MapGet("/login", (HttpContext ctx) =>
            s.IsSignedIn(ctx) ? Results.Redirect("/") : Html(ctx, Pages.Login(Nonce(ctx), null)));

        app.MapPost("/login", async (HttpContext ctx) =>
        {
            if (!s.Throttle.TryBegin(out var retryAfter))
                return Html(ctx, Pages.Login(Nonce(ctx), $"Too many wrong attempts. Try again in {Math.Max(1, (int)Math.Ceiling(retryAfter.TotalMinutes))} minute(s)."), StatusCodes.Status429TooManyRequests);

            var ok = false; var lockedNow = false; var failures = 0;
            try
            {
                string? attempt = null;
                if (ctx.Request.HasFormContentType)
                {
                    try { attempt = (await ctx.Request.ReadFormAsync(ctx.RequestAborted))["passphrase"].ToString(); }
                    catch (Exception ex) when (ex is InvalidDataException or BadHttpRequestException or IOException) { /* an oversized or broken form is a wrong passphrase */ }
                }
                ok = s.Passphrase.Matches(attempt);
            }
            finally
            {
                lockedNow = s.Throttle.Finish(ok, out failures);   // always gives the reserved slot back
            }

            if (ok)
            {
                ctx.Response.Cookies.Append(CookieName, s.Sessions.Create(), new CookieOptions
                {
                    HttpOnly = true, SameSite = SameSiteMode.Strict, Secure = ctx.Request.IsHttps, Path = "/",
                    MaxAge = TimeSpan.FromHours(s.Options.SessionHours), IsEssential = true,
                });
                s.Log.LogInformation("Web page: signed in");
                return Results.Redirect("/");
            }

            s.Log.LogWarning("Web page: wrong passphrase ({Failures} in a row){Locked}", failures, lockedNow ? ", login locked" : "");
            if (lockedNow) await s.OnLockoutAsync();
            await Task.Delay(LoginThrottle.DelayFor(failures), s.Delay, ctx.RequestAborted);
            return Html(ctx, Pages.Login(Nonce(ctx), "Wrong passphrase."), StatusCodes.Status401Unauthorized);
        });

        app.MapPost("/logout", (HttpContext ctx) =>
        {
            s.Sessions.Remove(ctx.Request.Cookies[CookieName]);
            ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/", HttpOnly = true, SameSite = SameSiteMode.Strict });
            return Results.Redirect("/login");
        });

        app.MapGet("/", async (HttpContext ctx) =>
        {
            if (!s.IsSignedIn(ctx)) return Results.Redirect("/login");

            var tz = s.TimeZone;
            var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(s.Clock.GetUtcNow(), tz).DateTime);
            // Dates outside the window are pulled back into it, so no value in the address can push a date calculation out of range.
            // The window is the days whose subject and sender are still kept: older entries are not listed.
            var earliest = today.AddDays(-(s.DetailDays - 1)); var latest = today.AddDays(1);
            DateOnly Clamp(DateOnly d) => d < earliest ? earliest : d > latest ? latest : d;
            var from = Clamp(ParseDate(ctx.Request.Query["from"]) ?? today.AddDays(-(s.Options.DefaultDays - 1)));
            var to = Clamp(ParseDate(ctx.Request.Query["to"]) ?? today);
            if (to < from) (from, to) = (to, from);
            if (to.DayNumber - from.DayNumber > 730) from = to.AddDays(-730);   // two years is plenty, and bounds one query

            // Filters: each is optional, and a value that is not understood is simply ignored. Text (sender, subject, account) is cleaned and
            // cut short and then only ever bound as a query parameter; the status must be the exact name of one of the fixed groups.
            // The account is not checked against a list: one with no rows just matches nothing.
            var status = ParseStatus(ctx.Request.Query["status"]);
            var invite = ParseInvite(ctx.Request.Query["invite"]);
            var sender = MessageFilter.CleanText(ctx.Request.Query["sender"]);
            var subject = MessageFilter.CleanText(ctx.Request.Query["subject"]);
            var account = MessageFilter.CleanText(ctx.Request.Query["account"]);

            var page = int.TryParse(ctx.Request.Query["page"], NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? Math.Clamp(p, 1, 100000) : 1;
            var size = s.Options.PageSize;
            try
            {
                var start = StartOfDay(from, tz); var end = StartOfDay(to.AddDays(1), tz);
                var filter = new MessageFilter(account, status, sender, subject, invite);
                var result = await s.Reader.ReadAsync(new MessageLogQuery(start, end, (page - 1) * size, size, filter, s.InviteSwitches), ctx.RequestAborted);
                var pages = Math.Max(1, (result.Total + size - 1) / size);
                if (page > pages)   // a page past the end shows the last one, not an empty list
                {
                    page = pages;
                    result = await s.Reader.ReadAsync(new MessageLogQuery(start, end, (page - 1) * size, size, filter), ctx.RequestAborted);
                }
                var view = new MessagesView(result.Rows, result.Total, from, to, Math.Min(page, pages), pages, size, tz, s.Links, s.DetailDays,
                    filter, result.Accounts ?? [], s.InviteSwitches);
                return Html(ctx, Pages.Messages(view, Nonce(ctx)));
            }
            catch (MessageLogUnavailableException)
            {
                // The worker has not created or migrated the database yet. It does that on start, so this clears itself.
                s.Log.LogWarning("Web page: the database is not ready");
                return Results.Text("The database is not ready yet. Try again in a minute.", "text/plain", System.Text.Encoding.UTF8, StatusCodes.Status503ServiceUnavailable);
            }
        });

        // The icon is not a secret and the browser asks for it on the sign-in page too, so it needs no session. It is one fixed
        // resource: nothing in the request chooses what is sent.
        app.MapGet("/favicon.ico", (HttpContext ctx) =>
        {
            ctx.Response.Headers.CacheControl = "public, max-age=86400";
            return Results.Bytes(Favicon.Value, "image/x-icon");
        });

        app.MapFallback(() => Results.NotFound());
    }

    private static readonly Lazy<byte[]> Favicon = new(() =>
    {
        using var stream = typeof(WebApp).Assembly.GetManifestResourceStream("favicon.ico") ?? throw new InvalidOperationException("favicon.ico is not built into the assembly.");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    });

    private static string Nonce(HttpContext ctx) => (string)ctx.Items["nonce"]!;

    private static void ApplyHeaders(HttpContext ctx)
    {
        var nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        ctx.Items["nonce"] = nonce;
        var h = ctx.Response.Headers;
        h["Content-Security-Policy"] = $"default-src 'none'; style-src 'nonce-{nonce}'; img-src 'self'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'";
        h["X-Content-Type-Options"] = "nosniff";
        h["X-Frame-Options"] = "DENY";
        h["Referrer-Policy"] = "no-referrer";
        h["Cache-Control"] = "no-store";
        h["Cross-Origin-Opener-Policy"] = "same-origin";
    }

    private static IResult Html(HttpContext ctx, string html, int status = StatusCodes.Status200OK) =>
        Results.Text(html, "text/html", System.Text.Encoding.UTF8, status);

    /// <summary>Only the exact name of a status group. Numbers, other capitals and anything else are ignored.</summary>
    internal static StatusGroup? ParseStatus(string? s) =>
        s is not null && Enum.GetNames<StatusGroup>().Contains(s, StringComparer.Ordinal) ? Enum.Parse<StatusGroup>(s) : null;

    internal static InviteFilter? ParseInvite(string? s) =>
        s is not null && Enum.GetNames<InviteFilter>().Contains(s, StringComparer.Ordinal) ? Enum.Parse<InviteFilter>(s) : null;

    /// <summary>Strict yyyy-MM-dd only (what a date input sends). Anything else is ignored and the default applies.</summary>
    internal static DateOnly? ParseDate(string? s) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;

    private static DateTimeOffset StartOfDay(DateOnly d, TimeZoneInfo tz)
    {
        var local = d.ToDateTime(TimeOnly.MinValue);
        if (tz.IsInvalidTime(local)) local = local.AddHours(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), tz), TimeSpan.Zero);
    }
}

/// <summary>Everything the endpoints need, built once. Tests build their own with fakes.</summary>
public sealed class WebAppServices(
    WebOptions options, PassphraseCheck passphrase, LoginThrottle throttle, SessionStore sessions,
    IMessageLogReader reader, MailLinks links, TimeZoneInfo timeZone, TimeProvider clock, ILogger log,
    Func<Task>? onLockout = null, TimeProvider? delayClock = null, int detailDays = 30, InviteSwitches? inviteSwitches = null)
{
    public WebOptions Options { get; } = options;
    public PassphraseCheck Passphrase { get; } = passphrase;
    public LoginThrottle Throttle { get; } = throttle;
    public SessionStore Sessions { get; } = sessions;
    public IMessageLogReader Reader { get; } = reader;
    public MailLinks Links { get; } = links;
    public TimeZoneInfo TimeZone { get; } = timeZone;
    public TimeProvider Clock { get; } = clock;
    /// <summary>How many days back the page lists: <c>Retention.MessageDetailDays</c>, after which subject and sender are blanked.</summary>
    public int DetailDays { get; } = Math.Max(1, detailDays);
    /// <summary>Which invitees are switched on in the settings, so a shadow-mode "would invite" matches what going live would do.</summary>
    public InviteSwitches InviteSwitches { get; } = inviteSwitches ?? InviteSwitches.AllOn;
    public ILogger Log { get; } = log;
    /// <summary>The clock that waits out the delay after a wrong passphrase. Tests pass one that does not really wait.</summary>
    public TimeProvider Delay { get; } = delayClock ?? TimeProvider.System;

    public bool IsSignedIn(HttpContext ctx) => Sessions.IsValid(ctx.Request.Cookies[WebApp.CookieName]);
    public Task OnLockoutAsync() => onLockout?.Invoke() ?? Task.CompletedTask;
}
