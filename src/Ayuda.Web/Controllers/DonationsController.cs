using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ayuda.Data;
using Ayuda.Infrastructure;
using Ayuda.Services;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Controllers;

[Route("api/donations")]
public sealed partial class DonationsController(AyudaCore core) : AyudaController(core)
{
    private const string Select = AyudaCore.DonationSelect;
    private static readonly string[] Types = { "Items", "Water", "Food", "Medical", "Shelter", "Other" };
    private const string InvalidDonation = "Select a valid donation type and enter non-negative details of up to 2,000 characters.";

    // /(?:^|[\s:=(₱$€£])-\s*(?:\d|\.\s*\d)/ with JavaScript's \s and ASCII \d.
    [GeneratedRegex(@"(?:^|[\t\n\v\f\r \u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF:=(₱$€£])-[\t\n\v\f\r \u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]*(?:[0-9]|\.[\t\n\v\f\r \u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]*[0-9])")]
    private static partial Regex NegativeAmount();

    private bool ValidTypeAndAmount(string type, string amount) =>
        Types.Contains(type) && amount.Length > 0 && amount.Length <= 2000 && !NegativeAmount().IsMatch(amount);

    private bool HasApprovedOfficial(string barangay) =>
        Core.Db.Get("SELECT 1 FROM users WHERE role = 'BARANGAY_OFFICIAL' AND status = 'APPROVED' AND json_extract(profile, '$.barangay') = ? LIMIT 1", barangay) is not null;

    [AcceptVerbs("GET", "HEAD"), Route("eligible-barangays")]
    public IActionResult EligibleBarangays()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        if (ActorStr("role") != "DONOR" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved donors can view barangays accepting general donations.");
        var staffed = Core.Db.All("SELECT DISTINCT json_extract(profile, '$.barangay') AS barangay FROM users WHERE role = 'BARANGAY_OFFICIAL' AND status = 'APPROVED'")
            .Select(row => row["barangay"]).OfType<string>().ToHashSet(StringComparer.Ordinal);
        return Json(200, new JsonObject { ["barangays"] = new JsonArray(Barangays.All.Where(staffed.Contains).Select(name => (JsonNode?)name).ToArray()) });
    }

    [AcceptVerbs("GET", "HEAD"), Route("")]
    public IActionResult List()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        Core.ExpireServerPledges();
        var role = ActorStr("role");
        var approved = ActorStr("status") == "APPROVED";
        var rows = new List<Row>();
        if (role == "DONOR" && approved)
            rows = Core.Db.All(Select + " WHERE donations.donor_id = ? ORDER BY donations.created_at DESC", ActorStr("id"));
        else if (role == "BARANGAY_OFFICIAL" && approved)
        {
            var assigned = Core.BarangayByName(AyudaCore.Str(Actor, "barangay"));
            if (assigned is not null) rows = Core.Db.All(Select + " WHERE donations.barangay_id = ? ORDER BY donations.created_at DESC", assigned["id"]);
        }
        else if (role == "DSWS_ADMIN" && approved)
            rows = Core.Db.All(Select + " ORDER BY donations.created_at DESC");
        else if (role == "HOUSEHOLD")
            rows = Core.Db.All(Select + " JOIN requests ON requests.id = donations.request_id WHERE requests.household_id = ? ORDER BY donations.created_at DESC", ActorStr("id"));
        return Json(200, new JsonObject { ["donations"] = new JsonArray(rows.Select(row => (JsonNode?)AyudaCore.NormalizeDonation(row)).ToArray()) });
    }

    [HttpPost("")]
    public IActionResult Create()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        if (ActorStr("role") != "DONOR" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved donors can submit donations.");
        var type = Body.String("type") is { } rawType ? Js.Trim(rawType) : "";
        var amount = Body.String("amount") is { } rawAmount ? Js.Trim(rawAmount) : "";
        var requestId = Body.String("requestId") is { Length: > 0 } rawRequestId ? rawRequestId : null;
        var requestedBarangay = Body.String("barangay") ?? "";
        if (!ValidTypeAndAmount(type, amount)) return Fail(400, InvalidDonation);
        Row? request = null;
        if (requestId is not null)
        {
            Core.ExpireServerPledges();
            request = Core.RequestById(requestId);
            if (request is null || request.Str("status") is not ("Approved" or "Under Verification")) return Fail(409, "This request is no longer available.");
            var existing = Core.Db.Get("SELECT id FROM donations WHERE donor_id = ? AND request_id = ? AND status_id = ? AND expires_at > ?",
                ActorStr("id"), requestId, Statuses.DonationId.Reserved, Core.NowIso());
            if (existing is not null) return Fail(409, "You already have an active pledge for this request.");
        }
        else if (!Barangays.Includes(requestedBarangay))
            return Fail(400, "Select a valid barangay for the donation review.");
        else if (!HasApprovedOfficial(requestedBarangay))
            return Fail(409, "General donations are not available for this barangay until an approved barangay official account is available.");
        var requestBarangay = request?.Str("barangay");
        var destination = Core.BarangayByName(string.IsNullOrEmpty(requestBarangay) ? requestedBarangay : requestBarangay);
        if (destination is null) return Fail(409, "The donation barangay is not configured.");
        var timestamp = Core.NowIso();
        var donationId = "DON-" + Ids.Uuid();
        var donor = ActorStr("name");
        var destinationName = destination.Str("name")!;
        var status = requestId is not null ? "Reserved" : "Pending Approval";
        var expiresAt = requestId is not null ? Js.IsoString(Core.Now() + 48 * 3600000L) : null;
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            var referenceCode = TransactionReferences.Next(Core.Db, "donations", "DON", TransactionReferences.ReferenceDate(timestamp));
            Core.Db.Run("INSERT INTO donations (id, reference_code, donor_id, request_id, donor, barangay_id, type, amount, status_id, created_at, expires_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                donationId, referenceCode, ActorStr("id"), requestId, donor, destination["id"], type, amount, Statuses.DonationId.Of(status), timestamp, expiresAt);
            if (requestId is not null && request!.Str("status") == "Approved")
                Core.Db.Run("UPDATE requests SET status_id = ?, pledged_at = ?, pledged_by = ?, updated_at = ? WHERE id = ? AND status_id = ?",
                    Statuses.RequestId.Pledged, timestamp, donor, timestamp, requestId, Statuses.RequestId.Approved);
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        var lowerType = Js.ToLower(type);
        Core.NotifyUser(ActorStr("id"), N("donation_submitted", requestId is not null ? "Pledge submitted" : "General donation submitted",
            requestId is not null ? $"Your pledge for {request!.Str("barangay")} was recorded." : $"Your {lowerType} donation for {destinationName} is waiting for barangay review.",
            requestId is not null ? "request" : "donation", requestId ?? donationId));
        var received = N("donation_received", requestId is not null ? "New request pledge" : "New general donation",
            $"{donor} submitted {lowerType} support for {destinationName}.", requestId is not null ? "request" : "donation", requestId ?? donationId);
        Core.NotifyApprovedRole("BARANGAY_OFFICIAL", received, destinationName);
        Core.NotifyApprovedRole("DSWS_ADMIN", received);
        if (requestId is not null)
        {
            var household = Core.Db.Get("SELECT household_id FROM requests WHERE id = ?", requestId);
            Core.NotifyUser(household?.Str("household_id"), N("donation_received", "Your request received donor support",
                $"A donor pledged {lowerType} support for your request in {destinationName}.", "request", requestId));
        }
        return Json(201, new JsonObject { ["donation"] = AyudaCore.NormalizeDonation(Core.DonationById(donationId)) });
    }

    [HttpPost("{id}/edit")]
    public IActionResult Edit(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        if (ActorStr("role") != "DONOR" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved donors can edit donations.");
        var type = Body.String("type") is { } rawType ? Js.Trim(rawType) : "";
        var amount = Body.String("amount") is { } rawAmount ? Js.Trim(rawAmount) : "";
        var requestedBarangay = Body.String("barangay") ?? "";
        if (!ValidTypeAndAmount(type, amount)) return Fail(400, InvalidDonation);
        var newBarangay = Core.BarangayByName(requestedBarangay);
        if (newBarangay is null) return Fail(400, "Select a valid barangay for the donation review.");
        Row? updated;
        string? oldBarangay;
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            var donation = Core.Db.Get(Select + " WHERE donations.id = ? AND donations.donor_id = ?", id, ActorStr("id"));
            if (donation is null) { Core.Db.Exec("ROLLBACK"); return Fail(404, "This donation is not available."); }
            if (donation["request_id"] is not null || donation.Str("status") != "Pending Approval")
            {
                Core.Db.Exec("ROLLBACK");
                return Fail(409, "Only general donations pending approval can be edited.");
            }
            if (donation.Str("barangay_id") != newBarangay.Str("id") && Core.Db.Get("SELECT 1 FROM donation_messages WHERE donation_id = ? LIMIT 1", donation["id"]) is not null)
            {
                Core.Db.Exec("ROLLBACK");
                return Fail(409, "The barangay cannot be changed after the donation conversation has started.");
            }
            if (!HasApprovedOfficial(requestedBarangay))
            {
                Core.Db.Exec("ROLLBACK");
                return Fail(409, "This barangay is not currently available for general donations.");
            }
            oldBarangay = donation.Str("barangay");
            Core.Db.Run("UPDATE donations SET type = ?, amount = ?, barangay_id = ? WHERE id = ? AND donor_id = ? AND request_id IS NULL AND status_id = ?",
                type, amount, newBarangay["id"], donation["id"], ActorStr("id"), Statuses.DonationId.PendingApproval);
            if (newBarangay.Str("name") != oldBarangay)
            {
                Core.Db.Run("""
                    DELETE FROM notifications
                              WHERE target_type = 'donation' AND target_id = ? AND type = 'donation_received'
                                AND user_id IN (
                                  SELECT id FROM users
                                  WHERE role = 'BARANGAY_OFFICIAL' AND json_extract(profile, '$.barangay') = ?
                                )
                    """, donation["id"], oldBarangay);
            }
            updated = Core.DonationById(donation.Str("id"));
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }

        var edited = AyudaCore.NormalizeDonation(updated)!;
        if (updated!.Str("barangay") != oldBarangay)
        {
            var notification = N("donation_received", "General donation updated",
                $"{updated.Str("donor")} updated a pending {Js.ToLower(updated.Str("type")!)} donation for {updated.Str("barangay")}.", "donation", updated.Str("id")!);
            Core.NotifyApprovedRole("BARANGAY_OFFICIAL", notification, updated.Str("barangay"));
            Core.NotifyApprovedRole("DSWS_ADMIN", notification);
        }
        return Json(200, new JsonObject { ["donation"] = edited });
    }

    [HttpPost("{id}/cancel")]
    public IActionResult Cancel(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        id = Param(id);
        if (ActorStr("role") != "DONOR" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved donors can cancel donations.");
        Core.ExpireServerPledges();
        var timestamp = Core.NowIso();
        Row? donation;
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            donation = Core.Db.Get(Select + " WHERE donations.id = ? AND donations.donor_id = ?", id, ActorStr("id"));
            if (donation is null) { Core.Db.Exec("ROLLBACK"); return Fail(404, "This donation is not available."); }
            var status = donation.Str("status");
            var expires = donation.Str("expires_at");
            if (status is not ("Pending Approval" or "Reserved") || (status == "Reserved" && (string.IsNullOrEmpty(expires) || string.CompareOrdinal(expires, timestamp) <= 0)))
            {
                Core.Db.Exec("ROLLBACK");
                return Fail(409, "This donation can no longer be cancelled.");
            }
            var changes = Core.Db.Run("""
                UPDATE donations SET status_id = ?, cancelled_at = ?
                        WHERE id = ? AND donor_id = ? AND status_id IN (?, ?)
                          AND (status_id != ? OR expires_at > ?)
                """,
                Statuses.DonationId.Cancelled, timestamp, donation["id"], ActorStr("id"),
                Statuses.DonationId.PendingApproval, Statuses.DonationId.Reserved,
                Statuses.DonationId.Reserved, timestamp);
            if (changes == 0) { Core.Db.Exec("ROLLBACK"); return Fail(409, "This donation can no longer be cancelled."); }
            if (donation["request_id"] is not null) Core.ExpireServerPledges();
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }

        var donor = donation.Str("donor");
        var lowerType = Js.ToLower(donation.Str("type")!);
        var cancellation = N("donation_status", "Donation cancelled", $"{donor} cancelled a {lowerType} donation for {donation.Str("barangay")}.", "donation", donation.Str("id")!);
        Core.NotifyApprovedRole("BARANGAY_OFFICIAL", cancellation, donation.Str("barangay"));
        Core.NotifyApprovedRole("DSWS_ADMIN", cancellation);
        if (donation["request_id"] is not null)
        {
            var household = Core.Db.Get("SELECT household_id FROM requests WHERE id = ?", donation["request_id"]);
            Core.NotifyUser(household?.Str("household_id"), cancellation with
            {
                Title = "Donor cancelled their pledge",
                Body = $"{donor} cancelled their {lowerType} pledge for your request.",
                TargetType = "request",
                TargetId = donation.Str("request_id")!,
            });
        }
        return Json(200, new JsonObject { ["donation"] = AyudaCore.NormalizeDonation(Core.DonationById(donation.Str("id"))) });
    }

    [HttpPost("{id}/approve")]
    public IActionResult Approve(string id) => Review(Param(id), "approve");

    [HttpPost("{id}/reject")]
    public IActionResult Reject(string id) => Review(Param(id), "reject");

    private IActionResult Review(string id, string action)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        if (ActorStr("role") != "BARANGAY_OFFICIAL" || ActorStr("status") != "APPROVED") return Fail(403, "Only approved barangay officials can review general donations.");
        var assigned = Core.BarangayByName(AyudaCore.Str(Actor, "barangay"));
        if (assigned is null) return Fail(409, "This official account has an unknown barangay assignment.");
        var donation = Core.Db.Get(Select + " WHERE donations.id = ? AND donations.barangay_id = ? AND donations.request_id IS NULL", id, assigned["id"]);
        if (donation is null || donation.Str("status") != "Pending Approval") return Fail(409, "This donation is no longer available for review.");
        var timestamp = Core.NowIso();
        if (action == "reject")
        {
            var reason = Body.String("reason") is { } rawReason ? Js.Trim(rawReason) : "";
            if (reason.Length == 0 || reason.Length > 2000) return Fail(400, "Enter a rejection reason with 1 to 2000 characters.");
            Core.Db.Run("UPDATE donations SET status_id = ?, rejection_reason = ?, reviewed_by = ?, reviewed_by_id = ?, rejected_at = ? WHERE id = ?",
                Statuses.DonationId.Rejected, reason, ActorStr("name"), ActorStr("id"), timestamp, donation["id"]);
        }
        else
        {
            Core.Db.Run("UPDATE donations SET status_id = ?, rejection_reason = NULL, reviewed_by = ?, reviewed_by_id = ?, approved_at = ? WHERE id = ?",
                Statuses.DonationId.Approved, ActorStr("name"), ActorStr("id"), timestamp, donation["id"]);
        }
        var type = donation.Str("type")!;
        var barangay = donation.Str("barangay");
        var donationId = donation.Str("id")!;
        var approve = action == "approve";
        Core.NotifyUser(donation.Str("donor_id"), N("donation_status", approve ? "General donation approved" : "General donation rejected",
            approve ? $"Your {Js.ToLower(type)} donation for {barangay} was approved."
                    : $"Your {Js.ToLower(type)} donation for {barangay} was rejected. Open its details for the reason.",
            "donation", donationId));
        Core.NotifyApprovedRole("DSWS_ADMIN", N("donation_status", approve ? "General donation approved citywide" : "General donation rejected citywide",
            $"{type} donation for {barangay} was {(approve ? "approved" : "rejected")}.", "donation", donationId));
        return Json(200, new JsonObject { ["donation"] = AyudaCore.NormalizeDonation(Core.DonationById(donationId)) });
    }

    private Row? DonationChatAccess(string donationId)
    {
        var donation = Core.DonationById(donationId);
        if (donation is null) return null;
        var approved = ActorStr("status") == "APPROVED";
        var donorAccess = ActorStr("role") == "DONOR" && approved && ActorStr("id") == donation.Str("donor_id");
        var officialAccess = ActorStr("role") == "BARANGAY_OFFICIAL" && approved && AyudaCore.Str(Actor, "barangay") == donation.Str("barangay");
        return donorAccess || officialAccess ? donation : null;
    }

    [AcceptVerbs("GET", "HEAD"), Route("{id}/messages")]
    public IActionResult Messages(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var donation = DonationChatAccess(Param(id));
        if (donation is null) return Fail(404, "This donation conversation is not available.");
        var rows = Core.Db.All("SELECT id, donation_id AS donationId, sender_id AS senderId, sender_name AS senderName, sender_role AS senderRole, message, created_at AS createdAt FROM donation_messages WHERE donation_id = ? ORDER BY created_at, rowid", donation["id"]);
        var messages = new JsonArray(rows.Select(row => (JsonNode?)new JsonObject
        {
            ["id"] = row.Str("id"),
            ["donationId"] = row.Str("donationId"),
            ["senderId"] = row.Str("senderId"),
            ["senderName"] = row.Str("senderName"),
            ["senderRole"] = row.Str("senderRole"),
            ["message"] = row.Str("message"),
            ["createdAt"] = row.Str("createdAt"),
        }).ToArray());
        return Json(200, new JsonObject { ["messages"] = messages });
    }

    [HttpPost("{id}/messages")]
    public IActionResult Send(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var donation = DonationChatAccess(Param(id));
        if (donation is null) return Fail(404, "This donation conversation is not available.");
        var message = Body.String("message") is { } rawMessage ? Js.Trim(rawMessage) : "";
        if (message.Length == 0 || message.Length > 2000) return Fail(400, "Enter a message with 1 to 2,000 characters.");
        var donationId = donation.Str("id")!;
        var wait = Core.Rate($"donation-chat:{ActorStr("id")}:{donationId}", 30, AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var record = new JsonObject
        {
            ["id"] = "MSG-" + Ids.Uuid(),
            ["donationId"] = donationId,
            ["senderId"] = ActorStr("id"),
            ["senderName"] = AyudaCore.Str(Actor, "name"),
            ["senderRole"] = AyudaCore.Str(Actor, "role"),
            ["message"] = message,
            ["createdAt"] = Core.NowIso(),
        };
        Core.Db.Run("INSERT INTO donation_messages (id, donation_id, sender_id, sender_name, sender_role, message, created_at) VALUES (?, ?, ?, ?, ?, ?, ?)",
            AyudaCore.Str(record, "id"), donationId, AyudaCore.Str(record, "senderId"), AyudaCore.Str(record, "senderName"), AyudaCore.Str(record, "senderRole"), message, AyudaCore.Str(record, "createdAt"));
        var requestId = donation.Str("request_id");
        var subject = !string.IsNullOrEmpty(requestId) ? $"pledge {donationId} for request {requestId}" : $"donation {donationId}";
        var notification = N("donation_message", "New donation message", $"{AyudaCore.Str(record, "senderName")} sent a message about {subject}.", "chat", donationId);
        if (ActorStr("role") == "DONOR") Core.NotifyApprovedRole("BARANGAY_OFFICIAL", notification, donation.Str("barangay"));
        else Core.NotifyUser(donation.Str("donor_id"), notification);
        return Json(201, new JsonObject { ["message"] = record });
    }
}
