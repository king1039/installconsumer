using System.Security.Cryptography;

namespace InstallConsumer.Services;

public static class PasswordCredentials
{
    private const int SaltSize = 16;
    private const int HashSize = 32;
    private const int Iterations = 310000;

    public static (string Salt, string Hash) Create(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(SaltSize);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return (Convert.ToBase64String(salt), Convert.ToBase64String(hash));
    }

    public static bool Verify(string password, string saltValue, string hashValue)
    {
        byte[] salt;
        byte[] expectedHash;
        try
        {
            salt = Convert.FromBase64String(saltValue);
            expectedHash = Convert.FromBase64String(hashValue);
        }
        catch (FormatException)
        {
            return false;
        }
        if (salt.Length != SaltSize || expectedHash.Length != HashSize) return false;
        var actualHash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, HashSize);
        return CryptographicOperations.FixedTimeEquals(actualHash, expectedHash);
    }
}
