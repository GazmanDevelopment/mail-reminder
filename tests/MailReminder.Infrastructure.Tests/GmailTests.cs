using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using MimeKit;
using MailReminder.Infrastructure.Gmail;
using MailReminder.Infrastructure.Graph;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Infrastructure.Tests;

public class GmailApiSourceTests : IDisposable
{
    private const string Address = "me@example.com";
    private static readonly long InternalDateMs = new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));
    private readonly SqliteStateStore _store;
    private readonly RouterHandler _http = new();

    public GmailApiSourceTests()
    {
        _store = new SqliteStateStore(_dir.File("s.db"), _clock);
        _store.MigrateAsync(default).GetAwaiter().GetResult();
    }

    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    private GmailApiSource Source(params string[] labels)
    {
        var client = new GraphClient(new HttpClient(_http) { BaseAddress = new Uri("https://gmail.googleapis.com/gmail/v1/") },
            new FakeTokens("gmail-1"), NullLogger<GraphClient>.Instance, (_, _) => Task.CompletedTask, "Gmail");
        return new GmailApiSource("gmail-1", Address, labels, 14, client, _store, _clock, NullLogger<GmailApiSource>.Instance);
    }

    private static async Task<List<MailItem>> Drain(GmailApiSource s)
    {
        var items = new List<MailItem>();
        await foreach (var m in s.GetNewMessagesAsync(default)) items.Add(m);
        return items;
    }

    // ---------------- canned replies ----------------

    private static string B64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static string RawMail(string subject = "Your bill", string body = "Pay by 15/01/2027.", string from = "billing@energy.example",
        params string[] authResultsTopFirst)
    {
        var m = new MimeMessage();
        m.From.Add(new MailboxAddress("Energy Co", from));
        m.To.Add(new MailboxAddress("Alex", Address));
        m.Subject = subject;
        m.Date = new DateTimeOffset(2026, 12, 9, 13, 0, 0, TimeSpan.FromHours(11));
        m.Body = new TextPart("plain") { Text = body };
        for (var i = authResultsTopFirst.Length - 1; i >= 0; i--) m.Headers.Insert(0, "Authentication-Results", authResultsTopFirst[i]);   // index 0 ends up on top
        using var ms = new MemoryStream();
        m.WriteTo(ms);
        return B64Url(ms.ToArray());
    }

    private static string Msg(string id, string[]? labels = null, string? raw = null, long? size = null) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["id"] = id, ["labelIds"] = labels ?? ["INBOX"], ["internalDate"] = InternalDateMs.ToString(), ["raw"] = raw ?? RawMail(),
            ["sizeEstimate"] = size ?? 2000,
        });

    private static string Profile(string email = Address, string historyId = "1000") => $"{{\"emailAddress\":\"{email}\",\"historyId\":\"{historyId}\",\"messagesTotal\":5}}";

    private static string List(string[] ids, string? next = null) =>
        "{" + (ids.Length > 0 ? "\"messages\":[" + string.Join(",", ids.Select(i => $"{{\"id\":\"{i}\",\"threadId\":\"t\"}}")) + "]," : "")
        + (next is null ? "" : $"\"nextPageToken\":\"{next}\",") + "\"resultSizeEstimate\":" + ids.Length + "}";

    private static string History(string historyId, string[][] entries, string? next = null, string[]? labels = null) =>
        "{\"history\":[" + string.Join(",", entries.Select((ids, n) =>
            $"{{\"id\":\"{n + 1}\",\"messagesAdded\":[" + string.Join(",", ids.Select(i => $"{{\"message\":{{\"id\":\"{i}\",\"labelIds\":[{string.Join(",", (labels ?? ["INBOX"]).Select(l => $"\"{l}\""))}]}}}}")) + "]}"))
        + "]," + (next is null ? "" : $"\"nextPageToken\":\"{next}\",") + $"\"historyId\":\"{historyId}\"}}";

    private RouterHandler Route(string historyId = "1000") => _http.Json("users/me/profile", Profile(historyId: historyId));

    // ---------------- first run ----------------

    [Fact]
    public async Task The_first_run_lists_the_backfill_window_for_each_label_and_maps_the_messages()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["m2", "m1"]))   // newest first, as the API returns
             .Json("messages/m1?format=raw", Msg("m1", raw: RawMail(subject: "First", body: "Pay by 15/01/2027.")))
             .Json("messages/m2?format=raw", Msg("m2", raw: RawMail(subject: "Second")));

        var items = await Drain(Source("INBOX"));

        items.Select(i => i.MessageId).ShouldBe(["m1", "m2"]);   // oldest first
        var first = items[0];
        (first.AccountId, first.SourceKind, first.FromAddress, first.FromName, first.Subject).ShouldBe(("gmail-1", "gmail", "billing@energy.example", "Energy Co", "First"));
        first.BodyText.ShouldContain("Pay by 15/01/2027.");
        first.ReceivedAt.ShouldBe(new DateTimeOffset(2026, 12, 9, 2, 0, 0, TimeSpan.Zero));   // Gmail's own receipt time, not the Date header

        var list = Uri.UnescapeDataString(_http.Requests.First(u => u.AbsolutePath.EndsWith("/messages")).Query);
        list.ShouldContain("q=newer_than:14d");
        list.ShouldContain("labelIds=INBOX");
    }

    [Fact]
    public async Task The_checkpoint_is_the_historyId_read_before_listing_and_is_stored_only_on_commit()
    {
        Route(historyId: "1000");
        _http.Json("users/me/messages?q=", List(["m1"])).Json("messages/m1?format=raw", Msg("m1"));
        var s = Source();
        await Drain(s);
        (await _store.GetCheckpointAsync("gmail-1", default)).ShouldBeNull();

        await s.CommitCheckpointAsync(default);
        var cp = (await _store.GetCheckpointAsync("gmail-1", default))!;
        (cp.Kind, cp.Value).ShouldBe(("gmail_history", "1000"));
    }

    [Fact]
    public async Task Several_labels_are_each_listed_and_their_messages_combined_without_repeats()
    {
        Route();
        _http.Json("labelIds=INBOX", List(["m1", "m2"])).Json("labelIds=Label_7", List(["m2", "m3"]))
             .Json("messages/m1?format=raw", Msg("m1")).Json("messages/m2?format=raw", Msg("m2", ["INBOX", "Label_7"])).Json("messages/m3?format=raw", Msg("m3", ["Label_7"]));
        (await Drain(Source("INBOX", "Label_7"))).Select(i => i.MessageId).Order().ShouldBe(["m1", "m2", "m3"]);
    }

    [Fact]
    public async Task A_long_list_is_followed_across_pages()
    {
        Route();
        var calls = 0;
        _http.Route("users/me/messages?q=", r => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(++calls == 1 ? List(["m1"], next: "PAGE2") : List(["m2"])) })
             .Json("messages/m1?format=raw", Msg("m1")).Json("messages/m2?format=raw", Msg("m2"));
        (await Drain(Source())).Select(i => i.MessageId).Order().ShouldBe(["m1", "m2"]);
        Uri.UnescapeDataString(_http.Requests.Last(u => u.Query.Contains("pageToken")).Query).ShouldContain("pageToken=PAGE2");
    }

    // ---------------- labels by name ----------------

    private static string LabelList(params (string Id, string Name)[] labels) =>
        JsonSerializer.Serialize(new { labels = labels.Select(l => new { id = l.Id, name = l.Name, type = "user" }).ToArray() });

    [Fact]
    public async Task A_label_name_is_resolved_to_its_id_before_listing()
    {
        Route();
        _http.Json("users/me/labels", LabelList(("Label_5", "Newsletters"), ("Label_9", "Receipts")))
             .Json("users/me/messages?q=", List(["m1"])).Json("messages/m1?format=raw", Msg("m1", ["Label_9"]));
        var items = await Drain(Source("receipts"));   // any case

        items.Select(i => i.MessageId).ShouldBe(["m1"]);
        Uri.UnescapeDataString(_http.Requests.First(u => u.AbsolutePath.EndsWith("/messages")).Query).ShouldContain("labelIds=Label_9");
    }

    [Fact]
    public async Task System_labels_and_label_ids_are_used_as_they_are_with_no_lookup()
    {
        Route();
        _http.Json("users/me/messages?q=", List([]));
        await Drain(Source("inbox", "Label_123"));   // "inbox" is fixed up to the id INBOX
        _http.Count("users/me/labels").ShouldBe(0);
        var queries = _http.Requests.Where(u => u.AbsolutePath.EndsWith("/messages")).Select(u => Uri.UnescapeDataString(u.Query)).ToList();
        queries.ShouldContain(q => q.Contains("labelIds=INBOX"));
        queries.ShouldContain(q => q.Contains("labelIds=Label_123"));
    }

    [Fact]
    public async Task An_unknown_label_name_is_a_clear_error_and_not_a_silently_empty_result()
    {
        Route();
        _http.Json("users/me/labels", LabelList(("Label_5", "Newsletters")));
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Drain(Source("Receipts")));
        ex.Message.ShouldContain("'Receipts' was not found");
        _http.Count("users/me/messages").ShouldBe(0);
    }

    [Fact]
    public async Task Names_are_looked_up_once_even_across_cycles()
    {
        Route();
        _http.Json("users/me/labels", LabelList(("Label_9", "Receipts"))).Json("users/me/messages?q=", List([]));
        var s = Source("Receipts");
        await Drain(s);
        await Drain(s);
        _http.Count("users/me/labels").ShouldBe(1);
    }

    // ---------------- relabelled mail ----------------

    [Fact]
    public async Task A_message_moved_into_a_watched_label_later_is_picked_up_from_the_history()
    {
        await _store.SetCheckpointAsync("gmail-1", new Checkpoint("gmail_history", "900"), default);
        Route();
        // "labelsAdded": the message came out of Spam and INBOX was just added.
        _http.Json("users/me/history", "{\"history\":[{\"id\":\"5\",\"labelsAdded\":[{\"message\":{\"id\":\"moved\",\"labelIds\":[\"INBOX\"]},\"labelIds\":[\"INBOX\"]}]},"
                                       + "{\"id\":\"6\",\"labelsAdded\":[{\"message\":{\"id\":\"starred\",\"labelIds\":[\"INBOX\",\"STARRED\"]},\"labelIds\":[\"STARRED\"]}]}],\"historyId\":\"1100\"}")
             .Json("messages/moved?format=raw", Msg("moved"));
        (await Drain(Source("INBOX"))).Select(i => i.MessageId).ShouldBe(["moved"]);
        _http.Count("messages/starred").ShouldBe(0);   // adding a star is not "arrived in the watched label"
        Uri.UnescapeDataString(_http.Requests.First(u => u.AbsolutePath.EndsWith("/history")).Query).ShouldContain("historyTypes=labelAdded");
    }

    // ---------------- incremental ----------------

    [Fact]
    public async Task With_a_checkpoint_only_the_history_is_asked_for_and_the_new_historyId_is_kept()
    {
        await _store.SetCheckpointAsync("gmail-1", new Checkpoint("gmail_history", "900"), default);
        Route(historyId: "1000");
        _http.Json("users/me/history", History("1100", [["m1"], ["m2", "m1"]]))
             .Json("messages/m1?format=raw", Msg("m1")).Json("messages/m2?format=raw", Msg("m2"));
        var s = Source();

        (await Drain(s)).Select(i => i.MessageId).ShouldBe(["m1", "m2"]);   // m1 appears twice in the history and is fetched once
        var history = Uri.UnescapeDataString(_http.Requests.First(u => u.AbsolutePath.EndsWith("/history")).Query);
        history.ShouldContain("startHistoryId=900");
        history.ShouldContain("historyTypes=messageAdded");
        _http.Count("users/me/messages?q=").ShouldBe(0);   // no backfill listing

        await s.CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("gmail-1", default))!.Value.ShouldBe("1100");
    }

    [Fact]
    public async Task History_pages_are_followed()
    {
        await _store.SetCheckpointAsync("gmail-1", new Checkpoint("gmail_history", "900"), default);
        Route();
        var calls = 0;
        _http.Route("users/me/history", _ => new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(++calls == 1 ? History("1050", [["m1"]], next: "H2") : History("1100", [["m2"]])) })
             .Json("messages/m1?format=raw", Msg("m1")).Json("messages/m2?format=raw", Msg("m2"));
        var s = Source();
        (await Drain(s)).Select(i => i.MessageId).ShouldBe(["m1", "m2"]);
        await s.CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("gmail-1", default))!.Value.ShouldBe("1100");   // the last page's historyId
    }

    [Fact]
    public async Task History_entries_for_other_labels_are_skipped_without_fetching_the_message()
    {
        await _store.SetCheckpointAsync("gmail-1", new Checkpoint("gmail_history", "900"), default);
        Route();
        _http.Json("users/me/history", History("1100", [["spam1"]], labels: ["SPAM"]));
        (await Drain(Source("INBOX"))).ShouldBeEmpty();
        _http.Count("messages/spam1").ShouldBe(0);
    }

    [Fact]
    public async Task An_expired_history_id_falls_back_to_the_backfill_window_and_takes_a_fresh_checkpoint()
    {
        await _store.SetCheckpointAsync("gmail-1", new Checkpoint("gmail_history", "1"), default);
        Route(historyId: "7777");
        _http.Route("users/me/history", _ => new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") })
             .Json("users/me/messages?q=", List(["m1"])).Json("messages/m1?format=raw", Msg("m1"));
        var s = Source();

        (await Drain(s)).Select(i => i.MessageId).ShouldBe(["m1"]);
        await s.CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("gmail-1", default))!.Value.ShouldBe("7777");
    }

    [Fact]
    public async Task A_checkpoint_of_another_kind_is_ignored_and_treated_as_a_first_run()
    {
        await _store.SetCheckpointAsync("gmail-1", new Checkpoint("imap_uid", "{}"), default);
        Route();
        _http.Json("users/me/messages?q=", List([]));
        await Drain(Source());
        _http.Count("users/me/history").ShouldBe(0);
    }

    // ---------------- skipping and failing ----------------

    [Fact]
    public async Task Messages_already_handled_are_skipped_before_the_raw_fetch()
    {
        await _store.CommitMessageAsync(new MessageCommit(new ProcessedMessage("gmail-1", "done", MessageOutcome.Shadow, 0, null), DateTimeOffset.UtcNow, []), default);
        Route();
        _http.Json("users/me/messages?q=", List(["done", "new"])).Json("messages/new?format=raw", Msg("new"));
        (await Drain(Source())).Select(i => i.MessageId).ShouldBe(["new"]);
        _http.Count("messages/done").ShouldBe(0);
    }

    [Fact]
    public async Task A_fetched_message_whose_labels_do_not_match_is_dropped()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["promo", "mail"]))
             .Json("messages/promo?format=raw", Msg("promo", ["CATEGORY_PROMOTIONS"])).Json("messages/mail?format=raw", Msg("mail"));
        (await Drain(Source("INBOX"))).Select(i => i.MessageId).ShouldBe(["mail"]);
    }

    [Fact]
    public async Task A_message_deleted_since_it_was_listed_is_skipped_quietly()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["gone", "here"]))
             .Json("messages/gone?format=raw", "{}", HttpStatusCode.NotFound).Json("messages/here?format=raw", Msg("here"));
        (await Drain(Source())).Select(i => i.MessageId).ShouldBe(["here"]);
    }

    [Fact]
    public async Task An_unparseable_message_is_skipped_and_does_not_stop_the_rest()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["bad", "good"]))
             .Json("messages/bad?format=raw", Msg("bad", raw: "!!!not-base64!!!")).Json("messages/good?format=raw", Msg("good"));
        (await Drain(Source())).Select(i => i.MessageId).ShouldBe(["good"]);
    }

    [Fact]
    public async Task A_huge_message_is_skipped()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["big"])).Json("messages/big?format=raw", Msg("big", size: GmailApiSource.MaxRawBytes + 1));
        (await Drain(Source())).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_token_for_a_different_mailbox_is_refused_before_anything_is_read()
    {
        _http.Json("users/me/profile", Profile(email: "someone.else@example.com"));
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Drain(Source()));
        ex.Message.ShouldContain("different mailbox");
        _http.Count("users/me/messages").ShouldBe(0);
    }

    [Fact]
    public async Task The_configured_address_is_compared_ignoring_case()
    {
        _http.Json("users/me/profile", Profile(email: "ME@Example.com")).Json("users/me/messages?q=", List([]));
        await Drain(Source());
    }

    [Fact]
    public async Task Stopping_early_stores_no_checkpoint()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["m1", "m2"])).Json("messages/m1?format=raw", Msg("m1")).Json("messages/m2?format=raw", Msg("m2"));
        var s = Source();
        await foreach (var _ in s.GetNewMessagesAsync(default)) break;
        (await _store.GetCheckpointAsync("gmail-1", default)).ShouldBeNull();
    }

    [Fact]
    public async Task Committing_before_any_run_does_nothing()
    {
        await Source().CommitCheckpointAsync(default);
        (await _store.GetCheckpointAsync("gmail-1", default)).ShouldBeNull();
    }

    [Fact]
    public async Task Ids_are_escaped_in_urls()
    {
        Route();
        _http.Json("users/me/messages?q=", List(["a/b"])).Json("messages/a%2Fb?format=raw", Msg("a/b"));
        await Drain(Source());
        _http.Requests.Last().AbsolutePath.ShouldContain("a%2Fb");
    }

    // ---------------- sender verification ----------------

    private const string Pass = "mx.google.com;       dkim=pass header.i=@energy.example;       spf=pass smtp.mailfrom=energy.example;       dmarc=pass (p=NONE sp=NONE dis=NONE) header.from=energy.example";
    private const string Fail = "mx.google.com;       spf=fail smtp.mailfrom=evil.example;       dmarc=fail (p=REJECT sp=REJECT dis=NONE) header.from=energy.example";
    private const string NoDmarc = "mx.google.com;       dkim=pass header.i=@energy.example;       spf=pass smtp.mailfrom=energy.example";

    private async Task<bool?> Verdict(params string[] headersTopFirst)
    {
        Route();
        _http.Json("users/me/messages?q=", List(["m1"])).Json("messages/m1?format=raw", Msg("m1", raw: RawMail(authResultsTopFirst: headersTopFirst)));
        return (await Drain(Source())).Single().SenderAuthenticated;
    }

    [Fact] public async Task A_dmarc_pass_from_gmails_own_header_is_authenticated() => (await Verdict(Pass)).ShouldBe(true);
    [Fact] public async Task A_dmarc_fail_is_reported_as_failed() => (await Verdict(Fail)).ShouldBe(false);
    [Fact] public async Task A_message_with_no_header_is_unknown() => (await Verdict()).ShouldBeNull();
    [Fact] public async Task A_header_with_no_dmarc_result_is_unknown() => (await Verdict(NoDmarc)).ShouldBeNull();

    [Fact]
    public async Task A_header_from_some_other_server_is_not_trusted() =>
        (await Verdict("evil.example; dmarc=pass header.from=energy.example")).ShouldBeNull();

    // The sender can add their own Authentication-Results header, claiming to be mx.google.com. It sits BELOW the real one.
    [Fact]
    public async Task A_pass_planted_by_the_sender_below_gmails_header_does_not_turn_unknown_into_authenticated() =>
        (await Verdict(NoDmarc, "mx.google.com; dmarc=pass header.from=energy.example")).ShouldBeNull();

    [Fact]
    public async Task A_pass_planted_by_the_sender_does_not_override_gmails_own_fail() =>
        (await Verdict(Fail, "mx.google.com; dmarc=pass header.from=energy.example")).ShouldBe(false);

    // ---------------- replay ----------------

    [Fact]
    public async Task A_single_message_can_be_fetched_again_regardless_of_its_labels()
    {
        _http.Json("messages/m1?format=raw", Msg("m1", ["CATEGORY_PROMOTIONS"], RawMail(subject: "Replay me")));
        var m = await Source("INBOX").GetMessageAsync("m1", default);
        (m!.MessageId, m.Subject, m.SourceKind).ShouldBe(("m1", "Replay me", "gmail"));
    }

    [Fact]
    public async Task A_replayed_message_that_no_longer_exists_is_null()
    {
        _http.Json("messages/gone?format=raw", "{}", HttpStatusCode.NotFound);
        (await Source().GetMessageAsync("gone", default)).ShouldBeNull();
    }

    [Fact] public void Base64url_decoding_handles_missing_padding_and_url_safe_characters() =>
        GmailApiSource.DecodeBase64Url(B64Url([0xFB, 0xFF, 0xFE, 0x01])).ShouldBe([0xFB, 0xFF, 0xFE, 0x01]);
}

public class GmailRetryTests
{
    private static (GraphClient Client, List<TimeSpan> Waits) Make(HttpMessageHandler h, string service)
    {
        var waits = new List<TimeSpan>();
        var client = new GraphClient(new HttpClient(h) { BaseAddress = new Uri("https://example.test/v1/") }, new FakeTokens(), NullLogger<GraphClient>.Instance,
            (t, _) => { waits.Add(t); return Task.CompletedTask; }, service);
        return (client, waits);
    }

    private static HttpResponseMessage Reply(HttpStatusCode code, string body = "{}") => new(code) { Content = new StringContent(body) };

    private static RouterHandler Flaky(HttpStatusCode first, string body = "{}")
    {
        var calls = 0;
        return new RouterHandler().Route("", _ => ++calls == 1 ? Reply(first, body) : Reply(HttpStatusCode.OK, "{\"ok\":true}"));
    }

    private const string Limit = "{\"error\":{\"code\":403,\"errors\":[{\"reason\":\"rateLimitExceeded\"}]}}";
    private const string UserLimit = "{\"error\":{\"code\":403,\"errors\":[{\"reason\":\"userRateLimitExceeded\"}]}}";
    private const string Denied = "{\"error\":{\"code\":403,\"errors\":[{\"reason\":\"insufficientPermissions\"}]}}";

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, Limit)]
    [InlineData(HttpStatusCode.Forbidden, UserLimit)]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.BadGateway, "{}")]
    [InlineData(HttpStatusCode.TooManyRequests, "{}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "{}")]
    public async Task Gmail_retries_rate_limits_and_transient_server_errors(HttpStatusCode code, string body)
    {
        var h = Flaky(code, body);
        var (client, waits) = Make(h, "Gmail");
        using var doc = await client.GetAsync("x", default);
        doc.RootElement.GetProperty("ok").GetBoolean().ShouldBeTrue();
        (h.Requests.Count, waits.Count).ShouldBe((2, 1));
    }

    [Fact]
    public async Task A_gmail_403_that_is_not_a_rate_limit_is_a_real_refusal_and_is_not_retried()
    {
        var h = new RouterHandler().Route("", _ => Reply(HttpStatusCode.Forbidden, Denied));
        var (client, waits) = Make(h, "Gmail");
        var ex = await Should.ThrowAsync<GraphException>(() => client.GetAsync("x", default));
        ex.Message.ShouldBe("Gmail returned HTTP 403.");
        (h.Requests.Count, waits.Count).ShouldBe((1, 0));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, Limit)]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.BadGateway, "{}")]
    public async Task Microsoft_graph_behaviour_is_unchanged_those_are_not_retried(HttpStatusCode code, string body)
    {
        var h = new RouterHandler().Route("", _ => Reply(code, body));
        var (client, waits) = Make(h, "Graph");
        await Should.ThrowAsync<GraphException>(() => client.GetAsync("x", default));
        (h.Requests.Count, waits.Count).ShouldBe((1, 0));
    }

    [Fact]
    public async Task A_gmail_rate_limit_that_never_clears_gives_up_after_the_usual_number_of_tries()
    {
        var h = new RouterHandler().Route("", _ => Reply(HttpStatusCode.Forbidden, Limit));
        var (client, _) = Make(h, "Gmail");
        await Should.ThrowAsync<GraphException>(() => client.GetAsync("x", default));
        h.Requests.Count.ShouldBe(GraphClient.MaxAttempts);
    }
}
