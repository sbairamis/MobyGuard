using Microsoft.EntityFrameworkCore;
using MobyGuard.Classes;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;

namespace MobyGuard.Repos;

public partial class RegistryRepository
{
    /// <summary>Pins an account may keep, so the table cannot grow without bound.</summary>
    internal const int MaxPinnedRepositories = 100;

    /// <summary>Pins <paramref name="repository"/> for the caller. Pinning one already pinned changes nothing.</summary>
    public async Task<Result> PinRepository(string repository, int callerId)
    {
        var repoName = repository.Trim().Trim('/');
        if (!RepositoryPatterns.IsValidRepositoryName(repoName))
        {
            return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
        }

        var (user, permissions, isAdmin) = await LoadCallerPermissions(callerId);
        if (user is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
        }

        if (!EvaluateUserRepoPermissions(repoName, isAdmin, permissions).CanPull)
        {
            return Result.Failure(RepositoryStatus.Forbidden, ResponseMessages.RegistryRepositoryAccessDenied);
        }

        var pins = context.PinnedRepositories.Where(p => p.UserId == callerId);
        if (await pins.AnyAsync(p => p.Repository == repoName))
        {
            return Result.Success();
        }

        if (await pins.CountAsync() >= MaxPinnedRepositories)
        {
            return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.TooManyPinnedRepositories);
        }

        var pin = new PinnedRepository { UserId = callerId, Repository = repoName };
        context.PinnedRepositories.Add(pin);
        try
        {
            await context.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // Pinned at the same moment from another tab: the pin is there, which is what was asked.
            context.Entry(pin).State = EntityState.Detached;
            if (!await pins.AsNoTracking().AnyAsync(p => p.Repository == repoName))
            {
                throw;
            }
        }

        return Result.Success();
    }

    /// <summary>Unpins <paramref name="repository"/> for the caller. Unpinning one not pinned changes nothing.</summary>
    public async Task<Result> UnpinRepository(string repository, int callerId)
    {
        var repoName = repository.Trim().Trim('/');
        if (!RepositoryPatterns.IsValidRepositoryName(repoName))
        {
            return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidRepositoryName);
        }

        await context.PinnedRepositories
            .Where(p => p.UserId == callerId && p.Repository == repoName)
            .ExecuteDeleteAsync();

        return Result.Success();
    }
}
