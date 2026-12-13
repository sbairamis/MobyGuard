using System.Linq.Expressions;
using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Auth;
using MobyGuard.Classes;
using MobyGuard.Database.Context;
using MobyGuard.Database.Dtos.UserDtos;
using MobyGuard.Database.Models;
using MobyGuard.Enumerators;
using MobyGuard.Global;
using MobyGuard.Helpers;
using MobyGuard.Pagination;
using MobyGuard.Services;

namespace MobyGuard.Repos;

public partial class UserRepository(
    DatabaseContext context,
    IHttpContextAccessor httpContextAccessor,
    SessionService sessionService,
    CredentialVerifier credentialVerifier,
    PasswordHasher passwordHasher,
    SetupTokenService setupTokenService,
    AuditService audit,
    TimeProvider timeProvider)
{
    private const int RootAdminUserId = 1;

    /// <summary>
    /// Held while an account is changed and its sessions are ended, and while a session is started. Checking a
    /// password takes long enough for an administrator to change the account meanwhile, so whoever starts a session
    /// reads the account again under this lock (<see cref="ReadVerifiedAccountAsync"/>).
    /// </summary>
    private static readonly SemaphoreSlim UserMutationLock = new(1, 1);
    private static readonly HashSet<string> ReservedUsernames = new(StringComparer.OrdinalIgnoreCase)
    {
        RegistryRepository.InternalRegistryActor,
        "system",
        "anonymous"
    };

    [GeneratedRegex(@"^[a-zA-Z0-9][a-zA-Z0-9._-]{1,63}$", RegexOptions.Compiled)]
    private static partial Regex UsernameRegex();

    public static bool IsValidUsername(string? username)
        => !string.IsNullOrWhiteSpace(username)
           && UsernameRegex().IsMatch(username)
           && !ReservedUsernames.Contains(username);

    private async Task<bool> IsUsernameTakenAsync(string normalizedUsername, int? excludeUserId = null)
    {
        var normalizedLower = normalizedUsername.ToLowerInvariant();
        return excludeUserId.HasValue
            ? await context.Users.AnyAsync(u => u.Id != excludeUserId.Value && u.Username.ToLower() == normalizedLower)
            : await context.Users.AnyAsync(u => u.Username.ToLower() == normalizedLower);
    }

    public async Task<Result<SetupStatusDto>> GetSetupStatus()
    {
        var hasUsers = await context.Users.AnyAsync();
        if (!hasUsers)
        {
            setupTokenService.EnsureTokenGenerated();
        }
        else
        {
            setupTokenService.InvalidateToken();
        }

        return Result<SetupStatusDto>.Success(new SetupStatusDto
        {
            SetupRequired = !hasUsers,
            ApiVersion = Variables.AppVersion
        });
    }

    public async Task<Result> VerifySetupToken(VerifySetupTokenDto dto)
    {
        if (await context.Users.AnyAsync())
        {
            setupTokenService.InvalidateToken();
            return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.SetupAlreadyCompleted);
        }

        setupTokenService.EnsureTokenGenerated();

        if (!setupTokenService.VerifyToken(dto.SetupToken))
        {
            return Result.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidSetupToken);
        }

        return Result.Success();
    }

    public async Task<Result<LoginResponseDto>> SetupInitialAdmin(SetupAdminDto dto)
    {
        var normalizedUsername = dto.Username?.Trim() ?? string.Empty;

        await UserMutationLock.WaitAsync();
        try
        {
            await using var transaction = await context.Database.BeginTransactionAsync();

            if (await context.Users.AnyAsync())
            {
                setupTokenService.InvalidateToken();
                return Result<LoginResponseDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.SetupAlreadyCompleted);
            }

            setupTokenService.EnsureTokenGenerated();

            if (!setupTokenService.VerifyToken(dto.SetupToken))
            {
                return Result<LoginResponseDto>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidSetupToken);
            }

            if (!IsValidUsername(normalizedUsername))
            {
                return Result<LoginResponseDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidUsername);
            }

            var (isValidPassword, passwordError) = PasswordPolicyValidator.Validate(dto.Password, normalizedUsername);
            if (!isValidPassword)
            {
                return Result<LoginResponseDto>.Failure(RepositoryStatus.BadRequest, passwordError);
            }

            var adminType = await context.UserTypes.FirstOrDefaultAsync(ut => ut.Type == Roles.Admin);
            if (adminType is null)
            {
                return Result<LoginResponseDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.UserTypeNotFound);
            }

            var salt = PasswordHasher.GenerateSalt();
            var now = timeProvider.GetUtcNow().UtcDateTime;

            var user = new User
            {
                Username = normalizedUsername,
                Password = passwordHasher.Hash(dto.Password, salt),
                Salt = salt,
                IsActive = true,
                UserTypeId = adminType.Id,
                LastLogin = now,
                CreatedAt = now,
                UpdatedAt = now
            };

            context.Users.Add(user);
            await context.SaveChangesAsync();

            audit.Record(
                AuditLogEnums.Description.Setup_Completed,
                target: user.Username,
                targetUserId: user.Id,
                details: AuditService.Describe(("role", adminType.Type)),
                actor: new AuditActor(user.Id, user.Username));

            await context.SaveChangesAsync();
            await transaction.CommitAsync();

            setupTokenService.InvalidateToken();

            await IssueAuthCookie(user.Id, user.Username, adminType.Type);

            return Result<LoginResponseDto>.Success(new LoginResponseDto
            {
                Id = user.Id,
                Username = user.Username,
                UserType = adminType.Type
            });
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    public async Task<Result<LoginResponseDto>> Login(LoginUserDto loginBodyDto, IPAddress? clientAddress)
    {
        var verified = await credentialVerifier.VerifyAsync(loginBodyDto.Username, loginBodyDto.Password, clientAddress);
        if (verified.Data is not { } user)
        {
            return Result<LoginResponseDto>.Failure(verified.Status, verified.ResponseMessage);
        }

        await UserMutationLock.WaitAsync();
        try
        {
            var current = await ReadVerifiedAccountAsync(user);
            if (current.Data is not { } account)
            {
                return Result<LoginResponseDto>.Failure(current.Status, current.ResponseMessage);
            }

            var role = account.UserType!.Type;
            if (string.Equals(role, Roles.Service, StringComparison.OrdinalIgnoreCase))
            {
                return Result<LoginResponseDto>.Failure(RepositoryStatus.Forbidden, ResponseMessages.ServiceAccountCannotLogin);
            }

            sessionService.ClearUserLoginRetries(account.Id, clientAddress);

            user.LastLogin = timeProvider.GetUtcNow().UtcDateTime;

            audit.Record(
                AuditLogEnums.Description.Login_Succeeded,
                actor: new AuditActor(account.Id, account.Username),
                clientAddress: clientAddress);

            await context.SaveChangesAsync();

            await IssueAuthCookie(account.Id, account.Username, role);

            return Result<LoginResponseDto>.Success(new LoginResponseDto
            {
                Id = account.Id,
                Username = account.Username,
                UserType = role
            });
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    /// <summary>
    /// Reads an account again after its password was verified, and fails when that check no longer counts: the
    /// account was deleted or deactivated, or its password changed. Call it while holding
    /// <see cref="UserMutationLock"/>, and take the name and role for a new session from the returned account.
    /// </summary>
    private async Task<Result<User>> ReadVerifiedAccountAsync(User verified)
    {
        var current = await context.Users
            .AsNoTracking()
            .Include(u => u.UserType)
            .FirstOrDefaultAsync(u => u.Id == verified.Id);

        if (current is null || !string.Equals(current.Password, verified.Password, StringComparison.Ordinal))
        {
            return Result<User>.Failure(RepositoryStatus.Unauthorized, ResponseMessages.InvalidCredentials);
        }

        return current.IsActive
            ? Result<User>.Success(current)
            : Result<User>.Failure(RepositoryStatus.Forbidden, ResponseMessages.UserIsInactive);
    }

    public async Task<Result> Logout(int callerId, string? jti)
    {
        if (!string.IsNullOrWhiteSpace(jti))
        {
            sessionService.RevokeAccessToken(callerId, jti);
        }

        if (httpContextAccessor.HttpContext is not null)
        {
            await httpContextAccessor.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        }

        return Result.Success();
    }

    public async Task<Result<PagedResponse<List<UserDto>>>> GetAllWithTypePaged(UserQueryFilterDto filter)
    {
        var validFilter = new PaginationFilter(filter.PageNumber, filter.PageSize);

        var query = context.Users.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(filter.Username))
        {
            var normalizedUsername = filter.Username.Trim().ToLowerInvariant();

            query = query.Where(user => user.Username.ToLower().Contains(normalizedUsername));
        }

        if (filter.UserTypeId.HasValue)
        {
            query = query.Where(user => user.UserTypeId == filter.UserTypeId.Value);
        }

        if (filter.IsActive.HasValue)
        {
            query = query.Where(user => user.IsActive == filter.IsActive.Value);
        }

        if (filter.FromDate.HasValue)
        {
            query = query.Where(user => user.CreatedAt >= filter.FromDate.Value);
        }

        if (filter.ToDate.HasValue)
        {
            query = query.Where(user => user.CreatedAt <= filter.ToDate.Value);
        }

        var totalRecords = await query.CountAsync();

        var results = await query
            .OrderBy(user => user.Id)
            .Skip((validFilter.PageNumber - 1) * validFilter.PageSize)
            .Take(validFilter.PageSize)
            .Select(ToUserDto)
            .ToListAsync();

        var pagedResponse = PaginationHelper.CreatePagedResponse(results, validFilter, totalRecords);

        return Result<PagedResponse<List<UserDto>>>.Success(pagedResponse);
    }

    public async Task<Result<UserDto>> Add(AddUserDto addUserDto)
    {
        var normalizedUsername = addUserDto.Username?.Trim() ?? string.Empty;

        if (!IsValidUsername(normalizedUsername))
        {
            return Result<UserDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidUsername);
        }

        if (!TryNormalizeDescription(addUserDto.Description, out var description))
        {
            return Result<UserDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidUserDescription);
        }

        await UserMutationLock.WaitAsync();
        try
        {
            if (await IsUsernameTakenAsync(normalizedUsername))
            {
                return Result<UserDto>.Failure(RepositoryStatus.Conflict, ResponseMessages.UserExists);
            }

            var (isValidPassword, passwordError) = PasswordPolicyValidator.Validate(addUserDto.Password, normalizedUsername);
            if (!isValidPassword)
            {
                return Result<UserDto>.Failure(RepositoryStatus.BadRequest, passwordError);
            }

            var userType = await context.UserTypes.FirstOrDefaultAsync(ut => ut.Id == addUserDto.UserTypeId);

            if (userType is null)
            {
                return Result<UserDto>.Failure(RepositoryStatus.BadRequest, ResponseMessages.UserTypeNotFound);
            }

            var salt = PasswordHasher.GenerateSalt();

            var user = new User
            {
                Username = normalizedUsername,
                Password = passwordHasher.Hash(addUserDto.Password, salt),
                Salt = salt,
                IsActive = true,
                Description = description,
                UserTypeId = userType.Id,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime,
                UpdatedAt = timeProvider.GetUtcNow().UtcDateTime
            };

            await using var transaction = await context.Database.BeginTransactionAsync();

            context.Users.Add(user);
            await context.SaveChangesAsync();

            audit.Record(
                AuditLogEnums.Description.User_Created,
                target: user.Username,
                targetUserId: user.Id,
                details: AuditService.Describe(("role", userType.Type), ("description", user.Description)));

            await context.SaveChangesAsync();
            await transaction.CommitAsync();

            return Result<UserDto>.Success(new UserDto
            {
                Id = user.Id,
                Username = user.Username,
                IsActive = user.IsActive,
                Description = user.Description,
                LastLogin = user.LastLogin,
                UserTypeId = user.UserTypeId,
                UserType = userType.Type,
                CreatedAt = user.CreatedAt,
                UpdatedAt = user.UpdatedAt
            });
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    public async Task<Result<UserDto>> GetById(int id)
    {
        var user = await context.Users
            .AsNoTracking()
            .Where(u => u.Id == id)
            .Select(ToUserDto)
            .FirstOrDefaultAsync();

        if (user is null)
        {
            return Result<UserDto>.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
        }

        return Result<UserDto>.Success(user);
    }

    public async Task<Result> Update(int id, UpdateUserDto updateUserDto, int callerId)
    {
        var normalizedUsername = updateUserDto.Username?.Trim() ?? string.Empty;

        await UserMutationLock.WaitAsync();
        try
        {
            var user = await context.Users.FindAsync(id);

            if (user is null)
            {
                return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
            }

            // An admin who demoted or deactivated themselves could leave no active admin behind.
            if (user.Id == callerId && (updateUserDto.UserTypeId != user.UserTypeId || !updateUserDto.IsActive))
            {
                return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.CannotChangeOwnTypeOrStatus);
            }

            // Protect the initial bootstrap root admin (Id == 1) from being demoted, disabled, or modified by other admins.
            if (user.Id == RootAdminUserId && (callerId != RootAdminUserId || updateUserDto.UserTypeId != user.UserTypeId || !updateUserDto.IsActive))
            {
                return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.CannotModifyRootAdmin);
            }

            if (!IsValidUsername(normalizedUsername))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidUsername);
            }

            // Leaving the description out keeps it, so API clients written before it existed do not erase it.
            var description = user.Description;
            if (updateUserDto.Description is not null && !TryNormalizeDescription(updateUserDto.Description, out description))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidUserDescription);
            }

            if (await IsUsernameTakenAsync(normalizedUsername, user.Id))
            {
                return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.UserExists);
            }

            var roleNames = await context.UserTypes
                .AsNoTracking()
                .Where(userType => userType.Id == updateUserDto.UserTypeId || userType.Id == user.UserTypeId)
                .ToDictionaryAsync(userType => userType.Id, userType => userType.Type);

            if (!roleNames.TryGetValue(updateUserDto.UserTypeId, out var newRoleName))
            {
                return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.UserTypeNotFound);
            }

            var shouldInvalidateSessions = !updateUserDto.IsActive
                                           || updateUserDto.UserTypeId != user.UserTypeId
                                           || normalizedUsername != user.Username;

            var changeDetails = AuditService.Diff(
                ("username", user.Username, normalizedUsername),
                ("role", roleNames.GetValueOrDefault(user.UserTypeId), newRoleName),
                ("isActive", user.IsActive, updateUserDto.IsActive),
                ("description", user.Description, description));

            user.Username = normalizedUsername;
            user.Description = description;
            user.UserTypeId = updateUserDto.UserTypeId;
            user.IsActive = updateUserDto.IsActive;
            user.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;

            if (changeDetails.Length > 0)
            {
                audit.Record(
                    AuditLogEnums.Description.User_Updated,
                    target: user.Username,
                    targetUserId: user.Id,
                    details: changeDetails);
            }

            await context.SaveChangesAsync();

            // Saving an account always lifts its login lockouts. Changes that affect its access also end its
            // sessions; only that is conditional, on what the admin changed.
            sessionService.ClearAllUserLoginRetries(id);
            if (shouldInvalidateSessions)
            {
                sessionService.DeleteUserEntries(id);
            }

            return Result.Success();
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    public async Task<Result> ChangePassword(ChangePasswordDto changePasswordDto, int callerId)
    {
        var user = await context.Users
            .Include(u => u.UserType)
            .FirstOrDefaultAsync(u => u.Id == callerId);

        if (user is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
        }

        if (string.IsNullOrEmpty(changePasswordDto.CurrentPassword)
            || !passwordHasher.Verify(changePasswordDto.CurrentPassword, user.Salt, user.Password))
        {
            return Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidCurrentPassword);
        }

        var (isValidPassword, passwordError) = PasswordPolicyValidator.Validate(changePasswordDto.Password, user.Username);
        if (!isValidPassword)
        {
            return Result.Failure(RepositoryStatus.BadRequest, passwordError);
        }

        // Hashed before taking the lock, so that password changes do not hold up every sign-in.
        var newPassword = HashNewPassword(changePasswordDto.Password);

        await UserMutationLock.WaitAsync();
        try
        {
            // An administrator may have reset the password or deactivated the account while the current password was
            // being checked. That decision stands.
            var current = await ReadVerifiedAccountAsync(user);
            if (current.Data is not { } account)
            {
                return current.Status == RepositoryStatus.Unauthorized
                    ? Result.Failure(RepositoryStatus.BadRequest, ResponseMessages.InvalidCurrentPassword)
                    : Result.Failure(current.Status, current.ResponseMessage);
            }

            audit.Record(
                AuditLogEnums.Description.Password_Changed,
                target: account.Username,
                targetUserId: account.Id);

            await SetPassword(user, newPassword);

            await IssueAuthCookie(account.Id, account.Username, account.UserType!.Type);

            return Result.Success();
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    public async Task<Result> ResetPassword(int id, ResetPasswordDto resetPasswordDto, int callerId)
    {
        await UserMutationLock.WaitAsync();
        try
        {
            return await ResetPasswordCoreAsync(id, resetPasswordDto, callerId);
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    private async Task<Result> ResetPasswordCoreAsync(int id, ResetPasswordDto resetPasswordDto, int callerId)
    {
        var user = await context.Users.FindAsync(id);

        if (user is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
        }

        if (user.Id == RootAdminUserId && callerId != RootAdminUserId)
        {
            return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.CannotModifyRootAdmin);
        }

        var (isValidPassword, passwordError) = PasswordPolicyValidator.Validate(resetPasswordDto.Password, user.Username);
        if (!isValidPassword)
        {
            return Result.Failure(RepositoryStatus.BadRequest, passwordError);
        }

        audit.Record(
            AuditLogEnums.Description.Password_Reset,
            target: user.Username,
            targetUserId: user.Id);

        await SetPassword(user, HashNewPassword(resetPasswordDto.Password));

        return Result.Success();
    }

    public async Task<Result> DeleteById(int id, int callerId)
    {
        await UserMutationLock.WaitAsync();
        try
        {
            return await DeleteByIdCoreAsync(id, callerId);
        }
        finally
        {
            UserMutationLock.Release();
        }
    }

    private async Task<Result> DeleteByIdCoreAsync(int id, int callerId)
    {
        var user = await context.Users.FindAsync(id);

        if (user is null)
        {
            return Result.Failure(RepositoryStatus.NotFound, ResponseMessages.UserNotFound);
        }

        if (user.Id == callerId)
        {
            return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.CannotDeleteYourself);
        }

        if (user.Id == RootAdminUserId)
        {
            return Result.Failure(RepositoryStatus.Conflict, ResponseMessages.CannotModifyRootAdmin);
        }

        var permissions = await context.RepositoryPermissions
            .Where(p => p.UserId == id)
            .ToListAsync();

        if (permissions.Count > 0)
        {
            context.RepositoryPermissions.RemoveRange(permissions);
        }

        context.Users.Remove(user);

        audit.Record(
            AuditLogEnums.Description.User_Deleted,
            target: user.Username,
            targetUserId: user.Id,
            details: AuditService.Describe(("removedPermissions", permissions.Count)));

        await context.SaveChangesAsync();

        sessionService.DeleteUserEntries(id);

        return Result.Success();
    }

    private (string Hash, string Salt) HashNewPassword(string password)
    {
        var salt = PasswordHasher.GenerateSalt();
        return (passwordHasher.Hash(password, salt), salt);
    }

    /// <summary>Stores a new password and ends every session of the account. Requires <see cref="UserMutationLock"/>.</summary>
    private async Task SetPassword(User user, (string Hash, string Salt) newPassword)
    {
        user.Salt = newPassword.Salt;
        user.Password = newPassword.Hash;
        user.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;

        await context.SaveChangesAsync();

        sessionService.DeleteUserEntries(user.Id);
    }

    private async Task IssueAuthCookie(int userId, string username, string role)
    {
        var jti = Guid.NewGuid().ToString("N");
        var sessionExpiry = TimeSpan.FromDays(Variables.SessionExpiryDays);

        sessionService.StoreActiveAccessToken(userId, jti, sessionExpiry);

        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, username),
            new Claim(ClaimTypes.Role, role),
            new Claim("jti", jti),
        };

        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        var principal = new ClaimsPrincipal(identity);

        var authProperties = new AuthenticationProperties
        {
            IsPersistent = true,
            ExpiresUtc = timeProvider.GetUtcNow().Add(sessionExpiry),
            AllowRefresh = true
        };

        if (httpContextAccessor.HttpContext is not null)
        {
            await httpContextAccessor.HttpContext.SignInAsync(
                CookieAuthenticationDefaults.AuthenticationScheme,
                principal,
                authProperties);
        }
    }

    internal const int MaxDescriptionLength = 500;

    /// <summary>Trims the description; null becomes empty. Fails when it is longer than <see cref="MaxDescriptionLength"/>.</summary>
    internal static bool TryNormalizeDescription(string? raw, out string description)
    {
        description = raw?.Trim() ?? string.Empty;
        return description.Length <= MaxDescriptionLength;
    }

    private readonly Expression<Func<User, UserDto>> ToUserDto = user => new UserDto
    {
        Id = user.Id,
        Username = user.Username,
        IsActive = user.IsActive,
        Description = user.Description,
        LastLogin = user.LastLogin,
        UserTypeId = user.UserTypeId,
        UserType = user.UserType!.Type,
        CreatedAt = user.CreatedAt,
        UpdatedAt = user.UpdatedAt
    };
}
