using FaceAttendanceSystem.Data;
using FaceAttendanceSystem.Models;
using Microsoft.EntityFrameworkCore;

namespace FaceAttendanceSystem.Services;

/// <summary>
/// Creates the first admin from configuration (never from a hard-coded
/// password) and flags any admin still using the old default password.
///
/// Set the secret outside source control, e.g. in /opt/faceattendance/.env:
///   Admin__InitialUsername=admin
///   Admin__InitialPassword=(long random value)
/// The seeded admin must change the password on first sign-in.
/// </summary>
public static class AdminSeeder
{
    // Passwords that were shipped as defaults and must never stay in use.
    private static readonly string[] KnownDefaultPasswords = { "admin123" };

    public static async Task RunAsync(IServiceProvider services, IConfiguration configuration, ILogger logger)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

        try
        {
            if (!await db.Admins.AnyAsync())
            {
                var username = configuration["Admin:InitialUsername"];
                var password = configuration["Admin:InitialPassword"];

                if (string.IsNullOrWhiteSpace(username) || string.IsNullOrWhiteSpace(password))
                {
                    logger.LogWarning(
                        "No admin account exists. Set Admin__InitialUsername and Admin__InitialPassword " +
                        "(environment variables) and restart to create one.");
                    return;
                }

                var policyError = PasswordPolicy.Validate(password, username);
                if (policyError != null)
                {
                    logger.LogError("Admin__InitialPassword rejected: {Reason} No admin created.", policyError);
                    return;
                }

                db.Admins.Add(new Admin
                {
                    Username = username.Trim(),
                    PasswordHash = PasswordHasher.HashPassword(password),
                    DisplayName = "Administrator",
                    CreatedAt = DateTime.Now,
                    MustChangePassword = true
                });
                await db.SaveChangesAsync();
                logger.LogInformation(
                    "Seeded initial admin {Username} from configuration; password change required on first sign-in.",
                    username);
                return;
            }

            // Existing databases may still hold the old admin/admin123 account.
            var admins = await db.Admins.Where(a => !a.MustChangePassword).ToListAsync();
            var flagged = 0;
            foreach (var admin in admins)
            {
                if (KnownDefaultPasswords.Any(p => PasswordHasher.VerifyPassword(p, admin.PasswordHash)))
                {
                    admin.MustChangePassword = true;
                    flagged++;
                }
            }

            if (flagged > 0)
            {
                await db.SaveChangesAsync();
                logger.LogWarning(
                    "{Count} admin account(s) still use a default password and must change it at next sign-in.",
                    flagged);
            }
        }
        catch (Exception ex)
        {
            // Do not take the whole site down if the DB is briefly unavailable
            // or the security migration has not been applied yet.
            logger.LogError(ex, "Admin seeding check failed. Has the AddSecurityHardening migration been applied?");
        }
    }

    public static bool IsKnownDefault(string password) => KnownDefaultPasswords.Contains(password);
}

public static class PasswordPolicy
{
    public const int MinLength = 10;

    /// <summary>Returns an error message, or null when the password is acceptable.</summary>
    public static string? Validate(string? password, string username)
    {
        if (string.IsNullOrWhiteSpace(password) || password.Length < MinLength)
            return $"Password must be at least {MinLength} characters.";
        if (!password.Any(char.IsLetter) || !password.Any(char.IsDigit))
            return "Password must contain both letters and numbers.";
        if (AdminSeeder.IsKnownDefault(password) ||
            (!string.IsNullOrWhiteSpace(username) && password.Contains(username.Trim(), StringComparison.OrdinalIgnoreCase)))
            return "Password is too easy to guess. Choose a different one.";
        return null;
    }
}
