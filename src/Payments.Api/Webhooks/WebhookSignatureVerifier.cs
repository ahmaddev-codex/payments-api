using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using Payments.Api.Providers;

namespace Payments.Api.Webhooks;

/// <summary>
/// Verifies headers of the form "t=1700000000,v1=hexsignature" where
/// signature = HMAC-SHA256(secret, "{t}.{rawBody}").
/// </summary>
public class WebhookSignatureVerifier(IOptions<PaymentProviderOptions> options, TimeProvider clock)
{
    public const string HeaderName = "X-Provider-Signature";

    public bool IsValid(string? header, string rawBody)
    {
        if (string.IsNullOrWhiteSpace(header) || !TryParse(header, out var timestamp, out var signatures))
        {
            return false;
        }

        // Reject old or future timestamps so a captured request can't be replayed later.
        var age = clock.GetUtcNow().ToUnixTimeSeconds() - timestamp;
        if (Math.Abs(age) > options.Value.WebhookToleranceSeconds)
        {
            return false;
        }

        var signedPayload = Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{rawBody}");

        foreach (var secret in ActiveSecrets())
        {
            var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), signedPayload);
            foreach (var candidate in signatures)
            {
                // Constant-time compare so the check doesn't leak timing information.
                if (candidate.Length == expected.Length && CryptographicOperations.FixedTimeEquals(candidate, expected))
                {
                    return true;
                }
            }
        }

        return false;
    }

    public static string Sign(string secret, long timestamp, string rawBody)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{rawBody}"));
        return $"t={timestamp},v1={Convert.ToHexString(mac).ToLowerInvariant()}";
    }

    private IEnumerable<string> ActiveSecrets()
    {
        if (!string.IsNullOrEmpty(options.Value.WebhookSecret))
        {
            yield return options.Value.WebhookSecret;
        }

        if (!string.IsNullOrEmpty(options.Value.PreviousWebhookSecret))
        {
            yield return options.Value.PreviousWebhookSecret;
        }
    }

    private static bool TryParse(string header, out long timestamp, out List<byte[]> signatures)
    {
        timestamp = 0;
        signatures = [];

        foreach (var part in header.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var kv = part.Split('=', 2);
            if (kv.Length != 2)
            {
                continue;
            }

            if (kv[0] == "t" && long.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out var t))
            {
                timestamp = t;
            }
            else if (kv[0] == "v1")
            {
                try
                {
                    signatures.Add(Convert.FromHexString(kv[1]));
                }
                catch (FormatException)
                {
                    // ignore malformed signature
                }
            }
        }

        return timestamp > 0 && signatures.Count > 0;
    }
}
