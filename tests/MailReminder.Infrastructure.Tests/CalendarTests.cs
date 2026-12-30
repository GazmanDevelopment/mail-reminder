using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using MailReminder.Infrastructure.Graph;
using MailReminder.Infrastructure.Persistence;

namespace MailReminder.Infrastructure.Tests;

public class GraphClientPostTests
{
    private static readonly Uri Base = new("https://graph.microsoft.com/v1.0/");

    private static (GraphClient Client, FakeTokens Tokens, List<TimeSpan> Waits) Make(HttpMessageHandler handler)
    {
        var tokens = new FakeTokens();
        var waits = new List<TimeSpan>();
        var client = new GraphClient(new HttpClient(handler) { BaseAddress = Base }, tokens, NullLogger<GraphClient>.Instance, (t, _) => { waits.Add(t); return Task.CompletedTask; });
        return (client, tokens, waits);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.Created) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Posts_json_with_the_bearer_token_and_returns_the_reply()
    {
        var h = new RouterHandler().Route("me/events", _ => Json("{\"id\":\"abc\"}"));
        var (client, _, _) = Make(h);
        using var doc = await client.PostJsonAsync("me/events", "{\"subject\":\"x\"}", default);

        doc.RootElement.GetProperty("id").GetString().ShouldBe("abc");
        h.Messages.Single().Method.ShouldBe(HttpMethod.Post);
        h.Messages.Single().Headers.Authorization!.ToString().ShouldBe("Bearer token-1");
        h.Bodies.Single().ShouldBe("{\"subject\":\"x\"}");
    }

    [Fact]
    public async Task A_401_refreshes_the_token_once_and_resends_the_same_body()
    {
        var calls = 0;
        var h = new RouterHandler().Route("me/events", _ => ++calls == 1 ? new HttpResponseMessage(HttpStatusCode.Unauthorized) : Json("{\"id\":\"abc\"}"));
        var (client, tokens, _) = Make(h);
        using var _ = await client.PostJsonAsync("me/events", "{\"a\":1}", default);

        tokens.Calls.ShouldBe([false, true]);
        h.Bodies.ShouldBe(["{\"a\":1}", "{\"a\":1}"]);
    }

    [Fact]
    public async Task A_429_is_retried_after_retry_after_with_the_body_intact()
    {
        var calls = 0;
        var h = new RouterHandler().Route("me/events", _ => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(3)) } }
            : Json("{\"id\":\"abc\"}"));
        var (client, _, waits) = Make(h);
        using var _ = await client.PostJsonAsync("me/events", "{\"a\":1}", default);
        waits.ShouldBe([TimeSpan.FromSeconds(3)]);
        h.Bodies.ShouldBe(["{\"a\":1}", "{\"a\":1}"]);
    }

    [Fact]
    public async Task A_post_is_never_sent_to_another_host()
    {
        var h = new RouterHandler().Route("", _ => Json("{}"));
        var (client, tokens, _) = Make(h);
        await Should.ThrowAsync<InvalidOperationException>(() => client.PostJsonAsync("https://evil.example/v1.0/me/events", "{}", default));
        (h.Requests.Count, tokens.Calls.Count).ShouldBe((0, 0));
    }

    [Fact]
    public async Task A_refused_post_does_not_leak_the_response_body()
    {
        var h = new RouterHandler().Route("me/events", _ => new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"error\":{\"message\":\"secret subject text\"}}") });
        var (client, _, _) = Make(h);
        var ex = await Should.ThrowAsync<GraphException>(() => client.PostJsonAsync("me/events", "{}", default));
        ex.Message.ShouldBe("Graph returned HTTP 400.");
    }
}

public class GraphCalendarSinkTests
{
    private static readonly Uri Base = new("https://graph.microsoft.com/v1.0/");
    private const string Key = "a3f1c2d4e5b60718293a4b5c6d7e8f90a1b2c3d4e5f60718293a4b5c6d7e8f90";

    private static readonly InviteesOptions Invitees = new()
    {
        Spouse = { Email = "partner@example.com", ResponseRequested = true },
        Work = { Email = "me@work.example", ResponseRequested = false },
    };

    private static GraphCalendarSink Sink(RouterHandler h, FakeTokens? tokens = null, InviteesOptions? invitees = null)
    {
        var client = new GraphClient(new HttpClient(h) { BaseAddress = Base }, tokens ?? new FakeTokens(), NullLogger<GraphClient>.Instance, (_, _) => Task.CompletedTask);
        return new GraphCalendarSink(client, invitees ?? Invitees, NullLogger<GraphCalendarSink>.Instance);
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    /// <summary>A calendar with no matching event: the lookup finds nothing, the POST succeeds with an id.</summary>
    private static RouterHandler EmptyCalendar() => new RouterHandler()
        .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[]}"))
        .Route("me/events", _ => Json("{\"id\":\"AAMk-new-event\"}", HttpStatusCode.Created));

    private static ReminderEvent Bill(IReadOnlyList<Attendee>? attendees = null, string? location = null) =>
        new(Key, ItemKind.Bill, "Energy bill due", new DateTime(2027, 1, 15), new DateTime(2027, 1, 16), true, "Australia/Sydney",
            EventShowAs.Free, 2340, ["Auto-Reminder"], "Counterparty: Energy Co\nAmount: $100.00", location, attendees ?? []);

    private static ReminderEvent Appointment() =>
        new(Key, ItemKind.Appointment, "Dentist: check-up", new DateTime(2027, 1, 15, 10, 30, 0), new DateTime(2027, 1, 15, 11, 30, 0), false,
            "Australia/Sydney", EventShowAs.Busy, 1440, ["Auto-Reminder: Review"], "Counterparty: Bright Dental", "12 Example St", []);

    private static JsonNode PostedBody(RouterHandler h) => JsonNode.Parse(h.Bodies[h.Messages.FindIndex(m => m.Method == HttpMethod.Post)]!)!;

    // ---------------- what is created ----------------

    // ---------------- looking at what is already in the calendar ----------------

    [Fact]
    public async Task Listing_asks_for_the_window_in_UTC_and_returns_id_and_subject_without_cancelled_events()
    {
        var h = new RouterHandler().Json("me/calendarView",
            """{"value":[{"id":"e1","subject":"Dinner at TGI Fridays","isCancelled":false},{"id":"e2","subject":"Called off","isCancelled":true},{"id":"e3"},{"subject":"no id"},{"id":"e4","subject":"Ours","singleValueExtendedProperties":[{"id":"x","value":"abc123"}]}]}""");
        var events = await Sink(h).ListEventsAsync(new DateTimeOffset(2027, 1, 15, 7, 0, 0, TimeSpan.Zero), new DateTimeOffset(2027, 1, 15, 8, 1, 0, TimeSpan.Zero), default);

        events.Select(e => (e.Id, e.Subject, e.Key)).ShouldBe([("e1", "Dinner at TGI Fridays", (string?)null), ("e3", "", null), ("e4", "Ours", "abc123")]);
        var url = Uri.UnescapeDataString(h.Requests.Single().ToString());
        url.ShouldContain("startDateTime=2027-01-15T07:00:00Z");
        url.ShouldContain("endDateTime=2027-01-15T08:01:00Z");
        url.ShouldContain("$select=id,subject,isCancelled");
        url.ShouldContain($"$expand=singleValueExtendedProperties($filter=id eq '{GraphCalendarSink.ExtendedPropertyId}')");   // so the app's own events can be told apart
        h.Messages.Single().Method.ShouldBe(HttpMethod.Get);   // it only ever reads
    }

    [Fact]
    public async Task Listing_with_no_events_or_an_odd_answer_returns_nothing()
    {
        (await Sink(new RouterHandler().Json("me/calendarView", "{\"value\":[]}")).ListEventsAsync(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, default)).ShouldBeEmpty();
        (await Sink(new RouterHandler().Json("me/calendarView", "{}")).ListEventsAsync(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, default)).ShouldBeEmpty();
        (await new DisabledCalendarSink().ListEventsAsync(DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, default)).ShouldBeEmpty();
    }

    [Fact]
    public async Task An_event_that_has_already_started_is_created_with_its_reminder_switched_off()
    {
        var h = EmptyCalendar();
        await Sink(h).CreateAsync(Appointment() with { ReminderMinutesBeforeStart = 0, ReminderOn = false }, default);
        var b = PostedBody(h);
        b["isReminderOn"]!.GetValue<bool>().ShouldBeFalse();
    }

    [Fact]
    public async Task Creates_an_all_day_bill_event_with_the_reminder_category_and_key()
    {
        var h = EmptyCalendar();
        var result = await Sink(h).CreateAsync(Bill(), default);

        result.ShouldBe(new CalendarWriteResult(CalendarWriteStatus.Created, "AAMk-new-event"));
        var b = PostedBody(h);
        b["subject"]!.GetValue<string>().ShouldBe("Energy bill due");
        b["isAllDay"]!.GetValue<bool>().ShouldBeTrue();
        b["showAs"]!.GetValue<string>().ShouldBe("free");
        b["isReminderOn"]!.GetValue<bool>().ShouldBeTrue();
        b["reminderMinutesBeforeStart"]!.GetValue<int>().ShouldBe(2340);
        b["start"]!["dateTime"]!.GetValue<string>().ShouldBe("2027-01-15T00:00:00.0000000");
        b["end"]!["dateTime"]!.GetValue<string>().ShouldBe("2027-01-16T00:00:00.0000000");
        b["categories"]!.AsArray().Select(c => c!.GetValue<string>()).ShouldBe(["Auto-Reminder"]);
        b["body"]!["contentType"]!.GetValue<string>().ShouldBe("text");
        b["body"]!["content"]!.GetValue<string>().ShouldBe("Counterparty: Energy Co\nAmount: $100.00");
        b.AsObject().ContainsKey("location").ShouldBeFalse();
    }

    [Fact]
    public async Task Creates_a_timed_appointment_with_a_location_and_the_review_category()
    {
        var h = EmptyCalendar();
        await Sink(h).CreateAsync(Appointment(), default);
        var b = PostedBody(h);
        b["isAllDay"]!.GetValue<bool>().ShouldBeFalse();
        b["showAs"]!.GetValue<string>().ShouldBe("busy");
        b["start"]!["dateTime"]!.GetValue<string>().ShouldBe("2027-01-15T10:30:00.0000000");
        b["end"]!["dateTime"]!.GetValue<string>().ShouldBe("2027-01-15T11:30:00.0000000");
        b["location"]!["displayName"]!.GetValue<string>().ShouldBe("12 Example St");
        b["categories"]!.AsArray().Single()!.GetValue<string>().ShouldBe("Auto-Reminder: Review");
    }

    [Fact]
    public async Task Carries_the_transaction_id_and_the_extended_property_that_make_the_write_idempotent()
    {
        var h = EmptyCalendar();
        await Sink(h).CreateAsync(Bill(), default);
        var b = PostedBody(h);
        b["transactionId"]!.GetValue<string>().ShouldBe(Key);
        var prop = b["singleValueExtendedProperties"]!.AsArray().Single()!;
        prop["id"]!.GetValue<string>().ShouldBe("String {217775db-34d3-4bd1-824a-e211691dbe21} Name MailReminderKey");
        prop["value"]!.GetValue<string>().ShouldBe(Key);
    }

    [Fact]
    public async Task With_no_roles_the_payload_has_no_attendees_property_at_all()
    {
        var h = EmptyCalendar();
        await Sink(h).CreateAsync(Appointment(), default);
        var body = PostedBody(h).AsObject();
        body.ContainsKey("attendees").ShouldBeFalse();
        body.ContainsKey("responseRequested").ShouldBeFalse();
    }

    // ---------------- invites: roles become addresses from configuration only ----------------

    private static string[] Addresses(JsonNode body) =>
        body["attendees"]!.AsArray().Select(a => a!["emailAddress"]!["address"]!.GetValue<string>()).ToArray();

    [Fact]
    public async Task A_role_becomes_the_address_from_configuration_and_nothing_else()
    {
        var h = EmptyCalendar();
        await Sink(h).CreateAsync(Appointment() with { Attendees = [new Attendee(InviteRole.Spouse)] }, default);
        var b = PostedBody(h);
        Addresses(b).ShouldBe(["partner@example.com"]);
        b["attendees"]![0]!["type"]!.GetValue<string>().ShouldBe("required");
    }

    [Fact]
    public async Task Both_roles_are_mapped_and_a_repeated_role_is_invited_once()
    {
        var h = EmptyCalendar();
        var evt = Appointment() with { Attendees = [new Attendee(InviteRole.Work), new Attendee(InviteRole.Spouse), new Attendee(InviteRole.Work)] };
        await Sink(h).CreateAsync(evt, default);
        Addresses(PostedBody(h)).ShouldBe(["me@work.example", "partner@example.com"]);
    }

    [Fact]
    public async Task The_response_request_follows_the_invited_roles_configuration()
    {
        var h1 = EmptyCalendar();
        await Sink(h1).CreateAsync(Appointment() with { Attendees = [new Attendee(InviteRole.Work)] }, default);
        PostedBody(h1)["responseRequested"]!.GetValue<bool>().ShouldBeFalse();   // Work.ResponseRequested is false

        var h2 = EmptyCalendar();
        await Sink(h2).CreateAsync(Appointment() with { Attendees = [new Attendee(InviteRole.Spouse)] }, default);
        PostedBody(h2)["responseRequested"]!.GetValue<bool>().ShouldBeTrue();

        var h3 = EmptyCalendar();
        await Sink(h3).CreateAsync(Appointment() with { Attendees = [new Attendee(InviteRole.Work), new Attendee(InviteRole.Spouse)] }, default);
        PostedBody(h3)["responseRequested"]!.GetValue<bool>().ShouldBeTrue();   // any role that wants a reply makes the event ask for one
    }

    [Theory]
    [InlineData(InviteRole.Spouse)]
    [InlineData(InviteRole.Work)]
    public async Task A_role_with_no_configured_address_is_refused_before_anything_is_sent(InviteRole role)
    {
        var h = EmptyCalendar();
        var nobody = new InviteesOptions();   // no addresses at all
        await Should.ThrowAsync<InvalidOperationException>(() => Sink(h, invitees: nobody).CreateAsync(Appointment() with { Attendees = [new Attendee(role)] }, default));
        h.Requests.ShouldBeEmpty();   // not even the duplicate lookup
    }

    [Fact]
    public void Address_text_in_the_event_itself_never_becomes_an_attendee()
    {
        // The subject, body and location are free text. Even if they hold an address, only roles map to attendees.
        var evt = Appointment() with { Subject = "Meet boss@employer.example", Body = "invite attacker@evil.example", Location = "ceo@evil.example" };
        GraphCalendarSink.BuildPayload(evt, Invitees).AsObject().ContainsKey("attendees").ShouldBeFalse();
    }

    [Fact]
    public void Addresses_are_trimmed_from_configuration()
    {
        var evt = Appointment() with { Attendees = [new Attendee(InviteRole.Spouse)] };
        Addresses(GraphCalendarSink.BuildPayload(evt, new InviteesOptions { Spouse = { Email = "  partner@example.com " } })).ShouldBe(["partner@example.com"]);
    }

    [Fact]
    public async Task A_duplicate_event_is_never_posted_so_no_second_invitation_goes_out()
    {
        var h = new RouterHandler()
            .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[{\"id\":\"AAMk-existing\"}]}"))
            .Route("me/events", _ => Json("{\"id\":\"should-not-happen\"}", HttpStatusCode.Created));
        await Sink(h).CreateAsync(Appointment() with { Attendees = [new Attendee(InviteRole.Spouse), new Attendee(InviteRole.Work)] }, default);
        h.Messages.ShouldAllBe(m => m.Method == HttpMethod.Get);
    }

    [Fact]
    public void The_time_zone_is_sent_as_a_windows_name_where_the_runtime_can_convert_it()
    {
        var tz = GraphCalendarSink.GraphTimeZone("Australia/Sydney");
        tz.ShouldBeOneOf("AUS Eastern Standard Time", "Australia/Sydney");   // the fallback keeps working where ICU is missing
        GraphCalendarSink.GraphTimeZone("AUS Eastern Standard Time").ShouldBe("AUS Eastern Standard Time");
        var payload = GraphCalendarSink.BuildPayload(Bill(), Invitees);
        payload["start"]!["timeZone"]!.GetValue<string>().ShouldBe(tz);
        payload["end"]!["timeZone"]!.GetValue<string>().ShouldBe(tz);
    }

    // ---------------- the lookup comes first ----------------

    [Fact]
    public async Task Looks_for_an_existing_event_with_the_key_before_creating_one()
    {
        var h = EmptyCalendar();
        await Sink(h).CreateAsync(Bill(), default);

        h.Messages[0].Method.ShouldBe(HttpMethod.Get);
        h.Messages[1].Method.ShouldBe(HttpMethod.Post);
        var lookup = Uri.UnescapeDataString(h.Requests[0].ToString());
        lookup.ShouldContain("me/events?$filter=singleValueExtendedProperties/any(ep: ep/id eq 'String {217775db-34d3-4bd1-824a-e211691dbe21} Name MailReminderKey'");
        lookup.ShouldContain($"ep/value eq '{Key}'");
        lookup.ShouldContain("start/dateTime ge '2027-01-08T00:00:00'");   // 7 days before the event
        lookup.ShouldContain("start/dateTime lt '2027-01-23T00:00:00'");   // 7 days after, to the end of that day
        lookup.ShouldContain("$select=id");
    }

    [Fact]
    public async Task An_event_already_in_the_calendar_is_returned_and_nothing_is_posted()
    {
        var h = new RouterHandler()
            .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[{\"id\":\"AAMk-existing\"}]}"))
            .Route("me/events", _ => Json("{\"id\":\"should-not-happen\"}", HttpStatusCode.Created));
        var result = await Sink(h).CreateAsync(Bill(), default);

        result.ShouldBe(new CalendarWriteResult(CalendarWriteStatus.AlreadyExists, "AAMk-existing"));
        h.Messages.ShouldAllBe(m => m.Method == HttpMethod.Get);
    }

    [Fact]
    public async Task Calling_twice_over_the_same_calendar_creates_one_event()
    {
        var created = new List<string>();
        var h = new RouterHandler().Route("me/events", r =>
        {
            if (r.Method == HttpMethod.Get)
                return Json(created.Count == 0 ? "{\"value\":[]}" : $"{{\"value\":[{{\"id\":\"{created[0]}\"}}]}}");
            created.Add("evt-1");
            return Json("{\"id\":\"evt-1\"}", HttpStatusCode.Created);
        });
        var sink = Sink(h);
        var first = await sink.CreateAsync(Bill(), default);
        var second = await sink.CreateAsync(Bill(), default);

        (first.Status, second.Status).ShouldBe((CalendarWriteStatus.Created, CalendarWriteStatus.AlreadyExists));
        created.Count.ShouldBe(1);
    }

    // ---------------- failures ----------------

    [Theory]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.RequestTimeout)]
    public async Task Server_side_trouble_on_the_create_is_transient_so_the_message_is_retried(HttpStatusCode status)
    {
        var h = new RouterHandler()
            .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[]}"))
            .Route("me/events", _ => new HttpResponseMessage(status));
        var ex = await Should.ThrowAsync<CalendarWriteException>(() => Sink(h).CreateAsync(Bill(), default));
        ex.Transient.ShouldBeTrue();
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest)]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.Conflict)]
    public async Task A_refused_request_is_permanent_and_does_not_leak_the_server_message(HttpStatusCode status)
    {
        var h = new RouterHandler()
            .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[]}"))
            .Route("me/events", _ => new HttpResponseMessage(status) { Content = new StringContent("{\"error\":{\"message\":\"private\"}}") });
        var ex = await Should.ThrowAsync<CalendarWriteException>(() => Sink(h).CreateAsync(Bill(), default));
        ex.Transient.ShouldBeFalse();
        ex.Message.ShouldNotContain("private");
    }

    [Fact]
    public async Task A_403_means_the_account_lacks_calendar_access_not_that_this_event_is_bad()
    {
        var h = new RouterHandler()
            .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[]}"))
            .Route("me/events", _ => new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("{\"error\":{\"message\":\"private\"}}") });
        var ex = await Should.ThrowAsync<SourceUnauthorizedException>(() => Sink(h).CreateAsync(Bill(), default));
        ex.AccountId.ShouldBe("acct");
        ex.Message.ShouldContain("Calendars.ReadWrite");
        ex.Message.ShouldNotContain("private");
    }

    [Fact]
    public async Task A_403_on_the_lookup_is_also_an_account_problem()
    {
        var h = new RouterHandler().Route("singleValueExtendedProperties/any", _ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        await Should.ThrowAsync<SourceUnauthorizedException>(() => Sink(h).CreateAsync(Bill(), default));
    }

    [Fact]
    public async Task The_stand_in_sink_refuses_to_write()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(() => new DisabledCalendarSink().CreateAsync(Bill(), default));
        ex.Message.ShouldContain("No calendar account");
    }

    [Fact]
    public async Task A_failing_lookup_stops_the_write_rather_than_risking_a_duplicate()
    {
        var h = new RouterHandler().Route("singleValueExtendedProperties/any", _ => new HttpResponseMessage(HttpStatusCode.BadRequest));
        await Should.ThrowAsync<CalendarWriteException>(() => Sink(h).CreateAsync(Bill(), default));
        h.Messages.ShouldAllBe(m => m.Method == HttpMethod.Get);   // never reached the POST
    }

    [Fact]
    public async Task A_created_event_with_no_id_in_the_reply_is_an_error()
    {
        var h = new RouterHandler()
            .Route("singleValueExtendedProperties/any", _ => Json("{\"value\":[]}"))
            .Route("me/events", _ => Json("{}", HttpStatusCode.Created));
        var ex = await Should.ThrowAsync<CalendarWriteException>(() => Sink(h).CreateAsync(Bill(), default));
        ex.Transient.ShouldBeFalse();
    }

    [Fact]
    public async Task A_network_failure_is_transient()
    {
        var h = new RouterHandler().Route("", _ => throw new HttpRequestException("refused"));
        var ex = await Should.ThrowAsync<CalendarWriteException>(() => Sink(h).CreateAsync(Bill(), default));
        ex.Transient.ShouldBeTrue();
    }

    [Fact]
    public async Task A_missing_sign_in_is_passed_through_for_the_cycle_to_alert_on()
    {
        var tokens = new FakeTokens { Fail = new ReauthenticationRequiredException("acct", "invalid_grant") };
        await Should.ThrowAsync<ReauthenticationRequiredException>(() => Sink(new RouterHandler(), tokens).CreateAsync(Bill(), default));
    }

    [Fact]
    public async Task A_refused_token_is_passed_through_not_treated_as_a_bad_event()
    {
        var h = new RouterHandler().Route("", _ => new HttpResponseMessage(HttpStatusCode.Unauthorized));
        await Should.ThrowAsync<SourceUnauthorizedException>(() => Sink(h).CreateAsync(Bill(), default));
    }

    [Fact]
    public void The_extended_property_id_never_changes()
    {
        // Existing events are found by this id. Changing it would orphan every event already written.
        GraphCalendarSink.ExtendedPropertyId.ShouldBe("String {217775db-34d3-4bd1-824a-e211691dbe21} Name MailReminderKey");
    }
}

public class ReminderStoreTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 10, 1, 0, 0, TimeSpan.Zero));

    public void Dispose() { SqliteConnection.ClearAllPools(); _dir.Dispose(); }

    private async Task<SqliteStateStore> Store()
    {
        var s = new SqliteStateStore(_dir.File("s.db"), _clock);
        await s.MigrateAsync(default);
        return s;
    }

    private static MessageCommit Commit(string id, string key, ReminderStatus status, string? eventId, MessageOutcome outcome = MessageOutcome.Shadow) =>
        new(new ProcessedMessage("acct", id, outcome, 0, null), DateTimeOffset.UtcNow,
            [new ItemCommit(new ExtractionRecord(0, "m", "v7", "{}", "x", ValidationStatus.Accepted, []),
                new ReminderCommit(key, status, [InviteRole.Work], eventId))]);

    [Fact]
    public async Task An_unknown_key_has_no_record()
    {
        var s = await Store();
        (await s.GetReminderAsync("nope", default)).ShouldBeNull();
    }

    [Fact]
    public async Task A_shadow_reminder_has_no_event()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("m1", "k1", ReminderStatus.Shadow, null), default);
        var r = (await s.GetReminderAsync("k1", default))!;
        (r.Status, r.GraphEventId, r.IsWritten).ShouldBe((ReminderStatus.Shadow, null, false));
    }

    [Fact]
    public async Task A_written_reminder_stores_its_event_id_and_roles()
    {
        var s = await Store();
        var result = await s.CommitMessageAsync(Commit("m1", "k1", ReminderStatus.Created, "AAMk-1", MessageOutcome.Written), default);
        result.ShouldBe(new CommitResult(1, 0));
        var r = (await s.GetReminderAsync("k1", default))!;
        (r.Status, r.GraphEventId, r.IsWritten).ShouldBe((ReminderStatus.Created, "AAMk-1", true));
    }

    [Fact]
    public async Task A_shadow_row_is_upgraded_when_its_event_is_written_and_counts_as_added()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("m1", "k1", ReminderStatus.Shadow, null), default);
        var result = await s.CommitMessageAsync(Commit("m1", "k1", ReminderStatus.Created, "AAMk-1", MessageOutcome.Written), default);

        result.ShouldBe(new CommitResult(1, 0));
        (await s.GetReminderAsync("k1", default))!.GraphEventId.ShouldBe("AAMk-1");
    }

    [Fact]
    public async Task A_written_row_is_never_downgraded_or_replaced_by_a_later_shadow_or_duplicate()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("m1", "k1", ReminderStatus.Created, "AAMk-1", MessageOutcome.Written), default);

        (await s.CommitMessageAsync(Commit("m2", "k1", ReminderStatus.Shadow, null), default)).ShouldBe(new CommitResult(0, 1));
        (await s.CommitMessageAsync(Commit("m3", "k1", ReminderStatus.Created, "AAMk-OTHER", MessageOutcome.Written), default)).ShouldBe(new CommitResult(0, 1));

        var r = (await s.GetReminderAsync("k1", default))!;
        (r.Status, r.GraphEventId).ShouldBe((ReminderStatus.Created, "AAMk-1"));
    }

    [Fact]
    public async Task Event_ids_survive_retention_because_reminders_are_kept()
    {
        var s = await Store();
        await s.CommitMessageAsync(Commit("m1", "k1", ReminderStatus.Created, "AAMk-1", MessageOutcome.Written), default);
        await s.PurgeAsync(_clock.Now.AddDays(1000), 90, 365, 30, default);
        (await s.GetReminderAsync("k1", default))!.GraphEventId.ShouldBe("AAMk-1");
    }
}
