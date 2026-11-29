using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;

namespace GhostStage.Core;

/// <summary>
/// Manages a per-session cryptographically random Bearer token stored in %LocalAppData%\GhostStage\auth.token
/// with current-user-only NTFS permissions. Prevents unauthorized local processes or scripts from calling
/// GhostStage's mutating or window-reading APIs without reading the user-scoped token file.
/// </summary>
internal static class LocalAuthToken
{
    public static readonly string TokenFilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GhostStage",
        "auth.token");

    private static string _token = string.Empty;

    public static string CurrentToken => _token;
    public static bool AclRestricted { get; private set; }
    public static string? AclWarning { get; private set; }

    public static string InitializeNewToken()
    {
        byte[] bytes = RandomNumberGenerator.GetBytes(24);
        _token = Convert.ToHexString(bytes).ToLowerInvariant();
        AclRestricted = false;
        AclWarning = null;
        string dir = Path.GetDirectoryName(TokenFilePath)!;
        Directory.CreateDirectory(dir);
        WriteTokenWithAtomicUserAcl(TokenFilePath, _token);
        return _token;
    }

    public static string? ReadTokenFromDisk()
    {
        try
        {
            return File.Exists(TokenFilePath) ? File.ReadAllText(TokenFilePath).Trim() : null;
        }
        catch
        {
            return null;
        }
    }

    public static bool Validate(string? authorizationHeader)
    {
        if (string.IsNullOrEmpty(_token)) return true;
        if (string.IsNullOrWhiteSpace(authorizationHeader)) return false;
        const string prefix = "Bearer ";
        if (!authorizationHeader.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return false;
        string supplied = authorizationHeader[prefix.Length..].Trim();
        return CryptographicOperations.FixedTimeEquals(
            System.Text.Encoding.UTF8.GetBytes(supplied),
            System.Text.Encoding.UTF8.GetBytes(_token));
    }

    private static void WriteTokenWithAtomicUserAcl(string path, string token)
    {
        try
        {
            var sec = new FileSecurity();
            sec.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            var me = WindowsIdentity.GetCurrent().User;
            if (me is not null)
            {
                sec.AddAccessRule(new FileSystemAccessRule(
                    me,
                    FileSystemRights.FullControl,
                    AccessControlType.Allow));
            }
            if (File.Exists(path)) File.Delete(path);
            using var fs = FileSystemAclExtensions.Create(
                new FileInfo(path),
                FileMode.CreateNew,
                FileSystemRights.WriteData | FileSystemRights.ReadData,
                FileShare.None,
                4096,
                FileOptions.None,
                sec);
            byte[] data = System.Text.Encoding.UTF8.GetBytes(token);
            fs.Write(data, 0, data.Length);
            fs.Flush();
            AclRestricted = true;
        }
        catch (Exception ex)
        {
            AclRestricted = false;
            AclWarning = $"Atomic NTFS ACL creation failed (refusing insecure plaintext write): {ex.Message}";
            ActivityLog.Record("Security", "token_acl", false, AclWarning);
            throw new InvalidOperationException(AclWarning, ex);
        }
    }
}
