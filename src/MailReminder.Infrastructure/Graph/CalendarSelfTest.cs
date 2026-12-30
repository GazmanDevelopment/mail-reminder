using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MailReminder.Infrastructure.Graph;

public sealed record SelfTestStep(string Name, bool Ok, string Detail);

/// <summary>
/// A live check of calendar writes against the real calendar, run by hand (`calendar-selftest --commit`, and only with
/// <c>Worker.DryRun</c> false). It creates ONE harmless event with no attendees, far in the future, and always removes it again:
/// create (with the configured appointment reminder), find it by its key, try to create it again (must not duplicate), read it back
/// (no attendees, and the reminder was stored as asked), delete it, confirm it is gone.
/// It only ever deletes the event it created (by the id Graph returned) and any other event that carries its own random key.
/// </summary>
public sealed class CalendarSelfTest(
    GraphClient graph, GraphCalendarSink sink, TimeProvider clock, Func<TimeSpan, CancellationToken, Task>? delay = null,
    int reminderMinutes = 10080)
{
    public const string Subject = "MailReminder self-test (safe to delete)";
    /// <summary>Graph's filtered queries can lag a write by a moment, so a find or "is it gone" check is repeated a few times before it fails.</summary>
    public const int Polls = 5;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? ((t, ct) => Task.Delay(t, ct));

    public async Task<IReadOnlyList<SelfTestStep>> RunAsync(Action<SelfTestStep>? report, CancellationToken ct)
    {
        var steps = new List<SelfTestStep>();
        void Add(string name, bool ok, string detail)
        {
            var s = new SelfTestStep(name, ok, detail);
            steps.Add(s);
            report?.Invoke(s);
        }

        var key = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("selftest|" + Guid.NewGuid().ToString("N"))));
        var start = clock.GetUtcNow().UtcDateTime.Date.AddDays(400).AddHours(3);   // about 13 months away, 03:00: the event is deleted straight away anyway
        var evt = new ReminderEvent(key, ItemKind.Appointment, Subject, start, start.AddMinutes(15), false, "Australia/Sydney",
            EventShowAs.Free, reminderMinutes, [], "Created and deleted by the MailReminder calendar self-test. Nobody is invited.", null, []);

        string? createdId = null;
        try
        {
            var before = await sink.FindAllByKeyAsync(key, start, 5, ct);
            Add("No event with the test key exists yet", before.Count == 0, $"{before.Count} found");
            if (before.Count != 0) return steps;

            var created = await sink.CreateAsync(evt, ct);
            createdId = created.EventId;
            Add("Create the event", created.Status == CalendarWriteStatus.Created && !string.IsNullOrEmpty(created.EventId), $"status {created.Status}");

            var found = await WaitForCountAsync(key, start, c => c == 1, ct);
            Add("Find it again by its key", found.Count == 1 && found[0] == createdId, $"{found.Count} found");

            var again = await sink.CreateAsync(evt, ct);
            var afterAgain = await WaitForCountAsync(key, start, c => c == 1, ct);
            Add("Creating the same event again does not duplicate it",
                again.Status == CalendarWriteStatus.AlreadyExists && again.EventId == createdId && afterAgain.Count == 1,
                $"status {again.Status}, {afterAgain.Count} event(s) now carry the key");

            using var read = await graph.GetAsync($"me/events/{Uri.EscapeDataString(createdId!)}?$select=subject,attendees,isAllDay,showAs,isReminderOn,reminderMinutesBeforeStart", ct);
            var root = read.RootElement;
            var attendees = root.TryGetProperty("attendees", out var a) && a.ValueKind == JsonValueKind.Array ? a.GetArrayLength() : -1;
            var subject = root.TryGetProperty("subject", out var s) ? s.GetString() : null;
            Add("The event has no attendees, so no invitation was sent", attendees == 0 && subject == Subject, $"{attendees} attendee(s)");

            // Outlook publishes no limit for the reminder, so check on the real calendar that a value like one week is kept as sent.
            var on = root.TryGetProperty("isReminderOn", out var r) && r.ValueKind == JsonValueKind.True;
            var stored = root.TryGetProperty("reminderMinutesBeforeStart", out var m) && m.ValueKind == JsonValueKind.Number && m.TryGetInt32(out var n) ? n : (int?)null;
            Add($"The calendar kept the {reminderMinutes}-minute reminder", on == (reminderMinutes > 0) && (reminderMinutes == 0 || stored == reminderMinutes),
                $"reminder {(on ? "on" : "off")}, {(stored is null ? "no value" : stored + " minutes")} stored");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Add("A step failed", false, Describe(ex));
        }
        finally
        {
            await CleanUpAsync(key, start, createdId, Add);
        }
        return steps;
    }

    /// <summary>
    /// First delete the event Graph told us it created, on its own (nothing else has to work for that). Then sweep for any other event
    /// carrying the test key, for example a duplicate from a retried request, and check its key just before deleting it.
    /// </summary>
    private async Task CleanUpAsync(string key, DateTime start, string? createdId, Action<string, bool, string> add)
    {
        var deleted = 0;
        var problems = new List<string>();
        var none = CancellationToken.None;   // cleanup must finish even if the person pressed Ctrl+C

        if (createdId is not null)
        {
            try { using var _ = await graph.DeleteAsync($"me/events/{Uri.EscapeDataString(createdId)}", none); deleted++; }
            catch (Exception ex) { problems.Add($"deleting the created event failed ({Describe(ex)})"); }
        }

        try
        {
            foreach (var id in await sink.FindAllByKeyAsync(key, start, 10, none))
            {
                if (id == createdId && deleted > 0) continue;   // already deleted, the index may still list it for a moment
                if (!await CarriesKeyAsync(id, key)) { problems.Add("an event that does not carry the test key was left alone"); continue; }
                using var _ = await graph.DeleteAsync($"me/events/{Uri.EscapeDataString(id)}", none);
                deleted++;
            }
        }
        catch (Exception ex) { problems.Add($"the sweep for stray test events failed ({Describe(ex)})"); }

        IReadOnlyList<string> left = [];
        try { left = await WaitForCountAsync(key, start, c => c == 0, none); }
        catch (Exception ex) { problems.Add($"the check that it is gone failed ({Describe(ex)})"); }

        if (createdId is null && deleted == 0 && problems.Count == 0) return;   // nothing was created, so there was nothing to remove
        var ok = problems.Count == 0 && left.Count == 0 && deleted > 0;
        var detail = $"{deleted} deleted, {left.Count} left";
        if (problems.Count > 0 || left.Count > 0) detail += $". Problems: {string.Join("; ", problems)}. If an event titled \"{Subject}\" is still in the calendar, remove it by hand";
        add("Delete the test event and confirm it is gone", ok, detail);
    }

    /// <summary>Looks the key up, repeating a few times while the answer does not satisfy <paramref name="accept"/>.</summary>
    private async Task<IReadOnlyList<string>> WaitForCountAsync(string key, DateTime start, Func<int, bool> accept, CancellationToken ct)
    {
        IReadOnlyList<string> ids = [];
        for (var attempt = 1; attempt <= Polls; attempt++)
        {
            ids = await sink.FindAllByKeyAsync(key, start, 5, ct);
            if (accept(ids.Count) || attempt == Polls) break;
            await _delay(TimeSpan.FromSeconds(2), ct);
        }
        return ids;
    }

    private async Task<bool> CarriesKeyAsync(string id, string key)
    {
        var filter = $"id eq '{GraphCalendarSink.ExtendedPropertyId}'";
        using var doc = await graph.GetAsync($"me/events/{Uri.EscapeDataString(id)}?$select=id&$expand=singleValueExtendedProperties($filter={Uri.EscapeDataString(filter)})", CancellationToken.None);
        if (!doc.RootElement.TryGetProperty("singleValueExtendedProperties", out var props) || props.ValueKind != JsonValueKind.Array) return false;
        return props.EnumerateArray().Any(p => p.TryGetProperty("value", out var v) && v.GetString() == key);
    }

    /// <summary>A short, safe description: an HTTP status or an exception type, never a response body.</summary>
    private static string Describe(Exception ex) => ex switch
    {
        GraphException g => $"HTTP {(int)g.StatusCode}",
        SourceUnauthorizedException => "refused (401/403). Check that Calendars.ReadWrite was consented to: run the sign-in again",
        _ => ex.GetType().Name,
    };
}
