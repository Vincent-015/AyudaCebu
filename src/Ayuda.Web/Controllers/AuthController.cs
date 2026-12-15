using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Ayuda.Infrastructure;
using Ayuda.Security;
using Ayuda.Services;
using Microsoft.AspNetCore.Mvc;

namespace Ayuda.Controllers;

[Route("api/auth")]
public sealed class AuthController(AyudaCore core) : AyudaController(core)
{
    private string Ip => HttpContext.Connection.RemoteIpAddress?.ToString() ?? "";

    [AcceptVerbs("GET", "HEAD"), Route("session")]
    public IActionResult Session() => Json(200, new JsonObject { ["user"] = Actor?.DeepClone() });

    [HttpPost("register")]
    public async Task<IActionResult> Register()
    {
        var wait = Core.Rate("register:" + Ip, 10, 60 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var input = Core.AccountInput(Body);
        if (input.Error is not null) return Fail(400, input.Error);
        if (!await Core.InsertAccount(input.User!, Body.String("password")!, input.Proof)) return Fail(409, "An account with this email already exists.");
        return Json(201, new JsonObject
        {
            ["user"] = input.User!.DeepClone(),
            ["message"] = AyudaCore.Str(input.User, "status") == "PENDING"
                ? "Account created. Your account is waiting for approval."
                : "Account created. You can now log in.",
        });
    }

    [HttpPost("login")]
    public async Task<IActionResult> Login()
    {
        var email = AyudaCore.CleanEmail(Body, "email");
        var password = Body.String("password");
        if (!SecurityUtil.ValidEmail(email) || password is null || password.Length > 128) return Fail(400, "Enter a valid email and password.");
        var wait = Core.Rate("login-ip:" + Ip, 30, 15 * AyudaCore.Minute);
        if (wait == 0) wait = Core.Rate("login-email:" + email, 10, 15 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var row = Core.UserByEmail(email);
        var storedHash = row?.Str("password_hash");
        var verified = await Core.Loop.Yield(() => SecurityUtil.VerifyPassword(password, string.IsNullOrEmpty(storedHash) ? Core.DummyPassword : storedHash));
        if (row is null || !verified || Core.UserByEmail(email)?.Str("password_hash") != storedHash) return Fail(401, "Invalid email or password.");
        var user = Core.PublicUser(row.Str("id"))!;
        if (AyudaCore.Str(user, "status") == "REJECTED") return Fail(403, "Your account was rejected and is deactivated. Contact an administrator for assistance.");
        if (AyudaCore.Str(user, "role") != "HOUSEHOLD" && AyudaCore.Str(user, "status") != "APPROVED") return Fail(403, "Your account is waiting for approval.");
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var duration = 8 * 60 * AyudaCore.Minute;
        if (Api.SessionHash is not null) Core.Db.Run("DELETE FROM sessions WHERE token_hash = ?", Api.SessionHash);
        Core.Db.Run("INSERT INTO sessions (token_hash, user_id, expires_at) VALUES (?, ?, ?)", SecurityUtil.Digest(token), AyudaCore.Str(user, "id"), Core.Now() + duration);
        SessionCookies.Set(HttpContext, Api.SessionCookieName, token, duration, Core.SecureCookies);
        return Json(200, new JsonObject { ["user"] = user });
    }

    [HttpPost("logout")]
    public IActionResult Logout()
    {
        if (Api.SessionHash is not null) Core.Db.Run("DELETE FROM sessions WHERE token_hash = ?", Api.SessionHash);
        SessionCookies.Clear(HttpContext, Api.SessionCookieName, Core.SecureCookies);
        return Json(200, new JsonObject { ["message"] = "You have been logged out." });
    }

    [HttpPost("change-password")]
    public async Task<IActionResult> ChangePassword()
    {
        if (RequireSignIn() is { } unauthorized) return unauthorized;
        var wait = Core.Rate("change-password:" + ActorStr("id"), 10, 15 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var record = Core.UserByEmail(ActorStr("email"));
        if (record is null) return Fail(401, "Your account session is no longer valid.");
        var currentPassword = Body.String("currentPassword");
        var newPassword = Body.String("newPassword");
        if (currentPassword is null || currentPassword.Length > 128 || newPassword is null) return Fail(400, "Enter your current password and a new password.");
        if (!SecurityUtil.ValidPassword(newPassword)) return Fail(400, "Use a password with 8 to 128 characters.");
        var recordHash = record.Str("password_hash");
        var validCurrent = await Core.Loop.Yield(() => SecurityUtil.VerifyPassword(currentPassword, recordHash));
        if (!validCurrent) return Fail(400, "Your current password is incorrect.");
        var nextHash = await Core.Loop.Yield(() => SecurityUtil.HashPassword(newPassword));
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            // A reset may have revoked this session while the password was being hashed.
            var activeSession = Core.Db.Get("SELECT user_id FROM sessions WHERE token_hash = ? AND expires_at > ?", Api.SessionHash, Core.Now());
            if (activeSession is null || activeSession.Str("user_id") != record.Str("id") || Core.UserByEmail(ActorStr("email"))?.Str("password_hash") != recordHash)
            {
                Core.Db.Exec("ROLLBACK");
                return Fail(409, "Your account changed during this request. Please log in again.");
            }
            Core.Db.Run("UPDATE users SET password_hash = ? WHERE id = ?", nextHash, record.Str("id"));
            Core.Db.Run("DELETE FROM password_resets WHERE email = ?", record.Str("email"));
            Core.Db.Run("DELETE FROM sessions WHERE user_id = ? AND token_hash != ?", record.Str("id"), Api.SessionHash);
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        return Json(200, new JsonObject { ["message"] = "Password changed successfully." });
    }

    [HttpPost("forgot-password")]
    public IActionResult ForgotPassword()
    {
        var email = AyudaCore.CleanEmail(Body, "email");
        if (!SecurityUtil.ValidEmail(email)) return Fail(400, "Enter a valid email address.");
        if (!Core.Mailer.Configured) return Fail(503, "Email delivery is not configured yet. Please contact the site administrator.");
        var wait = Core.Rate("forgot-ip:" + Ip, 20, 60 * AyudaCore.Minute);
        if (wait == 0) wait = Core.Rate("forgot-cooldown:" + email, 1, AyudaCore.Minute);
        if (wait == 0) wait = Core.Rate("forgot-email:" + email, 5, 60 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        // Respond before looking up the account or contacting the provider, so delivery
        // time and provider errors do not reveal whether an email is registered.
        HttpContext.Items[JsResult.AfterKey] = (Func<Task>)(() => SendRecovery(email));
        return Json(202, new JsonObject { ["message"] = AyudaCore.ResetMessage });
    }

    private async Task SendRecovery(string email)
    {
        var core = Core;
        try
        {
            string code, challengeId;
            using (await core.Loop.EnterAsync())
            {
                if (core.UserByEmail(email) is null) return;
                code = RandomNumberGenerator.GetInt32(0, 1000000).ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(6, '0');
                challengeId = Ids.Uuid().ToString();
                core.Db.Run("INSERT OR REPLACE INTO password_resets (email, challenge_id, code_hash, expires_at, attempts, created_at) VALUES (?, ?, ?, ?, 0, ?)",
                    email, challengeId, SecurityUtil.CodeDigest(core.Secret, email, challengeId, code), core.Now() + 10 * AyudaCore.Minute, core.Now());
            }
            try
            {
                await core.Mailer.SendRecoveryCode(email, code);
            }
            catch
            {
                // Never log codes, passwords, mail credentials, or provider response bodies.
                using (await core.Loop.EnterAsync())
                    core.Db.Run("DELETE FROM password_resets WHERE email = ? AND challenge_id = ?", email, challengeId);
                core.Logger.Error("Password recovery email could not be delivered. Check the server email configuration.");
            }
        }
        catch
        {
            core.Logger.Error("Password recovery could not be completed.");
        }
    }

    [HttpPost("reset-password")]
    public async Task<IActionResult> ResetPassword()
    {
        var email = AyudaCore.CleanEmail(Body, "email");
        var code = Body.String("code");
        var password = Body.String("password");
        if (!SecurityUtil.ValidEmail(email) || code is null || !System.Text.RegularExpressions.Regex.IsMatch(code, "^[0-9]{6}\\z")) return Fail(400, AyudaCore.InvalidCode);
        if (!SecurityUtil.ValidPassword(password)) return Fail(400, "Use a password with 8 to 128 characters.");
        var wait = Core.Rate("reset-ip:" + Ip, 30, 15 * AyudaCore.Minute);
        if (wait > 0) return Limit(wait);
        var challenge = Core.Db.Get("SELECT * FROM password_resets WHERE email = ?", email);
        if (challenge is null || challenge.Long("expires_at") <= Core.Now() || challenge.Long("attempts") >= 5) return Fail(400, AyudaCore.InvalidCode);
        Core.Db.Run("UPDATE password_resets SET attempts = attempts + 1 WHERE email = ?", email);
        if (!SecurityUtil.EqualDigest(challenge.Str("code_hash"), SecurityUtil.CodeDigest(Core.Secret, email, challenge.Str("challenge_id")!, code))) return Fail(400, AyudaCore.InvalidCode);
        var passwordHash = await Core.Loop.Yield(() => SecurityUtil.HashPassword(password!));
        // A transaction ensures that simultaneous reset submissions cannot reuse a code.
        Core.Db.Exec("BEGIN IMMEDIATE");
        try
        {
            var current = Core.Db.Get("SELECT * FROM password_resets WHERE email = ?", email);
            if (current is null || current.Str("challenge_id") != challenge.Str("challenge_id") || current.Long("expires_at") <= Core.Now() || current.Long("attempts") > 5)
            {
                Core.Db.Exec("ROLLBACK");
                return Fail(400, AyudaCore.InvalidCode);
            }
            var user = Core.UserByEmail(email);
            if (user is null) { Core.Db.Exec("ROLLBACK"); return Fail(400, AyudaCore.InvalidCode); }
            Core.Db.Run("UPDATE users SET password_hash = ? WHERE id = ?", passwordHash, user.Str("id"));
            Core.Db.Run("DELETE FROM password_resets WHERE email = ?", email);
            Core.Db.Run("DELETE FROM sessions WHERE user_id = ?", user.Str("id"));
            Core.Db.Exec("COMMIT");
        }
        catch { Core.Db.Exec("ROLLBACK"); throw; }
        SessionCookies.Clear(HttpContext, Api.SessionCookieName, Core.SecureCookies);
        return Json(200, new JsonObject { ["message"] = "Password updated. Please log in with your new password." });
    }
}
