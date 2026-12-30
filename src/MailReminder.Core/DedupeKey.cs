using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MailReminder.Core;

public static class DedupeKey
{
    /// <summary>SHA-256 hex (lowercase) of the normalised key parts joined by '|'.</summary>
    public static string Compute(ValidatedItem item) => Hash(Parts(item));

    public static string[] Parts(ValidatedItem item)
    {
        var counterparty = Normalise(item.Counterparty);
        if (item.Kind == ItemKind.Appointment)
            return ["appt", counterparty, item.Start!.Value.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)];

        var due = item.DueDate!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var reference = NormaliseReference(item.Reference);
        return reference.Length > 0
            ? ["bill", counterparty, reference, due]
            : ["bill", counterparty, item.Amount?.ToString("0.00", CultureInfo.InvariantCulture) ?? "", due];
    }

    private static string Hash(string[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', parts))));

    private static string Normalise(string? s) => TextNormaliser.Collapse(s).ToLowerInvariant();

    private static string NormaliseReference(string? s) =>
        new(Normalise(s).Where(char.IsLetterOrDigit).ToArray());
}
