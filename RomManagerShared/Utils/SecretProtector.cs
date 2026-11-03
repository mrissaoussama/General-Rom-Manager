using System.Security.Cryptography;
using System.Text;

namespace RomManagerShared.Utils;

/// <summary>
/// Encrypts plugin secrets (API keys) at rest. Windows: DPAPI for the current user, stored as <c>dpapi:&lt;base64&gt;</c>.
/// Other systems have no built-in equivalent; values stay as they are and the settings file is created readable by
/// the user only (see <see cref="WriteFile"/>).
/// </summary>
public static class SecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = "RomManager plugin secret"u8.ToArray();

    public static string Protect(string value)
    {
        if (value.Length == 0 || !OperatingSystem.IsWindows()) return value;
        return Prefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser));
    }

    /// <summary>The plain value; empty when it was encrypted for another user or machine.</summary>
    public static string Unprotect(string stored)
    {
        TryUnprotect(stored, out var value);
        return value;
    }

    /// <summary>
    /// False (and an empty <paramref name="value"/>) when <paramref name="stored"/> was encrypted for another user or
    /// machine: callers keep the stored value instead of overwriting it with the empty one.
    /// </summary>
    public static bool TryUnprotect(string stored, out string value)
    {
        value = "";
        if (!stored.StartsWith(Prefix, StringComparison.Ordinal))
        {
            value = stored;
            return true;
        }
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            value = Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            AppLog.Warn($"[Plugins] a saved secret cannot be decrypted (another user or machine?): {ex.Message}");
            return false;
        }
    }

    /// <summary>On Linux and macOS: owner read/write only (0600).</summary>
    public static void RestrictToUser(string file)
    {
        if (OperatingSystem.IsWindows()) return;
        try { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        catch (Exception ex) { AppLog.Warn($"[Plugins] cannot restrict {file}: {ex.Message}"); }
    }

    /// <summary>
    /// Replaces <paramref name="path"/> atomically (a temp file next to it, then a move). With
    /// <paramref name="userOnly"/> on Linux and macOS the temp file is created with mode 0600, so the content is never
    /// readable by others, not even briefly.
    /// </summary>
    public static void WriteFile(string path, string contents, bool userOnly)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var tmp = path + ".tmp";
        File.Delete(tmp); // UnixCreateMode only applies to a file that is created
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (userOnly && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var stream = new FileStream(tmp, options))
            using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                writer.Write(contents);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        if (userOnly) RestrictToUser(path); // a file that existed before keeps its mode through the move on some systems
    }
}
