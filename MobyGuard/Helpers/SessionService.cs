using System.Net;

namespace MobyGuard.Helpers;

/// <summary>
/// Scoped session coordinator managing in-memory active session JTIs and failed sign-ins per client address.
/// </summary>
public class SessionService(SessionCacheService cacheService)
{
    public void StoreActiveAccessToken(int userId, string jti, TimeSpan expiry)
    {
        cacheService.StoreActiveAccessToken(userId, jti, expiry);
    }

    public bool IsAccessTokenActive(int userId, string jti)
    {
        return cacheService.IsAccessTokenActive(userId, jti);
    }

    public void RevokeAccessToken(int userId, string jti)
    {
        cacheService.RevokeAccessToken(userId, jti);
    }

    public void IncreaseClientLoginFailures(IPAddress? clientAddress)
    {
        cacheService.IncreaseClientLoginFailures(clientAddress);
    }

    public bool IsLockedClient(IPAddress? clientAddress)
    {
        return cacheService.IsLockedClient(clientAddress);
    }

    public void RememberSignIn(string username, string password, IPAddress? clientAddress)
    {
        cacheService.RememberSignIn(username, password, clientAddress);
    }

    public bool IsKnownSignIn(string username, string password, IPAddress? clientAddress)
    {
        return cacheService.IsKnownSignIn(username, password, clientAddress);
    }

    public ushort FingerprintSignIn(string username, string password)
    {
        return cacheService.FingerprintSignIn(username, password);
    }

    public void DeleteUserEntries(int userId)
    {
        cacheService.RevokeUserAccessTokens(userId);
    }
}
