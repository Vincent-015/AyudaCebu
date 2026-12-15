using System.Text.Json.Nodes;
using Ayuda.Infrastructure;
using Ayuda.Services;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Controllers;

[Route("api/notifications")]
public sealed class NotificationsController(AyudaCore core) : AyudaController(core)
{
    [AcceptVerbs("GET", "HEAD"), Route("")]
    public IActionResult List()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var rows = Core.Db.All("SELECT id, type, title, body, target_type AS targetType, target_id AS targetId, created_at AS createdAt, read_at AS readAt FROM notifications WHERE user_id = ? ORDER BY created_at DESC, rowid DESC LIMIT 40", ActorStr("id"));
        var unreadCount = Core.Db.Get("SELECT COUNT(*) AS count FROM notifications WHERE user_id = ? AND read_at IS NULL", ActorStr("id"))!.Long("count");
        var notifications = new JsonArray();
        foreach (var row in rows)
        {
            notifications.Add(new JsonObject
            {
                ["id"] = row.Str("id"),
                ["type"] = row.Str("type"),
                ["title"] = row.Str("title"),
                ["body"] = row.Str("body"),
                ["targetType"] = row.Str("targetType"),
                ["targetId"] = row.Str("targetId"),
                ["createdAt"] = row.Str("createdAt"),
                ["readAt"] = row.Str("readAt"),
            });
        }
        return Json(200, new JsonObject { ["notifications"] = notifications, ["unreadCount"] = (double)unreadCount });
    }

    [HttpPost("read-all")]
    public IActionResult ReadAll()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var changes = Core.Db.Run("UPDATE notifications SET read_at = ? WHERE user_id = ? AND read_at IS NULL", Core.NowIso(), ActorStr("id"));
        return Json(200, new JsonObject { ["updated"] = (double)changes });
    }

    [HttpPost("{id}/read")]
    public IActionResult Read(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        var changes = Core.Db.Run("UPDATE notifications SET read_at = ? WHERE id = ? AND user_id = ? AND read_at IS NULL", Core.NowIso(), id, ActorStr("id"));
        var exists = changes > 0 || Core.Db.Get("SELECT 1 FROM notifications WHERE id = ? AND user_id = ?", id, ActorStr("id")) is not null;
        if (!exists) return Fail(404, "This notification is not available.");
        return Json(200, new JsonObject { ["updated"] = changes > 0 });
    }
}

[Route("api/location")]
public sealed class LocationController(AyudaCore core) : AyudaController(core)
{
    [HttpPost("reverse")]
    public async Task<IActionResult> Reverse()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        if (ActorStr("role") != "HOUSEHOLD" || ActorStr("status") != "APPROVED") return Fail(403, "An approved household account is required to look up an address.");
        var latitude = Body.Number("latitude");
        var longitude = Body.Number("longitude");
        if (!Geocoder.ValidCoordinates(latitude, longitude)) return Fail(400, "Enter valid latitude and longitude coordinates.");
        var wait = Core.Rate("location-reverse:" + ActorStr("id"), 20, 10 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        try
        {
            var address = await Core.Loop.Yield(() => Core.Geocoder.Reverse(latitude!.Value, longitude!.Value));
            return Json(200, new JsonObject { ["address"] = address });
        }
        catch (GeocodingException error)
        {
            if (error.RetryAfter is { } retryAfter) Response.Headers["Retry-After"] = retryAfter.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Fail(error.Status, error.Message);
        }
    }
}
