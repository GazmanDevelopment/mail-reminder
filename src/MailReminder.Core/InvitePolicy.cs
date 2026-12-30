using Microsoft.Extensions.Options;

namespace MailReminder.Core;

/// <summary>Deterministic invite rules. Returns roles only; addresses never leave configuration.</summary>
public sealed class InvitePolicy(IOptions<InviteesOptions> options, IOptions<CalendarOptions> calendar) : IInvitePolicy
{
    private readonly InviteesOptions _o = options.Value;
    private readonly CalendarOptions _c = calendar.Value;   // the same default duration the event itself gets

    public IReadOnlyList<Attendee> Resolve(ValidatedItem item, MailItem source) => Decide(item, source).Attendees;

    public InviteDecision Decide(ValidatedItem item, MailItem source)
    {
        if (item.Status != ValidationStatus.Accepted) return InviteDecision.None;
        // A sender whose DMARC check FAILED is a spoofed From address. It earns nothing, not even a suggestion.
        if (source.SenderAuthenticated == false) return InviteDecision.None;
        // An unknown result (not checked, or no DMARC verdict) counts as unverified while RequireAuthenticatedSender is on:
        // everything below that would be an invite becomes, at most, a "Suggested: invite ..." note for the owner.
        var verified = source.SenderAuthenticated == true || !_o.RequireAuthenticatedSender;

        var attendees = new List<Attendee>();
        var suggest = false;

        // Spouse, by rule: an Accepted item from a sender on the always-invite list, of an allowed kind.
        // Spouse, by text: Accepted + invite_spouse + evidence in source + trusted sender + kind allowed.
        var spouseConfigured = !string.IsNullOrWhiteSpace(_o.Spouse.Email);
        var kindAllowed = KindAllowed(_o.Spouse.AllowedKinds, item.Kind);
        if (spouseConfigured && kindAllowed && SenderTrust.IsTrusted(source.FromAddress, _o.Spouse.AlwaysInviteSenders))
        {
            if (verified) attendees.Add(new Attendee(InviteRole.Spouse)); else suggest = true;
        }
        else if (spouseConfigured && item.InviteSpouse && EvidenceInSource(item, source) && kindAllowed)
        {
            if (SenderTrust.IsTrusted(source.FromAddress, _o.TrustedSenders) && verified) attendees.Add(new Attendee(InviteRole.Spouse));
            else suggest = true;
        }

        // Work: Accepted appointment overlapping working hours on a working day (local time), from a verified and (by default)
        // trusted sender, because the work calendar gets the real title, time and place of whatever the email said.
        var workSenderOk = !_o.Work.TrustedSendersOnly || SenderTrust.IsTrusted(source.FromAddress, _o.TrustedSenders);
        if (verified && workSenderOk && !string.IsNullOrWhiteSpace(_o.Work.Email) && item.Kind == ItemKind.Appointment
            && KindAllowed(_o.Work.AllowedKinds, item.Kind) && OverlapsWorkingHours(item))
            attendees.Add(new Attendee(InviteRole.Work));

        return new InviteDecision(attendees, suggest);
    }

    private static bool EvidenceInSource(ValidatedItem item, MailItem source) =>
        TextNormaliser.ContainsNormalised(SourceText.Full(source), item.InviteEvidence);

    private static bool KindAllowed(List<string> allowed, ItemKind kind) =>
        allowed.Any(k => k.Equals(kind.ToString(), StringComparison.OrdinalIgnoreCase));

    private bool OverlapsWorkingHours(ValidatedItem item)
    {
        var wh = _o.Work.WorkingHours;
        var days = wh.DaySet;
        var start = item.Start!.Value;
        var end = item.End ?? (item.AllDay ? start.AddDays(1) : start.AddMinutes(_c.DefaultAppointmentMinutes));
        for (var day = start.Date; day <= end.Date; day = day.AddDays(1))
        {
            if (!days.Contains(day.DayOfWeek)) continue;
            var windowStart = day + wh.StartTime.ToTimeSpan();
            var windowEnd = day + wh.EndTime.ToTimeSpan();
            if (start < windowEnd && end > windowStart) return true;
        }
        return false;
    }
}

public static class SenderTrust
{
    /// <summary>
    /// Matches the bare sender address against trusted entries: "@domain" matches that exact domain,
    /// anything else must equal the full address. Display names are never consulted.
    /// </summary>
    public static bool IsTrusted(string? fromAddress, IEnumerable<string> trusted)
    {
        var address = fromAddress?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(address) || address.Any(c => char.IsWhiteSpace(c) || c is '<' or '>' or ',' or ';')) return false;
        var at = address.IndexOf('@');
        if (at <= 0 || at != address.LastIndexOf('@') || at == address.Length - 1) return false;
        var domain = address[(at + 1)..];

        foreach (var raw in trusted)
        {
            var t = raw.Trim().ToLowerInvariant();
            if (t.Length == 0) continue;
            if (t.StartsWith('@') ? domain == t[1..] : address == t) return true;
        }
        return false;
    }
}
