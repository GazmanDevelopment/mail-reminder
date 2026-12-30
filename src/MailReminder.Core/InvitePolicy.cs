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
        if (item.Status != ValidationStatus.Accepted)
            return InviteDecision.None with { WhyNot = [$"Nobody: the item was not accepted (it is {item.Status}), and only accepted items can invite anyone."] };
        // A sender whose DMARC check FAILED is a spoofed From address. It earns nothing, not even a suggestion.
        if (source.SenderAuthenticated == false)
            return InviteDecision.None with { WhyNot = ["Nobody: the sender's DMARC check FAILED, so the From address may be forged. Nothing is invited or suggested."] };
        // An unknown result (not checked, or no DMARC verdict) counts as unverified while RequireAuthenticatedSender is on:
        // everything below that would be an invite becomes, at most, a "Suggested: invite ..." note for the owner.
        // A sender on AuthExemptSenders (an exact address) may also have an unknown result. A FAILED result was refused above, whoever sent it.
        var exempt = source.SenderAuthenticated is null && SenderTrust.IsExactAddress(source.FromAddress, _o.AuthExemptSenders);
        var verified = source.SenderAuthenticated == true || !_o.RequireAuthenticatedSender || exempt;

        var attendees = new List<Attendee>();
        var suggest = false;
        var why = SuggestReason.None;
        var whyNot = new List<string>();
        // Only an unknown result gets here unverified: a failed one returned above, and a pass is verified.
        const string notVerified = "the sender's authentication result is unknown (no DMARC pass was found in the message headers; for mail you send to yourself, the exact address can go in Invitees.AuthExemptSenders)";

        // Spouse, by rule: an Accepted item from a sender on the always-invite list, of an allowed kind.
        // Spouse, by text: Accepted + invite_spouse + evidence in source + trusted sender + kind allowed.
        var spouseConfigured = !string.IsNullOrWhiteSpace(_o.Spouse.Email);
        var kindAllowed = KindAllowed(_o.Spouse.AllowedKinds, item.Kind);
        if (!spouseConfigured) whyNot.Add("Spouse: Invitees.Spouse.Email is not set.");
        else if (!kindAllowed) whyNot.Add($"Spouse: the item is a {item.Kind.ToString().ToLowerInvariant()}, which is not in Invitees.Spouse.AllowedKinds.");
        else if (SenderTrust.IsTrusted(source.FromAddress, _o.Spouse.AlwaysInviteSenders))
        {
            if (verified) attendees.Add(new Attendee(InviteRole.Spouse));
            else { suggest = true; why |= SuggestReason.SenderNotVerified; whyNot.Add($"Spouse: the sender is on AlwaysInviteSenders, but {notVerified}, so she is only suggested."); }
        }
        else if (!item.InviteSpouse) whyNot.Add("Spouse: the model did not ask for her to be invited (invite_spouse was false).");
        else if (!EvidenceInSource(item, source)) whyNot.Add("Spouse: the model asked for her, but the evidence it quoted was not found in the email, so the request was ignored.");
        else
        {
            var trusted = SenderTrust.IsTrusted(source.FromAddress, _o.TrustedSenders);
            if (trusted && verified) attendees.Add(new Attendee(InviteRole.Spouse));
            else
            {
                suggest = true;
                if (!trusted) { why |= SuggestReason.SenderNotTrusted; whyNot.Add("Spouse: the model asked for her, but the sender is not on Invitees.TrustedSenders, so she is only suggested."); }
                if (!verified) { why |= SuggestReason.SenderNotVerified; whyNot.Add($"Spouse: the model asked for her, but {notVerified}, so she is only suggested."); }
            }
        }

        // Work: Accepted appointment overlapping working hours on a working day (local time), from a verified and (by default)
        // trusted sender, because the work calendar gets the real title, time and place of whatever the email said.
        var workSenderOk = !_o.Work.TrustedSendersOnly || SenderTrust.IsTrusted(source.FromAddress, _o.TrustedSenders);
        var workConfigured = !string.IsNullOrWhiteSpace(_o.Work.Email);
        var workKind = item.Kind == ItemKind.Appointment && KindAllowed(_o.Work.AllowedKinds, item.Kind);
        var workHours = workKind && OverlapsWorkingHours(item);
        if (verified && workSenderOk && workConfigured && workKind && workHours)
            attendees.Add(new Attendee(InviteRole.Work));
        else
        {
            if (!workConfigured) whyNot.Add("Work: Invitees.Work.Email is not set.");
            else if (!workKind) whyNot.Add("Work: only appointments go to the work calendar, and Invitees.Work.AllowedKinds must list them.");
            else if (!workHours) whyNot.Add($"Work: the appointment is outside working hours ({_o.Work.WorkingHours.Start} to {_o.Work.WorkingHours.End} on {string.Join(", ", _o.Work.WorkingHours.Days)}).");
            else
            {
                if (!workSenderOk) whyNot.Add("Work: the sender is not on Invitees.TrustedSenders (Work.TrustedSendersOnly is on).");
                if (!verified) whyNot.Add($"Work: {notVerified}.");
            }
        }

        // The exemption mattered only when it was the sole reason the check passed.
        var usedExemption = exempt && _o.RequireAuthenticatedSender && attendees.Count > 0;
        return new InviteDecision(attendees, suggest, why, whyNot, usedExemption);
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
    /// <summary>True when the bare sender address equals one of the listed full addresses. A "@domain" entry never matches here.</summary>
    public static bool IsExactAddress(string? fromAddress, IEnumerable<string> addresses)
    {
        var address = fromAddress?.Trim().ToLowerInvariant();
        if (string.IsNullOrEmpty(address)) return false;
        return IsTrusted(address, addresses.Where(a => !a.TrimStart().StartsWith('@')));
    }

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
