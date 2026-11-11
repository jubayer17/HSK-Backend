using HousekeepingParser.Accounts;
using HousekeepingParser.Core;
using HousekeepingParser.Operations;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Azure.Functions.Worker;
using static HousekeepingParser.Functions.OperationsFunctions;

namespace HousekeepingParser.Functions;

/// <summary>Holidays (Q3), room count overrides (Q5), follow-up bookings (Q9) and sign-in accounts.</summary>
public sealed class AdminFunctions(
    Api api,
    IHolidayService holidays,
    IRoomCountOverrideService overrides,
    IFollowUpBookingService followUps,
    IUserAdminService users,
    IClock clock)
{
    // ---------- holidays ----------

    [Function("HolidayList")]
    public Task<IActionResult> HolidayList([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "holidays")] HttpRequest req) =>
        api.RunAsync(req, async _ =>
        {
            var year = int.TryParse(req.Query["year"], out var y) && y is > 2000 and < 2100 ? y : clock.Today().Year;
            return Api.Ok((await holidays.ListAsync(year, req.HttpContext.RequestAborted)).Select(ToDto));
        });

    [Function("HolidaySave")]
    public Task<IActionResult> HolidaySave([HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "holidays/{date}")] HttpRequest req, string date) =>
        api.RunAsync(req, async user =>
        {
            var b = await Api.ReadJsonAsync<SaveHolidayRequest>(req);
            if (!b.Confirmed) throw BusinessRuleException.BadRequest("The holiday must be confirmed.");
            if (!Enum.TryParse<HolidayTreatment>(b.Treatment, out var treatment) || !Enum.IsDefined(treatment))
                throw BusinessRuleException.BadRequest("Choose FLAT_RATE or WAIVER.");
            return Api.Ok(ToDto(await holidays.SaveAsync(user, new Holiday(RequiredDate(date), b.Label ?? "", treatment), req.HttpContext.RequestAborted)));
        });

    [Function("HolidayDelete")]
    public Task<IActionResult> HolidayDelete([HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "holidays/{date}")] HttpRequest req, string date) =>
        api.RunAsync(req, async user =>
        {
            await holidays.DeleteAsync(user, RequiredDate(date), req.HttpContext.RequestAborted);
            return new NoContentResult();
        });

    internal static HolidayDto ToDto(Holiday h) => new(Date(h.Date), h.Label, h.Treatment.ToString());

    // ---------- room count override ----------

    [Function("RoomCountOverrideList")]
    public Task<IActionResult> RoomCountOverrideList([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "room-count-overrides/{date}")] HttpRequest req, string date) =>
        api.RunAsync(req, async _ => Api.Ok((await overrides.ListAsync(RequiredDate(date), req.HttpContext.RequestAborted)).Select(ToDto)));

    [Function("RoomCountOverrideSet")]
    public Task<IActionResult> RoomCountOverrideSet([HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "room-count-overrides/{date}")] HttpRequest req, string date) =>
        api.RunAsync(req, async user =>
        {
            var b = await Api.ReadJsonAsync<SetRoomCountOverrideRequest>(req);
            if (!b.Confirmed) throw BusinessRuleException.BadRequest("The override must be confirmed.");
            var o = await overrides.SetAsync(user, RhythmFunctions.ParseHotel(b.HotelId), RequiredDate(date), b.Rooms, b.Reason ?? "", req.HttpContext.RequestAborted);
            return Api.Ok(ToDto(o));
        });

    [Function("RoomCountOverrideDelete")]
    public Task<IActionResult> RoomCountOverrideDelete(
        [HttpTrigger(AuthorizationLevel.Anonymous, "delete", Route = "room-count-overrides/{date}/{hotelId:int}")] HttpRequest req, string date, int hotelId) =>
        api.RunAsync(req, async user =>
        {
            await overrides.DeleteAsync(user, RhythmFunctions.ParseHotel(hotelId), RequiredDate(date), req.HttpContext.RequestAborted);
            return new NoContentResult();
        });

    internal static RoomCountOverrideDto ToDto(RoomCountOverride o) =>
        new((int)o.Hotel, Date(o.Date), o.ParsedRooms, o.SummaryRooms, o.OverrideRooms, o.Reason, o.CreatedBy, Iso(o.CreatedAtUtc));

    // ---------- follow-up bookings ----------

    [Function("FollowUpBookingList")]
    public Task<IActionResult> FollowUpBookingList([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "follow-up-bookings")] HttpRequest req) =>
        api.RunAsync(req, async _ => Api.Ok((await followUps.ListAsync(OptionalDate(req.Query["date"]), req.HttpContext.RequestAborted)).Select(ToDto)));

    [Function("FollowUpBookingAdd")]
    public Task<IActionResult> FollowUpBookingAdd([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "follow-up-bookings")] HttpRequest req) =>
        api.RunAsync(req, async user =>
        {
            var b = await Api.ReadJsonAsync<NewFollowUpBookingRequest>(req);
            if (!b.Confirmed) throw BusinessRuleException.BadRequest("The follow-up booking must be confirmed.");
            var model = new NewFollowUpBooking(RhythmFunctions.ParseHotel(b.HotelId), b.RoomNo ?? "", RequiredDate(b.NewDeparture ?? ""), b.NewRoomNo,
                b.CleanerAvailable, b.CleanedByType, b.EmployeeName, b.Note);
            return Api.Ok(ToDto(await followUps.AddAsync(user, model, req.HttpContext.RequestAborted)), 201);
        });

    private static FollowUpBookingDto ToDto(FollowUpBooking f) => new(
        f.Id.ToString(), (int)f.Hotel, Date(f.LoggedDate), f.RoomNo, Date(f.ArrivalDate), f.OldDeparture is { } o ? Date(o) : null, Date(f.NewDeparture),
        f.NewRoomNo, f.RoomMoveId?.ToString(), f.CreatedBy, Iso(f.CreatedAtUtc));

    // ---------- sign-in accounts ----------

    [Function("UserList")]
    public Task<IActionResult> UserList([HttpTrigger(AuthorizationLevel.Anonymous, "get", Route = "users")] HttpRequest req) =>
        api.RunAsync(req, async user => Api.Ok((await users.ListAsync(user, req.HttpContext.RequestAborted)).Select(ToDto)));

    [Function("UserAdd")]
    public Task<IActionResult> UserAdd([HttpTrigger(AuthorizationLevel.Anonymous, "post", Route = "users")] HttpRequest req) =>
        api.RunAsync(req, async user => Api.Ok(ToDto(await users.SaveAsync(user, null, await ReadUserAsync(req), req.HttpContext.RequestAborted)), 201));

    [Function("UserUpdate")]
    public Task<IActionResult> UserUpdate([HttpTrigger(AuthorizationLevel.Anonymous, "put", Route = "users/{id}")] HttpRequest req, string id) =>
        api.RunAsync(req, async user =>
        {
            if (!Guid.TryParse(id, out var userId)) return Api.Error(404, "Account not found.");
            return Api.Ok(ToDto(await users.SaveAsync(user, userId, await ReadUserAsync(req), req.HttpContext.RequestAborted)));
        });

    private static async Task<SaveUserAccount> ReadUserAsync(HttpRequest req)
    {
        var b = await Api.ReadJsonAsync<SaveUserRequest>(req);
        if (!b.Confirmed) throw BusinessRuleException.BadRequest("The change must be confirmed.");
        if (!Enum.TryParse<Role>(b.Role, out var role) || !Enum.IsDefined(role)) throw BusinessRuleException.BadRequest("Choose Director or Operations.");
        return new SaveUserAccount(b.Username ?? "", b.DisplayName ?? "", role, b.Active, string.IsNullOrEmpty(b.Password) ? null : b.Password);
    }

    private static UserAccountDto ToDto(UserAccount u) => new(u.Id.ToString(), u.Username, u.DisplayName, u.Role.ToString(), u.Active, Iso(u.CreatedAtUtc));
}
