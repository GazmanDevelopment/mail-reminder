using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging.Abstractions;
using MailReminder.Infrastructure.Graph;

namespace MailReminder.Infrastructure.Tests;

/// <summary>A tiny in-memory stand-in for the calendar part of Graph: create, filter by extended property, read back, delete.</summary>
public sealed class FakeCalendar : HttpMessageHandler
{
    public record Stored(string Id, string Key, JsonObject Body);

    public Dictionary<string, Stored> Events { get; } = [];
    public List<string> Deletes { get; } = [];
    public int Posts { get; private set; }
    public HttpStatusCode? FailPost { get; set; }
    public bool AddAttendeeOnReadBack { get; set; }
    public string? WrongKeyOnExpand { get; set; }
    public bool DeleteFails { get; set; }
    public bool SpawnDuplicate { get; set; }                 // a second event with the same key appears with the first create
    public bool FilterQueriesFailAfterCreate { get; set; }   // every "find by key" after the first create answers HTTP 400
    public int LagAfterCreate { get; set; }                  // this many "find by key" queries miss the new event
    public int? ClampReminderTo { get; set; }                // the calendar stores this reminder instead of the one sent
    public int LingerAfterDelete { get; set; }               // this many "find by key" queries still list a deleted event
    private readonly List<(string Id, string Key)> _deleted = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var url = Uri.UnescapeDataString(request.RequestUri!.ToString());
        var path = request.RequestUri!.AbsolutePath;
        HttpResponseMessage Json(JsonNode n, HttpStatusCode c = HttpStatusCode.OK) => new(c) { Content = new StringContent(n.ToJsonString(), Encoding.UTF8, "application/json") };

        if (request.Method == HttpMethod.Post && path.EndsWith("/me/events"))
        {
            Posts++;
            if (FailPost is { } f) return Task.FromResult(new HttpResponseMessage(f));
            var body = JsonNode.Parse(request.Content!.ReadAsStringAsync(ct).Result)!.AsObject();
            var key = body["singleValueExtendedProperties"]![0]!["value"]!.GetValue<string>();
            // Like Graph, a POST that repeats an earlier transactionId returns the event that was already made.
            var sameTransaction = Events.Values.FirstOrDefault(e => e.Id.StartsWith("evt-") && e.Body["transactionId"]?.GetValue<string>() == body["transactionId"]?.GetValue<string>());
            if (sameTransaction is not null) return Task.FromResult(Json(new JsonObject { ["id"] = sameTransaction.Id }, HttpStatusCode.Created));
            var id = $"evt-{Events.Count + 1}";
            Events[id] = new Stored(id, key, body);
            if (SpawnDuplicate && !Events.ContainsKey("stray-1")) Events["stray-1"] = new Stored("stray-1", key, body);
            return Task.FromResult(Json(new JsonObject { ["id"] = id }, HttpStatusCode.Created));
        }
        if (request.Method == HttpMethod.Get && path.EndsWith("/me/events"))
        {
            if (FilterQueriesFailAfterCreate && Posts > 0) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest));
            var matching = Events.Values.Where(e => url.Contains($"ep/value eq '{e.Key}'")).Select(e => e.Id).ToList();
            if (matching.Count > 0 && LagAfterCreate > 0) { LagAfterCreate--; matching.Clear(); }
            if (matching.Count == 0 && LingerAfterDelete > 0 && _deleted.Any(d => url.Contains($"ep/value eq '{d.Key}'")))
            {
                LingerAfterDelete--;
                matching.AddRange(_deleted.Where(d => url.Contains($"ep/value eq '{d.Key}'")).Select(d => d.Id));
            }
            var hits = matching.Select(i => (JsonNode)new JsonObject { ["id"] = i }).ToArray();
            return Task.FromResult(Json(new JsonObject { ["value"] = new JsonArray(hits) }));
        }
        var id2 = path[(path.LastIndexOf('/') + 1)..];
        if (!Events.TryGetValue(id2, out var ev)) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("{}") });
        if (request.Method == HttpMethod.Delete)
        {
            if (DeleteFails) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            Deletes.Add(id2);
            _deleted.Add((id2, ev.Key));
            Events.Remove(id2);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NoContent));
        }
        if (request.Method == HttpMethod.Get)
        {
            var reply = new JsonObject { ["id"] = id2, ["subject"] = ev.Body["subject"]!.GetValue<string>(), ["isAllDay"] = false };
            var attendees = ev.Body["attendees"]?.DeepClone() ?? new JsonArray();
            if (AddAttendeeOnReadBack) attendees = new JsonArray(new JsonObject { ["emailAddress"] = new JsonObject { ["address"] = "someone@example.com" } });
            reply["attendees"] = attendees;
            reply["isReminderOn"] = ev.Body["isReminderOn"]?.DeepClone();
            reply["reminderMinutesBeforeStart"] = ClampReminderTo is { } clamp ? clamp : ev.Body["reminderMinutesBeforeStart"]?.DeepClone();
            if (url.Contains("$expand=singleValueExtendedProperties"))
                reply["singleValueExtendedProperties"] = new JsonArray(new JsonObject { ["id"] = GraphCalendarSink.ExtendedPropertyId, ["value"] = WrongKeyOnExpand ?? ev.Key });
            return Task.FromResult(Json(reply));
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.MethodNotAllowed));
    }
}

public class CalendarSelfTestTests
{
    private static readonly Uri Base = new("https://graph.microsoft.com/v1.0/");

    private static CalendarSelfTest Make(FakeCalendar calendar, int reminderMinutes = 10080)
    {
        var client = new GraphClient(new HttpClient(calendar) { BaseAddress = Base }, new FakeTokens(), NullLogger<GraphClient>.Instance, (_, _) => Task.CompletedTask);
        var sink = new GraphCalendarSink(client, new InviteesOptions(), NullLogger<GraphCalendarSink>.Instance);
        return new CalendarSelfTest(client, sink, new TestClock(new DateTimeOffset(2026, 12, 30, 0, 0, 0, TimeSpan.Zero)), (_, _) => Task.CompletedTask, reminderMinutes);
    }

    [Fact]
    public async Task A_clean_run_passes_every_step_creates_one_event_without_attendees_and_deletes_it()
    {
        var cal = new FakeCalendar();
        var steps = await Make(cal).RunAsync(null, default);

        steps.ShouldAllBe(s => s.Ok, string.Join("; ", steps.Where(s => !s.Ok).Select(s => $"{s.Name}: {s.Detail}")));
        steps.Count.ShouldBe(7);
        cal.Posts.ShouldBe(1);                    // the second create found the first and did not post
        cal.Deletes.ShouldBe(["evt-1"]);
        cal.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task The_test_event_has_no_attendees_property_and_is_far_in_the_future()
    {
        var cal = new FakeCalendar { DeleteFails = true };   // keep it so the stored body can be inspected
        await Make(cal).RunAsync(null, default);
        var body = cal.Events.Values.Single().Body;

        body.ContainsKey("attendees").ShouldBeFalse();
        body["subject"]!.GetValue<string>().ShouldBe(CalendarSelfTest.Subject);
        DateTime.Parse(body["start"]!["dateTime"]!.GetValue<string>()).ShouldBeGreaterThan(new DateTime(2027, 12, 1));
    }

    [Fact]
    public async Task The_test_event_is_created_with_the_configured_reminder_and_the_calendar_keeping_it_passes()
    {
        var cal = new FakeCalendar { DeleteFails = true };
        var steps = await Make(cal, reminderMinutes: 10080).RunAsync(null, default);

        cal.Events.Values.Single().Body["reminderMinutesBeforeStart"]!.GetValue<int>().ShouldBe(10080);
        steps.Single(s => s.Name.Contains("reminder")).Ok.ShouldBeTrue();
    }

    [Fact]
    public async Task A_calendar_that_changes_the_reminder_fails_the_test_but_the_event_is_still_deleted()
    {
        var cal = new FakeCalendar { ClampReminderTo = 1440 };
        var steps = await Make(cal, reminderMinutes: 10080).RunAsync(null, default);

        var step = steps.Single(s => s.Name.Contains("reminder"));
        step.Ok.ShouldBeFalse();
        step.Detail.ShouldContain("1440");
        cal.Deletes.ShouldBe(["evt-1"]);
        cal.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_read_back_with_an_attendee_fails_the_test_but_the_event_is_still_deleted()
    {
        var cal = new FakeCalendar { AddAttendeeOnReadBack = true };
        var steps = await Make(cal).RunAsync(null, default);

        steps.Single(s => s.Name.StartsWith("The event has no attendees")).Ok.ShouldBeFalse();
        cal.Deletes.ShouldBe(["evt-1"]);
        cal.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_failed_create_is_reported_and_nothing_is_deleted()
    {
        var cal = new FakeCalendar { FailPost = HttpStatusCode.InternalServerError };
        var steps = await Make(cal).RunAsync(null, default);

        steps.Any(s => !s.Ok).ShouldBeTrue();
        steps.ShouldContain(s => s.Name == "A step failed");
        steps.ShouldNotContain(s => s.Name.StartsWith("Delete"));   // nothing was created, so no misleading PASS for a delete
        cal.Deletes.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_refused_permission_is_a_failed_step_with_advice_not_a_crash()
    {
        var cal = new FakeCalendar { FailPost = HttpStatusCode.Forbidden };
        var steps = await Make(cal).RunAsync(null, default);
        var failed = steps.Single(s => s.Name == "A step failed");
        failed.Detail.ShouldContain("Calendars.ReadWrite");
    }

    [Fact]
    public async Task The_created_event_is_deleted_even_when_every_lookup_after_the_create_fails()
    {
        var cal = new FakeCalendar { FilterQueriesFailAfterCreate = true };
        var steps = await Make(cal).RunAsync(null, default);

        cal.Deletes.ShouldBe(["evt-1"]);        // deleted by its id, without any lookup
        cal.Events.ShouldBeEmpty();
        steps.Last().Ok.ShouldBeFalse();         // but the run still reports that the checks could not be completed
        steps.Last().Detail.ShouldContain("1 deleted");
    }

    [Fact]
    public async Task A_short_lag_in_the_filtered_queries_is_waited_out()
    {
        var cal = new FakeCalendar { LagAfterCreate = 2, LingerAfterDelete = 2 };
        var steps = await Make(cal).RunAsync(null, default);
        steps.ShouldAllBe(s => s.Ok, string.Join("; ", steps.Where(s => !s.Ok).Select(s => $"{s.Name}: {s.Detail}")));
    }

    [Fact]
    public async Task A_long_lag_fails_the_find_but_the_event_is_still_removed()
    {
        var cal = new FakeCalendar { LagAfterCreate = 50 };
        var steps = await Make(cal).RunAsync(null, default);
        steps.Single(s => s.Name == "Find it again by its key").Ok.ShouldBeFalse();
        cal.Deletes.ShouldContain("evt-1");
        cal.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_stray_duplicate_that_carries_the_test_key_is_swept_up_too()
    {
        var cal = new FakeCalendar { SpawnDuplicate = true };
        await Make(cal).RunAsync(null, default);
        cal.Deletes.Order().ShouldBe(["evt-1", "stray-1"]);
        cal.Events.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_stray_event_that_does_not_carry_the_test_key_is_never_deleted()
    {
        // The created event is deleted by the id Graph returned. A different event that merely matches the lookup is checked first.
        var cal = new FakeCalendar { SpawnDuplicate = true, WrongKeyOnExpand = "somebody-elses-key" };
        var steps = await Make(cal).RunAsync(null, default);

        cal.Deletes.ShouldBe(["evt-1"]);
        cal.Events.Keys.ShouldBe(["stray-1"]);
        steps.Last().Ok.ShouldBeFalse();
        steps.Last().Detail.ShouldContain("left alone");
    }

    [Fact]
    public async Task A_refused_delete_is_reported_with_how_to_remove_the_event_by_hand()
    {
        var cal = new FakeCalendar { DeleteFails = true };
        var steps = await Make(cal).RunAsync(null, default);

        var last = steps.Last();
        last.Ok.ShouldBeFalse();
        last.Detail.ShouldContain("HTTP 403");
        last.Detail.ShouldContain($"remove it by hand");
        last.Detail.ShouldContain(CalendarSelfTest.Subject);
    }

    [Fact]
    public async Task Steps_are_reported_as_they_happen()
    {
        var seen = new List<string>();
        await Make(new FakeCalendar()).RunAsync(s => seen.Add(s.Name), default);
        seen.First().ShouldBe("No event with the test key exists yet");
        seen.Last().ShouldBe("Delete the test event and confirm it is gone");
    }

    [Fact]
    public void Only_the_self_test_ever_deletes_anything_in_the_calendar()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "MailReminder.slnx"))) dir = dir.Parent;
        var users = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Where(f => File.ReadAllText(f).Contains("DeleteAsync(") || File.ReadAllText(f).Contains("HttpMethod.Delete"))
            .Select(Path.GetFileName).Order().ToList();
        users.ShouldBe(["CalendarSelfTest.cs", "GraphClient.cs"]);
    }

    [Fact]
    public async Task A_successful_delete_with_no_body_is_not_parsed_as_json()
    {
        var h = new RouterHandler().Route("me/events/x", _ => new HttpResponseMessage(HttpStatusCode.NoContent));
        var client = new GraphClient(new HttpClient(h) { BaseAddress = Base }, new FakeTokens(), NullLogger<GraphClient>.Instance, (_, _) => Task.CompletedTask);
        using var doc = await client.DeleteAsync("me/events/x", default);
        h.Messages.Single().Method.ShouldBe(HttpMethod.Delete);
    }
}
