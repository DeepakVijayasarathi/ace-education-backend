using System.Security.Cryptography;
using System.Text;

namespace iucs.ace.application.Common
{
    /// <summary>Ties a login token to the PIN it was issued under, so changing or resetting the
    /// PIN ends older sessions.</summary>
    public static class SessionStamp
    {
        public const string ClaimType = "pinv";

        public static string For(string pinHash) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pinHash)))[..16];
    }
}
