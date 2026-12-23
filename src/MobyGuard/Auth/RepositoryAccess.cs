using MobyGuard.Database.Models;
using MobyGuard.Helpers;

namespace MobyGuard.Auth;

/// <summary>
/// What an account may do on one repository. Permissions only add access: the result combines every permission
/// whose repository pattern matches, and there are no deny rules.
/// </summary>
public readonly record struct RepositoryAccess(bool CanPull, bool CanPush, bool CanDelete)
{
    public static RepositoryAccess Full { get; } = new(true, true, true);

    public static RepositoryAccess For(string repositoryName, IEnumerable<RepositoryPermission> permissions)
    {
        bool canPull = false, canPush = false, canDelete = false;

        foreach (var permission in permissions)
        {
            if (RepositoryPatterns.PatternMatchesRepository(permission.RepositoryPattern, repositoryName))
            {
                canPull |= permission.CanPull;
                canPush |= permission.CanPush;
                canDelete |= permission.CanDelete;
            }
        }

        return new RepositoryAccess(canPull, canPush, canDelete);
    }
}
