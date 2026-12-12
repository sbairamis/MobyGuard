using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using MobyGuard.Configuration;

namespace MobyGuard.Auth;

/// <summary>
/// Checks the shared secret the registry sends with its notifications, in the X-Registry-Webhook-Secret header or
/// as "Authorization: Bearer &lt;secret&gt;". The comparison takes constant time. While no secret is configured,
/// every notification is refused.
/// </summary>
public class RegistryEventAuthenticator(IOptions<RegistryTokenOptions> options)
{
    public const string SecretHeader = "X-Registry-Webhook-Secret";

    public bool IsAuthorized(HttpRequest request)
    {
        var expectedSecret = options.Value.WebhookSecret;
        var providedSecret = ReadProvidedSecret(request);

        if (string.IsNullOrWhiteSpace(expectedSecret) || string.IsNullOrEmpty(providedSecret))
        {
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expectedSecret),
            Encoding.UTF8.GetBytes(providedSecret));
    }

    private static string? ReadProvidedSecret(HttpRequest request)
    {
        if (request.Headers.TryGetValue(SecretHeader, out var customSecret)
            && !string.IsNullOrWhiteSpace(customSecret))
        {
            return customSecret.ToString().Trim();
        }

        if (request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var raw = authHeader.ToString().Trim();
            if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                return raw["Bearer ".Length..].Trim();
            }
        }

        return null;
    }
}
