namespace EstirahaLibraryCopier.Core.Security;

/// <summary>
/// Encrypts and decrypts user-provided secrets (tokens/passwords/cookies) for local persistence.
/// On Windows, implemented via DPAPI (ProtectedData.Protect with CurrentUser scope).
/// </summary>
public interface ISecretProtector
{
    string Protect(string plaintext);
    string Unprotect(string protectedText);
}

/// <summary>
/// Non-persistent or test-only pass-through protector used in cross-platform unit tests.
/// Production Windows builds use WindowsDpapiSecretProtector.
/// </summary>
public sealed class InMemoryPlainSecretProtector : ISecretProtector
{
    public string Protect(string plaintext) => plaintext ?? string.Empty;
    public string Unprotect(string protectedText) => protectedText ?? string.Empty;
}
