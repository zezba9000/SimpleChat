using System.Security.Cryptography;

namespace SimpleChat.Networking;

public sealed class AesCipher
{
    private readonly byte[] _key;

    public AesCipher(byte[] key)
    {
        if (key.Length != 32)
            throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(key));
        _key = key;
    }

    public static byte[] GenerateKey() => RandomNumberGenerator.GetBytes(32);

    public byte[] Encrypt(byte[] plain)
    {
        var iv = RandomNumberGenerator.GetBytes(16);
        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var encryptor = aes.CreateEncryptor();
        var cipher = encryptor.TransformFinalBlock(plain, 0, plain.Length);
        var result = new byte[iv.Length + cipher.Length];
        Buffer.BlockCopy(iv, 0, result, 0, iv.Length);
        Buffer.BlockCopy(cipher, 0, result, iv.Length, cipher.Length);
        return result;
    }

    public byte[] Decrypt(byte[] payload)
    {
        if (payload.Length < 17)
            throw new CryptographicException("Encrypted payload too short.");

        var iv = new byte[16];
        Buffer.BlockCopy(payload, 0, iv, 0, 16);
        var cipher = new byte[payload.Length - 16];
        Buffer.BlockCopy(payload, 16, cipher, 0, cipher.Length);

        using var aes = Aes.Create();
        aes.Key = _key;
        aes.IV = iv;
        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;

        using var decryptor = aes.CreateDecryptor();
        return decryptor.TransformFinalBlock(cipher, 0, cipher.Length);
    }
}
