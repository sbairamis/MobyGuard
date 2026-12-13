using System.Net;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;

namespace MobyGuard.Auth;

/// <summary>
/// Checks a username and password for both ways of signing in: the web dashboard and <c>docker login</c>.
/// Applies the sign-in lockouts, counts failures and remembers from where an account signed in.
/// <para>A client must not learn whether an account exists before it knows the password. For an existing and an
/// unknown name the answers, the lockouts and the work done are therefore the same.</para>
/// </summary>
public class CredentialVerifier(
    DatabaseContext context,
    SessionService sessionService,
    PasswordHasher passwordHasher,
    PasswordCheckLimiter passwordCheckLimiter,
    SignInLockout lockout,
    KnownClientService knownClients)
{
    public async Task<Result<User>> VerifyAsync(string username, string password, IPAddress? clientAddress)
    {
        // Several people and CI jobs can share one address. Somebody else's failures must not stop a sign-in that
        // worked from it before.
        var device = await knownClients.FindDeviceAsync(username);
        var knownSignIn = sessionService.IsKnownSignIn(username, password, clientAddress)
                          || (device is not null && !lockout.IsLocked(username, device));

        if (!knownSignIn && sessionService.IsLockedClient(clientAddress))
        {
            return Result<User>.Failure(RepositoryStatus.TooManyRequests, ResponseMessages.TooManyRequests);
        }

        using var turn = await passwordCheckLimiter.WaitForTurnAsync(clientAddress, knownSignIn);

        // Asks again, because checks that were ahead in the queue may have used up the limit.
        if (!turn.IsAcquired || (!knownSignIn && sessionService.IsLockedClient(clientAddress)))
        {
            return Result<User>.Failure(RepositoryStatus.TooManyRequests, ResponseMessages.TooManyRequests);
        }

        var knownClient = device ?? await knownClients.FindInNetworkAsync(username, clientAddress);

        var user = await context.Users
            .Include(u => u.UserType)
            .FirstOrDefaultAsync(u => u.Username == username);

        using var attempt = lockout.TryStart(username, knownClient);
        if (attempt is null)
        {
            return Result<User>.Failure(RepositoryStatus.TooManyRequests, ResponseMessages.TooManyRequests);
        }

        if (user is null)
        {
            // Spend the same time as a real check so a response time does not reveal whether the account exists.
            passwordHasher.VerifyPlaceholder(password);
        }

        if (user is null || !passwordHasher.Verify(password, user.Password))
        {
            attempt.Fail(sessionService.FingerprintSignIn(username, password));
            sessionService.IncreaseClientLoginFailures(clientAddress);

            return Result<User>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidCredentials);
        }

        if (!user.IsActive)
        {
            return Result<User>.Failure(RepositoryStatus.Forbidden, ResponseMessages.UserIsInactive);
        }

        sessionService.RememberSignIn(username, password, clientAddress);
        await knownClients.RememberNetworkAsync(user.Id, clientAddress);

        return Result<User>.Success(user);
    }
}
