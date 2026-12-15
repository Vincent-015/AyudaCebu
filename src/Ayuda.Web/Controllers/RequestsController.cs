using System.Text.Json.Nodes;
using Ayuda.Data;
using Ayuda.Infrastructure;
using Ayuda.Services;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Controllers;

[Route("api/requests")]
public sealed class RequestsController(AyudaCore core) : AyudaController(core)
{
    private const string Select = AyudaCore.RequestSelect;

    [AcceptVerbs("GET", "HEAD"), Route("")]
    public IActionResult List()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        Core.ExpireServerPledges();
        var role = ActorStr("role");
        List<Row> rows;
        if (role == "HOUSEHOLD")
            rows = Core.Db.All(Select + " WHERE requests.household_id = ? ORDER BY requests.created_at DESC", ActorStr("id"));
        else if (role == "BARANGAY_OFFICIAL")
        {
            var assigned = Core.BarangayByName(AyudaCore.Str(Actor, "barangay"));
            rows = assigned is not null ? Core.Db.All(Select + " WHERE requests.barangay_id = ? ORDER BY requests.created_at DESC", assigned["id"]) : new();
        }
        else if (role == "DONOR")
            rows = Core.Db.All(Select + """
                 WHERE requests.status_id IN (?, ?)
                          OR requests.id IN (SELECT request_id FROM donations WHERE donor_id = ?)
                        ORDER BY requests.created_at DESC
                """, Statuses.RequestId.Approved, Statuses.RequestId.UnderVerification, ActorStr("id"));
        else if (role == "DSWS_ADMIN")
            rows = Core.Db.All(Select + " ORDER BY requests.created_at DESC");
        else rows = new();
        return Json(200, new JsonObject { ["requests"] = new JsonArray(rows.Select(row => (JsonNode?)AyudaCore.NormalizeRequest(row)).ToArray()) });
    }

    [HttpPost("")]
    public IActionResult Create()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var request = Core.RequestInput(Body, Actor!);
        if (request.Error is not null) return Fail(400, request.Error);
        var barangay = Core.BarangayByName(request.Barangay);
        if (barangay is null) return Fail(409, "The request barangay is not configured.");
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            var referenceCode = TransactionReferences.Next(Core.Db, "requests", "REQ", TransactionReferences.ReferenceDate(request.CreatedAt));
            Core.Db.Run("INSERT INTO requests (id, reference_code, household_id, household, barangay_id, contact, category, disaster, urgency, description, status_id, location, gps, gps_accuracy, gps_captured_at, photos, created_at, updated_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                request.Id, referenceCode, request.HouseholdId, request.Household, barangay["id"], request.Contact, request.Category, request.Disaster,
                request.Urgency, request.Description, Statuses.RequestId.Of(request.Status), request.Location, request.Gps, request.GpsAccuracy,
                request.GpsCapturedAt, Js.Stringify(request.Photos), request.CreatedAt, request.UpdatedAt);
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        var notification = N("request_created", "New household request",
            $"{request.Household} submitted a {Js.ToLower(request.Category)} request in {request.Barangay}.", "request", request.Id);
        Core.NotifyApprovedRole("BARANGAY_OFFICIAL", notification, request.Barangay);
        Core.NotifyApprovedRole("DSWS_ADMIN", notification);
        return Json(201, new JsonObject { ["request"] = AyudaCore.NormalizeRequest(Core.RequestById(request.Id)) });
    }

    [HttpPost("{id}/edit")]
    public IActionResult Edit(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        if (ActorStr("role") != "HOUSEHOLD" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved household accounts can edit requests.");
        Row? updated;
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            var existing = Core.Db.Get(Select + " WHERE requests.id = ? AND requests.household_id = ?", id, ActorStr("id"));
            if (existing is null) { Core.Db.Exec("ROLLBACK"); return Fail(404, "This request is not available."); }
            if (existing.Str("status") != "Under Verification") { Core.Db.Exec("ROLLBACK"); return Fail(409, "Only requests under verification can be edited."); }
            var request = Core.RequestInput(Body, Actor!, existing, AyudaCore.ParsePhotos(existing["photos"]));
            if (request.Error is not null) { Core.Db.Exec("ROLLBACK"); return Fail(400, request.Error); }
            var barangay = Core.BarangayByName(request.Barangay);
            if (barangay is null) { Core.Db.Exec("ROLLBACK"); return Fail(409, "The request barangay is not configured."); }
            if (request.Barangay != existing.Str("barangay"))
            {
                var activePledge = Core.Db.Get("SELECT 1 FROM donations WHERE request_id = ? AND status_id = ? AND expires_at > ? LIMIT 1", existing["id"], Statuses.DonationId.Reserved, Core.NowIso());
                var conversation = Core.Db.Get("""
                    SELECT 1 FROM request_messages WHERE request_id = ?
                              UNION ALL
                              SELECT 1 FROM donation_messages JOIN donations ON donations.id = donation_messages.donation_id
                              WHERE donations.request_id = ? LIMIT 1
                    """, existing["id"], existing["id"]);
                if (activePledge is not null || conversation is not null)
                {
                    Core.Db.Exec("ROLLBACK");
                    return Fail(409, "The barangay cannot be changed while this request has an active pledge or conversation.");
                }
            }
            var previousBarangay = existing.Str("barangay");
            Core.Db.Run("""
                UPDATE requests SET barangay_id = ?, contact = ?, category = ?, disaster = ?, urgency = ?,
                        description = ?, location = ?, gps = ?, gps_accuracy = ?, gps_captured_at = ?, photos = ?, updated_at = ?
                        WHERE id = ? AND household_id = ? AND status_id = ?
                """,
                barangay["id"], request.Contact, request.Category, request.Disaster, request.Urgency,
                request.Description, request.Location, request.Gps, request.GpsAccuracy, request.GpsCapturedAt,
                Js.Stringify(request.Photos), request.UpdatedAt, existing["id"], ActorStr("id"), Statuses.RequestId.UnderVerification);
            if (request.Barangay != previousBarangay)
            {
                Core.Db.Run("""
                    DELETE FROM notifications
                              WHERE target_type = 'request' AND target_id = ? AND type IN ('request_created', 'request_updated')
                                AND user_id IN (
                                  SELECT id FROM users
                                  WHERE role = 'BARANGAY_OFFICIAL' AND json_extract(profile, '$.barangay') = ?
                                )
                    """, existing["id"], previousBarangay);
            }
            updated = Core.RequestById(existing.Str("id"));
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }

        var notification = N("request_updated", "Household request updated",
            $"{updated!.Str("household")} updated a {Js.ToLower(updated.Str("category")!)} request in {updated.Str("barangay")}.", "request", updated.Str("id")!);
        Core.NotifyApprovedRole("BARANGAY_OFFICIAL", notification, updated.Str("barangay"));
        Core.NotifyApprovedRole("DSWS_ADMIN", notification);
        return Json(200, new JsonObject { ["request"] = AyudaCore.NormalizeRequest(updated) });
    }

    private Row? AssignedRequest(Row assigned, string id) =>
        Core.Db.Get(Select + " WHERE requests.id = ? AND requests.barangay_id = ?", id, assigned["id"]);

    [HttpPost("{id}/approve")]
    public IActionResult Approve(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        if (ActorStr("role") != "BARANGAY_OFFICIAL" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved barangay officials can approve requests.");
        Core.ExpireServerPledges();
        var assigned = Core.BarangayByName(AyudaCore.Str(Actor, "barangay"));
        if (assigned is null) return Fail(409, "This official account has an unknown barangay assignment.");
        var request = AssignedRequest(assigned, id);
        if (request is null || request.Str("status") != "Under Verification") return Fail(409, "This request is no longer available for approval.");
        var active = Core.Db.Get("SELECT created_at, donor FROM donations WHERE request_id = ? AND status_id = ? AND expires_at > ? ORDER BY created_at, id",
            request["id"], Statuses.DonationId.Reserved, Core.NowIso());
        var timestamp = Core.NowIso();
        Core.Db.Run("UPDATE requests SET status_id = ?, approved_at = ?, approved_by = ?, rejection_reason = NULL, pledged_at = ?, pledged_by = ?, updated_at = ? WHERE id = ?",
            active is not null ? Statuses.RequestId.Pledged : Statuses.RequestId.Approved, timestamp, ActorStr("name"),
            Or(active?["created_at"]), Or(active?["donor"]), timestamp, request["id"]);
        var category = request.Str("category")!;
        var barangay = request.Str("barangay");
        var requestId = request.Str("id")!;
        Core.NotifyUser(request.Str("household_id"), N("request_status", "Request approved",
            $"Your {Js.ToLower(category)} request in {barangay} was approved{(active is not null ? " and has donor support" : "")}.", "request", requestId));
        Core.NotifyRequestDonors(requestId, N("request_status", "Request verification updated", $"A request you supported in {barangay} was approved.", "request", requestId));
        Core.NotifyApprovedRole("DSWS_ADMIN", N("request_status", "Request approved citywide", $"{category} assistance in {barangay} was approved.", "request", requestId));
        return Json(200, new JsonObject { ["request"] = AyudaCore.NormalizeRequest(Core.RequestById(requestId)) });
    }

    /// <summary><c>value || null</c></summary>
    private static object? Or(object? value) => value is null or "" ? null : value;

    [HttpPost("{id}/reject")]
    public IActionResult Reject(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        if (ActorStr("role") != "BARANGAY_OFFICIAL" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved barangay officials can reject requests.");
        var reason = Body.String("reason") is { } rawReason ? Js.Trim(rawReason) : "";
        if (reason.Length == 0 || reason.Length > 2000) return Fail(400, "Enter a rejection reason with 1 to 2000 characters.");
        var assigned = Core.BarangayByName(AyudaCore.Str(Actor, "barangay"));
        if (assigned is null) return Fail(409, "This official account has an unknown barangay assignment.");
        var request = AssignedRequest(assigned, id);
        if (request is null || request.Str("status") != "Under Verification") return Fail(409, "This request is no longer available for rejection.");
        var timestamp = Core.NowIso();
        var category = request.Str("category")!;
        var barangay = request.Str("barangay");
        var requestId = request.Str("id")!;
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            Core.Db.Run("UPDATE requests SET status_id = ?, rejection_reason = ?, reviewed_by = ?, pledged_at = NULL, pledged_by = NULL, updated_at = ? WHERE id = ?",
                Statuses.RequestId.Rejected, reason, ActorStr("name"), timestamp, requestId);
            Core.Db.Run("UPDATE donations SET status_id = ?, cancelled_at = ? WHERE request_id = ? AND status_id = ?",
                Statuses.DonationId.Cancelled, timestamp, requestId, Statuses.DonationId.Reserved);
            Core.NotifyUser(request.Str("household_id"), N("request_status", "Request rejected",
                $"Your {Js.ToLower(category)} request in {barangay} was rejected. Open it to see the reason.", "request", requestId));
            Core.NotifyRequestDonors(requestId, N("request_status", "Supported request rejected", $"A request you supported in {barangay} was rejected.", "request", requestId));
            Core.NotifyApprovedRole("DSWS_ADMIN", N("request_status", "Request rejected citywide", $"{category} assistance in {barangay} was rejected.", "request", requestId));
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        return Json(200, new JsonObject { ["request"] = AyudaCore.NormalizeRequest(Core.RequestById(requestId)) });
    }

    [HttpPost("{id}/fulfill")]
    public IActionResult Fulfill(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        if (ActorStr("role") != "BARANGAY_OFFICIAL" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved barangay officials can fulfil requests.");
        Core.ExpireServerPledges();
        var assigned = Core.BarangayByName(AyudaCore.Str(Actor, "barangay"));
        if (assigned is null) return Fail(409, "This official account has an unknown barangay assignment.");
        var request = AssignedRequest(assigned, id);
        var timestamp = Core.NowIso();
        if (request is null || request.Str("status") != "Pledged") return Fail(409, "Only a pledged request in your barangay can be fulfilled.");
        var requestId = request.Str("id")!;
        var active = Core.Db.All("SELECT id FROM donations WHERE request_id = ? AND status_id = ? AND expires_at > ?", requestId, Statuses.DonationId.Reserved, timestamp);
        if (active.Count == 0) return Fail(409, "This request has no active pledge to fulfil.");
        var category = request.Str("category")!;
        var barangay = request.Str("barangay");
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            Core.Db.Run("UPDATE requests SET status_id = ?, fulfilled_at = ?, fulfilled_by_id = ?, updated_at = ? WHERE id = ?",
                Statuses.RequestId.Fulfilled, timestamp, ActorStr("id"), timestamp, requestId);
            Core.Db.Run("UPDATE donations SET status_id = ?, completed_at = ? WHERE request_id = ? AND status_id = ?",
                Statuses.DonationId.Completed, timestamp, requestId, Statuses.DonationId.Reserved);
            Core.NotifyUser(request.Str("household_id"), N("request_status", "Request fulfilled",
                $"Your {Js.ToLower(category)} request in {barangay} was marked fulfilled.", "request", requestId));
            Core.NotifyRequestDonors(requestId, N("request_status", "Donation delivered", $"The request you supported in {barangay} was marked fulfilled.", "request", requestId));
            Core.NotifyApprovedRole("DSWS_ADMIN", N("request_status", "Request fulfilled citywide", $"{category} assistance in {barangay} was marked fulfilled.", "request", requestId));
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        return Json(200, new JsonObject { ["request"] = AyudaCore.NormalizeRequest(Core.RequestById(requestId)) });
    }

    private Row? RequestChatAccess(string requestId)
    {
        var actor = Actor!;
        if (AyudaCore.Str(actor, "status") != "APPROVED" || AyudaCore.Str(actor, "role") is not ("HOUSEHOLD" or "BARANGAY_OFFICIAL")) return null;
        Core.ExpireServerPledges();
        var request = Core.RequestById(requestId);
        if (request is null || request.Str("status") is not ("Approved" or "Pledged" or "Fulfilled")) return null;
        var householdAccess = AyudaCore.Str(actor, "role") == "HOUSEHOLD" && AyudaCore.Str(actor, "id") == request.Str("household_id");
        var officialAccess = AyudaCore.Str(actor, "role") == "BARANGAY_OFFICIAL" && AyudaCore.Str(actor, "barangay") == request.Str("barangay");
        return householdAccess || officialAccess ? request : null;
    }

    [AcceptVerbs("GET", "HEAD"), Route("{id}/messages")]
    public IActionResult Messages(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var request = RequestChatAccess(Param(id));
        if (request is null) return Fail(404, "This request conversation is not available. Chat opens after barangay approval.");
        var rows = Core.Db.All("SELECT id, request_id AS requestId, sender_id AS senderId, sender_name AS senderName, sender_role AS senderRole, message, created_at AS createdAt FROM request_messages WHERE request_id = ? ORDER BY created_at, rowid", request["id"]);
        var messages = new JsonArray(rows.Select(row => (JsonNode?)new JsonObject
        {
            ["id"] = row.Str("id"),
            ["requestId"] = row.Str("requestId"),
            ["senderId"] = row.Str("senderId"),
            ["senderName"] = row.Str("senderName"),
            ["senderRole"] = row.Str("senderRole"),
            ["message"] = row.Str("message"),
            ["createdAt"] = row.Str("createdAt"),
        }).ToArray());
        return Json(200, new JsonObject { ["messages"] = messages, ["request"] = AyudaCore.NormalizeRequest(request) });
    }

    [HttpPost("{id}/messages")]
    public IActionResult Send(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var request = RequestChatAccess(Param(id));
        if (request is null) return Fail(404, "This request conversation is not available. Chat opens after barangay approval.");
        var message = Body.String("message") is { } rawMessage ? Js.Trim(rawMessage) : "";
        if (message.Length == 0 || message.Length > 2000) return Fail(400, "Enter a message with 1 to 2,000 characters.");
        var requestId = request.Str("id")!;
        var wait = Core.Rate($"request-chat:{ActorStr("id")}:{requestId}", 30, AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var record = new JsonObject
        {
            ["id"] = "MSG-" + Ids.Uuid(),
            ["requestId"] = requestId,
            ["senderId"] = ActorStr("id"),
            ["senderName"] = AyudaCore.Str(Actor, "name"),
            ["senderRole"] = AyudaCore.Str(Actor, "role"),
            ["message"] = message,
            ["createdAt"] = Core.NowIso(),
        };
        var notification = N("request_message", "New relief request message",
            $"{AyudaCore.Str(Actor, "name")} sent a message about your {Js.ToLower(request.Str("category")!)} request in {request.Str("barangay")}.", "request_chat", requestId);
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            Core.Db.Run("INSERT INTO request_messages (id, request_id, sender_id, sender_name, sender_role, message, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)",
                AyudaCore.Str(record, "id"), requestId, AyudaCore.Str(record, "senderId"), AyudaCore.Str(record, "senderName"), AyudaCore.Str(record, "senderRole"), message, AyudaCore.Str(record, "createdAt"));
            if (ActorStr("role") == "HOUSEHOLD") Core.NotifyApprovedRole("BARANGAY_OFFICIAL", notification, request.Str("barangay"));
            else Core.NotifyUser(request.Str("household_id"), notification);
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        return Json(201, new JsonObject { ["message"] = record, ["request"] = AyudaCore.NormalizeRequest(request) });
    }
}
