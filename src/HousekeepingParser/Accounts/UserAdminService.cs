using System.Text.RegularExpressions;
using Dapper;
using HousekeepingParser.Audit;
using HousekeepingParser.Core;
using HousekeepingParser.Data;
using Microsoft.Data.SqlClient;

namespace HousekeepingParser.Accounts;

public sealed record UserAccount(Guid Id, string Username, string DisplayName, Role Role, bool Active, DateTime CreatedAtUtc);

/// <summary>Null password on update = keep the current one.</summary>
public sealed record SaveUserAccount(string Username, string DisplayName, Role Role, bool Active, string? Password);

public interface IUserAdminService
{
    Task<IReadOnlyList<UserAccount>> ListAsync(CurrentUser user, CancellationToken ct);
    Task<UserAccount> SaveAsync(CurrentUser user, Guid? id, SaveUserAccount account, CancellationToken ct);
}

/// <summary>Sign-in accounts (Hotel Director vs. Operations); Director only, audited, no passwords in the audit.</summary>
public sealed partial class UserAdminService(IDbConnectionFactory db, IAuditLog audit) : IUserAdminService
{
    public const int MinPasswordLength = 10;

    /// <summary>Q8 auto-run account; hidden here and never able to sign in.</summary>
    public const string SystemUsername = "system.autorun";

    public async Task<IReadOnlyList<UserAccount>> ListAsync(CurrentUser user, CancellationToken ct)
    {
        Require(user);
        await using var c = await db.OpenAsync(ct);
        return await LoadAsync(c, null, null);
    }

    public async Task<UserAccount> SaveAsync(CurrentUser user, Guid? id, SaveUserAccount a, CancellationToken ct)
    {
        Require(user);
        var username = a.Username.Trim().ToLowerInvariant();
        var display = a.DisplayName.Trim();
        if (username == SystemUsername) throw BusinessRuleException.Conflict("This username is reserved.");
        if (!UsernamePattern().IsMatch(username)) throw BusinessRuleException.BadRequest("The username needs 3 to 64 characters: letters, digits, dot, dash or underscore.");
        if (display.Length is 0 or > 100) throw BusinessRuleException.BadRequest("Enter a display name (up to 100 characters).");
        if (id is null && a.Password is null) throw BusinessRuleException.BadRequest("Set a password for the new account.");
        if (a.Password is { } pw && (pw.Length < MinPasswordLength || pw.Length > 200))
            throw BusinessRuleException.BadRequest($"The password needs at least {MinPasswordLength} characters.");
        if (id == user.User.UserId && (!a.Active || a.Role != Role.Director))
            throw BusinessRuleException.Conflict("You cannot deactivate your own account or remove your own Director role.");

        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.app_user WHERE username = @username AND (@id IS NULL OR user_id <> @id)",
                new { username, id }, tx) > 0)
            throw BusinessRuleException.Conflict($"The username \"{username}\" is already taken.");

        var hash = a.Password is { } p ? PasswordHasher.Hash(p) : null;
        Guid userId;
        if (id is { } existing)
        {
            var before = (await LoadAsync(c, tx, existing)).SingleOrDefault() ?? throw BusinessRuleException.NotFound("Account not found.");
            await c.ExecuteAsync(
                """
                UPDATE dbo.app_user SET username = @username, display_label = @display, role = @role, is_active = @Active,
                    password_hash = ISNULL(@hash, password_hash)
                WHERE user_id = @existing
                """, new { username, display, role = a.Role.ToString(), a.Active, hash, existing }, tx);
            // Keep at least one active Director.
            if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.app_user WHERE role = 'Director' AND is_active = 1", transaction: tx) == 0)
                throw BusinessRuleException.Conflict("At least one active Hotel Director account must remain.");
            // A deactivated account or a new password ends open sessions.
            if (!a.Active || hash is not null || before.Role != a.Role)
                await c.ExecuteAsync("UPDATE dbo.app_session SET revoked_at_utc = SYSUTCDATETIME() WHERE user_id = @existing AND revoked_at_utc IS NULL", new { existing }, tx);
            userId = existing;
            await audit.DirectorActionAsync(c, tx, user, "USER_UPDATE", null, new
            {
                userId, before = new { before.Username, before.DisplayName, role = before.Role.ToString(), before.Active },
                after = new { username, display, role = a.Role.ToString(), a.Active }, passwordChanged = hash is not null,
            }, null);
        }
        else
        {
            userId = Guid.NewGuid();
            await c.ExecuteAsync(
                "INSERT INTO dbo.app_user (user_id, username, display_label, role, password_hash, is_active) VALUES (@userId, @username, @display, @role, @hash, @Active)",
                new { userId, username, display, role = a.Role.ToString(), hash, a.Active }, tx);
            await audit.DirectorActionAsync(c, tx, user, "USER_CREATE", null, new { userId, username, display, role = a.Role.ToString(), a.Active }, null);
        }
        await tx.CommitAsync(ct);
        return (await LoadAsync(c, null, userId)).Single();
    }

    private static void Require(CurrentUser user)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can manage sign-in accounts.");
    }

    private static async Task<IReadOnlyList<UserAccount>> LoadAsync(SqlConnection c, SqlTransaction? tx, Guid? id) =>
        (await c.QueryAsync<Row>(
            """
            SELECT user_id AS Id, username AS Username, display_label AS DisplayName, role AS Role, is_active AS Active, created_at_utc AS CreatedAtUtc
            FROM dbo.app_user WHERE (@id IS NULL OR user_id = @id) AND username <> @system ORDER BY is_active DESC, role, username
            """, new { id, system = SystemUsername }, tx)).Select(r => new UserAccount(r.Id, r.Username, r.DisplayName, Enum.Parse<Role>(r.Role), r.Active, r.CreatedAtUtc)).ToList();

    [GeneratedRegex("^[a-z0-9._-]{3,64}$")]
    private static partial Regex UsernamePattern();

    private sealed class Row
    {
        public Guid Id { get; set; }
        public string Username { get; set; } = "";
        public string DisplayName { get; set; } = "";
        public string Role { get; set; } = "";
        public bool Active { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
