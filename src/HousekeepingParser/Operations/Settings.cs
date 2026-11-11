using System.Globalization;
using System.Net.Mail;
using Dapper;
using HousekeepingParser.Accounts;
using HousekeepingParser.Audit;
using HousekeepingParser.Core;
using HousekeepingParser.Data;
using Microsoft.Data.SqlClient;

namespace HousekeepingParser.Operations;

public enum ReportKind
{
    DAILY_TASK_SHEET,
    DAILY_HANDOVER,
    WEEKLY,
    MONTHLY,
}

/// <summary>Contract prices. Null = not agreed; the dashboard hides € amounts.</summary>
public sealed record Prices(
    decimal? RoomNovotel,
    decimal? RoomIbis,
    decimal? Check,
    decimal? Hausdame,
    decimal? HausdameAssistenz,
    decimal? FloorSupervisor,
    decimal? Hausmann,
    decimal? ExtraReinigung,
    decimal? InternalRoom)
{
    public decimal? Room(HotelId hotel) => hotel == HotelId.Novotel ? RoomNovotel : RoomIbis;
}

/// <summary>A price change that starts later than today.</summary>
public sealed record PriceChange(string Key, DateOnly ValidFrom, decimal? Price);

public sealed record AppSettings(
    string Objekt,
    string Kostenstelle,
    int PauschaleChecks,
    string PauschaleLabel,
    bool EmailEnabled,
    Prices Prices,
    IReadOnlyDictionary<ReportKind, IReadOnlyList<string>> Recipients)
{
    /// <summary>Q4: unused flat-rate checks move into the next billing period.</summary>
    public bool CarryOver { get; init; }

    /// <summary>Q8: process the PDFs in the Opera inbox at 06:55.</summary>
    public bool AutoRun { get; init; }

    /// <summary>On save: first day the new prices apply; default the 1st of next month.</summary>
    public DateOnly? PricesValidFrom { get; init; }

    public IReadOnlyList<PriceChange> ScheduledPrices { get; init; } = [];
}

/// <summary>Prices by day; each key keeps its own change dates.</summary>
public sealed class PriceBook(IReadOnlyDictionary<string, SortedList<DateOnly, decimal?>> history)
{
    public decimal? Value(string key, DateOnly day)
    {
        if (!history.TryGetValue(key, out var list)) return null;
        decimal? value = null;
        foreach (var (from, price) in list)
        {
            if (from > day) break;
            value = price;
        }
        return value;
    }

    public bool HasHistory(string key) => history.TryGetValue(key, out var l) && l.Count > 0;

    public Prices On(DateOnly day) => new(Value("price_room_novotel", day), Value("price_room_ibis", day), Value("price_check", day),
        Value("rate_hausdame", day), Value("rate_hausdame_assistenz", day), Value("rate_floor_supervisor", day), Value("rate_hausmann", day),
        Value("rate_extra_reinigung", day), Value("cost_internal_room", day));

    public IReadOnlyList<PriceChange> After(DateOnly day) => history
        .SelectMany(kv => kv.Value.Where(x => x.Key > day).Select(x => new PriceChange(kv.Key, x.Key, x.Value)))
        .OrderBy(x => x.ValidFrom).ThenBy(x => x.Key).ToList();
}

public interface ISettingsService
{
    Task<AppSettings> GetAsync(CancellationToken ct);
    Task<AppSettings> SaveAsync(CurrentUser user, AppSettings settings, CancellationToken ct);
    Task<PriceBook> PriceBookAsync(CancellationToken ct);
    Task<AppSettings> CancelPriceChangeAsync(CurrentUser user, string key, DateOnly validFrom, CancellationToken ct);
}

/// <summary>App settings and report recipients; Director only, audited.</summary>
public sealed class SettingsService(IDbConnectionFactory db, IAuditLog audit, IClock clock) : ISettingsService
{
    /// <summary>Prices that were never set apply from this date, so there is no history to protect.</summary>
    internal static readonly DateOnly Beginning = new(2000, 1, 1);

    public static IReadOnlyList<string> PriceKeyNames => PriceKeys.Select(k => k.Key).ToList();

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    private static readonly (string Key, Func<Prices, decimal?> Get)[] PriceKeys =
    [
        ("price_room_novotel", p => p.RoomNovotel),
        ("price_room_ibis", p => p.RoomIbis),
        ("price_check", p => p.Check),
        ("rate_hausdame", p => p.Hausdame),
        ("rate_hausdame_assistenz", p => p.HausdameAssistenz),
        ("rate_floor_supervisor", p => p.FloorSupervisor),
        ("rate_hausmann", p => p.Hausmann),
        ("rate_extra_reinigung", p => p.ExtraReinigung),
        ("cost_internal_room", p => p.InternalRoom),
    ];

    public async Task<AppSettings> GetAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await LoadAsync(c, null, clock.Today());
    }

    public async Task<PriceBook> PriceBookAsync(CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return await LoadPriceBookAsync(c, null);
    }

    internal static async Task<PriceBook> LoadPriceBookAsync(SqlConnection c, SqlTransaction? tx)
    {
        var rows = await c.QueryAsync<(string Key, DateTime From, decimal? Price)>(
            "SELECT price_key, valid_from, price FROM dbo.price_schedule", transaction: tx);
        return new PriceBook(rows.GroupBy(r => r.Key).ToDictionary(g => g.Key,
            g => new SortedList<DateOnly, decimal?>(g.ToDictionary(r => DateOnly.FromDateTime(r.From), r => r.Price))));
    }

    internal static async Task<AppSettings> LoadAsync(SqlConnection c, SqlTransaction? tx, DateOnly today)
    {
        var values = (await c.QueryAsync<(string Key, string? Value)>("SELECT setting_key, setting_value FROM dbo.app_setting", transaction: tx))
            .ToDictionary(r => r.Key, r => r.Value);
        string Text(string key, string fallback) => values.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : fallback;

        var recipients = (await c.QueryAsync<(string Kind, string Email)>(
                "SELECT report_kind, email FROM dbo.report_recipient ORDER BY email", transaction: tx))
            .GroupBy(r => r.Kind).ToDictionary(g => Enum.Parse<ReportKind>(g.Key), g => (IReadOnlyList<string>)g.Select(x => x.Email).ToList());
        foreach (var k in Enum.GetValues<ReportKind>()) recipients.TryAdd(k, []);
        var book = await LoadPriceBookAsync(c, tx);

        return new AppSettings(
            Text("objekt", "Novotel / Ibis Budget Münster"),
            Text("kostenstelle", "4900"),
            int.TryParse(Text("pauschale_checks", "30"), Inv, out var p) ? p : 30,
            values.GetValueOrDefault("pauschale_label") ?? "",
            !string.Equals(Text("email_enabled", "true"), "false", StringComparison.OrdinalIgnoreCase),
            book.On(today),
            recipients)
        {
            CarryOver = string.Equals(Text("billing_carry_over", "false"), "true", StringComparison.OrdinalIgnoreCase),
            AutoRun = string.Equals(Text("auto_run_enabled", "false"), "true", StringComparison.OrdinalIgnoreCase),
            ScheduledPrices = book.After(today),
        };
    }

    /// <summary>First day new prices apply when the Director gives no date.</summary>
    public static DateOnly DefaultValidFrom(DateOnly today) => Berlin.FirstOfMonth(today).AddMonths(1);

    public async Task<AppSettings> SaveAsync(CurrentUser user, AppSettings s, CancellationToken ct)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can change prices and recipients.");
        if (string.IsNullOrWhiteSpace(s.Objekt) || s.Objekt.Length > 200) throw BusinessRuleException.BadRequest("Enter the Objekt (up to 200 characters).");
        if (string.IsNullOrWhiteSpace(s.Kostenstelle) || s.Kostenstelle.Length > 40) throw BusinessRuleException.BadRequest("Enter the Kostenstelle.");
        if (s.PauschaleChecks is < 0 or > 1000) throw BusinessRuleException.BadRequest("Flat-rate checks must be between 0 and 1000.");
        foreach (var (key, get) in PriceKeys)
        {
            if (get(s.Prices) is { } v && (v < 0 || v > 100_000)) throw BusinessRuleException.BadRequest("Prices must be numbers, 0 or more.");
        }
        foreach (var e in s.Recipients.Values.SelectMany(x => x))
        {
            if (!IsEmail(e)) throw BusinessRuleException.BadRequest($"\"{e}\" is not a valid email address.");
        }

        var today = clock.Today();
        var validFrom = s.PricesValidFrom ?? DefaultValidFrom(today);
        if (validFrom < today) throw BusinessRuleException.BadRequest("New prices cannot start in the past: past days keep the prices they had.");

        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        var before = await LoadAsync(c, tx, today);
        var book = await LoadPriceBookAsync(c, tx);
        var rows = new List<(string Key, string? Value)>
        {
            ("objekt", s.Objekt.Trim()),
            ("kostenstelle", s.Kostenstelle.Trim()),
            ("pauschale_checks", s.PauschaleChecks.ToString(Inv)),
            ("pauschale_label", s.PauschaleLabel.Trim()),
            ("email_enabled", s.EmailEnabled ? "true" : "false"),
            ("billing_carry_over", s.CarryOver ? "true" : "false"),
            ("auto_run_enabled", s.AutoRun ? "true" : "false"),
        };
        var changed = new List<PriceChange>();
        foreach (var (key, get) in PriceKeys)
        {
            var value = get(s.Prices) is { } v ? Math.Round(v, 2) : (decimal?)null;
            if (value == book.Value(key, validFrom)) continue;
            // A price set for the first time has no past to protect.
            var from = book.HasHistory(key) ? validFrom : Beginning;
            await c.ExecuteAsync(
                """
                UPDATE dbo.price_schedule SET price = @value, created_by = @user, created_at_utc = SYSUTCDATETIME() WHERE price_key = @key AND valid_from = @from;
                IF @@ROWCOUNT = 0 INSERT INTO dbo.price_schedule (price_key, valid_from, price, created_by) VALUES (@key, @from, @value, @user);
                """, new { key, from, value, user = user.User.UserId }, tx);
            changed.Add(new PriceChange(key, from, value));
        }
        foreach (var (key, value) in rows)
        {
            await c.ExecuteAsync(
                """
                UPDATE dbo.app_setting SET setting_value = @value, updated_by = @user, updated_at_utc = SYSUTCDATETIME() WHERE setting_key = @key;
                IF @@ROWCOUNT = 0 INSERT INTO dbo.app_setting (setting_key, setting_value, updated_by) VALUES (@key, @value, @user);
                """, new { key, value, user = user.User.UserId }, tx);
        }
        await c.ExecuteAsync("DELETE FROM dbo.report_recipient", transaction: tx);
        foreach (var (kind, list) in s.Recipients)
        {
            foreach (var email in list.Select(e => e.Trim().ToLowerInvariant()).Distinct())
                await c.ExecuteAsync("INSERT INTO dbo.report_recipient (report_kind, email, created_by) VALUES (@kind, @email, @user)",
                    new { kind = kind.ToString(), email, user = user.User.UserId }, tx);
        }
        if (before.CarryOver != s.CarryOver) await WeeklyBillingService.RecomputeAsync(c, tx, s.CarryOver);
        await audit.DirectorActionAsync(c, tx, user, "SETTINGS_SAVE", null, new { before, after = s with { Prices = before.Prices }, priceChanges = changed }, null);
        await tx.CommitAsync(ct);
        return await GetAsync(ct);
    }

    public async Task<AppSettings> CancelPriceChangeAsync(CurrentUser user, string key, DateOnly validFrom, CancellationToken ct)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can change prices.");
        if (validFrom <= clock.Today()) throw BusinessRuleException.Conflict("Only price changes that have not started yet can be cancelled.");
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        var n = await c.ExecuteAsync("DELETE FROM dbo.price_schedule WHERE price_key = @key AND valid_from = @validFrom", new { key, validFrom }, tx);
        if (n == 0) throw BusinessRuleException.NotFound("This price change does not exist.");
        await audit.DirectorActionAsync(c, tx, user, "PRICE_CHANGE_CANCEL", null, new { key, validFrom }, null);
        await tx.CommitAsync(ct);
        return await GetAsync(ct);
    }

    public static bool IsEmail(string e)
    {
        if (string.IsNullOrWhiteSpace(e) || e.Length > 254 || e.Contains(' ')) return false;
        return MailAddress.TryCreate(e, out var a) && a.Address == e && a.Host.Contains('.');
    }
}
