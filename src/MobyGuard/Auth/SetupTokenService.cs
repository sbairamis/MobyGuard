using System.Security.Cryptography;
using System.Text;

namespace MobyGuard.Auth;

public class SetupTokenService(ILogger<SetupTokenService> logger)
{
    /// <summary>
    /// A framed block, so the token stands out among the startup lines. The label sits alone on its line with the
    /// token on the next, so <c>docker compose logs mobyguard | grep -A1 "Setup token"</c> prints just the two.
    /// </summary>
    internal const string SetupTokenMessage =
        "==============================================================\n" +
        "Open the dashboard and enter this token.\n" +
        "It works once, and a restart replaces it.\n" +
        "Setup token:\n" +
        "{SetupToken}\n" +
        "==============================================================";

    private readonly Lock _lock = new();
    private string? _token;

    public string? CurrentToken
    {
        get
        {
            lock (_lock)
            {
                return _token;
            }
        }
    }

    public string EnsureTokenGenerated()
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(_token))
            {
                return _token;
            }

            _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));

            logger.LogInformation(SetupTokenMessage, _token);

            return _token;
        }
    }

    public bool VerifyToken(string? providedToken)
    {
        if (string.IsNullOrWhiteSpace(providedToken))
        {
            return false;
        }

        string? expected;
        lock (_lock)
        {
            expected = _token;
        }

        if (string.IsNullOrEmpty(expected))
        {
            return false;
        }

        var providedBytes = Encoding.UTF8.GetBytes(providedToken.Trim());
        var expectedBytes = Encoding.UTF8.GetBytes(expected);

        return CryptographicOperations.FixedTimeEquals(providedBytes, expectedBytes);
    }

    public void InvalidateToken()
    {
        lock (_lock)
        {
            _token = null;
        }
    }
}
