using Dapper;
using HousekeepingParser.Accounts;
using HousekeepingParser.Audit;
using HousekeepingParser.Core;
using HousekeepingParser.Operations;
using Xunit;

namespace HousekeepingParser.Tests;

/// <summary>Pure rules for Q3 (holidays), Q4 (carry-over) and effective-dated prices.</summary>
public class ClientConfirmationTests
{
    private static readonly DateOnly Mon = new(2026, 10, 19);

    [Fact]
    public void Carry_over_off_keeps_signed_weekly_amounts()
    {
        var days = new[] { new BillingDay(HotelId.Novotel, Mon, 23, 30), new BillingDay(HotelId.Novotel, Mon.AddDays(7), 45, 30) };
        var ledger = WeeklyBillingService.Ledger(days, carryOver: false);
        Assert.Equal([-7, 15], ledger.Select(p => p.Billed));
        Assert.All(ledger, p => Assert.Equal(0, p.CarryIn + p.CarryOut));
    }

    [Fact]
    public void Carry_over_moves_unused_allowance_into_the_next_period()
    {
        var days = new[]
        {
            new BillingDay(HotelId.Novotel, Mon, 23, 30),
            new BillingDay(HotelId.Novotel, Mon.AddDays(7), 45, 30),
            new BillingDay(HotelId.IbisBudget, Mon, 40, 30),
        };
        var ledger = WeeklyBillingService.Ledger(days, carryOver: true);
        var novotel = ledger.Where(p => p.Hotel == HotelId.Novotel).ToList();
        Assert.Equal((0, 0, 7), (novotel[0].Billed, novotel[0].CarryIn, novotel[0].CarryOut));
        Assert.Equal((8, 7, 0), (novotel[1].Billed, novotel[1].CarryIn, novotel[1].CarryOut));
        // Hotels never share a carry.
        Assert.Equal(10, ledger.Single(p => p.Hotel == HotelId.IbisBudget).Billed);
    }

    [Fact]
    public void Ledger_splits_a_week_at_the_month_end_like_the_reports()
    {
        var days = new[] { new BillingDay(HotelId.Novotel, new DateOnly(2026, 8, 31), 23, 30), new BillingDay(HotelId.Novotel, new DateOnly(2026, 9, 1), 45, 30) };
        var ledger = WeeklyBillingService.Ledger(days, carryOver: true);
        Assert.Equal(2, ledger.Count);
        Assert.Equal((new DateOnly(2026, 8, 31), new DateOnly(2026, 8, 31)), (ledger[0].From, ledger[0].To));
        Assert.Equal((new DateOnly(2026, 9, 1), new DateOnly(2026, 9, 6)), (ledger[1].From, ledger[1].To));
        Assert.Equal(8, ledger[1].Billed);
    }

    [Fact]
    public void Holiday_treatment_decides_the_flat_rate_prefill()
    {
        var saturday = new DateOnly(2026, 10, 10);
        Assert.False(HolidayService.FlatRateDefault(saturday, null));
        Assert.True(HolidayService.FlatRateDefault(Mon, null));
        Assert.True(HolidayService.FlatRateDefault(saturday, new Holiday(saturday, "x", HolidayTreatment.FLAT_RATE)));
        Assert.False(HolidayService.FlatRateDefault(Mon, new Holiday(Mon, "x", HolidayTreatment.WAIVER)));
    }

    [Fact]
    public void Price_book_returns_the_price_valid_on_each_day()
    {
        var book = new PriceBook(new Dictionary<string, SortedList<DateOnly, decimal?>>
        {
            ["price_room_novotel"] = new() { [new DateOnly(2000, 1, 1)] = 10m, [new DateOnly(2026, 11, 1)] = 12m },
        });
        Assert.Equal(10m, book.On(new DateOnly(2026, 10, 31)).RoomNovotel);
        Assert.Equal(12m, book.On(new DateOnly(2026, 11, 1)).RoomNovotel);
        Assert.Null(book.On(new DateOnly(2026, 11, 1)).RoomIbis);
        Assert.Single(book.After(new DateOnly(2026, 10, 10)));
        Assert.Equal(new DateOnly(2026, 11, 1), SettingsService.DefaultValidFrom(new DateOnly(2026, 10, 10)));
    }
}

public sealed partial class DatabaseTests
{
    private static Prices OnlyRooms(decimal novotel, decimal ibis) => new(novotel, ibis, null, null, null, null, null, null, null);

    [DockerFact]
    public async Task Price_change_applies_from_its_date_and_past_days_keep_the_old_price()
    {
        var e = await CreateAsync();
        var settings = new SettingsService(e.Db, new SqlAuditLog(), e.Clock);
        var s = await settings.GetAsync(default);

        // First prices have no history to protect: they apply to every day.
        await settings.SaveAsync(e.Director, s with { Prices = OnlyRooms(10m, 5m) }, default);
        var book = await settings.PriceBookAsync(default);
        Assert.Equal(10m, book.On(new DateOnly(2026, 1, 1)).RoomNovotel);

        // A change defaults to the 1st of next month.
        s = await settings.GetAsync(default);
        var saved = await settings.SaveAsync(e.Director, s with { Prices = OnlyRooms(12m, 5m) }, default);
        Assert.Equal(10m, saved.Prices.RoomNovotel);
        var change = Assert.Single(saved.ScheduledPrices);
        Assert.Equal(("price_room_novotel", new DateOnly(2026, 11, 1), (decimal?)12m), (change.Key, change.ValidFrom, change.Price));
        book = await settings.PriceBookAsync(default);
        Assert.Equal(10m, book.On(new DateOnly(2026, 10, 31)).RoomNovotel);
        Assert.Equal(12m, book.On(new DateOnly(2026, 11, 1)).RoomNovotel);

        var past = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            settings.SaveAsync(e.Director, s with { Prices = OnlyRooms(15m, 5m), PricesValidFrom = new DateOnly(2026, 10, 1) }, default));
        Assert.Equal(400, past.Status);

        var cancelled = await settings.CancelPriceChangeAsync(e.Director, "price_room_novotel", new DateOnly(2026, 11, 1), default);
        Assert.Empty(cancelled.ScheduledPrices);
    }

    [DockerFact]
    public async Task Holiday_sets_the_flat_rate_prefill_of_a_new_close()
    {
        var e = await CreateAsync();
        var audit = new SqlAuditLog();
        var holidays = new HolidayService(e.Db, audit);
        var closes = new DailyCloseService(e.Db, new RoomCheckService(e.Db, audit, e.Clock), audit, e.Clock);
        var saturday = e.Clock.Today();
        Assert.All((await closes.GetAsync(saturday, default)).Input.Hotels, h => Assert.False(h.FlatRateDay));

        await holidays.SaveAsync(e.Director, new Holiday(saturday, "Stadtfest", HolidayTreatment.FLAT_RATE), default);
        var view = await closes.GetAsync(saturday, default);
        Assert.Equal("Stadtfest", view.Holiday?.Label);
        Assert.All(view.Input.Hotels, h => Assert.True(h.FlatRateDay));

        var friday = saturday.AddDays(-1);
        await holidays.SaveAsync(e.Director, new Holiday(friday, "Feiertag", HolidayTreatment.WAIVER), default);
        Assert.All((await closes.GetAsync(friday, default)).Input.Hotels, h => Assert.False(h.FlatRateDay));

        var denied = await Assert.ThrowsAsync<BusinessRuleException>(() => holidays.SaveAsync(e.Operations, new Holiday(friday, "x", HolidayTreatment.WAIVER), default));
        Assert.Equal(403, denied.Status);
        Assert.Equal(2, (await holidays.ListAsync(2026, default)).Count);
    }

    [DockerFact]
    public async Task Room_count_override_replaces_the_total_and_is_locked_after_confirmation()
    {
        var e = await CreateAsync();
        var audit = new SqlAuditLog();
        var overrides = new RoomCountOverrideService(e.Db, audit, e.Clock);
        var closes = new DailyCloseService(e.Db, new RoomCheckService(e.Db, audit, e.Clock), audit, e.Clock);
        var day = e.Clock.Today();

        var denied = await Assert.ThrowsAsync<BusinessRuleException>(() => overrides.SetAsync(e.Operations, HotelId.Novotel, day, 84, "summary says 84", default));
        Assert.Equal(403, denied.Status);
        await overrides.SetAsync(e.Director, HotelId.Novotel, day, 84, "summary says 84", default);

        var view = await closes.GetAsync(day, default);
        Assert.Equal(84, view.Hotel(HotelId.Novotel).TotalRooms);
        Assert.Equal(84, view.Hotel(HotelId.Novotel).Override?.OverrideRooms);

        // The close must add up to the override, then confirms with it as the snapshot.
        var input = view.Input with
        {
            Hotels = view.Input.Hotels.Select(h => h with
            {
                Cleaners = [new CloseCleaner(null, "A.", h.Hotel == HotelId.Novotel ? 84 : 0, 0, 0, 0, null, null, 0m)],
                Rooms = h.Rooms.ToDictionary(kv => kv.Key, _ => (IReadOnlyList<string>)[]),
            }).ToList(),
        };
        var confirmed = await closes.ConfirmAsync(e.Operations, day, input, default);
        Assert.Equal(84, confirmed.Hotel(HotelId.Novotel).TotalRooms);

        var locked = await Assert.ThrowsAsync<BusinessRuleException>(() => overrides.SetAsync(e.Director, HotelId.Novotel, day, 80, "changed", default));
        Assert.Equal(409, locked.Status);
    }

    [DockerFact]
    public async Task Carry_over_switch_rebuilds_the_billing_ledger()
    {
        var e = await CreateAsync();
        var audit = new SqlAuditLog();
        var checks = new RoomCheckService(e.Db, audit, e.Clock);
        var closes = new DailyCloseService(e.Db, checks, audit, e.Clock);
        var settings = new SettingsService(e.Db, audit, e.Clock);
        var rooms = RoomInventory.Rooms(HotelId.Novotel).ToArray();

        // Two Mondays: 23 checks on a flat-rate day (-7), then 45 (+15).
        foreach (var (day, count) in new[] { (new DateOnly(2026, 9, 28), 23), (new DateOnly(2026, 10, 5), 45) })
        {
            await checks.AddAsync(e.Operations, new(HotelId.Novotel, day, null, "ProjectManager", "PM", rooms.Take(count).ToArray(), null), default);
            var input = (await closes.GetAsync(day, default)).Input;
            input = input with
            {
                Hotels = input.Hotels.Select(h => h with
                {
                    FlatRateDay = h.Hotel == HotelId.Novotel,
                    PauschaleChecks = 30,
                    Cleaners = [],
                    Rooms = h.Rooms.ToDictionary(kv => kv.Key, _ => (IReadOnlyList<string>)[]),
                }).ToList(),
            };
            await closes.ConfirmAsync(e.Operations, day, input, default);
        }

        async Task<int[]> Billed()
        {
            await using var c = await e.Db.OpenAsync(default);
            return (await WeeklyBillingService.LoadAsync(c, new DateOnly(2026, 9, 1), new DateOnly(2026, 10, 31)))
                .Where(p => p.Hotel == HotelId.Novotel).OrderBy(p => p.From).Select(p => p.Billed).ToArray();
        }

        Assert.Equal(new[] { -7, 15 }, await Billed());
        var s = await settings.GetAsync(default);
        await settings.SaveAsync(e.Director, s with { CarryOver = true }, default);
        Assert.Equal(new[] { 0, 8 }, await Billed());
    }

    [DockerFact]
    public async Task Follow_up_booking_extends_the_stay_and_a_room_change_books_a_red_clean()
    {
        var e = await CreateAsync();
        var audit = new SqlAuditLog();
        var moves = new RoomMoveService(e.Db, audit, e.Clock);
        var followUps = new FollowUpBookingService(e.Db, moves, audit, e.Clock);
        var today = e.Clock.Today();
        var rooms = RoomInventory.Rooms(HotelId.Novotel).Take(3).ToArray();
        await using (var c = await e.Db.OpenAsync(default))
        {
            foreach (var room in rooms.Take(2))
                await c.ExecuteAsync(
                    "INSERT INTO dbo.guest_rhythm_assignment (hotel_id, room_no, arrival_date, departure_date, rhythm_type) VALUES (2, @room, @arrival, @departure, 'TwoTages')",
                    new { room, arrival = today.AddDays(-2), departure = today.AddDays(1) });
        }

        var extended = await followUps.AddAsync(e.Operations, new(HotelId.Novotel, rooms[0], today.AddDays(4), null, false, null, null, null), default);
        Assert.Equal(today.AddDays(1), extended.OldDeparture);
        Assert.Null(extended.RoomMoveId);

        var moved = await followUps.AddAsync(e.Operations, new(HotelId.Novotel, rooms[1], today.AddDays(3), rooms[2], true, "External", null, null), default);
        Assert.NotNull(moved.RoomMoveId);
        var move = Assert.Single(await moves.ListAsync(today, default));
        Assert.Equal((rooms[1], rooms[2]), (move.RoomNo, move.ToRoomNo));

        await using (var c = await e.Db.OpenAsync(default))
        {
            var departures = (await c.QueryAsync<(string Room, DateTime Departure)>(
                "SELECT room_no, departure_date FROM dbo.guest_rhythm_assignment WHERE hotel_id = 2")).ToDictionary(r => r.Room, r => DateOnly.FromDateTime(r.Departure));
            Assert.Equal(today.AddDays(4), departures[rooms[0]]);
            Assert.Equal(today, departures[rooms[1]]);
            Assert.Equal(today.AddDays(3), departures[rooms[2]]);
        }

        var unknown = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            followUps.AddAsync(e.Operations, new(HotelId.IbisBudget, RoomInventory.Rooms(HotelId.IbisBudget).First(), today.AddDays(2), null, false, null, null, null), default));
        Assert.Equal(409, unknown.Status);
        Assert.Equal(2, (await followUps.ListAsync(today, default)).Count);
    }

    [DockerFact]
    public async Task Director_manages_sign_in_accounts_and_deactivation_ends_sessions()
    {
        var e = await CreateAsync();
        var users = new UserAdminService(e.Db, new SqlAuditLog());

        Assert.Equal(403, (await Assert.ThrowsAsync<BusinessRuleException>(() => users.ListAsync(e.Operations, default))).Status);
        Assert.Equal(400, (await Assert.ThrowsAsync<BusinessRuleException>(() =>
            users.SaveAsync(e.Director, null, new("night.shift", "Night shift", Role.Operations, true, "short"), default))).Status);

        var created = await users.SaveAsync(e.Director, null, new("Night.Shift", "Night shift", Role.Operations, true, "a-long-password"), default);
        Assert.Equal("night.shift", created.Username);
        var (_, token, _) = await e.Auth.LoginAsync("night.shift", "a-long-password", default);
        Assert.NotNull(await e.Auth.ResolveAsync(token, default));

        await users.SaveAsync(e.Director, created.Id, new("night.shift", "Night shift", Role.Operations, false, null), default);
        Assert.Null(await e.Auth.ResolveAsync(token, default));
        await Assert.ThrowsAsync<BusinessRuleException>(() => e.Auth.LoginAsync("night.shift", "a-long-password", default));

        var self = await Assert.ThrowsAsync<BusinessRuleException>(() =>
            users.SaveAsync(e.Director, e.Director.User.UserId, new("director", "Hotel Director", Role.Operations, true, null), default));
        Assert.Equal(409, self.Status);
        Assert.Equal(3, (await users.ListAsync(e.Director, default)).Count);
    }

    [DockerFact]
    public async Task Auto_run_reads_the_opera_inbox_only_when_enabled_and_once_a_day()
    {
        var e = await CreateAsync();
        await SetBothRhythms(e);
        var settings = new SettingsService(e.Db, new SqlAuditLog(), e.Clock);
        var auto = new HousekeepingParser.Runs.AutoRunService(e.Db, e.Blobs, e.Runs, settings, e.Clock,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<HousekeepingParser.Runs.AutoRunService>.Instance);
        const string inbox = HousekeepingParser.Storage.Containers.OperaInbox;
        await e.Blobs.UploadAsync(inbox, "ibis.pdf", SyntheticPdf.Create(6, Fixtures.Ibis0830), default);
        await e.Blobs.UploadAsync(inbox, "novotel.pdf", SyntheticPdf.Create(6, Fixtures.Novotel0830), default);

        Assert.Equal("disabled", (await auto.CreateRunAsync(default)).Status);
        Assert.Equal(2, (await e.Blobs.ListAsync(inbox, default)).Count);

        await settings.SaveAsync(e.Director, (await settings.GetAsync(default)) with { AutoRun = true }, default);
        var started = await auto.CreateRunAsync(default);
        Assert.Equal(("started", 2), (started.Status, started.Files));
        Assert.Empty(await e.Blobs.ListAsync(inbox, default));
        Assert.Equal(2, (await e.Blobs.ListAsync(HousekeepingParser.Storage.Containers.Archive, default)).Count);

        await e.Blobs.UploadAsync(inbox, "late.pdf", SyntheticPdf.Create(6, Fixtures.Ibis0830), default);
        Assert.Equal("already_ran", (await auto.CreateRunAsync(default)).Status);

        // The system account never appears in the account list and cannot sign in.
        var users = new UserAdminService(e.Db, new SqlAuditLog());
        Assert.DoesNotContain(await users.ListAsync(e.Director, default), u => u.Username == UserAdminService.SystemUsername);
    }
}
