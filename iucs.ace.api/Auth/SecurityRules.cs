using System.Net;
using System.Security.Cryptography;
using System.Text;
using iucs.ace.domain.Enums;
using Microsoft.AspNetCore.HttpOverrides;
using IPNetwork = Microsoft.AspNetCore.HttpOverrides.IPNetwork;

namespace iucs.ace.api.Auth
{
    public static class SecurityRules
    {
        /// <summary>For endpoints that return other people's records: the teacher and parent
        /// presets hold some View permissions, so a permission alone is not enough.</summary>
        public const string OfficeRoles =
            $"{nameof(UserRole.Admin)},{nameof(UserRole.SubAdmin)},{nameof(UserRole.AdmissionTeam)}";

        /// <summary>Guest and recorder tokens have no account behind them: they open the classroom
        /// hub only, plus (guest) the class presentation they are watching.</summary>
        public static bool IsAllowedForAccountlessToken(string purpose, string method, PathString path)
        {
            if (path.StartsWithSegments("/hubs/classroom"))
            {
                return true;
            }

            if (purpose != "guest-classroom" || !HttpMethods.IsGet(method)
                || !path.StartsWithSegments("/api/sessions", out var rest))
            {
                return false;
            }

            var parts = (rest.Value ?? string.Empty).Trim('/').Split('/');
            return parts.Length is 2 or 3 && Guid.TryParse(parts[0], out _)
                && parts[1].Equals("presentation", StringComparison.OrdinalIgnoreCase)
                && (parts.Length == 2 || parts[2].Equals("file", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>A startup warning when stored PINs are encrypted with the JWT signing key because
        /// no PinVault:Key is set; null when there is nothing to warn about. Never includes a value.</summary>
        public static string? PinVaultWarning(string? pinVaultKey, bool isDevelopment) =>
            isDevelopment || !string.IsNullOrWhiteSpace(pinVaultKey)
                ? null
                : "PinVault:Key is not set, so stored PINs are encrypted with a key derived from Jwt:SigningKey. "
                    + "Rotating Jwt:SigningKey, or setting a different PinVault:Key later, makes the PINs already stored unreadable "
                    + "(sign-in is not affected; staff must reset a PIN to see it again).";

        /// <summary>Proof that a personal meeting room link came from its owner.</summary>
        public static string PersonalRoomKey(string signingKey, Guid ownerId, string roomId) =>
            Convert.ToHexString(HMACSHA256.HashData(
                Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes($"personal-room:{ownerId}:{roomId}")))[..32];

        public static bool IsPersonalRoomKey(string? key, string signingKey, Guid ownerId, string roomId) =>
            key is not null && CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(key), Encoding.UTF8.GetBytes(PersonalRoomKey(signingKey, ownerId, roomId)));

        /// <summary>X-Forwarded-For/Proto are believed only from ForwardedHeaders:KnownProxies (IPs)
        /// and :KnownNetworks (CIDR). With neither set: loopback and private addresses, which covers
        /// a reverse proxy on the same host or Docker network but no caller on the internet.</summary>
        public static ForwardedHeadersOptions TrustedProxyOptions(IConfiguration configuration)
        {
            var options = new ForwardedHeadersOptions
            {
                ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                ForwardLimit = 1,
            };
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();

            var proxies = configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [];
            var networks = configuration.GetSection("ForwardedHeaders:KnownNetworks").Get<string[]>() ?? [];
            if (proxies.Length == 0 && networks.Length == 0)
            {
                networks = ["127.0.0.0/8", "::1/128", "10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "fc00::/7"];
            }

            foreach (var proxy in proxies)
            {
                options.KnownProxies.Add(IPAddress.Parse(proxy.Trim()));
            }

            foreach (var network in networks)
            {
                var parsed = System.Net.IPNetwork.Parse(network.Trim());
                options.KnownNetworks.Add(new IPNetwork(parsed.BaseAddress, parsed.PrefixLength));
            }

            return options;
        }
    }
}
