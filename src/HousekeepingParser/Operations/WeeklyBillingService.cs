using Dapper;
using HousekeepingParser.Core;
using Microsoft.Data.SqlClient;

namespace HousekeepingParser.Operations;

public sealed record BillingDay(HotelId Hotel, DateOnly Date, int Checks, int Allowance);
public sealed record WeeklyBillingTotal(HotelId Hotel, DateOnly WeekStart, DateOnly From, DateOnly To,
    int ConfirmedDays, int Checks, int Allowance, int BillableChecks)
{
    public int CarryIn { get; init; }
    public int CarryOut { get; init; }
}

/// <summary>One ledger line: a Monday–Sunday week cut at the month end, as on the reports.</summary>
public sealed record BillingPeriod(HotelId Hotel, DateOnly WeekStart, DateOnly From, DateOnly To,
    int ConfirmedDays, int Checks, int Allowance, int CarryIn, int CarryOut, int Billed);

public static class WeeklyBillingService
{
    // Confirmed by the user: keep signed amounts (23 - 30 = -7) unless the client switches carry-over on (Q4).
    public static int DailyAmount(int checks, bool flatRateDay, int allowance) => checks - (flatRateDay ? allowance : 0);

    public static DateOnly Monday(DateOnly date) => date.AddDays(-(((int)date.DayOfWeek + 6) % 7));

    public static IReadOnlyList<WeeklyBillingTotal> Aggregate(IEnumerable<BillingDay> days) => days
        .GroupBy(d => (d.Hotel, Week: Monday(d.Date)))
        .Select(g => new WeeklyBillingTotal(g.Key.Hotel, g.Key.Week, g.Min(d => d.Date), g.Max(d => d.Date),
            g.Count(), g.Sum(d => d.Checks), g.Sum(d => d.Allowance), g.Sum(d => d.Checks) - g.Sum(d => d.Allowance)))
        .OrderBy(w => w.WeekStart).ThenBy(w => w.Hotel).ToList();

    public static IReadOnlyList<WeeklyBillingTotal> Month(DateOnly month, IEnumerable<BillingDay> days)
    {
        var first = new DateOnly(month.Year, month.Month, 1);
        // Filter before grouping: a week crossing months contributes only this month's confirmed days.
        // Missing/unconfirmed days incur neither checks nor an assumed allowance.
        return Aggregate(days.Where(d => d.Date >= first && d.Date < first.AddMonths(1)));
    }

    /// <summary>Ledger over all confirmed days; with carry-over, unused allowance reduces the next period.</summary>
    public static IReadOnlyList<BillingPeriod> Ledger(IEnumerable<BillingDay> days, bool carryOver)
    {
        var result = new List<BillingPeriod>();
        foreach (var hotel in days.GroupBy(d => d.Hotel))
        {
            var carry = 0;
            foreach (var g in hotel.GroupBy(d => (Week: Monday(d.Date), d.Date.Year, d.Date.Month)).OrderBy(g => g.Min(d => d.Date)))
            {
                var firstOfMonth = new DateOnly(g.Key.Year, g.Key.Month, 1);
                var from = g.Key.Week > firstOfMonth ? g.Key.Week : firstOfMonth;
                var lastOfMonth = firstOfMonth.AddMonths(1).AddDays(-1);
                var to = g.Key.Week.AddDays(6) < lastOfMonth ? g.Key.Week.AddDays(6) : lastOfMonth;
                var checks = g.Sum(d => d.Checks);
                var allowance = g.Sum(d => d.Allowance);
                var raw = checks - allowance;
                int carryIn = 0, carryOut = 0, billed = raw;
                if (carryOver)
                {
                    carryIn = carry;
                    billed = raw - carryIn;
                    if (billed < 0)
                    {
                        carryOut = -billed;
                        billed = 0;
                    }
                }
                carry = carryOut;
                result.Add(new BillingPeriod(hotel.Key, g.Key.Week, from, to, g.Count(), checks, allowance, carryIn, carryOut, billed));
            }
        }
        return result.OrderBy(p => p.From).ThenBy(p => p.Hotel).ToList();
    }

    /// <summary>Uses the stored ledger for the month's weeks when carry-over is on.</summary>
    public static IReadOnlyList<WeeklyBillingTotal> WithLedger(IReadOnlyList<WeeklyBillingTotal> weeks, IReadOnlyList<BillingPeriod> ledger) => weeks
        .Select(w => ledger.FirstOrDefault(p => p.Hotel == w.Hotel && p.WeekStart == w.WeekStart && p.From <= w.From && p.To >= w.To) is { } p
            ? w with { BillableChecks = p.Billed, CarryIn = p.CarryIn, CarryOut = p.CarryOut }
            : w)
        .ToList();

    /// <summary>Rebuilds the stored ledger from confirmed closes; cheap at two hotels.</summary>
    public static async Task RecomputeAsync(SqlConnection c, SqlTransaction? tx, bool carryOver)
    {
        var days = (await c.QueryAsync<(DateTime Date, byte Hotel, int Checks, bool Flat, int Allowance)>(
            """
            SELECT d.report_date, h.hotel_id, ISNULL(h.checks_pm, 0) + ISNULL(h.checks_apm, 0), h.flat_rate_day, h.pauschale_checks
            FROM dbo.daily_close d JOIN dbo.daily_close_hotel h ON h.close_id = d.close_id
            WHERE d.status = 'confirmed'
            """, transaction: tx))
            .Select(r => new BillingDay((HotelId)r.Hotel, DateOnly.FromDateTime(r.Date), r.Checks, r.Flat ? r.Allowance : 0));
        var ledger = Ledger(days, carryOver);
        await c.ExecuteAsync("DELETE FROM dbo.weekly_billing_summary", transaction: tx);
        await c.ExecuteAsync(
            """
            INSERT INTO dbo.weekly_billing_summary (hotel_id, period_from, period_to, week_start, confirmed_days, checks_done, checks_allowance,
                carry_over_in, carry_over_out, checks_billed)
            VALUES (@hotel, @From, @To, @WeekStart, @ConfirmedDays, @Checks, @Allowance, @CarryIn, @CarryOut, @Billed)
            """, ledger.Select(p => new { hotel = (byte)p.Hotel, p.From, p.To, p.WeekStart, p.ConfirmedDays, p.Checks, p.Allowance, p.CarryIn, p.CarryOut, p.Billed }), tx);
    }

    public static async Task<IReadOnlyList<BillingPeriod>> LoadAsync(SqlConnection c, DateOnly from, DateOnly to)
    {
        var rows = await c.QueryAsync<(byte Hotel, DateTime WeekStart, DateTime From, DateTime To, int Days, int Checks, int Allowance, int In, int Out, int Billed)>(
            """
            SELECT hotel_id, week_start, period_from, period_to, confirmed_days, checks_done, checks_allowance, carry_over_in, carry_over_out, checks_billed
            FROM dbo.weekly_billing_summary WHERE period_to >= @from AND period_from <= @to
            """, new { from, to });
        return rows.Select(r => new BillingPeriod((HotelId)r.Hotel, DateOnly.FromDateTime(r.WeekStart), DateOnly.FromDateTime(r.From),
            DateOnly.FromDateTime(r.To), r.Days, r.Checks, r.Allowance, r.In, r.Out, r.Billed)).ToList();
    }
}
