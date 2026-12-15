using System.Text.Json.Nodes;
using Ayuda.Infrastructure;
using Ayuda.Services;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Controllers;

[Route("api/accounts")]
public sealed class AccountsController(AyudaCore core) : AyudaController(core)
{
    [AcceptVerbs("GET", "HEAD"), Route("")]
    public IActionResult List()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        JsonArray users;
        if (ActorStr("role") == "DSWS_ADMIN" && ActorStr("status") == "APPROVED")
            users = new JsonArray(Core.Db.All("SELECT profile FROM users ORDER BY rowid").Select(row => (JsonNode?)AyudaCore.Profile(row)).ToArray());
        else if (ActorStr("role") == "BARANGAY_OFFICIAL" && ActorStr("status") == "APPROVED")
            users = new JsonArray(Core.Db.All("SELECT profile FROM users WHERE id = ? OR (role = 'HOUSEHOLD' AND json_extract(profile, '$.barangay') = ?) ORDER BY rowid",
                ActorStr("id"), AyudaCore.Str(Actor, "barangay")).Select(row => (JsonNode?)AyudaCore.Profile(row)).ToArray());
        else users = new JsonArray(Actor!.DeepClone());
        return Json(200, new JsonObject { ["users"] = users });
    }

    [AcceptVerbs("GET", "HEAD"), Route("{id}/residency-proof")]
    public IActionResult ResidencyProof(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var user = Core.PublicUser(Param(id));
        if (!AyudaCore.CanReview(Actor, user) || AyudaCore.Str(user, "status") != "PENDING") return Fail(403, "You cannot view this residency document.");
        var document = Core.Db.Get("SELECT mime_type, content FROM residency_documents WHERE user_id = ?", AyudaCore.Str(user, "id"));
        var mime = document?.Str("mime_type");
        if (document is null || mime is null || !AyudaCore.ResidencyProofTypes.Contains(mime)) return Fail(404, "Residency proof is not available.");
        Response.Headers.CacheControl = "no-store";
        var content = document.Bytes("content") ?? System.Text.Encoding.UTF8.GetBytes(document.Str("content") ?? "");
        return Json(200, new JsonObject { ["mimeType"] = mime, ["data"] = Convert.ToBase64String(content) });
    }

    [HttpPost("{id}/residency-proof")]
    public IActionResult UploadResidencyProof(string id)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var user = Core.PublicUser(Param(id));
        if (user is null || ActorStr("id") != AyudaCore.Str(user, "id") || AyudaCore.Str(user, "role") != "HOUSEHOLD" || AyudaCore.Str(user, "status") != "PENDING")
            return Fail(403, "Only the pending household account can upload its residency document.");
        var document = AyudaCore.ParseResidencyProof(Body.Get("residencyProof"));
        if (document is null) return Fail(400, "Upload a valid residency document (PDF, JPG, PNG, or WebP, up to 2 MB).");
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            Core.Db.Run("INSERT OR REPLACE INTO residency_documents (user_id, mime_type, content, uploaded_at) VALUES (?, ?, ?, ?)",
                AyudaCore.Str(user, "id"), document.MimeType, document.Content, Core.NowIso());
            user["residencyProofSubmitted"] = true;
            Core.Db.Run("UPDATE users SET profile = ? WHERE id = ?", Js.Stringify(user), AyudaCore.Str(user, "id"));
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        return Json(200, new JsonObject { ["user"] = user });
    }

    [HttpPost("officials")]
    public async Task<IActionResult> CreateOfficial()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        if (ActorStr("role") != "DSWS_ADMIN" || ActorStr("status") != "APPROVED") return Fail(403, "Only DSWS administrators can create official accounts.");
        var wait = Core.Rate("official-create:" + ActorStr("id"), 30, 60 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var input = Core.AccountInput(Body, "BARANGAY_OFFICIAL");
        if (input.Error is not null) return Fail(400, input.Error);
        input.User!["approvedAt"] = Core.NowIso();
        input.User["approvedBy"] = AyudaCore.Str(Actor, "email");
        if (!await Core.InsertAccount(input.User, Body.String("password")!)) return Fail(409, "An account with this email already exists.");
        return Json(201, new JsonObject { ["user"] = input.User.DeepClone() });
    }

    [HttpPost("{id}/approve")]
    public IActionResult Approve(string id) => Review(Param(id), "approve");

    [HttpPost("{id}/reject")]
    public IActionResult Reject(string id) => Review(Param(id), "reject");

    private IActionResult Review(string id, string action)
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var user = Core.PublicUser(id);
        if (!AyudaCore.CanReview(Actor, user)) return Fail(403, "You cannot review this account.");
        if (AyudaCore.Str(user, "status") != "PENDING") return Fail(409, "This account has already been reviewed.");
        var reason = Body.String("reason") is { } rawReason ? Js.Trim(rawReason) : "";
        if (action == "reject" && (reason.Length == 0 || reason.Length > 2000)) return Fail(400, "Enter a rejection reason with 1 to 2000 characters.");
        user!["status"] = action == "approve" ? "APPROVED" : "REJECTED";
        if (action == "approve")
        {
            user["approvedAt"] = Core.NowIso();
            user["approvedBy"] = AyudaCore.Str(Actor, "email");
        }
        else
        {
            user["rejectionReason"] = reason;
            user["reviewedAt"] = Core.NowIso();
            user["reviewedBy"] = AyudaCore.Str(Actor, "email");
        }
        if (AyudaCore.Str(user, "role") == "HOUSEHOLD")
        {
            Core.Db.Run("DELETE FROM residency_documents WHERE user_id = ?", AyudaCore.Str(user, "id"));
            user["residencyProofSubmitted"] = false;
        }
        Core.Db.Run("UPDATE users SET profile = ? WHERE id = ?", Js.Stringify(user), AyudaCore.Str(user, "id"));
        if (action == "reject") Core.Db.Run("DELETE FROM sessions WHERE user_id = ?", AyudaCore.Str(user, "id"));
        return Json(200, new JsonObject { ["user"] = user });
    }
}
