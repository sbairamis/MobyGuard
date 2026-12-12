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
/// Applies the sign-in lockout and counts failures; clearing the count after a successful sign-in is left to the
/// caller, which may still refuse the account for its own reasons.
/// </summary>
public class CredentialVerifier(DatabaseContext context, SessionService sessionService)
{
    public async Task<Result<User>> VerifyAsync(string username, string password, IPAddress? clientAddress)
    {
        var user = await context.Users
            .Include(u => u.UserType)
            .FirstOrDefaultAsync(u => u.Username == username);

        if (user is null)
        {
            if (sessionService.IsLockedUnknownUser(username, clientAddress))
            {
                return Result<User>.Failure(RepositoryStatus.TooManyRequests, ResponseMessages.TooManyRequests);
            }

            // Spend the same time as a real check so a response time does not reveal whether the account exists.
            PasswordHasher.VerifyDummy(password);
            sessionService.IncreaseUnknownUserLoginRetries(username, clientAddress);

            return Result<User>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidCredentials);
        }

        if (sessionService.IsLockedUser(user.Id, clientAddress))
        {
            return Result<User>.Failure(RepositoryStatus.TooManyRequests, ResponseMessages.TooManyRequests);
        }

        if (!PasswordHasher.Verify(password, user.Salt, user.Password))
        {
            sessionService.IncreaseUserLoginRetries(user.Id, clientAddress);

            return Result<User>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidCredentials);
        }

        if (!user.IsActive)
        {
            return Result<User>.Failure(RepositoryStatus.Forbidden, ResponseMessages.UserIsInactive);
        }

        return Result<User>.Success(user);
    }
}
