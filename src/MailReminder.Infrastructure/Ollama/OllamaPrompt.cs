using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace MailReminder.Infrastructure.Ollama;

/// <summary>Prompt v6 and the user-message format. Bump <see cref="Version"/> whenever the prompt text or schema changes.</summary>
public static partial class OllamaPrompt
{
    public const string Version = "v6";

    private static readonly CultureInfo Au = CultureInfo.GetCultureInfo("en-AU");
    private static readonly Lazy<string> Template = new(() => ReadResource("prompt-v6.txt"));
    private static readonly Lazy<string> SchemaJson = new(() => ReadResource("schema-v6.json"));

    public static string Schema => SchemaJson.Value;

    public static string BuildSystemPrompt(DateOnly today, DateOnly received, IReadOnlyList<string> spouseAliases)
    {
        var aliases = spouseAliases.Count > 0 ? string.Join(", ", spouseAliases) : "partner, spouse";
        var text = DatePlaceholder().Replace(Template.Value, m =>
        {
            var date = m.Groups["name"].Value == "today" ? today : received;
            return date.ToString(m.Groups["fmt"].Value, Au);
        });
        return text.Replace("{spouseAliases}", aliases);
    }

    /// <summary>From/Subject header, body, then attachments, cut at <paramref name="maxInputChars"/> (same cut the validator uses).</summary>
    public static string BuildUserMessage(MailItem mail, int maxInputChars)
    {
        var cut = SourceText.Cut(mail, maxInputChars);
        var sb = new StringBuilder();
        sb.Append("From: ").Append(mail.FromName).Append(" <").Append(mail.FromAddress).Append(">\n");
        sb.Append("Subject: ").Append(mail.Subject).Append("\n\n");
        sb.Append("<email_body>\n").Append(Defang(cut.Body)).Append("\n</email_body>\n");
        foreach (var a in cut.Attachments)
            sb.Append("\n<attachment name=\"").Append(Defang(a.Name).Replace("\"", "'")).Append("\">\n").Append(Defang(a.Text)).Append("\n</attachment>\n");
        return sb.ToString();
    }

    /// <summary>Stops untrusted text closing our delimiters early and posing as instructions outside the block.</summary>
    internal static string Defang(string text) => ClosingTag().Replace(text, "<\\/$1");

    private static string ReadResource(string name)
    {
        using var s = typeof(OllamaPrompt).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Embedded resource '{name}' is missing.");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    [GeneratedRegex(@"</(email_body|attachment)", RegexOptions.IgnoreCase)]
    private static partial Regex ClosingTag();

    [GeneratedRegex(@"\{(?<name>today|received):(?<fmt>[^}]+)\}")]
    private static partial Regex DatePlaceholder();
}
