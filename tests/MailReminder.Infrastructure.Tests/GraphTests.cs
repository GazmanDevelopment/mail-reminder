using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using MailReminder.Infrastructure.Graph;
using MailReminder.Infrastructure.Persistence;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace MailReminder.Infrastructure.Tests;

public class GraphClientTests
{
    private static readonly Uri Base = new("https://graph.microsoft.com/v1.0/");

    private static (GraphClient Client, FakeTokens Tokens, List<TimeSpan> Waits) Make(HttpMessageHandler handler, FakeTokens? tokens = null)
    {
        tokens ??= new FakeTokens();
        var waits = new List<TimeSpan>();
        var client = new GraphClient(new HttpClient(handler) { BaseAddress = Base }, tokens, NullLogger<GraphClient>.Instance,
            (t, _) => { waits.Add(t); return Task.CompletedTask; });
        return (client, tokens, waits);
    }

    private static HttpResponseMessage Status(HttpStatusCode code, Action<HttpResponseMessage>? configure = null)
    {
        var r = new HttpResponseMessage(code) { Content = new StringContent("{\"error\":{\"message\":\"private detail\"}}") };
        configure?.Invoke(r);
        return r;
    }

    private static HttpResponseMessage Ok(string json = "{\"value\":[]}") => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Sends_the_bearer_token_the_prefer_header_and_resolves_relative_paths()
    {
        var h = new RouterHandler().Route("me/messages", _ => Ok());
        var (client, tokens, _) = Make(h);
        using var doc = await client.GetAsync("me/messages?$top=1", default, "IdType=\"ImmutableId\"");
        h.Requests.Single().ToString().ShouldBe("https://graph.microsoft.com/v1.0/me/messages?$top=1");
        h.Messages.Single().Headers.Authorization!.ToString().ShouldBe("Bearer token-1");
        h.Messages.Single().Headers.GetValues("Prefer").Single().ShouldBe("IdType=\"ImmutableId\"");
        tokens.Calls.ShouldBe([false]);
    }

    [Fact]
    public async Task A_401_refreshes_the_token_once_and_retries()
    {
        var calls = 0;
        var h = new RouterHandler().Route("me", r => ++calls == 1 ? Status(HttpStatusCode.Unauthorized) : Ok());
        var (client, tokens, _) = Make(h);
        using var _ = await client.GetAsync("me/messages", default);
        tokens.Calls.ShouldBe([false, true]);
        h.Messages[1].Headers.Authorization!.ToString().ShouldBe("Bearer token-2");
    }

    [Fact]
    public async Task A_401_after_a_refresh_is_reported_as_refused()
    {
        var h = new RouterHandler().Route("me", _ => Status(HttpStatusCode.Unauthorized));
        var (client, _, _) = Make(h);
        var ex = await Should.ThrowAsync<SourceUnauthorizedException>(() => client.GetAsync("me/messages", default));
        ex.AccountId.ShouldBe("acct");
        h.Requests.Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_429_waits_for_retry_after_then_succeeds()
    {
        var calls = 0;
        var h = new RouterHandler().Route("me", _ => ++calls == 1
            ? Status(HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(7)))
            : Ok());
        var (client, _, waits) = Make(h);
        using var _ = await client.GetAsync("me/messages", default);
        waits.ShouldBe([TimeSpan.FromSeconds(7)]);
    }

    [Fact]
    public async Task A_503_without_retry_after_backs_off_exponentially_and_gives_up_after_five_tries()
    {
        var h = new RouterHandler().Route("me", _ => Status(HttpStatusCode.ServiceUnavailable));
        var (client, _, waits) = Make(h);
        var ex = await Should.ThrowAsync<GraphException>(() => client.GetAsync("me/messages", default));
        ex.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        h.Requests.Count.ShouldBe(GraphClient.MaxAttempts);
        waits.ShouldBe([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(40)]);
    }

    [Fact]
    public async Task A_huge_retry_after_is_capped()
    {
        var calls = 0;
        var h = new RouterHandler().Route("me", _ => ++calls == 1
            ? Status(HttpStatusCode.TooManyRequests, r => r.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromHours(3)))
            : Ok());
        var (client, _, waits) = Make(h);
        using var _ = await client.GetAsync("me/messages", default);
        waits.Single().ShouldBe(GraphClient.MaxWait);
    }

    [Fact]
    public async Task Other_errors_are_not_retried_and_do_not_leak_the_response_body()
    {
        var h = new RouterHandler().Route("me", _ => Status(HttpStatusCode.Forbidden));
        var (client, _, waits) = Make(h);
        var ex = await Should.ThrowAsync<GraphException>(() => client.GetAsync("me/messages", default));
        (ex.StatusCode, h.Requests.Count, waits.Count).ShouldBe((HttpStatusCode.Forbidden, 1, 0));
        ex.Message.ShouldBe("Graph returned HTTP 403.");
    }

    [Theory]
    [InlineData("https://evil.example/v1.0/me/messages")]
    [InlineData("https://graph.microsoft.com.evil.example/v1.0/me")]
    [InlineData("http://graph.microsoft.com/v1.0/me")]
    [InlineData("https://graph.microsoft.com:8443/v1.0/me")]
    public async Task Never_sends_the_token_to_another_host_scheme_or_port(string url)
    {
        var h = new RouterHandler().Route("", _ => Ok());
        var (client, tokens, _) = Make(h);
        await Should.ThrowAsync<InvalidOperationException>(() => client.GetAsync(url, default));
        (h.Requests.Count, tokens.Calls.Count).ShouldBe((0, 0));   // no request, and the token was never even fetched
    }

    [Fact]
    public async Task Follows_an_absolute_link_on_the_same_host()
    {
        var h = new RouterHandler().Route("page2", _ => Ok());
        var (client, _, _) = Make(h);
        using var _ = await client.GetAsync("https://graph.microsoft.com/v1.0/me/messages?$skiptoken=page2", default);
        h.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_missing_sign_in_surfaces_as_reauthentication_required()
    {
        var (client, _, _) = Make(new RouterHandler(), new FakeTokens { Fail = new ReauthenticationRequiredException("acct", "no sign-in") });
        await Should.ThrowAsync<ReauthenticationRequiredException>(() => client.GetAsync("me", default));
    }
}

public class GraphMailSourceTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));
    private readonly SqliteStateStore _store;
    private readonly RouterHandler _http = new();

    public GraphMailSourceTests()
    {
        _store = new SqliteStateStore(_dir.File("s.db"), _clock);
        _store.MigrateAsync(default).GetAwaiter().GetResult();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    private GraphMailSource Source(params string[] folders)
    {
        var client = new GraphClient(new HttpClient(_http) { BaseAddress = new Uri("https://graph.microsoft.com/v1.0/") },
            new FakeTokens(), NullLogger<GraphClient>.Instance, (_, _) => Task.CompletedTask);
        return new GraphMailSource("acct", folders.Length == 0 ? ["Inbox"] : folders, 14, client, _store, _clock, NullLogger<GraphMailSource>.Instance);
    }

    private static async Task<List<MailItem>> Drain(GraphMailSource s)
    {
        var items = new List<MailItem>();
        await foreach (var m in s.GetNewMessagesAsync(default)) items.Add(m);
        return items;
    }

    private static string Msg(string id, string subject = "Your bill", string html = "<p>Pay by 15/01/2027</p>", string from = "billing@energy.example",
        bool attachments = false, string? type = null, string contentType = "html", bool draft = false, string received = "2026-12-09T02:00:00Z")
    {
        var o = new Dictionary<string, object?>
        {
            ["id"] = id, ["receivedDateTime"] = received, ["subject"] = subject, ["hasAttachments"] = attachments, ["isDraft"] = draft,
            ["from"] = new { emailAddress = new { address = from, name = "Energy Co" } },
            ["body"] = new { contentType, content = html },
        };
        if (type is not null) o["@odata.type"] = type;
        return JsonSerializer.Serialize(o);
    }

    private static string Page(string[] messages, string? next = null, string? delta = null)
    {
        var parts = new List<string> { "\"value\":[" + string.Join(",", messages) + "]" };
        if (next is not null) parts.Add($"\"@odata.nextLink\":\"{next}\"");
        if (delta is not null) parts.Add($"\"@odata.deltaLink\":\"{delta}\"");
        return "{" + string.Join(",", parts) + "}";
    }

    private const string DeltaBase = "https://graph.microsoft.com/v1.0/me/mailFolders/Inbox/messages/delta";

    private static string Pdf(string text)
    {
        var b = new PdfDocumentBuilder();
        b.AddPage(595, 842).AddText(text, 12, new PdfPoint(40, 780), b.AddStandard14Font(Standard14Font.Helvetica));
        return Convert.ToBase64String(b.Build());
    }

    private void NoHeaders() => _http.Json("internetMessageHeaders", "{}");

    // ---------------- first run, paging, mapping ----------------

    [Fact]
    public async Task The_first_run_backfills_only_the_configured_days_and_asks_for_immutable_ids()
    {
        _http.Json("messages/delta", Page([], delta: DeltaBase + "?$deltatoken=t1"));
        await Drain(Source());
        var url = Uri.UnescapeDataString(_http.Requests.Single().ToString());
        url.ShouldStartWith("https://graph.microsoft.com/v1.0/me/mailFolders/Inbox/messages/delta?$select=id,receivedDateTime,from,subject,body,hasAttachments,isDraft");
        url.ShouldContain("$filter=receivedDateTime ge 2026-11-26T01:00:00Z");   // 10 Dec minus 14 days
        _http.Messages.Single().Headers.GetValues("Prefer").Single().ShouldContain("IdType=\"ImmutableId\"");
    }

    [Fact]
    public async Task Follows_next_links_and_maps_every_field()
    {
        _http.Json("messages/delta?$select", Page([Msg("a")], next: DeltaBase + "?$skiptoken=p2"))
             .Json("skiptoken=p2", Page([Msg("b", subject: "Second", html: "<table><tr><td>When</td><td>Friday</td></tr></table>")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();

        var items = await Drain(Source());
        items.Select(i => i.MessageId).ShouldBe(["a", "b"]);
        var b = items[1];
        (b.AccountId, b.SourceKind, b.FromAddress, b.FromName, b.Subject).ShouldBe(("acct", "graph", "billing@energy.example", "Energy Co", "Second"));
        b.BodyText.ShouldContain("When | Friday");
        b.ReceivedAt.ShouldBe(new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero));
        b.HasCalendarPart.ShouldBeFalse();
        b.Attachments.ShouldBeEmpty();
    }

    [Fact]
    public async Task Plain_text_bodies_pass_through_untouched()
    {
        _http.Json("messages/delta", Page([Msg("a", html: "Pay <by> 15/01/2027", contentType: "text")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        (await Drain(Source())).Single().BodyText.ShouldBe("Pay <by> 15/01/2027");
    }

    [Fact]
    public async Task Removed_items_and_drafts_are_skipped()
    {
        _http.Json("messages/delta", Page(["{\"id\":\"gone\",\"@removed\":{\"reason\":\"deleted\"}}", Msg("draft", draft: true), Msg("keep")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        (await Drain(Source())).Select(m => m.MessageId).ShouldBe(["keep"]);
    }

    [Fact]
    public async Task Already_final_messages_are_skipped_before_any_extra_requests_are_made()
    {
        await _store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("acct", "done", MessageOutcome.Shadow, 0, null), DateTimeOffset.UtcNow, []), default);
        _http.Json("messages/delta", Page([Msg("done", attachments: true), Msg("new")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        (await Drain(Source())).Select(m => m.MessageId).ShouldBe(["new"]);
        _http.Count("done").ShouldBe(0);   // no header or attachment calls for the skipped message
    }

    [Fact]
    public async Task A_message_still_waiting_on_a_retry_is_returned_again()
    {
        await _store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("acct", "retry", MessageOutcome.Error, 1, "X"), DateTimeOffset.UtcNow, []), default);
        _http.Json("messages/delta", Page([Msg("retry")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        (await Drain(Source())).Select(m => m.MessageId).ShouldBe(["retry"]);
    }

    // ---------------- checkpoints ----------------

    [Fact]
    public async Task The_delta_link_is_only_stored_when_the_caller_commits()
    {
        _http.Json("messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        var s = Source();
        await Drain(s);
        (await _store.GetCheckpointAsync("acct", default)).ShouldBeNull();

        await s.CommitCheckpointAsync(default);
        var cp = (await _store.GetCheckpointAsync("acct", default))!;
        cp.Kind.ShouldBe("graph_delta");
        JsonSerializer.Deserialize<Dictionary<string, string>>(cp.Value)!["Inbox"].ShouldEndWith("deltatoken=t1");

        await s.CommitCheckpointAsync(default);   // nothing pending: harmless
    }

    [Fact]
    public async Task The_next_run_resumes_from_the_stored_delta_link()
    {
        await _store.SetCheckpointAsync("acct", new Checkpoint("graph_delta", JsonSerializer.Serialize(new Dictionary<string, string> { ["Inbox"] = DeltaBase + "?$deltatoken=stored" })), default);
        _http.Json("deltatoken=stored", Page([Msg("new")], delta: DeltaBase + "?$deltatoken=t2"));
        NoHeaders();
        (await Drain(Source())).Select(m => m.MessageId).ShouldBe(["new"]);
        Uri.UnescapeDataString(_http.Requests[0].Query).ShouldContain("deltatoken=stored");
        _http.Count("$filter").ShouldBe(0);   // no backfill filter when resuming
    }

    [Fact]
    public async Task An_expired_delta_link_falls__back_to_a_fresh_backfill()
    {
        await _store.SetCheckpointAsync("acct", new Checkpoint("graph_delta", JsonSerializer.Serialize(new Dictionary<string, string> { ["Inbox"] = DeltaBase + "?$deltatoken=old" })), default);
        _http.Route("deltatoken=old", _ => new HttpResponseMessage(HttpStatusCode.Gone) { Content = new StringContent("{}") })
             .Json("$filter=receivedDateTime", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=fresh"));
        NoHeaders();
        (await Drain(Source())).Select(m => m.MessageId).ShouldBe(["a"]);
    }

    [Fact]
    public async Task Stopping_early_stores_no_delta_link()
    {
        _http.Json("messages/delta?$select", Page([Msg("a"), Msg("b")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        var s = Source();
        await foreach (var _ in s.GetNewMessagesAsync(default)) break;   // the cycle hit its limit
        await s.CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("acct", default)).ShouldBeNull();
    }

    [Fact]
    public async Task Each_folder_keeps_its_own_delta_link()
    {
        _http.Json("mailFolders/inbox/childFolders", Children(("BILLS-ID", "Bills")))
             .Json("mailFolders/Inbox/messages/delta", Page([], delta: "https://graph.microsoft.com/v1.0/me/mailFolders/Inbox/messages/delta?$deltatoken=i"))
             .Json("mailFolders/BILLS-ID/messages/delta", Page([], delta: "https://graph.microsoft.com/v1.0/me/mailFolders/BILLS-ID/messages/delta?$deltatoken=b"));
        var s = Source("Inbox", "Inbox\\Bills");
        await Drain(s);
        await s.CommitCheckpointAsync(default);
        var links = JsonSerializer.Deserialize<Dictionary<string, string>>((await _store.GetCheckpointAsync("acct", default))!.Value)!;
        links.Keys.OrderBy(k => k).ShouldBe(["Inbox", "Inbox\\Bills"]);
        links["Inbox\\Bills"].ShouldEndWith("deltatoken=b");
    }

    // ---------------- folder paths ----------------

    private static string Children(params (string Id, string Name)[] folders) =>
        JsonSerializer.Serialize(new { value = folders.Select(f => new { id = f.Id, displayName = f.Name }).ToArray() });

    private const string EmptyDelta = "{\"value\":[],\"@odata.deltaLink\":\"https://graph.microsoft.com/v1.0/x?$deltatoken=t\"}";

    [Theory]
    [InlineData("Inbox")]
    [InlineData("inbox")]
    [InlineData("Archive")]
    [InlineData("junkemail")]
    public async Task Well_known_names_are_used_as_they_are_with_no_lookup(string name)
    {
        _http.Json("messages/delta", EmptyDelta);
        await Drain(Source(name));
        _http.Requests.Count.ShouldBe(1);
        _http.Requests[0].AbsolutePath.ShouldContain($"/me/mailFolders/{name}/messages/delta");
    }

    [Fact]
    public async Task A_folder_id_is_used_as_it_is_with_no_lookup()
    {
        var id = "AAMkADhlYjM3MjFlLTFiNzAtNGE2Yy1iYTJlLTc5Zjg0ZjQ1ZTUxMAAuAAAAAABVm-MyAbc=";
        _http.Json("messages/delta", EmptyDelta);
        await Drain(Source(id));
        _http.Requests.Count.ShouldBe(1);
        Uri.UnescapeDataString(_http.Requests[0].AbsolutePath).ShouldContain(id);   // the "=" is URL-escaped on the wire
    }

    [Theory]
    [InlineData("Inbox\\Receipts 2026")]
    [InlineData("Inbox/Receipts 2026")]
    [InlineData(" Inbox \\ Receipts 2026 ")]
    public async Task A_path_under_a_well_known_folder_is_resolved_to_the_subfolder_id(string path)
    {
        _http.Json("mailFolders/inbox/childFolders", Children(("OTHER", "Receipts"), ("SUB-ID-1", "Receipts 2026")))
             .Json("mailFolders/SUB-ID-1/messages/delta", Page([Msg("a")], delta: "https://graph.microsoft.com/v1.0/me/mailFolders/SUB-ID-1/messages/delta?$deltatoken=s"));
        NoHeaders();
        (await Drain(Source(path))).Select(m => m.MessageId).ShouldBe(["a"]);

        var lookup = Uri.UnescapeDataString(_http.Requests[0].ToString());
        lookup.ShouldContain("me/mailFolders/inbox/childFolders?$filter=displayName eq 'Receipts 2026'");
    }

    [Fact]
    public async Task A_deeper_path_and_a_top_level_display_name_are_walked_one_level_at_a_time()
    {
        _http.Json("me/mailFolders?$filter", Children(("TOP", "Finance")))
             .Json("mailFolders/TOP/childFolders", Children(("LEAF", "Bills")))
             .Json("mailFolders/LEAF/messages/delta", EmptyDelta);
        await Drain(Source("Finance\\Bills"));
        _http.Requests.Count.ShouldBe(3);
        _http.Requests[2].AbsolutePath.ShouldContain("/me/mailFolders/LEAF/messages/delta");
    }

    [Fact]
    public async Task Folder_names_are_matched_ignoring_case_and_quotes_are_escaped_in_the_filter()
    {
        _http.Json("mailFolders/inbox/childFolders", Children(("X1", "O'Brien Bills")))
             .Json("mailFolders/X1/messages/delta", EmptyDelta);
        await Drain(Source("inbox\\o'brien bills"));
        Uri.UnescapeDataString(_http.Requests[0].ToString()).ShouldContain("displayName eq 'o''brien bills'");
        _http.Requests[1].AbsolutePath.ShouldContain("/mailFolders/X1/");
    }

    [Fact]
    public async Task The_lookup_is_done_once_per_run_and_cached_across_runs_of_the_same_source()
    {
        _http.Json("mailFolders/inbox/childFolders", Children(("SUB", "Receipts 2026")))
             .Json("mailFolders/SUB/messages/delta", EmptyDelta);
        var s = Source("Inbox\\Receipts 2026");
        await Drain(s);
        await Drain(s);
        _http.Count("childFolders").ShouldBe(1);
    }

    [Fact]
    public async Task A_folder_that_does_not_exist_is_skipped_and_the_other_folders_still_run_and_commit()
    {
        _http.Json("mailFolders/inbox/childFolders", Children(("OTHER", "Receipts")))
             .Json("mailFolders/Inbox/messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=i"));
        NoHeaders();
        var s = Source("Inbox", "Inbox\\Missing Folder");
        (await Drain(s)).Select(m => m.MessageId).ShouldBe(["a"]);
        await s.CommitCheckpointAsync(default);

        var links = JsonSerializer.Deserialize<Dictionary<string, string>>((await _store.GetCheckpointAsync("acct", default))!.Value)!;
        links.Keys.ShouldBe(["Inbox"]);   // only the folder that was read gets a delta link
    }

    [Fact]
    public async Task A_subfolder_and_the_inbox_keep_separate_delta_links_and_backfills()
    {
        await _store.SetCheckpointAsync("acct", new Checkpoint("graph_delta", JsonSerializer.Serialize(new Dictionary<string, string> { ["Inbox"] = DeltaBase + "?$deltatoken=inbox-old" })), default);
        _http.Json("deltatoken=inbox-old", Page([], delta: DeltaBase + "?$deltatoken=inbox-new"))
             .Json("mailFolders/inbox/childFolders", Children(("SUB", "Receipts 2026")))
             .Json("mailFolders/SUB/messages/delta", Page([Msg("s1")], delta: "https://graph.microsoft.com/v1.0/me/mailFolders/SUB/messages/delta?$deltatoken=sub1"));
        NoHeaders();

        var s = Source("Inbox", "Inbox\\Receipts 2026");
        (await Drain(s)).Select(m => m.MessageId).ShouldBe(["s1"]);
        _http.Count("deltatoken=inbox-old").ShouldBe(1);                       // the inbox resumed from its own link
        _http.Count("$filter=receivedDateTime").ShouldBe(1);                   // only the new subfolder was backfilled
        await s.CommitCheckpointAsync(default);

        var links = JsonSerializer.Deserialize<Dictionary<string, string>>((await _store.GetCheckpointAsync("acct", default))!.Value)!;
        links["Inbox"].ShouldEndWith("inbox-new");
        links["Inbox\\Receipts 2026"].ShouldEndWith("sub1");
    }

    [Fact]
    public async Task A_delta_link_pointing_at_another_host_is_refused()
    {
        _http.Json("messages/delta?$select", Page([], next: "https://evil.example/steal"));
        await Should.ThrowAsync<InvalidOperationException>(() => Drain(Source()));
        _http.Requests.Count.ShouldBe(1);
    }

    // ---------------- attachments, invites, authentication ----------------

    [Fact]
    public async Task Pdf_attachments_contribute_text_and_ics_marks_a_native_invite()
    {
        _http.Json("messages/delta", Page([Msg("a", attachments: true)], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("messages/a/attachments?$select", JsonSerializer.Serialize(new { value = new object[]
             {
                 new { id = "p", name = "bill.pdf", contentType = "application/pdf", size = 2000 },
                 new { id = "i", name = "invite.ics", contentType = "application/octet-stream", size = 300 },
                 new { id = "j", name = "photo.jpg", contentType = "image/jpeg", size = 900 },
             } }))
             .Json("attachments/p", $"{{\"id\":\"p\",\"contentBytes\":\"{Pdf("Amount due 99.00")}\"}}");
        NoHeaders();

        var m = (await Drain(Source())).Single();
        m.HasCalendarPart.ShouldBeTrue();
        m.Attachments.Single().Name.ShouldBe("bill.pdf");
        m.Attachments.Single().Text.ShouldContain("Amount due 99.00");
        _http.Count("attachments/j").ShouldBe(0);   // images are never downloaded
        _http.Count("attachments/i").ShouldBe(0);
    }

    [Fact]
    public async Task An_oversized_pdf_is_not_downloaded()
    {
        _http.Json("messages/delta", Page([Msg("a", attachments: true)], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("messages/a/attachments?$select", $"{{\"value\":[{{\"id\":\"big\",\"name\":\"scan.pdf\",\"contentType\":\"application/pdf\",\"size\":{GraphMailSource.MaxAttachmentBytes + 1}}}]}}");
        NoHeaders();
        (await Drain(Source())).Single().Attachments.ShouldBeEmpty();
        _http.Count("attachments/big").ShouldBe(0);
    }

    [Fact]
    public async Task A_failing_attachment_list_drops_the_attachments_but_keeps_the_message()
    {
        _http.Json("messages/delta", Page([Msg("a", attachments: true), Msg("b")], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("messages/a/attachments", "{}", HttpStatusCode.InternalServerError);
        NoHeaders();
        var items = await Drain(Source());
        items.Select(i => i.MessageId).ShouldBe(["a", "b"]);   // the bad one did not stall the rest
        items[0].Attachments.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failing_single_attachment_download_skips_only_that_attachment()
    {
        _http.Json("messages/delta", Page([Msg("a", attachments: true)], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("messages/a/attachments?$select", JsonSerializer.Serialize(new { value = new object[]
             {
                 new { id = "p1", name = "bad.pdf", contentType = "application/pdf", size = 100 },
                 new { id = "p2", name = "good.pdf", contentType = "application/pdf", size = 100 },
             } }))
             .Json("attachments/p1", "{}", HttpStatusCode.Forbidden)
             .Json("attachments/p2", $"{{\"id\":\"p2\",\"contentBytes\":\"{Pdf("Amount due 5.00")}\"}}");
        NoHeaders();
        var m = (await Drain(Source())).Single();
        m.Attachments.Select(a => a.Name).ShouldBe(["good.pdf"]);
    }

    [Fact]
    public async Task An_event_message_is_a_native_invite()
    {
        _http.Json("messages/delta", Page([Msg("a", type: "#microsoft.graph.eventMessageRequest")], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        (await Drain(Source())).Single().HasCalendarPart.ShouldBeTrue();
    }

    [Theory]
    [InlineData("spf=pass; dkim=pass; dmarc=pass action=none header.from=energy.example", true)]
    [InlineData("spf=fail; dmarc=fail action=quarantine header.from=energy.example", false)]
    [InlineData("spf=pass; dkim=pass", null)]
    public async Task The_authentication_results_header_sets_the_sender_verdict(string header, bool? expected)
    {
        _http.Json("messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("internetMessageHeaders", JsonSerializer.Serialize(new { internetMessageHeaders = new[]
                 { new { name = "Received", value = "from x" }, new { name = "Authentication-Results", value = header } } }));
        (await Drain(Source())).Single().SenderAuthenticated.ShouldBe(expected);
    }

    [Fact]
    public async Task A_pass_planted_by_the_sender_below_the_real_header_does_not_count()
    {
        // internetMessageHeaders are in message order, newest first. The real header has no DMARC result; the planted one claims a pass.
        _http.Json("messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("internetMessageHeaders", JsonSerializer.Serialize(new { internetMessageHeaders = new[]
                 {
                     new { name = "Authentication-Results", value = "spf=pass; dkim=pass" },
                     new { name = "Received", value = "from x" },
                     new { name = "Authentication-Results", value = "dmarc=pass header.from=energy.example" },
                 } }));
        (await Drain(Source())).Single().SenderAuthenticated.ShouldBeNull();
    }

    private GraphMailSource PinnedSource(string authservId)
    {
        var client = new GraphClient(new HttpClient(_http) { BaseAddress = new Uri("https://graph.microsoft.com/v1.0/") },
            new FakeTokens(), NullLogger<GraphClient>.Instance, (_, _) => Task.CompletedTask);
        return new GraphMailSource("acct", ["Inbox"], 14, client, _store, _clock, NullLogger<GraphMailSource>.Instance, authservId);
    }

    private void Headers(params string[] topFirst) =>
        _http.Json("messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("internetMessageHeaders", JsonSerializer.Serialize(new { internetMessageHeaders = topFirst.Select(v => new { name = "Authentication-Results", value = v }).ToArray() }));

    [Fact]
    public async Task A_pinned_server_id_lets_the_matching_topmost_header_count()
    {
        Headers("hotmail.com; dkim=pass; dmarc=pass header.from=energy.example");
        (await Drain(PinnedSource("hotmail.com"))).Single().SenderAuthenticated.ShouldBe(true);
    }

    [Theory]
    [InlineData("dmarc=pass header.from=energy.example")]                    // no server named at all
    [InlineData("evil.example; dmarc=pass header.from=energy.example")]      // some other server
    public async Task A_pinned_server_id_rejects_a_header_that_does_not_name_it(string header)
    {
        Headers(header);
        (await Drain(PinnedSource("hotmail.com"))).Single().SenderAuthenticated.ShouldBeNull();
    }

    [Fact]
    public async Task Without_a_pinned_id_the_topmost_header_counts_as_before()
    {
        Headers("spf=pass; dkim=pass; dmarc=pass action=none header.from=energy.example");
        (await Drain(Source())).Single().SenderAuthenticated.ShouldBe(true);
    }

    [Fact]
    public async Task A_planted_pass_does_not_hide_the_real_fail()
    {
        _http.Json("messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("internetMessageHeaders", JsonSerializer.Serialize(new { internetMessageHeaders = new[]
                 {
                     new { name = "Authentication-Results", value = "spf=fail; dmarc=fail action=quarantine" },
                     new { name = "Authentication-Results", value = "dmarc=pass" },
                 } }));
        (await Drain(Source())).Single().SenderAuthenticated.ShouldBe(false);
    }

    [Fact]
    public async Task When_the_headers_cannot_be_read_the_verdict_is_unknown_and_never_authenticated()
    {
        _http.Json("messages/delta", Page([Msg("a")], delta: DeltaBase + "?$deltatoken=t1"))
             .Json("internetMessageHeaders", "{}", HttpStatusCode.Forbidden);
        (await Drain(Source())).Single().SenderAuthenticated.ShouldBeNull();
    }

    // ---------------- single message (for replay) ----------------

    [Fact]
    public async Task A_single_message_can_be_fetched_by_id_and_mapped_like_any_other()
    {
        NoHeaders();
        _http.Json("me/messages/abc", Msg("abc", subject: "Booking", html: "<p>Friday 15 January</p>"));
        var m = await Source().GetMessageAsync("abc", default);

        m.ShouldNotBeNull();
        (m.MessageId, m.Subject, m.AccountId, m.SourceKind).ShouldBe(("abc", "Booking", "acct", "graph"));
        m.BodyText.ShouldContain("Friday 15 January");
        _http.Messages.First().Headers.GetValues("Prefer").Single().ShouldContain("IdType=\"ImmutableId\"");
    }

    [Fact]
    public async Task A_message_id_is_escaped_in_the_url()
    {
        NoHeaders();
        _http.Json("me/messages/", Msg("a/b=c"));
        await Source().GetMessageAsync("a/b=c", default);
        _http.Requests[0].AbsolutePath.ShouldContain("me/messages/a%2Fb%3Dc");
    }

    [Fact]
    public async Task A_message_that_no_longer_exists_comes_back_as_null_not_an_error()
    {
        _http.Json("me/messages/gone", "{}", HttpStatusCode.NotFound);
        (await Source().GetMessageAsync("gone", default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_message_without_a_sender_still_maps()
    {
        _http.Json("messages/delta", Page(["{\"id\":\"a\",\"receivedDateTime\":\"2026-12-09T02:00:00Z\",\"subject\":\"S\"}"], delta: DeltaBase + "?$deltatoken=t1"));
        NoHeaders();
        var m = (await Drain(Source())).Single();
        (m.FromAddress, m.FromName, m.BodyText).ShouldBe(("", null, ""));
    }
}
