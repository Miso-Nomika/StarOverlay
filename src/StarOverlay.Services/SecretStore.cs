using System.Security.Cryptography;
using System.Text;

#pragma warning disable CA1416 // DPAPI is Windows only, as is the whole program

namespace StarOverlay.Framework;

/// <summary>
/// Secret settings (an API key) on disk: encrypted with Windows DPAPI for the current Windows user, so the plugin's settings file never holds the plain text
/// and another user (or another PC) cannot read it. (The settings window shows it whole so the user can check it; it is never logged.)
/// </summary>
public static class SecretStore
{
    const string Prefix = "dpapi:";
    static readonly byte[] Entropy = Encoding.UTF8.GetBytes("StarOverlay.Secret");

    /// <summary>The text to store for a secret ("" for an empty one).</summary>
    public static string Protect(string? plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        var sealedBytes = ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(sealedBytes);
    }

    /// <summary>The plain secret of a stored text; "" when there is none or it cannot be opened (another user, another PC, or not encrypted at all).</summary>
    public static string Unprotect(string? stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith(Prefix, StringComparison.Ordinal)) return "";
        try
        {
            return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(stored[Prefix.Length..]), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return "";
        }
    }
}
