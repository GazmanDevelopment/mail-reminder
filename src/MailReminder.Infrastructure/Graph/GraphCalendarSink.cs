using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;

namespace MailReminder.Infrastructure.Graph;

/// <summary>Stands in when no Microsoft account is configured. It can never be reached in live mode, because option validation forbids that.</summary>
public sealed class DisabledCalendarSink : ICalendarSink
{
    public Task<CalendarWriteResult> CreateAsync(ReminderEvent evt, CancellationToken ct) =>
        throw new InvalidOperationException("No calendar account is configured, so nothing can be written.");

    public Task<IReadOnlyList<ExistingEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ExistingEvent>>([]);
}

/// <summary>
/// Creates reminder events in the signed-in user's default Outlook calendar, idempotently:
/// <list type="number">
/// <item>look for an existing event that carries this dedupe key in a single-value extended property (this also covers a lost or restored database);</item>
/// <item>otherwise create it with <c>transactionId</c> set to the key, so Graph itself drops a retried POST, and with the same extended property.</item>
/// </list>
/// The database check that comes before step 1 lives in the pipeline.
/// <para>
/// Attendees are the one thing here that reaches other people (creating an event with attendees makes Graph email them an
/// invitation). The event carries roles only. This class turns a role into an address from the <c>Invitees</c> configuration,
/// and from nowhere else: no address in the event, the extracted data or the email can become an attendee.
/// </para>
/// </summary>
public sealed class GraphCalendarSink(GraphClient graph, InviteesOptions invitees, ILogger<GraphCalendarSink> log) : ICalendarSink
{
    /// <summary>Fixed for this app: events created by it carry this named property, which holds the dedupe key. Never change it.</summary>
    public const string ExtendedPropertyGuid = "217775db-34d3-4bd1-824a-e211691dbe21";
    public const string ExtendedPropertyName = "MailReminderKey";
    public static readonly string ExtendedPropertyId = $"String {{{ExtendedPropertyGuid}}} Name {ExtendedPropertyName}";

    /// <summary>Half-width of the window around the event date in which a key is searched for.</summary>
    public const int LookupWindowDays = 7;

    public async Task<CalendarWriteResult> CreateAsync(ReminderEvent evt, CancellationToken ct)
    {
        // Built first: a role with no configured address fails here, before anything is sent anywhere.
        var payload = BuildPayload(evt, invitees);

        try
        {
            if (await FindByKeyAsync(evt.DedupeKey, evt.Start, ct) is { } existing)
            {
                log.LogInformation("Event for key {Key} already exists, not creating another", evt.DedupeKey[..8]);
                return new CalendarWriteResult(CalendarWriteStatus.AlreadyExists, existing);
            }

            using var created = await graph.PostJsonAsync("me/events", payload.ToJsonString(), ct);
            var id = created.RootElement.TryGetProperty("id", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            if (string.IsNullOrEmpty(id)) throw new CalendarWriteException("Graph created an event but returned no id.", transient: false);
            log.LogInformation("Created {Kind} event for key {Key} with {Attendees} attendee(s)", evt.Kind, evt.DedupeKey[..8], evt.Attendees.Count);
            return new CalendarWriteResult(CalendarWriteStatus.Created, id);
        }
        catch (GraphException ex) when (ex.StatusCode == HttpStatusCode.Forbidden)
        {
            // Not this message's fault: the calendar permission was not granted, or the account has no calendar access.
            // The account stops and alerts, and the message is not parked.
            throw new SourceUnauthorizedException(graph.AccountId,
                "The calendar refused the request (HTTP 403). Check that the Calendars.ReadWrite permission was consented to for this account.");
        }
        catch (GraphException ex)
        {
            var transient = ex.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                or HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout;
            throw new CalendarWriteException($"The calendar refused the request (HTTP {(int)ex.StatusCode}).", transient, ex);
        }
        catch (HttpRequestException ex)
        {
            throw new CalendarWriteException("Cannot reach the calendar service.", transient: true, ex);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new CalendarWriteException("The calendar service did not answer in time.", transient: true, ex);
        }
    }

    /// <summary>
    /// Read-only: the id and subject of the events in the default calendar between two instants. Used to notice an appointment that is already
    /// there, whoever put it there. Cancelled events are left out. At most 50 are returned: the window is minutes wide.
    /// </summary>
    public async Task<IReadOnlyList<ExistingEvent>> ListEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken ct)
    {
        const string format = "yyyy-MM-dd'T'HH:mm:ss'Z'";
        var path = $"me/calendarView?startDateTime={from.UtcDateTime.ToString(format, System.Globalization.CultureInfo.InvariantCulture)}"
                 + $"&endDateTime={to.UtcDateTime.ToString(format, System.Globalization.CultureInfo.InvariantCulture)}&$select=id,subject,isCancelled&$top=50"
                 + $"&$expand=singleValueExtendedProperties($filter=id eq '{ExtendedPropertyId}')";
        using var doc = await graph.GetAsync(path, ct);
        var events = new List<ExistingEvent>();
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array) return events;
        foreach (var e in value.EnumerateArray())
        {
            if (e.TryGetProperty("isCancelled", out var c) && c.ValueKind == JsonValueKind.True) continue;
            if (e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { Length: > 0 } s)
            {
                string? key = null;
                if (e.TryGetProperty("singleValueExtendedProperties", out var props) && props.ValueKind == JsonValueKind.Array)
                    key = props.EnumerateArray().Select(p => p.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null).FirstOrDefault(v => v is not null);
                events.Add(new ExistingEvent(s, e.TryGetProperty("subject", out var subj) && subj.ValueKind == JsonValueKind.String ? subj.GetString() ?? "" : "", key));
            }
        }
        return events;
    }

    /// <summary>Read-only: the id of an existing event carrying this key near this date, or null.</summary>
    public async Task<string?> FindByKeyAsync(string key, DateTime eventStartLocal, CancellationToken ct) =>
        (await FindAllByKeyAsync(key, eventStartLocal, 1, ct)).FirstOrDefault();

    /// <summary>Read-only: up to <paramref name="top"/> ids of events carrying this key near this date.</summary>
    internal async Task<IReadOnlyList<string>> FindAllByKeyAsync(string key, DateTime eventStartLocal, int top, CancellationToken ct)
    {
        var from = eventStartLocal.AddDays(-LookupWindowDays).ToString("yyyy-MM-dd'T'00:00:00", System.Globalization.CultureInfo.InvariantCulture);
        var to = eventStartLocal.AddDays(LookupWindowDays + 1).ToString("yyyy-MM-dd'T'00:00:00", System.Globalization.CultureInfo.InvariantCulture);
        var filter = $"singleValueExtendedProperties/any(ep: ep/id eq '{ExtendedPropertyId}' and ep/value eq '{key.Replace("'", "''")}')"
                   + $" and start/dateTime ge '{from}' and start/dateTime lt '{to}'";
        using var doc = await graph.GetAsync($"me/events?$filter={Uri.EscapeDataString(filter)}&$select=id&$top={top}", ct);
        var ids = new List<string>();
        if (!doc.RootElement.TryGetProperty("value", out var value) || value.ValueKind != JsonValueKind.Array) return ids;
        foreach (var e in value.EnumerateArray())
            if (e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String && id.GetString() is { } s) ids.Add(s);
        return ids;
    }

    internal static JsonObject BuildPayload(ReminderEvent evt, InviteesOptions invitees)
    {
        const string format = "yyyy-MM-dd'T'HH:mm:ss.0000000";
        var tz = GraphTimeZone(evt.TimeZone);
        var payload = new JsonObject
        {
            ["subject"] = evt.Subject,
            ["body"] = new JsonObject { ["contentType"] = "text", ["content"] = evt.Body },
            ["start"] = new JsonObject { ["dateTime"] = evt.Start.ToString(format, System.Globalization.CultureInfo.InvariantCulture), ["timeZone"] = tz },
            ["end"] = new JsonObject { ["dateTime"] = evt.End.ToString(format, System.Globalization.CultureInfo.InvariantCulture), ["timeZone"] = tz },
            ["isAllDay"] = evt.IsAllDay,
            ["showAs"] = evt.ShowAs == EventShowAs.Free ? "free" : "busy",
            ["isReminderOn"] = evt.ReminderOn,
            ["reminderMinutesBeforeStart"] = evt.ReminderMinutesBeforeStart,
            ["categories"] = new JsonArray(evt.Categories.Select(c => (JsonNode)JsonValue.Create(c)!).ToArray()),
            ["transactionId"] = evt.DedupeKey,
            ["singleValueExtendedProperties"] = new JsonArray(new JsonObject { ["id"] = ExtendedPropertyId, ["value"] = evt.DedupeKey }),
        };
        if (!string.IsNullOrWhiteSpace(evt.Location)) payload["location"] = new JsonObject { ["displayName"] = evt.Location };

        var roles = evt.Attendees.Select(a => a.Role).Distinct().ToList();
        if (roles.Count > 0)
        {
            payload["attendees"] = new JsonArray(roles.Select(r => (JsonNode)new JsonObject
            {
                ["emailAddress"] = new JsonObject { ["address"] = AddressFor(r, invitees) },
                ["type"] = "required",
            }).ToArray());
            // One flag covers the whole event: ask for a response if any invited role should give one.
            payload["responseRequested"] = roles.Any(r => ResponseRequestedFor(r, invitees));
        }
        return payload;   // with no roles there is deliberately no "attendees" property at all
    }

    /// <summary>The only place a role becomes an address, and the address comes from configuration.</summary>
    internal static string AddressFor(InviteRole role, InviteesOptions invitees)
    {
        var address = role switch { InviteRole.Spouse => invitees.Spouse.Email, InviteRole.Work => invitees.Work.Email, _ => "" };
        return string.IsNullOrWhiteSpace(address)
            ? throw new InvalidOperationException($"No address is configured for the {role} role, so it cannot be invited.")
            : address.Trim();
    }

    private static bool ResponseRequestedFor(InviteRole role, InviteesOptions invitees) =>
        role switch { InviteRole.Spouse => invitees.Spouse.ResponseRequested, InviteRole.Work => invitees.Work.ResponseRequested, _ => false };

    /// <summary>Graph accepts Windows zone names everywhere. IANA ids such as Australia/Sydney are converted where the runtime can.</summary>
    internal static string GraphTimeZone(string ianaOrWindows) =>
        TimeZoneInfo.TryConvertIanaIdToWindowsId(ianaOrWindows, out var windows) && !string.IsNullOrEmpty(windows) ? windows : ianaOrWindows;
}
