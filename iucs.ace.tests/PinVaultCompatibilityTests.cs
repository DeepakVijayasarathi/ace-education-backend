using System.Security.Cryptography;
using System.Text;
using iucs.ace.application.Common.Options;
using iucs.ace.application.Helper;
using Microsoft.Extensions.Options;
using Xunit;

namespace iucs.ace.tests
{
    public class PinVaultCompatibilityTests
    {
        [Fact]
        public void Values_saved_under_the_original_label_can_still_be_read()
        {
            const string secret = "test-key-test-key-test-key-test-key";
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(secret), 32,
                salt: null, info: Encoding.UTF8.GetBytes("reader-nest/pin-vault/v1"));
            var plain = Encoding.UTF8.GetBytes("4821");
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var cipher = new byte[plain.Length];
            using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plain, cipher, tag);
            var saved = "v1:" + Convert.ToBase64String([.. nonce, .. tag, .. cipher]);

            var vault = new AesGcmPinVault(Options.Create(new PinVaultOptions { Key = secret }));

            Assert.Equal("4821", vault.TryReveal(saved));
        }
    }
}
