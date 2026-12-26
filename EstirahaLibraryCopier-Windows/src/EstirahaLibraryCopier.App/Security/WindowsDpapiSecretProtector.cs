using System.Security.Cryptography;
using System.Text;
using EstirahaLibraryCopier.Core.Security;

namespace EstirahaLibraryCopier.App.Security;

/// <summary>
/// Encrypts user tokens/passwords/cookies locally on Windows using DPAPI (CurrentUser scope).
/// Secrets never leave the user's Windows account profile in plaintext.
/// </summary>
public sealed class WindowsDpapiSecretProtector : ISecretProtector
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("EstirahaLibraryCopier-Windows-DPAPI-v1");

    public string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return string.Empty;

        var raw = Encoding.UTF8.GetBytes(plaintext);
        var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Convert.ToBase64String(encrypted);
    }

    public string Unprotect(string protectedText)
    {
        if (string.IsNullOrEmpty(protectedText))
            return string.Empty;

        var encrypted = Convert.FromBase64String(protectedText);
        var raw = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
        return Encoding.UTF8.GetString(raw);
    }
}
