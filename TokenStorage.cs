using System.Security.Cryptography;
using System.Text;

namespace Voxta.DiscordClient;

public interface ITokenStorage
{
    void SaveToken(string token);
    string? RetrieveToken();
}

public class TokenStorage : ITokenStorage
{
    private static readonly string AppDataDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Voxta.DiscordClient");

    private static readonly string TokenFilePath = Path.Combine(AppDataDirectory, "token.dat");

    public void SaveToken(string token)
    {
#if WINDOWS
        Directory.CreateDirectory(AppDataDirectory);

        var encryptedToken = ProtectedData.Protect(
            Encoding.UTF8.GetBytes(token),
            null,
            DataProtectionScope.CurrentUser);

        File.WriteAllBytes(TokenFilePath, encryptedToken);
#else
        // On non-Windows, store in plain text (not ideal but functional)
        Directory.CreateDirectory(AppDataDirectory);
        File.WriteAllText(TokenFilePath, token);
#endif
    }

    public string? RetrieveToken()
    {
#if WINDOWS
        if (!File.Exists(TokenFilePath))
            return null;

        var encryptedToken = File.ReadAllBytes(TokenFilePath);

        var decryptedToken = ProtectedData.Unprotect(
            encryptedToken,
            null,
            DataProtectionScope.CurrentUser);

        return Encoding.UTF8.GetString(decryptedToken);
#else
        if (!File.Exists(TokenFilePath))
            return null;

        return File.ReadAllText(TokenFilePath);
#endif
    }
}
