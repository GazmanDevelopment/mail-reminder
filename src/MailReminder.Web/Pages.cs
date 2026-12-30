using System.Globalization;
using System.Net;
using System.Text;
using Microsoft.Extensions.Options;

namespace MailReminder.Web;

/// <summary>Where "Open email" goes. Built only from the account's configuration and the message id: fixed hosts, encoded ids.</summary>
public sealed class MailLinks(IOptions<AccountsOptions> accounts)
{
    public string? For(string accountId, string messageId)
    {
        var a = accounts.Value;
        var ms = a.Microsoft.FirstOrDefault(m => string.Equals(m.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (ms is not null)
        {
            var host = string.IsNullOrWhiteSpace(ms.TenantId) ? "outlook.live.com" : "outlook.office.com";
            return $"https://{host}/owa/?ItemID={Uri.EscapeDataString(messageId)}&exvsurl=1&viewmodel=ReadMessageItem";
        }
        var gm = a.Gmail.FirstOrDefault(g => string.Equals(g.Id, accountId, StringComparison.OrdinalIgnoreCase));
        if (gm is not null && gm.Mode.Equals("Api", StringComparison.OrdinalIgnoreCase))
            return $"https://mail.google.com/mail/u/{Uri.EscapeDataString(gm.Address)}/#all/{Uri.EscapeDataString(messageId)}";
        return null;   // IMAP ids are not addresses a browser can open
    }
}

public sealed record MessagesView(
    IReadOnlyList<MessageLogRow> Rows, int Total, DateOnly From, DateOnly To, int Page, int PageCount, int PageSize,
    TimeZoneInfo TimeZone, MailLinks Links);

/// <summary>
/// All HTML is built here and every value that did not come from a constant goes through <see cref="Enc"/>. Email-derived text (the
/// model's output, domains) is untrusted. There is no script on any page; the one style block carries the response's nonce.
/// </summary>
public static class Pages
{
    private static string Enc(string? s) => WebUtility.HtmlEncode(s ?? "");

    private const string Css = """
        body{font:15px/1.4 system-ui,sans-serif;margin:0;background:#f5f6f8;color:#1b1f24}
        main{max-width:1200px;margin:0 auto;padding:16px}
        h1{font-size:20px;margin:0}
        header{display:flex;justify-content:space-between;align-items:center;margin-bottom:12px}
        form.inline{display:inline}
        .bar{background:#fff;border:1px solid #d8dce1;border-radius:6px;padding:10px 12px;margin-bottom:12px}
        label{margin-right:8px}
        input,button{font:inherit;padding:5px 8px}
        table{width:100%;border-collapse:collapse;background:#fff;border:1px solid #d8dce1}
        th,td{text-align:left;padding:7px 9px;border-bottom:1px solid #e6e9ed;vertical-align:top}
        th{background:#eef0f3;font-size:13px}
        .badge{display:inline-block;padding:1px 8px;border-radius:10px;font-size:12px;white-space:nowrap}
        .EventCreated{background:#d9f2df;color:#14532d}.NothingToDo{background:#e6e9ed;color:#374151}
        .NeedsYou{background:#fdecc8;color:#7a4b00}.Failed{background:#fbd5d5;color:#7f1d1d}.Shadow{background:#d8e7fb;color:#1e3a8a}
        .yes{color:#14532d;font-weight:600}.no{color:#7a4b00}.check{color:#374151}
        .muted{color:#6b7280;font-size:13px}.err{color:#7f1d1d;margin:8px 0}
        .login{max-width:340px;margin:12vh auto}
        @media(max-width:700px){th:nth-child(2),td:nth-child(2),th:nth-child(3),td:nth-child(3){display:none}}
        """;

    private static string Shell(string title, string nonce, string body) =>
        $"""
        <!doctype html>
        <html lang="en-AU"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1">
        <meta name="robots" content="noindex"><title>{Enc(title)}</title><style nonce="{Enc(nonce)}">{Css}</style></head>
        <body><main>{body}</main></body></html>
        """;

    public static string Login(string nonce, string? error) =>
        Shell("Mail reminder", nonce,
            $"""
            <div class="bar login"><h1>Mail reminder</h1>
            <form method="post" action="/login">
            <p><label for="p">Passphrase</label><br><input id="p" name="passphrase" type="password" autocomplete="current-password" autofocus required maxlength="{PassphraseCheck.MaxInputLength}"></p>
            {(error is null ? "" : $"<p class=\"err\">{Enc(error)}</p>")}
            <button type="submit">Sign in</button></form></div>
            """);

    public static string Messages(MessagesView v, string nonce)
    {
        var sb = new StringBuilder();
        sb.Append("<header><h1>Processed mail</h1><form class=\"inline\" method=\"post\" action=\"/logout\"><button type=\"submit\">Sign out</button></form></header>");
        sb.Append($"<form class=\"bar\" method=\"get\" action=\"/\"><label for=\"from\">From</label><input id=\"from\" name=\"from\" type=\"date\" value=\"{Iso(v.From)}\">");
        sb.Append($"<label for=\"to\">To</label><input id=\"to\" name=\"to\" type=\"date\" value=\"{Iso(v.To)}\"> <button type=\"submit\">Show</button></form>");
        sb.Append($"<p class=\"muted\">{v.Total.ToString(CultureInfo.InvariantCulture)} email{(v.Total == 1 ? "" : "s")} received {Fmt(v.From)} to {Fmt(v.To)}. ")
          .Append("\"Safe to archive\": the app made an event from everything it found. \"Glance first\": it found nothing in the email, so archive it only if it is not a bill or appointment. \"Keep for now\": something is waiting on you, or no event exists yet. This is advice only: the page cannot change your mail.</p>");

        if (v.Rows.Count == 0) sb.Append("<p>Nothing in this range.</p>");
        else
        {
            sb.Append("<table><thead><tr><th>Received</th><th>Account</th><th>Sender</th><th>Status</th><th>What it found</th><th>Archive?</th><th></th></tr></thead><tbody>");
            foreach (var row in v.Rows) AppendRow(sb, row, v);
            sb.Append("</tbody></table>");
            AppendPager(sb, v);
        }
        return Shell("Processed mail", nonce, sb.ToString());
    }

    private static void AppendRow(StringBuilder sb, MessageLogRow row, MessagesView v)
    {
        var received = TimeZoneInfo.ConvertTime(row.ReceivedAt, v.TimeZone).ToString("dd/MM/yyyy HH:mm", CultureInfo.InvariantCulture);
        var group = MessageStatus.Group(row.Outcome);
        var advice = MessageStatus.Advice(row);
        var link = v.Links.For(row.AccountId, row.MessageId);

        sb.Append("<tr><td>").Append(Enc(received)).Append("</td><td>").Append(Enc(row.AccountId)).Append("</td><td>")
          .Append(row.SenderDomain is null ? "<span class=\"muted\">not recorded</span>" : Enc(row.SenderDomain)).Append("</td><td>")
          .Append($"<span class=\"badge {group}\">{Enc(MessageStatus.Label(row.Outcome, row.Attempts))}</span></td><td>");
        if (row.Items.Count == 0) sb.Append("<span class=\"muted\">-</span>");
        foreach (var item in row.Items)
        {
            var parts = new[] { item.Counterparty, item.Kind, item.Amount, item.Date }.Where(p => !string.IsNullOrEmpty(p));
            sb.Append("<div>").Append(Enc(string.Join(" · ", parts)));
            if (item.Validation != ValidationStatus.Accepted) sb.Append(" <span class=\"muted\">(").Append(Enc(item.Validation.ToString().ToLowerInvariant())).Append(")</span>");
            sb.Append("</div>");
        }
        sb.Append("</td><td>").Append(advice switch
          {
              ArchiveAdvice.Safe => "<span class=\"yes\">Safe to archive</span>",
              ArchiveAdvice.CheckFirst => "<span class=\"check\">Glance first: nothing found</span>",
              _ => "<span class=\"no\">Keep for now</span>",
          }).Append("</td><td>");
        if (link is not null) sb.Append("<a href=\"").Append(Enc(link)).Append("\" target=\"_blank\" rel=\"noopener noreferrer\">Open email</a>");
        sb.Append("</td></tr>");
    }

    private static void AppendPager(StringBuilder sb, MessagesView v)
    {
        if (v.PageCount <= 1) return;
        string Href(int page) => $"/?from={Iso(v.From)}&amp;to={Iso(v.To)}&amp;page={page.ToString(CultureInfo.InvariantCulture)}";
        sb.Append("<p>");
        if (v.Page > 1) sb.Append($"<a href=\"{Href(v.Page - 1)}\">Newer</a> ");
        sb.Append($"Page {v.Page.ToString(CultureInfo.InvariantCulture)} of {v.PageCount.ToString(CultureInfo.InvariantCulture)}");
        if (v.Page < v.PageCount) sb.Append($" <a href=\"{Href(v.Page + 1)}\">Older</a>");
        sb.Append("</p>");
    }

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Fmt(DateOnly d) => d.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
}
