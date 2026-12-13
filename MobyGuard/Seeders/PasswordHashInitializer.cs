using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using MobyGuard.Database.Context;
using MobyGuard.Helpers;

namespace MobyGuard.Seeders;

/// <summary>
/// Brings the stored password hashes up to date when MobyGuard starts, which needs none of the passwords: converts
/// hashes from before the PHC format and adds the configured pepper to those without one. Stops the start when the
/// pepper is not the one the hashes were made with, because every sign-in would fail as if the password were wrong.
/// </summary>
public static class PasswordHashInitializer
{
    public static void Initialize(DatabaseContext context, PasswordHasher passwordHasher, ILogger logger)
    {
        // A hash in neither format belongs to an account that cannot sign in. It is left as it is.
        var accounts = context.Users
            .Where(u => u.Password != string.Empty)
            .ToList()
            .Select(user => (User: user, Hash: PasswordHash.Parse(user.Password) ?? PasswordHash.FromSeparateColumns(user.Password, user.Salt)))
            .Where(account => account.Hash is not null)
            .Select(account => (account.User, Hash: account.Hash!))
            .ToList();

        if (accounts.Any(account => account.Hash.KeyId is not null && account.Hash.KeyId != passwordHasher.KeyId))
        {
            throw new InvalidOperationException(passwordHasher.HasPepper
                ? "PasswordOptions:Pepper (PASSWORD_PEPPER) is not the pepper the stored passwords were made with. Set it back to the previous value."
                : "PasswordOptions:Pepper (PASSWORD_PEPPER) is not set, but the stored passwords were made with a pepper. Set it to the previous value.");
        }

        var withoutPepper = passwordHasher.HasPepper ? accounts.Count(account => account.Hash.KeyId is null) : 0;
        foreach (var (user, hash) in accounts)
        {
            user.Password = passwordHasher.AddPepper(hash).ToString();
            user.Salt = string.Empty;
        }

        var converted = context.SaveChanges();
        if (converted > 0)
        {
            logger.LogInformation("Updated the stored password hash of {Count} account(s).", converted);
        }

        if (withoutPepper > 0)
        {
            logger.LogInformation("Added the password pepper to {Count} existing account(s).", withoutPepper);
            RemoveReplacedHashes(context, logger);
        }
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
