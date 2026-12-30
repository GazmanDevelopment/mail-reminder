namespace MailReminder.Infrastructure;

/// <summary>Secrets are files in one folder. Names are plain file names: no paths, so no escaping the folder.</summary>
public sealed class FileSecretProvider(string directory) : ISecretProvider
{
    public string? Get(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name != Path.GetFileName(name) || name is "." or "..")
            throw new ArgumentException("A secret name must be a plain file name.", nameof(name));
        var path = Path.Combine(directory, name);
        return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
    }
}
