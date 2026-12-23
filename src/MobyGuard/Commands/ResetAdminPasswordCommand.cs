using System.Security.Cryptography;
using MobyGuard.Database.Context;
using MobyGuard.Enumerators;
using MobyGuard.Helpers;
using MobyGuard.Services;

namespace MobyGuard.Commands;

/// <summary>
/// Gives an administrator a new random password, for when no administrator can sign in any more. Whoever can run it
/// can also read and change the database, so it asks for nothing else.
/// <code>docker compose exec mobyguard dotnet MobyGuard.dll reset-admin-password</code>
/// It runs in a process of its own. Sessions and lockouts are in the memory of the running server and end when that is
/// restarted.
/// </summary>
public sealed class ResetAdminPasswordCommand(
    DatabaseContext context,
    PasswordHasher passwordHasher,
    AuditService audit,
    TimeProvider timeProvider)
{
    public const string Name = "reset-admin-password";

    /// <summary>Letters and digits that are hard to confuse when the password is copied by hand.</summary>
    private const string PasswordCharacters = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
    private const int PasswordLength = 24;

    /// <returns>The exit code of the process.</returns>
    public int Run(TextWriter output)
    {
        // The first administrator cannot be deleted, disabled or given another role, so this is normally that one.
        var admin = context.Users
            .Where(u => u.UserTypeId == (int)PrimaryKeys.UserTypes.Admin)
            .OrderByDescending(u => u.IsActive)
            .ThenBy(u => u.Id)
            .FirstOrDefault();

        if (admin is null)
        {
            output.WriteLine("There is no administrator account yet. Open the dashboard to create it.");
            return 1;
        }

        var password = RandomNumberGenerator.GetString(PasswordCharacters, PasswordLength);

        admin.Password = passwordHasher.Hash(password);
        admin.Salt = string.Empty;
        admin.IsActive = true;
        admin.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;

        audit.Record(
            AuditLogEnums.Description.Password_Reset,
            target: admin.Username,
            targetUserId: admin.Id,
            details: AuditService.Describe(("command", Name)));

        context.SaveChanges();

        output.WriteLine($"Username: {admin.Username}");
        output.WriteLine($"New password: {password}");
        output.WriteLine();
        output.WriteLine("Restart MobyGuard now. This ends the sessions that were opened with the old password.");
        output.WriteLine("Then sign in and change the password.");
        return 0;
    }
}
