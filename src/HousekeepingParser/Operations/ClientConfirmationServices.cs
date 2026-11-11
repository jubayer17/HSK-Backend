using Dapper;
using HousekeepingParser.Accounts;
using HousekeepingParser.Audit;
using HousekeepingParser.Core;
using HousekeepingParser.Data;
using Microsoft.Data.SqlClient;

namespace HousekeepingParser.Operations;

// ---------- Q3: public holidays ----------

public enum HolidayTreatment
{
    /// <summary>The flat rate applies on this day, even at a weekend.</summary>
    FLAT_RATE,

    /// <summary>The flat rate is waived; every check is billed.</summary>
    WAIVER,
}

public sealed record Holiday(DateOnly Date, string Label, HolidayTreatment Treatment);

public interface IHolidayService
{
    Task<IReadOnlyList<Holiday>> ListAsync(int year, CancellationToken ct);
    Task<Holiday> SaveAsync(CurrentUser user, Holiday holiday, CancellationToken ct);
    Task DeleteAsync(CurrentUser user, DateOnly date, CancellationToken ct);
}

/// <summary>Holidays set the flat-rate pre-fill of new daily closes.</summary>
public sealed class HolidayService(IDbConnectionFactory db, IAuditLog audit) : IHolidayService
{
    public async Task<IReadOnlyList<Holiday>> ListAsync(int year, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Row>(
            "SELECT holiday_date AS Date, label AS Label, treatment AS Treatment FROM dbo.holiday WHERE YEAR(holiday_date) = @year ORDER BY holiday_date",
            new { year })).Select(r => r.ToModel()).ToList();
    }

    public async Task<Holiday> SaveAsync(CurrentUser user, Holiday h, CancellationToken ct)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can set public holidays.");
        var label = h.Label.Trim();
        if (label.Length is 0 or > 100) throw BusinessRuleException.BadRequest("Enter a name for the holiday (up to 100 characters).");
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            UPDATE dbo.holiday SET label = @label, treatment = @treatment WHERE holiday_date = @date;
            IF @@ROWCOUNT = 0 INSERT INTO dbo.holiday (holiday_date, label, treatment, created_by) VALUES (@date, @label, @treatment, @user);
            """, new { date = h.Date, label, treatment = h.Treatment.ToString(), user = user.User.UserId }, tx);
        await audit.DirectorActionAsync(c, tx, user, "HOLIDAY_SAVE", null, new { h.Date, label, treatment = h.Treatment.ToString() }, null);
        await tx.CommitAsync(ct);
        return h with { Label = label };
    }

    public async Task DeleteAsync(CurrentUser user, DateOnly date, CancellationToken ct)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can set public holidays.");
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        if (await c.ExecuteAsync("DELETE FROM dbo.holiday WHERE holiday_date = @date", new { date }, tx) == 0)
            throw BusinessRuleException.NotFound("This day is not marked as a holiday.");
        await audit.DirectorActionAsync(c, tx, user, "HOLIDAY_DELETE", null, new { date }, null);
        await tx.CommitAsync(ct);
    }

    internal static async Task<Holiday?> FindAsync(SqlConnection c, SqlTransaction? tx, DateOnly date) =>
        (await c.QuerySingleOrDefaultAsync<Row>(
            "SELECT holiday_date AS Date, label AS Label, treatment AS Treatment FROM dbo.holiday WHERE holiday_date = @date", new { date }, tx))?.ToModel();

    /// <summary>Flat-rate pre-fill: a holiday decides, otherwise Monday–Friday.</summary>
    public static bool FlatRateDefault(DateOnly date, Holiday? holiday) => holiday?.Treatment switch
    {
        HolidayTreatment.FLAT_RATE => true,
        HolidayTreatment.WAIVER => false,
        _ => date.DayOfWeek is >= DayOfWeek.Monday and <= DayOfWeek.Friday,
    };

    private sealed class Row
    {
        public DateOnly Date { get; set; }
        public string Label { get; set; } = "";
        public string Treatment { get; set; } = "";
        public Holiday ToModel() => new(Date, Label, Enum.Parse<HolidayTreatment>(Treatment));
    }
}

// ---------- Q5: room count override ----------

public sealed record RoomCountOverride(HotelId Hotel, DateOnly Date, int? ParsedRooms, int? SummaryRooms, int OverrideRooms, string Reason, string CreatedBy, DateTime CreatedAtUtc);

public interface IRoomCountOverrideService
{
    Task<IReadOnlyList<RoomCountOverride>> ListAsync(DateOnly date, CancellationToken ct);
    Task<RoomCountOverride> SetAsync(CurrentUser user, HotelId hotel, DateOnly date, int rooms, string reason, CancellationToken ct);
    Task DeleteAsync(CurrentUser user, HotelId hotel, DateOnly date, CancellationToken ct);
}

/// <summary>The Director's room total replaces the Opera summary total for that day's close and billing.</summary>
public sealed class RoomCountOverrideService(IDbConnectionFactory db, IAuditLog audit, IClock clock) : IRoomCountOverrideService
{
    public async Task<IReadOnlyList<RoomCountOverride>> ListAsync(DateOnly date, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await LoadAsync(c, null, date)).Values.OrderBy(o => o.Hotel).ToList();
    }

    public async Task<RoomCountOverride> SetAsync(CurrentUser user, HotelId hotel, DateOnly date, int rooms, string reason, CancellationToken ct)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can override a room count.");
        if (rooms is < 0 or > 1000) throw BusinessRuleException.BadRequest("The room count must be between 0 and 1000.");
        if (date > clock.Today()) throw BusinessRuleException.BadRequest("A room count cannot be set for a future day.");
        var why = reason.Trim();
        if (why.Length is < 3 or > 300) throw BusinessRuleException.BadRequest("Give a short reason for the override (3 to 300 characters).");
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await EnsureOpenAsync(c, tx, date);
        var sheet = await DailyCloseService.SheetAsync(c, tx, hotel, date);
        int? parsed = sheet is null ? null : await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM dbo.room_rows WHERE file_id = @file", new { file = sheet.FileId }, tx);
        var p = new { hotel = (byte)hotel, date, parsed, summary = sheet?.Summary.TotalRooms, rooms, why, user = user.User.UserId };
        await c.ExecuteAsync(
            """
            DELETE FROM dbo.room_count_override WHERE hotel_id = @hotel AND report_date = @date;
            INSERT INTO dbo.room_count_override (hotel_id, report_date, parsed_rooms, summary_rooms, override_rooms, reason, created_by)
            VALUES (@hotel, @date, @parsed, @summary, @rooms, @why, @user);
            """, p, tx);
        await audit.DirectorActionAsync(c, tx, user, "ROOM_COUNT_OVERRIDE", hotel, new { date, parsed, summary = p.summary, rooms }, why);
        await tx.CommitAsync(ct);
        return (await LoadAsync(c, null, date))[hotel];
    }

    public async Task DeleteAsync(CurrentUser user, HotelId hotel, DateOnly date, CancellationToken ct)
    {
        if (!user.IsDirector) throw BusinessRuleException.Forbidden("Only the Hotel Director can override a room count.");
        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        await EnsureOpenAsync(c, tx, date);
        if (await c.ExecuteAsync("DELETE FROM dbo.room_count_override WHERE hotel_id = @hotel AND report_date = @date", new { hotel = (byte)hotel, date }, tx) == 0)
            throw BusinessRuleException.NotFound("There is no override for this day.");
        await audit.DirectorActionAsync(c, tx, user, "ROOM_COUNT_OVERRIDE_REMOVE", hotel, new { date }, null);
        await tx.CommitAsync(ct);
    }

    private static async Task EnsureOpenAsync(SqlConnection c, SqlTransaction tx, DateOnly date)
    {
        // A confirmed day is a snapshot; reopen it first.
        var status = await c.ExecuteScalarAsync<string?>("SELECT status FROM dbo.daily_close WITH (UPDLOCK) WHERE report_date = @date", new { date }, tx);
        if (status == "confirmed") throw BusinessRuleException.Conflict("This day is confirmed. Reopen it before changing the room count.");
    }

    internal static async Task<IReadOnlyDictionary<HotelId, RoomCountOverride>> LoadAsync(SqlConnection c, SqlTransaction? tx, DateOnly date) =>
        (await c.QueryAsync<Row>(
            """
            SELECT o.hotel_id AS Hotel, o.report_date AS Date, o.parsed_rooms AS ParsedRooms, o.summary_rooms AS SummaryRooms, o.override_rooms AS OverrideRooms,
                   o.reason AS Reason, u.display_label AS CreatedBy, o.created_at_utc AS CreatedAtUtc
            FROM dbo.room_count_override o JOIN dbo.app_user u ON u.user_id = o.created_by WHERE o.report_date = @date
            """, new { date }, tx)).ToDictionary(r => (HotelId)r.Hotel, r => r.ToModel());

    private sealed class Row
    {
        public byte Hotel { get; set; }
        public DateOnly Date { get; set; }
        public int? ParsedRooms { get; set; }
        public int? SummaryRooms { get; set; }
        public int OverrideRooms { get; set; }
        public string Reason { get; set; } = "";
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public RoomCountOverride ToModel() => new((HotelId)Hotel, Date, ParsedRooms, SummaryRooms, OverrideRooms, Reason, CreatedBy, CreatedAtUtc);
    }
}

// ---------- Q9: follow-up bookings (stay extensions) ----------

public sealed record NewFollowUpBooking(HotelId Hotel, string RoomNo, DateOnly NewDeparture, string? NewRoomNo,
    bool CleanerAvailable, string? CleanedByType, string? EmployeeName, string? Note);

public sealed record FollowUpBooking(Guid Id, HotelId Hotel, DateOnly LoggedDate, string RoomNo, DateOnly ArrivalDate, DateOnly? OldDeparture,
    DateOnly NewDeparture, string? NewRoomNo, Guid? RoomMoveId, string CreatedBy, DateTime CreatedAtUtc);

public interface IFollowUpBookingService
{
    Task<IReadOnlyList<FollowUpBooking>> ListAsync(DateOnly? date, CancellationToken ct);
    Task<FollowUpBooking> AddAsync(CurrentUser user, NewFollowUpBooking booking, CancellationToken ct);
}

/// <summary>Extends the current stay; a room change also books a Red room-move clean (Q9).</summary>
public sealed class FollowUpBookingService(IDbConnectionFactory db, IRoomMoveService moves, IAuditLog audit, IClock clock) : IFollowUpBookingService
{
    public async Task<IReadOnlyList<FollowUpBooking>> ListAsync(DateOnly? date, CancellationToken ct)
    {
        await using var c = await db.OpenAsync(ct);
        return (await c.QueryAsync<Row>(
            """
            SELECT TOP (500) b.booking_id AS Id, b.hotel_id AS Hotel, b.logged_date AS LoggedDate, b.room_no AS RoomNo, b.arrival_date AS ArrivalDate,
                   b.old_departure AS OldDeparture, b.new_departure AS NewDeparture, b.new_room_no AS NewRoomNo, b.room_move_id AS RoomMoveId,
                   u.display_label AS CreatedBy, b.created_at_utc AS CreatedAtUtc
            FROM dbo.follow_up_booking_log b JOIN dbo.app_user u ON u.user_id = b.created_by
            WHERE @date IS NULL OR b.logged_date = @date
            ORDER BY b.created_at_utc DESC
            """, new { date })).Select(r => r.ToModel()).ToList();
    }

    public async Task<FollowUpBooking> AddAsync(CurrentUser user, NewFollowUpBooking b, CancellationToken ct)
    {
        var today = clock.Today();
        var room = b.RoomNo.Trim();
        var newRoom = string.IsNullOrWhiteSpace(b.NewRoomNo) ? null : b.NewRoomNo.Trim();
        var shortName = Hotels.ShortName(b.Hotel);
        if (!RoomInventory.Contains(b.Hotel, room)) throw BusinessRuleException.BadRequest($"Room {(room.Length > 0 ? room : "?")} does not exist at {shortName}.");
        if (b.NewDeparture <= today) throw BusinessRuleException.BadRequest("The new departure must be after today.");
        if (b.NewDeparture > today.AddDays(365)) throw BusinessRuleException.BadRequest("The new departure is more than a year away.");
        // Validates the room change with the same rules as a room move.
        var move = newRoom is null ? null : RoomMoveService.Validate(new NewRoomMove(b.Hotel, room, newRoom, b.CleanerAvailable,
            b.CleanedByType ?? "", b.EmployeeName, string.IsNullOrWhiteSpace(b.Note) ? "Follow-up booking" : b.Note));

        await using var c = await db.OpenAsync(ct);
        await using var tx = (SqlTransaction)await c.BeginTransactionAsync(ct);
        var hotel = (byte)b.Hotel;
        var stay = await c.QueryFirstOrDefaultAsync<(Guid Id, DateTime Arrival, DateTime? Departure)>(
            """
            SELECT TOP (1) assignment_id, arrival_date, departure_date FROM dbo.guest_rhythm_assignment WITH (UPDLOCK)
            WHERE hotel_id = @hotel AND room_no = @room AND arrival_date <= @today AND (departure_date IS NULL OR departure_date >= @today)
            ORDER BY arrival_date DESC
            """, new { hotel, room, today }, tx);
        if (stay.Id == Guid.Empty)
            throw BusinessRuleException.Conflict($"No current stay is known for room {room} at {shortName}. Stays come from the morning upload.");
        var arrival = DateOnly.FromDateTime(stay.Arrival);
        DateOnly? oldDeparture = stay.Departure is { } d ? DateOnly.FromDateTime(d) : null;
        if (oldDeparture is { } od && b.NewDeparture <= od)
            throw BusinessRuleException.BadRequest($"The new departure must be after the current one ({od:dd.MM.yyyy}).");

        Guid? moveId = null;
        if (move is not null)
        {
            if (await c.ExecuteScalarAsync<int>(
                    "SELECT COUNT(*) FROM dbo.guest_rhythm_assignment WHERE hotel_id = @hotel AND room_no = @newRoom AND arrival_date <= @today AND (departure_date IS NULL OR departure_date > @today)",
                    new { hotel, newRoom, today }, tx) > 0)
                throw BusinessRuleException.Conflict($"Room {newRoom} is still occupied.");
            moveId = await moves.InsertAsync(c, tx, user, move, today, null);
            // The guest leaves the old room today and keeps the rhythm frozen at check-in (Q2).
            await c.ExecuteAsync("UPDATE dbo.guest_rhythm_assignment SET departure_date = @today WHERE assignment_id = @id", new { today, id = stay.Id }, tx);
            await c.ExecuteAsync(
                """
                IF NOT EXISTS (SELECT 1 FROM dbo.guest_rhythm_assignment WHERE hotel_id = @hotel AND room_no = @newRoom AND arrival_date = @arrival)
                INSERT INTO dbo.guest_rhythm_assignment (hotel_id, room_no, arrival_date, departure_date, rhythm_type, config_id)
                SELECT hotel_id, @newRoom, arrival_date, @newDeparture, rhythm_type, config_id FROM dbo.guest_rhythm_assignment WHERE assignment_id = @id
                """, new { hotel, newRoom, arrival, newDeparture = b.NewDeparture, id = stay.Id }, tx);
        }
        else
        {
            await c.ExecuteAsync("UPDATE dbo.guest_rhythm_assignment SET departure_date = @newDeparture WHERE assignment_id = @id",
                new { newDeparture = b.NewDeparture, id = stay.Id }, tx);
        }

        var id = Guid.NewGuid();
        await c.ExecuteAsync(
            """
            INSERT INTO dbo.follow_up_booking_log (booking_id, hotel_id, logged_date, room_no, arrival_date, old_departure, new_departure, new_room_no, room_move_id, created_by)
            VALUES (@id, @hotel, @today, @room, @arrival, @oldDeparture, @newDeparture, @newRoom, @moveId, @user)
            """, new { id, hotel, today, room, arrival, oldDeparture, newDeparture = b.NewDeparture, newRoom, moveId, user = user.User.UserId }, tx);
        await audit.ConfirmationAsync(c, tx, user, "FOLLOW_UP_BOOKING_ADD", "follow_up_booking_log", id,
            new { hotelId = (int)b.Hotel, room, oldDeparture, newDeparture = b.NewDeparture, newRoom });
        await tx.CommitAsync(ct);
        return new FollowUpBooking(id, b.Hotel, today, room, arrival, oldDeparture, b.NewDeparture, newRoom, moveId, user.User.DisplayName, clock.UtcNow);
    }

    private sealed class Row
    {
        public Guid Id { get; set; }
        public byte Hotel { get; set; }
        public DateOnly LoggedDate { get; set; }
        public string RoomNo { get; set; } = "";
        public DateOnly ArrivalDate { get; set; }
        public DateOnly? OldDeparture { get; set; }
        public DateOnly NewDeparture { get; set; }
        public string? NewRoomNo { get; set; }
        public Guid? RoomMoveId { get; set; }
        public string CreatedBy { get; set; } = "";
        public DateTime CreatedAtUtc { get; set; }
        public FollowUpBooking ToModel() => new(Id, (HotelId)Hotel, LoggedDate, RoomNo, ArrivalDate, OldDeparture, NewDeparture, NewRoomNo, RoomMoveId, CreatedBy, CreatedAtUtc);
    }
}
