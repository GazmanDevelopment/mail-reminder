using System.Net;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MailReminder.Web;

namespace MailReminder.Web.Tests;

/// <summary>A clock the tests move by hand. Timers fire at once, so the pause after a wrong passphrase costs nothing.</summary>
public sealed class TestClock(DateTimeOffset now) : TimeProvider
{
    public DateTimeOffset Now { get; set; } = now;
    public override DateTimeOffset GetUtcNow() => Now;
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
        TimeProvider.System.CreateTimer(callback, state, TimeSpan.Zero, Timeout.InfiniteTimeSpan);
}

public sealed class FakeReader : IMessageLogReader
{
    public List<MessageLogRow> Rows { get; } = [];
    public MessageLogQuery? LastQuery { get; private set; }
    public bool Unavailable { get; set; }
    public List<string> Accounts { get; } = ["ms-personal", "gmail"];

    public Task<MessageLogPage> ReadAsync(MessageLogQuery query, CancellationToken ct)
    {
        LastQuery = query;
        if (Unavailable) throw new MessageLogUnavailableException(new InvalidOperationException("no database"));
        return Task.FromResult(new MessageLogPage(Rows.Skip(query.Skip).Take(query.Take).ToList(), Rows.Count, Accounts));
    }
}

public sealed class WebHarness : IAsyncDisposable
{
    public const string Passphrase = "correct horse battery";
    public TestClock Clock { get; } = new(new DateTimeOffset(2026, 12, 30, 2, 0, 0, TimeSpan.Zero));   // 13:00 in Sydney
    public FakeReader Reader { get; } = new();
    public int Lockouts { get; private set; }
    public WebOptions Options { get; } = new() { Enabled = true, PageSize = 10 };
    public WebApplication App { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;

    public static async Task<WebHarness> StartAsync(Action<WebOptions>? configure = null, int detailDays = 30, InviteSwitches? inviteSwitches = null)
    {
        var h = new WebHarness();
        configure?.Invoke(h.Options);
        var accounts = Microsoft.Extensions.Options.Options.Create(new AccountsOptions
        {
            Microsoft = [new MicrosoftAccountOptions { Id = "ms-personal", ClientId = Guid.NewGuid().ToString() }],
            Gmail = [new GmailAccountOptions { Id = "gmail", Address = "me@gmail.example", Mode = "Api" }, new GmailAccountOptions { Id = "imap", Address = "me@imap.example", Mode = "Imap" }],
        });
        var services = new WebAppServices(h.Options, new PassphraseCheck(Passphrase),
            new LoginThrottle(h.Options.MaxFailures, TimeSpan.FromMinutes(h.Options.LockoutMinutes), h.Clock),
            new SessionStore(TimeSpan.FromHours(h.Options.SessionHours), h.Clock),
            h.Reader, new MailLinks(accounts), TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"), h.Clock, NullLogger.Instance, detailDays: detailDays, inviteSwitches: inviteSwitches,
            onLockout: () => { h.Lockouts++; return Task.CompletedTask; }, delayClock: h.Clock);

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        h.App = builder.Build();
        WebApp.Map(h.App, services);
        await h.App.StartAsync();
        h.Client = h.App.GetTestClient();
        return h;
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await App.DisposeAsync();
    }

    public Task<HttpResponseMessage> LoginAsync(string passphrase) =>
        Client.PostAsync("/login", new FormUrlEncodedContent([new("passphrase", passphrase)]));

    /// <summary>Signs in and returns a request builder that carries the session cookie.</summary>
    public async Task<string> SignInAsync()
    {
        var r = await LoginAsync(Passphrase);
        r.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        return CookieFrom(r)!;
    }

    public static string? CookieFrom(HttpResponseMessage r) =>
        r.Headers.TryGetValues("Set-Cookie", out var v) ? v.FirstOrDefault(c => c.StartsWith(WebApp.CookieName + "="))?.Split(';')[0] : null;

    public Task<HttpResponseMessage> GetAsync(string url, string? cookie)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (cookie is not null) req.Headers.Add("Cookie", cookie);
        return Client.SendAsync(req);
    }

    public static MessageLogRow Row(string id, MessageOutcome outcome, string domain = "billing.example", int attempts = 0,
        DateTimeOffset? received = null, params MessageLogItem[] items) =>
        new("ms-personal", id, received ?? new DateTimeOffset(2026, 12, 29, 23, 30, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero),
            outcome, attempts, domain, items);
}

public class WebAppTests
{
    [Fact]
    public async Task The_message_list_needs_a_session_and_sends_everyone_else_to_the_login()
    {
        await using var h = await WebHarness.StartAsync();
        var r = await h.GetAsync("/", null);
        r.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        r.Headers.Location!.OriginalString.ShouldBe("/login");
        h.Reader.LastQuery.ShouldBeNull();   // the database is never touched for an anonymous visitor
    }

    [Fact]
    public async Task A_forged_or_malformed_cookie_is_not_a_session()
    {
        await using var h = await WebHarness.StartAsync();
        foreach (var cookie in new[] { $"{WebApp.CookieName}=abc", $"{WebApp.CookieName}=", $"{WebApp.CookieName}={new string('a', 500)}" })
            (await h.GetAsync("/", cookie)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Every_response_carries_the_security_headers_and_no_server_banner()
    {
        await using var h = await WebHarness.StartAsync();
        var r = await h.GetAsync("/login", null);
        r.StatusCode.ShouldBe(HttpStatusCode.OK);
        var csp = r.Headers.GetValues("Content-Security-Policy").Single();
        csp.ShouldContain("default-src 'none'");
        csp.ShouldContain("frame-ancestors 'none'");
        csp.ShouldNotContain("script-src");
        csp.ShouldNotContain("unsafe-inline");
        r.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        r.Headers.GetValues("Referrer-Policy").Single().ShouldBe("no-referrer");
        r.Headers.GetValues("Cache-Control").Single().ShouldBe("no-store");
        r.Headers.Contains("Server").ShouldBeFalse();

        var nonce = csp.Split("'nonce-")[1].Split('\'')[0];
        (await r.Content.ReadAsStringAsync()).ShouldContain($"<style nonce=\"{nonce}\">");
    }

    [Fact]
    public async Task The_right_passphrase_signs_in_with_a_locked_down_cookie_and_shows_the_list()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("m1", MessageOutcome.Written, items: new MessageLogItem("bill", "Water Co", "$123.45", "12/01/2027", ValidationStatus.Accepted)));

        var login = await h.LoginAsync(WebHarness.Passphrase);
        login.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        var setCookie = login.Headers.GetValues("Set-Cookie").Single();
        setCookie.ShouldContain("httponly", Case.Insensitive);
        setCookie.ShouldContain("samesite=strict", Case.Insensitive);

        var page = await h.GetAsync("/", WebHarness.CookieFrom(login));
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await page.Content.ReadAsStringAsync();
        html.ShouldContain("Water Co");
        html.ShouldContain("$123.45");
        html.ShouldContain("Event created");
        html.ShouldContain("Safe to archive");
        html.ShouldContain("billing.example");
        html.ShouldContain("30/12/2026 10:30");   // 23:30 UTC on the 29th is 10:30 in Sydney, in dd/MM/yyyy
    }

    [Theory]
    [InlineData("")]
    [InlineData("wrong")]
    [InlineData("correct horse battery ")]
    [InlineData("CORRECT HORSE BATTERY")]
    public async Task A_wrong_passphrase_gets_no_session(string attempt)
    {
        await using var h = await WebHarness.StartAsync();
        var r = await h.LoginAsync(attempt);
        r.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        WebHarness.CookieFrom(r).ShouldBeNull();
        (await r.Content.ReadAsStringAsync()).ShouldContain("Wrong passphrase");
    }

    [Fact]
    public async Task A_login_without_a_form_body_or_with_a_huge_one_is_just_a_wrong_passphrase()
    {
        await using var h = await WebHarness.StartAsync();
        (await h.Client.PostAsync("/login", new StringContent("{}", new MediaTypeHeaderValue("application/json")))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        (await h.LoginAsync(new string('x', 100_000))).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task Too_many_wrong_passphrases_lock_the_login_even_against_the_right_one_and_raise_one_alert()
    {
        await using var h = await WebHarness.StartAsync();
        for (var i = 0; i < h.Options.MaxFailures; i++) (await h.LoginAsync("nope")).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        h.Lockouts.ShouldBe(1);

        var locked = await h.LoginAsync(WebHarness.Passphrase);
        locked.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        WebHarness.CookieFrom(locked).ShouldBeNull();
        (await h.LoginAsync("nope")).StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        h.Lockouts.ShouldBe(1);

        h.Clock.Now += TimeSpan.FromMinutes(h.Options.LockoutMinutes) + TimeSpan.FromSeconds(1);
        (await h.LoginAsync(WebHarness.Passphrase)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task A_right_passphrase_in_between_clears_the_count()
    {
        await using var h = await WebHarness.StartAsync();
        for (var i = 0; i < h.Options.MaxFailures - 1; i++) await h.LoginAsync("nope");
        (await h.LoginAsync(WebHarness.Passphrase)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        for (var i = 0; i < h.Options.MaxFailures - 1; i++) await h.LoginAsync("nope");
        (await h.LoginAsync(WebHarness.Passphrase)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        h.Lockouts.ShouldBe(0);
    }

    [Fact]
    public async Task A_session_ends_on_sign_out_and_after_its_lifetime()
    {
        await using var h = await WebHarness.StartAsync();
        var cookie = await h.SignInAsync();
        (await h.GetAsync("/", cookie)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var req = new HttpRequestMessage(HttpMethod.Post, "/logout");
        req.Headers.Add("Cookie", cookie);
        (await h.Client.SendAsync(req)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
        (await h.GetAsync("/", cookie)).StatusCode.ShouldBe(HttpStatusCode.Redirect);

        var second = await h.SignInAsync();
        h.Clock.Now += TimeSpan.FromHours(h.Options.SessionHours) + TimeSpan.FromMinutes(1);
        (await h.GetAsync("/", second)).StatusCode.ShouldBe(HttpStatusCode.Redirect);
    }

    [Fact]
    public async Task Text_that_came_from_an_email_is_escaped_and_the_page_has_no_script()
    {
        await using var h = await WebHarness.StartAsync();
        var hostile = "<script>alert(1)</script><img src=x onerror=alert(2)>";
        h.Reader.Rows.Add(WebHarness.Row("m1", MessageOutcome.Review, domain: "\"><script>alert(3)</script>",
            items: new MessageLogItem("bill", hostile, "$1.00", hostile, ValidationStatus.Review)));
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();
        html.ShouldNotContain("<script", Case.Insensitive);
        html.ShouldNotContain("<img", Case.Insensitive);
        html.ShouldContain("&lt;script&gt;alert(1)");
    }

    [Fact]
    public async Task The_sign_in_label_is_a_block_with_room_for_the_focus_ring_and_no_line_break_hack()
    {
        await using var h = await WebHarness.StartAsync();
        var html = await (await h.GetAsync("/login", null)).Content.ReadAsStringAsync();

        html.ShouldContain("<label class=\"block\" for=\"p\">Passphrase</label><input id=\"p\"");
        html.ShouldNotContain("Passphrase</label><br>");
        html.ShouldContain("label.block{display:block;margin:0 0 10px}");
    }

    [Fact]
    public async Task A_repeated_item_is_labelled_on_the_page()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("m1", MessageOutcome.Shadow,
            items: new MessageLogItem("appointment", "TGI Fridays", null, "31/12/2026 18:30", ValidationStatus.Accepted, IsRepeat: true)));
        h.Reader.Rows.Add(WebHarness.Row("m2", MessageOutcome.Shadow,
            items: new MessageLogItem("appointment", "TGI Fridays", null, "31/12/2026 18:30", ValidationStatus.Accepted)));
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.Split("(repeat: already handled)").Length.ShouldBe(2);   // exactly one of the two rows carries it
    }

    [Fact]
    public async Task The_favicon_is_served_without_signing_in_and_is_one_fixed_icon_file()
    {
        await using var h = await WebHarness.StartAsync();
        var r = await h.GetAsync("/favicon.ico", null);

        r.StatusCode.ShouldBe(HttpStatusCode.OK);
        r.Content.Headers.ContentType!.MediaType.ShouldBe("image/x-icon");
        r.Headers.CacheControl!.ToString().ShouldContain("max-age=86400");
        r.Headers.Contains("Set-Cookie").ShouldBeFalse();
        var bytes = await r.Content.ReadAsByteArrayAsync();
        bytes.Length.ShouldBeGreaterThan(100);
        bytes.Take(4).ShouldBe(new byte[] { 0, 0, 1, 0 });   // the ICO header: reserved 0, type 1 (icon)
        h.Reader.LastQuery.ShouldBeNull();                    // no database access for it
    }

    [Theory]
    [InlineData("/favicon.png")]
    [InlineData("/favicon.ico.bak")]
    [InlineData("/favicon.ico/x")]
    [InlineData("/assets/favicon.ico")]
    [InlineData("/Assets/favicon.ico")]
    public async Task Only_the_exact_favicon_path_serves_the_icon(string path)
    {
        await using var h = await WebHarness.StartAsync();
        (await h.GetAsync(path, null)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task The_pages_link_to_the_icon_and_the_policy_allows_only_images_from_the_page_itself()
    {
        await using var h = await WebHarness.StartAsync();
        var login = await h.GetAsync("/login", null);
        (await login.Content.ReadAsStringAsync()).ShouldContain("<link rel=\"icon\" href=\"/favicon.ico\"");
        login.Headers.GetValues("Content-Security-Policy").Single().ShouldContain("img-src 'self'");
    }

    [Fact]
    public async Task The_page_shows_the_sender_and_subject_escaped_and_says_when_they_are_removed()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("m1", MessageOutcome.NoItems) with
        {
            Sender = "Bright Dental <reception@dentist.example>", Subject = "Your appointment on Friday",
        });
        h.Reader.Rows.Add(WebHarness.Row("m2", MessageOutcome.NoItems, domain: "x.example") with
        {
            Sender = "<script>alert(1)</script> <a@b.example>", Subject = "\"><img src=x onerror=alert(2)>",
        });
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("Bright Dental &lt;reception@dentist.example&gt;");
        html.ShouldContain("Your appointment on Friday");
        html.ShouldNotContain("<script", Case.Insensitive);
        html.ShouldNotContain("<img", Case.Insensitive);
        html.ShouldContain("&lt;script&gt;alert(1)&lt;/script&gt;");
        html.ShouldContain("The page lists the last 30 days: subjects and senders are removed after that.");
    }

    [Fact]
    public async Task A_row_without_a_saved_sender_shows_its_domain_and_one_without_a_subject_says_so()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("old", MessageOutcome.Written, domain: "legacy.example"));   // from before the sender and subject were kept
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("<td>legacy.example</td>");
        html.ShouldContain("<span class=\"muted\">not recorded</span>");
    }

    [Theory]
    [InlineData(30, "2026-12-01", "2026-12-01")]   // 29 days before 30/12 is the oldest day shown
    [InlineData(30, "2026-11-30", "2026-12-01")]   // older than that is pulled forward
    [InlineData(30, "2020-01-01", "2026-12-01")]
    [InlineData(7, "2026-12-01", "2026-12-24")]
    public async Task The_page_never_lists_days_older_than_the_detail_window(int detailDays, string asked, string used)
    {
        await using var h = await WebHarness.StartAsync(detailDays: detailDays);
        (await h.GetAsync($"/?from={asked}&to=2026-12-30", await h.SignInAsync())).StatusCode.ShouldBe(HttpStatusCode.OK);

        var local = DateOnly.Parse(used);
        var expected = TimeZoneInfo.ConvertTimeToUtc(local.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"));
        h.Reader.LastQuery!.From.UtcDateTime.ShouldBe(expected);
    }

    [Theory]
    [InlineData(MessageOutcome.Written, 0, "Safe to archive")]
    [InlineData(MessageOutcome.SkippedNativeInvite, null, "Safe to archive")]
    [InlineData(MessageOutcome.NoItems, null, "Glance first")]
    [InlineData(MessageOutcome.SkippedFilter, null, "Glance first")]
    [InlineData(MessageOutcome.Shadow, 0, "Keep for now")]
    [InlineData(MessageOutcome.Review, 1, "Keep for now")]
    [InlineData(MessageOutcome.Rejected, 1, "Keep for now")]
    [InlineData(MessageOutcome.Error, null, "Keep for now")]
    [InlineData(MessageOutcome.Written, 1, "Keep for now")]   // one item made an event and another was held back
    public async Task The_archive_advice_is_three_way_and_cautious(MessageOutcome outcome, int? waiting, string expected)
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("m1", outcome) with { ItemsWaiting = waiting });
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();
        var cell = html[html.IndexOf("</span></td><td>", StringComparison.Ordinal)..];   // from the status badge on
        foreach (var other in new[] { "Safe to archive</span>", "Glance first: nothing found</span>", "Keep for now</span>" }.Where(o => !o.StartsWith(expected)))
            cell.ShouldNotContain(other);
        cell.ShouldContain(expected);
    }

    [Fact]
    public async Task Open_email_links_use_fixed_hosts_and_encoded_ids_and_exist_only_where_a_browser_can_open_the_message()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("AAk=/x&y\"z", MessageOutcome.Written));
        h.Reader.Rows.Add(new MessageLogRow("gmail", "18c0ffee", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, MessageOutcome.NoItems, 0, "x.example", []));
        h.Reader.Rows.Add(new MessageLogRow("imap", "INBOX:1:2", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, MessageOutcome.NoItems, 0, "x.example", []));
        h.Reader.Rows.Add(new MessageLogRow("gone", "id", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, MessageOutcome.NoItems, 0, "x.example", []));
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("href=\"https://outlook.live.com/owa/?ItemID=AAk%3D%2Fx%26y%22z&amp;exvsurl=1&amp;viewmodel=ReadMessageItem\"");
        html.ShouldContain("href=\"https://mail.google.com/mail/u/me%40gmail.example/#all/18c0ffee\"");
        System.Text.RegularExpressions.Regex.Matches(html, "Open email").Count.ShouldBe(2);
        System.Text.RegularExpressions.Regex.Matches(html, "rel=\"noopener noreferrer\"").Count.ShouldBe(2);
    }

    [Fact]
    public async Task The_page_opens_on_the_last_week_in_sydney_time_and_bad_input_falls_back_to_that()
    {
        await using var h = await WebHarness.StartAsync();
        var cookie = await h.SignInAsync();

        await h.GetAsync("/", cookie);
        // Today is 30/12/2026 in Sydney (UTC+11). The last 7 days run from 24/12 00:00 to 31/12 00:00 local, which is 13:00 UTC on the 23rd to 13:00 UTC on the 30th.
        h.Reader.LastQuery!.From.ShouldBe(new DateTimeOffset(2026, 12, 23, 13, 0, 0, TimeSpan.Zero));
        h.Reader.LastQuery.ToExclusive.ShouldBe(new DateTimeOffset(2026, 12, 30, 13, 0, 0, TimeSpan.Zero));
        h.Reader.LastQuery.Skip.ShouldBe(0);
        h.Reader.LastQuery.Take.ShouldBe(10);

        foreach (var bad in new[] { "/?from=garbage&to=2026-13-45", "/?from=30/12/2026&to=31/12/2026", "/?from=%27;drop%20table&to=", "/?page=-5", "/?page=abc", "/?page=99999999999999999999" })
        {
            (await h.GetAsync(bad, cookie)).StatusCode.ShouldBe(HttpStatusCode.OK, bad);
            h.Reader.LastQuery!.Skip.ShouldBe(0, bad);
        }
    }

    [Fact]
    public async Task A_date_range_given_backwards_is_swapped_and_a_huge_one_is_capped()
    {
        await using var h = await WebHarness.StartAsync();
        var cookie = await h.SignInAsync();

        await h.GetAsync("/?from=2026-12-20&to=2026-12-10", cookie);
        h.Reader.LastQuery!.From.ShouldBe(new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.Zero));   // 10/12 00:00 Sydney
        h.Reader.LastQuery.ToExclusive.ShouldBe(new DateTimeOffset(2026, 12, 20, 13, 0, 0, TimeSpan.Zero));

        await h.GetAsync("/?from=1990-01-01&to=2026-12-30", cookie);
        (h.Reader.LastQuery!.ToExclusive - h.Reader.LastQuery.From).TotalDays.ShouldBeLessThanOrEqualTo(732);
    }

    [Fact]
    public async Task Paging_walks_through_the_rows_and_clamps_a_page_past_the_end()
    {
        await using var h = await WebHarness.StartAsync();
        for (var i = 0; i < 25; i++) h.Reader.Rows.Add(WebHarness.Row($"m{i}", MessageOutcome.NoItems));
        var cookie = await h.SignInAsync();

        var first = await (await h.GetAsync("/?page=1", cookie)).Content.ReadAsStringAsync();
        first.ShouldContain("Page 1 of 3");
        first.ShouldContain("page=2");
        first.ShouldNotContain("Newer");

        var last = await (await h.GetAsync("/?page=3", cookie)).Content.ReadAsStringAsync();
        last.ShouldContain("Page 3 of 3");
        last.ShouldContain("Newer");
        last.ShouldNotContain("Older");

        h.Reader.LastQuery!.Skip.ShouldBe(20);
        (await (await h.GetAsync("/?page=500", cookie)).Content.ReadAsStringAsync()).ShouldContain("Page 3 of 3");
    }

    [Fact]
    public async Task Filters_in_the_address_reach_the_reader_cleaned_and_the_form_shows_what_is_applied()
    {
        await using var h = await WebHarness.StartAsync();
        var html = await (await h.GetAsync("/?status=NeedsYou&account=gmail&sender=Bright%20Dental&subject=%20%20Friday%0D%0Abooking%20", await h.SignInAsync())).Content.ReadAsStringAsync();

        var f = h.Reader.LastQuery!.Filter!;
        (f.Status, f.Account, f.Sender, f.Subject).ShouldBe((StatusGroup.NeedsYou, "gmail", "Bright Dental", "Friday booking"));
        html.ShouldContain("<option value=\"NeedsYou\" selected>");
        html.ShouldContain("<option value=\"gmail\" selected>");
        html.ShouldContain("name=\"sender\" type=\"text\" maxlength=\"100\" value=\"Bright Dental\"");
        html.ShouldContain("value=\"Friday booking\"");
        html.ShouldContain("matching your filters");
        html.ShouldContain("Clear filters");
    }

    [Fact]
    public async Task With_no_filters_the_reader_gets_an_empty_filter_and_the_page_has_no_clear_link()
    {
        await using var h = await WebHarness.StartAsync();
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();
        h.Reader.LastQuery!.Filter!.IsEmpty.ShouldBeTrue();
        html.ShouldNotContain("Clear filters");
        html.ShouldNotContain("matching your filters");
    }

    [Theory]
    [InlineData("status=1")]               // a number is not a group, even though it would parse as one
    [InlineData("status=needsyou")]        // exact names only
    [InlineData("status=NeedsYou,Failed")]
    [InlineData("status=Nope")]
    [InlineData("status=")]
    [InlineData("sender=")]
    [InlineData("sender=%20%20%E2%80%AE")] // only spaces and a direction override: nothing left
    public async Task A_filter_that_is_not_understood_or_empty_is_ignored(string query)
    {
        await using var h = await WebHarness.StartAsync();
        (await h.GetAsync("/?" + query, await h.SignInAsync())).StatusCode.ShouldBe(HttpStatusCode.OK);
        h.Reader.LastQuery!.Filter!.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task Filter_text_is_cut_to_a_hundred_characters_and_cannot_break_out_of_the_form()
    {
        await using var h = await WebHarness.StartAsync();
        var html = await (await h.GetAsync("/?sender=" + new string('a', 500) + "&subject=%22%3E%3Cscript%3Ealert(1)%3C/script%3E&account=%22%3E%3Cimg%20src=x%3E", await h.SignInAsync())).Content.ReadAsStringAsync();

        h.Reader.LastQuery!.Filter!.Sender!.Length.ShouldBe(100);
        html.ShouldNotContain("<script", Case.Insensitive);
        html.ShouldNotContain("<img", Case.Insensitive);
        html.ShouldContain("&quot;&gt;&lt;script&gt;alert(1)&lt;/script&gt;");
    }

    [Fact]
    public async Task The_account_choice_appears_only_when_there_is_more_than_one_account()
    {
        await using var h = await WebHarness.StartAsync();
        var cookie = await h.SignInAsync();
        (await (await h.GetAsync("/", cookie)).Content.ReadAsStringAsync()).ShouldContain("id=\"account\"");

        h.Reader.Accounts.Clear(); h.Reader.Accounts.Add("ms-personal");
        (await (await h.GetAsync("/", cookie)).Content.ReadAsStringAsync()).ShouldNotContain("id=\"account\"");
    }

    [Fact]
    public async Task The_pager_keeps_the_dates_and_filters_encoded_and_escaped()
    {
        await using var h = await WebHarness.StartAsync();
        for (var i = 0; i < 25; i++) h.Reader.Rows.Add(WebHarness.Row($"m{i}", MessageOutcome.NoItems));
        var html = await (await h.GetAsync("/?status=Failed&sender=a%26b%20%22c%22&page=2", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("status=Failed&amp;sender=a%26b%20%22c%22&amp;page=3");   // %26 and %22 survive as data, not as new parameters or a closed attribute
        html.ShouldContain("status=Failed&amp;sender=a%26b%20%22c%22&amp;page=1");
    }

    [Fact]
    public async Task A_filter_with_no_matches_says_so_and_does_not_claim_the_range_is_empty()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Clear();
        var html = await (await h.GetAsync("/?status=Failed", await h.SignInAsync())).Content.ReadAsStringAsync();
        html.ShouldContain("Nothing matches these filters in this range.");
    }

    [Fact]
    public async Task The_table_has_work_and_spouse_columns_that_say_who_is_or_would_be_invited()
    {
        await using var h = await WebHarness.StartAsync();
        MessageLogItem Item(ReminderStatus st, InviteRole[] resolved, InviteRole[]? invited) =>
            new("bill", "Water Co", null, null, ValidationStatus.Accepted, Invites: new ItemInvites(resolved, invited, st));
        h.Reader.Rows.Add(WebHarness.Row("shadow", MessageOutcome.Shadow, items: Item(ReminderStatus.Shadow, [InviteRole.Work], null)));
        h.Reader.Rows.Add(WebHarness.Row("live", MessageOutcome.Written, items: Item(ReminderStatus.Created, [InviteRole.Spouse, InviteRole.Work], [InviteRole.Spouse])));
        h.Reader.Rows.Add(WebHarness.Row("none", MessageOutcome.NoItems));
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("<th>Work</th><th>Spouse</th>");
        html.ShouldContain("<span class=\"inv WouldInvite\">Would invite</span>");
        html.ShouldContain("<span class=\"inv Invited\">Invited</span>");
        html.ShouldContain("<span class=\"inv SwitchedOff\">Switched off</span>");   // the live row: spouse invited, work chosen but off
        html.ShouldContain("<span class=\"inv None\">-</span>");
        html.ShouldContain("\"Would invite\" means shadow mode");
        html.ShouldNotContain("<p class=\"muted\"></p>");
        // two cells per row, in the order work then spouse
        System.Text.RegularExpressions.Regex.Matches(html, "<span class=\"inv ").Count.ShouldBe(6);
        System.Text.RegularExpressions.Regex.Match(html, "inv (\\w+)\">[^<]*</span></td><td><span class=\"inv (\\w+)\"").Groups.Cast<System.Text.RegularExpressions.Group>().Skip(1).Select(g => g.Value).ShouldBe(["WouldInvite", "NotInvited"]);
    }

    [Fact]
    public async Task In_shadow_mode_a_person_whose_invite_is_switched_off_in_the_settings_is_not_promised_an_invite()
    {
        await using var h = await WebHarness.StartAsync(inviteSwitches: new InviteSwitches(Work: false, Spouse: true));
        h.Reader.Rows.Add(WebHarness.Row("both", MessageOutcome.Shadow,
            items: new MessageLogItem("bill", "Water Co", null, null, ValidationStatus.Accepted, Invites: new ItemInvites([InviteRole.Work, InviteRole.Spouse], null, ReminderStatus.Shadow))));
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("<span class=\"inv SwitchedOff\">Switched off</span></td><td><span class=\"inv WouldInvite\">Would invite</span>");   // work off, spouse on
        h.Reader.LastQuery!.Switches.ShouldBe(new InviteSwitches(false, true));   // and the filter is told the same
    }

    [Fact]
    public async Task A_suggested_spouse_shows_as_suggested_with_the_reason_and_is_not_counted_as_invited()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Rows.Add(WebHarness.Row("self", MessageOutcome.Shadow,
            items: new MessageLogItem("appointment", "Self", null, null, ValidationStatus.Accepted,
                Invites: new ItemInvites([], null, ReminderStatus.Shadow, SuggestReason.SenderNotVerified))));
        var html = await (await h.GetAsync("/", await h.SignInAsync())).Content.ReadAsStringAsync();

        html.ShouldContain("<span class=\"inv Suggested\">Suggested: sender not verified</span>");
        html.ShouldContain("<span class=\"inv NotInvited\">No</span></td><td><span class=\"inv Suggested\">");   // work No, then spouse Suggested
        html.ShouldContain("\"Suggested\" (spouse only) means the email asked for her");
    }

    [Fact]
    public async Task The_invite_filter_reaches_the_reader_shows_in_the_form_and_survives_paging()
    {
        await using var h = await WebHarness.StartAsync();
        for (var i = 0; i < 25; i++) h.Reader.Rows.Add(WebHarness.Row($"m{i}", MessageOutcome.NoItems));
        var html = await (await h.GetAsync("/?invite=Spouse&page=2", await h.SignInAsync())).Content.ReadAsStringAsync();

        h.Reader.LastQuery!.Filter!.Invite.ShouldBe(InviteFilter.Spouse);
        html.ShouldContain("<option value=\"Spouse\" selected>Spouse</option>");
        html.ShouldContain("matching your filters");
        html.ShouldContain("invite=Spouse&amp;page=3");
        html.ShouldContain("invite=Spouse&amp;page=1");
    }

    [Theory]
    [InlineData("invite=1")]
    [InlineData("invite=work")]
    [InlineData("invite=Work,Spouse")]
    [InlineData("invite=Everyone")]
    [InlineData("invite=")]
    public async Task An_invite_filter_that_is_not_one_of_the_three_is_ignored(string query)
    {
        await using var h = await WebHarness.StartAsync();
        (await h.GetAsync("/?" + query, await h.SignInAsync())).StatusCode.ShouldBe(HttpStatusCode.OK);
        h.Reader.LastQuery!.Filter!.Invite.ShouldBeNull();
        h.Reader.LastQuery.Filter.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task While_the_database_is_not_ready_the_page_says_so_and_nothing_else()
    {
        await using var h = await WebHarness.StartAsync();
        h.Reader.Unavailable = true;
        var r = await h.GetAsync("/", await h.SignInAsync());
        r.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await r.Content.ReadAsStringAsync()).ShouldNotContain("Exception");
    }

    [Fact]
    public async Task Nothing_but_the_four_routes_exists_and_nothing_can_be_written_by_any_method()
    {
        await using var h = await WebHarness.StartAsync();
        var cookie = await h.SignInAsync();
        foreach (var path in new[] { "/api", "/admin", "/static/app.js", "/robots.txt", "/index.html", "/../etc/passwd", "/%2e%2e/secret" })
        {
            var req = new HttpRequestMessage(HttpMethod.Get, path);
            req.Headers.Add("Cookie", cookie);
            (await h.Client.SendAsync(req)).StatusCode.ShouldBe(HttpStatusCode.NotFound, path);
        }
        foreach (var method in new[] { HttpMethod.Put, HttpMethod.Delete, HttpMethod.Patch, HttpMethod.Post })
        {
            var req = new HttpRequestMessage(method, "/");
            req.Headers.Add("Cookie", cookie);
            ((int)(await h.Client.SendAsync(req)).StatusCode).ShouldBeOneOf(404, 405);
        }
    }

    [Fact]
    public void The_web_assembly_cannot_reach_the_database_or_mail_services_at_all()
    {
        var names = typeof(WebApp).Assembly.GetReferencedAssemblies().Select(a => a.Name).ToList();
        names.ShouldNotContain("MailReminder.Infrastructure");
        names.ShouldNotContain("Microsoft.Data.Sqlite");
        names.ShouldNotContain("Microsoft.Graph");
    }

    [Fact]
    public void The_web_assembly_defines_no_route_that_changes_anything_but_login_and_logout()
    {
        var source = File.ReadAllText(Path.Combine(FindRepoRoot(), "src", "MailReminder.Web", "WebApp.cs"));
        System.Text.RegularExpressions.Regex.Matches(source, @"app\.Map(Put|Delete|Patch|Methods)\b").Count.ShouldBe(0);
        System.Text.RegularExpressions.Regex.Matches(source, @"app\.MapPost\(""([^""]+)""").Select(m => m.Groups[1].Value).ShouldBe(["/login", "/logout"]);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MailReminder.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}

public class WebAuthTests
{
    [Fact]
    public void The_passphrase_check_is_exact_and_refuses_oversized_input()
    {
        var c = new PassphraseCheck("correct horse battery");
        c.Matches("correct horse battery").ShouldBeTrue();
        c.Matches("correct horse batter").ShouldBeFalse();
        c.Matches("Correct horse battery").ShouldBeFalse();
        c.Matches(null).ShouldBeFalse();
        c.Matches("").ShouldBeFalse();
        c.Matches(new string('a', PassphraseCheck.MaxInputLength + 1)).ShouldBeFalse();
    }

    [Fact]
    public void The_throttle_locks_after_the_limit_and_frees_itself()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var t = new LoginThrottle(3, TimeSpan.FromMinutes(5), clock);
        Miss(t).ShouldBeFalse();
        Miss(t).ShouldBeFalse();
        t.TryBegin(out _).ShouldBeTrue();   // still allowed: two misses of three
        t.Finish(false, out _).ShouldBeTrue();   // the third miss starts the lockout
        t.TryBegin(out var left).ShouldBeFalse();
        left.ShouldBe(TimeSpan.FromMinutes(5));
        clock.Now += TimeSpan.FromMinutes(5);
        t.TryBegin(out _).ShouldBeTrue();
        t.Finish(false, out var again).ShouldBeFalse();
        again.ShouldBe(1);   // a fresh count after a lockout
    }

    private static bool Miss(LoginThrottle t)
    {
        t.TryBegin(out _).ShouldBeTrue();
        return t.Finish(false, out _);
    }

    [Fact]
    public void A_right_passphrase_clears_the_misses()
    {
        var t = new LoginThrottle(3, TimeSpan.FromMinutes(5), new TestClock(DateTimeOffset.UnixEpoch));
        Miss(t); Miss(t);
        t.TryBegin(out _).ShouldBeTrue();
        t.Finish(true, out var n).ShouldBeFalse();
        n.ShouldBe(0);
        Miss(t); Miss(t);
        t.TryBegin(out _).ShouldBeTrue();   // two fresh misses are not yet a lockout
    }

    [Fact]
    public void A_burst_of_parallel_guesses_cannot_get_more_than_the_allowance()
    {
        var t = new LoginThrottle(5, TimeSpan.FromMinutes(5), new TestClock(DateTimeOffset.UnixEpoch));
        // 50 guesses all arrive before any of them has been checked.
        var admitted = Enumerable.Range(0, 50).Count(n => t.TryBegin(out var retry));
        admitted.ShouldBe(5);
        for (var i = 0; i < admitted; i++) t.Finish(false, out _);
        t.TryBegin(out _).ShouldBeFalse();   // and now it is locked
    }

    [Fact]
    public void A_finished_guess_gives_its_slot_back()
    {
        var t = new LoginThrottle(5, TimeSpan.FromMinutes(5), new TestClock(DateTimeOffset.UnixEpoch));
        for (var i = 0; i < 100; i++) { t.TryBegin(out _).ShouldBeTrue(); t.Finish(true, out _); }
    }

    [Fact]
    public void The_delay_after_a_wrong_answer_grows_but_is_capped()
    {
        LoginThrottle.DelayFor(1).ShouldBeLessThan(LoginThrottle.DelayFor(4));
        LoginThrottle.DelayFor(10_000).ShouldBe(TimeSpan.FromSeconds(3));
        LoginThrottle.DelayFor(0).ShouldBeGreaterThan(TimeSpan.Zero);
    }

    [Fact]
    public void Sessions_are_random_expire_and_are_capped()
    {
        var clock = new TestClock(DateTimeOffset.UnixEpoch);
        var s = new SessionStore(TimeSpan.FromHours(1), clock);
        var a = s.Create(); var b = s.Create();
        a.ShouldNotBe(b);
        a.Length.ShouldBeGreaterThanOrEqualTo(40);
        s.IsValid(a).ShouldBeTrue();
        s.IsValid(a + "x").ShouldBeFalse();
        s.IsValid(null).ShouldBeFalse();
        clock.Now += TimeSpan.FromHours(1);
        s.IsValid(a).ShouldBeFalse();

        var tokens = Enumerable.Range(0, SessionStore.MaxSessions + 5).Select(_ => { clock.Now += TimeSpan.FromSeconds(1); return s.Create(); }).ToList();
        tokens.Count(s.IsValid).ShouldBe(SessionStore.MaxSessions);
        s.IsValid(tokens[^1]).ShouldBeTrue();   // the oldest go first
        s.IsValid(tokens[0]).ShouldBeFalse();
    }
}

public class WebUiServiceTests
{
    private sealed class FakeSecrets(string? value) : ISecretProvider
    {
        public string? Get(string name) => value;
    }

    private sealed class NoAlerts : IAlertNotifier
    {
        public Task SendAsync(string title, string message, AlertPriority priority, CancellationToken ct) => Task.CompletedTask;
    }

    private static WebUiService Service(WebOptions o, string? secret) =>
        new(Microsoft.Extensions.Options.Options.Create(o), Microsoft.Extensions.Options.Options.Create(new WorkerOptions()), Microsoft.Extensions.Options.Options.Create(new RetentionOptions()), Microsoft.Extensions.Options.Options.Create(new InviteesOptions()), new FakeReader(), new FakeSecrets(secret),
            new NoAlerts(), new MailLinks(Microsoft.Extensions.Options.Options.Create(new AccountsOptions())), TimeProvider.System, NullLoggerFactory.Instance);

    [Fact]
    public async Task A_port_that_is_already_taken_leaves_the_page_off_and_does_not_stop_the_app()
    {
        using var taken = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        taken.Start();
        var port = ((System.Net.IPEndPoint)taken.LocalEndpoint).Port;

        var s = Service(new WebOptions { Enabled = true, ListenAddress = "127.0.0.1", Port = port }, "a long enough passphrase");
        await s.StartAsync(default);   // does not throw: mail processing must carry on
        await s.StopAsync(default);
    }

    [Fact]
    public async Task When_the_page_is_off_nothing_starts_and_no_secret_is_read()
    {
        var s = Service(new WebOptions { Enabled = false }, null);
        await s.StartAsync(default);
        await s.StopAsync(default);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("q7Xk2")]
    [InlineData("elevenchars")]
    public async Task When_the_page_is_on_a_missing_or_short_passphrase_stops_the_app_before_anything_listens(string? secret)
    {
        var s = Service(new WebOptions { Enabled = true }, secret);
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => s.StartAsync(default));
        ex.Message.ShouldContain("web-passphrase");
        if (!string.IsNullOrEmpty(secret)) ex.Message.ShouldNotContain(secret);   // the message never repeats the secret
    }
}

public class WebHardeningTests
{
    [Theory]
    [InlineData("/?from=0001-01-01&to=0001-01-01")]
    [InlineData("/?to=9999-12-31")]
    [InlineData("/?from=0001-01-01&to=9999-12-31")]
    [InlineData("/?from=9999-12-31&to=0001-01-01")]
    public async Task Extreme_dates_are_pulled_back_into_range_and_never_cause_an_error(string url)
    {
        await using var h = await WebHarness.StartAsync();
        var r = await h.GetAsync(url, await h.SignInAsync());
        r.StatusCode.ShouldBe(HttpStatusCode.OK, url);
        var q = h.Reader.LastQuery!;
        (q.ToExclusive - q.From).TotalDays.ShouldBeLessThanOrEqualTo(732);
        q.From.ShouldBeGreaterThan(new DateTimeOffset(2016, 1, 1, 0, 0, 0, TimeSpan.Zero));
        q.ToExclusive.ShouldBeLessThan(new DateTimeOffset(2027, 1, 5, 0, 0, 0, TimeSpan.Zero));
    }

    private sealed class BrokenReader : IMessageLogReader
    {
        public Task<MessageLogPage> ReadAsync(MessageLogQuery query, CancellationToken ct) =>
            throw new InvalidOperationException("secret detail: SELECT * FROM somewhere");
    }

    [Fact]
    public async Task An_unexpected_fault_shows_one_plain_line_and_keeps_its_headers_and_leaks_nothing()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 30, 2, 0, 0, TimeSpan.Zero));
        var accounts = Microsoft.Extensions.Options.Options.Create(new AccountsOptions());
        var o = new WebOptions { Enabled = true };
        var services = new WebAppServices(o, new PassphraseCheck(WebHarness.Passphrase), new LoginThrottle(5, TimeSpan.FromMinutes(5), clock),
            new SessionStore(TimeSpan.FromHours(1), clock), new BrokenReader(), new MailLinks(accounts), TimeZoneInfo.Utc, clock, NullLogger.Instance, delayClock: clock);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        await using var app = builder.Build();
        WebApp.Map(app, services);
        await app.StartAsync();
        var client = app.GetTestClient();

        var login = await client.PostAsync("/login", new FormUrlEncodedContent([new("passphrase", WebHarness.Passphrase)]));
        var req = new HttpRequestMessage(HttpMethod.Get, "/");
        req.Headers.Add("Cookie", WebHarness.CookieFrom(login));
        var r = await client.SendAsync(req);

        r.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var body = await r.Content.ReadAsStringAsync();
        body.ShouldNotContain("secret detail");
        body.ShouldNotContain("InvalidOperation");
        body.ShouldNotContain("   at ");
        r.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        r.Headers.Contains("Content-Security-Policy").ShouldBeTrue();
        r.Headers.GetValues("Cache-Control").Single().ShouldContain("no-store");   // the framework's own error handler sets it too
    }
}

public class DeploymentTests
{
    [Fact]
    public void The_container_runs_on_the_aspnet_image_because_the_worker_links_against_it_even_with_the_page_off()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MailReminder.slnx"))) dir = dir.Parent;
        var dockerfile = File.ReadAllLines(Path.Combine(dir!.FullName, "deploy", "Dockerfile"));
        var from = dockerfile.Where(l => l.StartsWith("FROM ")).ToList();
        from.Last().ShouldContain("dotnet/aspnet:10.0");
        File.ReadAllText(Path.Combine(dir.FullName, "deploy", "compose.yaml")).ShouldContain("\"8088:8088\"");
    }
}
