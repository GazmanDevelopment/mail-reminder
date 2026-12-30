using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;

namespace MailReminder.Infrastructure.Graph;

/// <summary>
/// The MSAL token cache for one account, encrypted with ASP.NET Core Data Protection and written atomically.
/// If the key ring is lost the file can no longer be read, which looks like "sign in again", not a crash.
/// </summary>
public sealed class TokenCacheFile(string path, IDataProtector protector)
{
    private readonly object _lock = new();

    public string Path { get; } = path;

    public byte[]? Read()
    {
        lock (_lock)
        {
            if (!File.Exists(Path)) return null;
            try { return protector.Unprotect(File.ReadAllBytes(Path)); }
            catch (CryptographicException) { return null; }
        }
    }

    public void Write(byte[] data)
    {
        lock (_lock)
        {
            var dir = System.IO.Path.GetDirectoryName(Path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = Path + ".tmp";
            // Created owner-only from the first byte on Linux, not chmod-ed afterwards.
            var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var fs = new FileStream(tmp, options)) fs.Write(protector.Protect(data));
            File.Move(tmp, Path, overwrite: true);
        }
    }
}
