using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Database.Context;
using MobyGuard.Helpers;

namespace MobyGuard.Seeders;

/// <summary>
/// Brings the stored password hashes in line with the configured pepper when MobyGuard starts: adds it to hashes
/// that have none, and stops the start when it is not the pepper the hashes were made with. Without that check every
/// sign-in would fail as if the password were wrong.
/// </summary>
public static class PasswordPepperInitializer
{
    public static void Initialize(DatabaseContext context, PasswordHasher passwordHasher, ILogger logger)
    {
        var users = context.Users.Where(u => u.Password != string.Empty).ToList();

        if (users.Any(u => PasswordHasher.IsPeppered(u.Password) && !passwordHasher.UsesCurrentPepper(u.Password)))
        {
            throw new InvalidOperationException(passwordHasher.HasPepper
                ? "PasswordOptions:Pepper (PASSWORD_PEPPER) is not the pepper the stored passwords were made with. Set it back to the previous value."
                : "PasswordOptions:Pepper (PASSWORD_PEPPER) is not set, but the stored passwords were made with a pepper. Set it to the previous value.");
        }

        var withoutPepper = users.Where(u => !PasswordHasher.IsPeppered(u.Password)).ToList();
        if (!passwordHasher.HasPepper || withoutPepper.Count == 0)
        {
            return;
        }

        foreach (var user in withoutPepper)
        {
            user.Password = passwordHasher.AddPepper(user.Password);
        }

        context.SaveChanges();
        logger.LogInformation("Added the password pepper to {Count} existing account(s).", withoutPepper.Count);

        RemoveReplacedHashes(context, logger);
    }

    /// <summary>SQLite leaves replaced values in the unused space of its files, where the old hashes could be found.</summary>
    private static void RemoveReplacedHashes(DatabaseContext context, ILogger logger)
    {
        try
        {
            context.Database.ExecuteSqlRaw("VACUUM;");
            context.Database.ExecuteSqlRaw("PRAGMA wal_checkpoint(TRUNCATE);");
        }
        catch (SqliteException ex)
        {
            logger.LogWarning(
                ex,
                "Could not compact the database after adding the password pepper. Its unused space may still contain password hashes without the pepper; run VACUUM on it.");
        }
    }
}
