using SimpleChat.Networking;

namespace SimpleChat.Tests;

public class AesCipherTests
{
    [Fact]
    public void RoundTrip_EncryptDecrypt_ReturnsOriginal()
    {
        var key = AesCipher.GenerateKey();
        var cipher = new AesCipher(key);
        var plain = "Hello SimpleChat — unicode ✓"u8.ToArray();

        var encrypted = cipher.Encrypt(plain);
        var decrypted = cipher.Decrypt(encrypted);

        Assert.Equal(plain, decrypted);
        Assert.NotEqual(plain, encrypted);
    }

    [Fact]
    public void Encrypt_ProducesDifferentCiphertextEachTime()
    {
        var cipher = new AesCipher(AesCipher.GenerateKey());
        var plain = "same payload"u8.ToArray();

        var a = cipher.Encrypt(plain);
        var b = cipher.Encrypt(plain);

        Assert.NotEqual(a, b);
    }
}
