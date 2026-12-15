using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Ayuda.Data;
using Ayuda.Infrastructure;
using Ayuda.Security;

namespace Ayuda.Services;

public sealed record Notification(string Type, string Title, string Body, string TargetType, string TargetId);

public sealed record AccountInput(string? Error, JsonObject? User = null, ResidencyProof? Proof = null);

public sealed record ResidencyProof(string MimeType, byte[] Content);

public sealed class RequestInput
{
    public string? Error { get; init; }
    public string Id { get; init; } = "";
    public string HouseholdId { get; init; } = "";
    public string Household { get; init; } = "";
    public string Barangay { get; init; } = "";
    public string Contact { get; init; } = "";
    public string Category { get; init; } = "";
    public string Disaster { get; init; } = "";
    public string Urgency { get; init; } = "";
    public string Description { get; init; } = "";
    public string Status { get; init; } = "";
    public string Location { get; init; } = "";
    public string Gps { get; init; } = "";
    public double? GpsAccuracy { get; init; }
    public string? GpsCapturedAt { get; init; }
    public JsonArray Photos { get; init; } = new();
    public string CreatedAt { get; init; } = "";
    public string UpdatedAt { get; init; } = "";
}

/// <summary>
/// State and helpers that lived in the createApp() closure of server/app.cjs.
/// Every method assumes the caller holds the <see cref="EventLoop"/> gate.
/// </summary>
public sealed partial class AyudaCore : IDisposable
{
    public const long Minute = 60000;
    public const int MaxResidencyProofBytes = 2 * 1024 * 1024;
    public static readonly string[] ResidencyProofTypes = { "application/pdf", "image/jpeg", "image/png", "image/webp" };
    public const string ResetMessage = "If an account exists for this email, a verification code will be sent. Check your inbox and spam folder.";
    public const string InvalidCode = "That verification code is invalid or expired. Request a new code if needed.";

    public const string RequestSelect = """
        SELECT requests.*, barangays.name AS barangay, request_statuses.name AS status FROM requests
                JOIN barangays ON barangays.id = requests.barangay_id
                JOIN request_statuses ON request_statuses.id = requests.status_id
        """;
    public const string DonationSelect = """
        SELECT donations.*, barangays.name AS barangay, donation_statuses.name AS status FROM donations
                JOIN barangays ON barangays.id = donations.barangay_id
                JOIN donation_statuses ON donation_statuses.id = donations.status_id
        """;

    public Db Db { get; }
    public IClock Clock { get; }
    public EventLoop Loop { get; }
    public IMailer Mailer { get; }
    public Geocoder Geocoder { get; }
    public IAppLogger Logger { get; }
    public string Secret { get; }
    public string AppOrigin { get; }
    public bool SecureCookies { get; }
    public string CookieName => SecureCookies ? "__Host-ayudaSession" : "ayudaSession";
    public string DummyPassword { get; private set; } = "";
    public JobTracker Jobs { get; } = new();

    public AyudaCore(Db db, IClock clock, EventLoop loop, IMailer mailer, Geocoder geocoder, IAppLogger logger, string secret, string appOrigin, bool secureCookies)
    {
        Db = db; Clock = clock; Loop = loop; Mailer = mailer; Geocoder = geocoder; Logger = logger;
        Secret = secret; AppOrigin = appOrigin; SecureCookies = secureCookies;
    }

    public long Now() => Clock.Now();
    public string NowIso() => Js.IsoString(Clock.Now());

    /// <summary>The bootstrap steps createApp() ran before returning: dummy hash and the first DSWS administrator.</summary>
    public async Task Initialize(string? adminName, string? adminEmail, string? adminPassword, bool adminConfigured)
    {
        DummyPassword = await SecurityUtil.HashPassword(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)));
        using var _ = await Loop.EnterAsync();
        if (adminConfigured && Db.Get("SELECT id FROM users WHERE role = 'DSWS_ADMIN'") is null)
        {
            var email = CleanEmail(adminEmail);
            if (!SecurityUtil.ValidEmail(email) || !SecurityUtil.ValidPassword(adminPassword))
                throw new InvalidOperationException("Set a valid ADMIN_EMAIL and ADMIN_PASSWORD (8 to 128 characters).");
            var user = new JsonObject
            {
                ["id"] = "ACC-" + Ids.Uuid(),
                ["email"] = email,
                ["name"] = adminName ?? "DSWS Administrator",
                ["role"] = "DSWS_ADMIN",
                ["status"] = "APPROVED",
                ["createdAt"] = NowIso(),
            };
            if (!await InsertAccount(user, adminPassword!))
                throw new InvalidOperationException("The bootstrap admin email already belongs to another account. Choose a different ADMIN_EMAIL.");
        }
    }

    // ---- small helpers -------------------------------------------------------------------------
    public static string? Str(JsonObject? obj, string key) =>
        obj is not null && obj.TryGetPropertyValue(key, out var node) && node is JsonValue value && value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() : null;

    public Row? BarangayByName(string? name) => Db.Get("SELECT id, name FROM barangays WHERE name = ?", name);

    public static JsonObject? Profile(Row? row) => row is null ? null : Js.Parse(row.Str("profile")!) as JsonObject;

    public Row? UserByEmail(string email) => Db.Get("SELECT * FROM users WHERE email = ?", email);

    public JsonObject? PublicUser(string? id) => Profile(Db.Get("SELECT profile FROM users WHERE id = ?", id));

    public static string CleanEmail(string? value) => value is null ? "" : Js.ToLower(Js.Trim(value));

    public static string CleanEmail(JsonBody body, string name) => CleanEmail(body.String(name));

    /// <summary>Fixed-window rate limit. Returns 0 when allowed, otherwise the seconds to wait.</summary>
    public long Rate(string key, long maximum, long duration)
    {
        var keyHash = SecurityUtil.Digest(key);
        var record = Db.Get("SELECT * FROM rate_limits WHERE key = ?", keyHash);
        if (record is null || record.Long("expires_at") <= Now())
        {
            Db.Run("INSERT OR REPLACE INTO rate_limits (key, count, expires_at) VALUES (?, 1, ?)", keyHash, Now() + duration);
            return 0;
        }
        if (record.Long("count") >= maximum) return Math.Max(1, (long)Math.Ceiling((record.Long("expires_at") - Now()) / 1000.0));
        Db.Run("UPDATE rate_limits SET count = count + 1 WHERE key = ?", keyHash);
        return 0;
    }

    public static bool CanReview(JsonObject? actor, JsonObject? account)
    {
        if (Str(actor, "status") != "APPROVED" || account is null) return false;
        var actorRole = Str(actor, "role");
        var accountRole = Str(account, "role");
        return (actorRole == "DSWS_ADMIN" && accountRole is "HOUSEHOLD" or "BARANGAY_OFFICIAL")
            || (actorRole == "BARANGAY_OFFICIAL" && accountRole == "HOUSEHOLD" && JsEquals(account["barangay"], actor!["barangay"]));
    }

    /// <summary>JavaScript === for profile values (strings, null, missing).</summary>
    public static bool JsEquals(JsonNode? a, JsonNode? b)
    {
        if (a is null || b is null) return a is null && b is null; // null === null; a missing property is undefined but both sides come from present keys here
        if (a is JsonValue va && b is JsonValue vb && va.GetValueKind() == vb.GetValueKind())
        {
            return va.GetValueKind() switch
            {
                JsonValueKind.String => va.GetValue<string>() == vb.GetValue<string>(),
                JsonValueKind.Number => va.GetValue<double>() == vb.GetValue<double>(),
                JsonValueKind.True or JsonValueKind.False => true,
                _ => false,
            };
        }
        return ReferenceEquals(a, b);
    }

    [GeneratedRegex(@"^data:(application/pdf|image/jpeg|image/png|image/webp);base64,([A-Za-z0-9+/]+={0,2})\z")]
    private static partial Regex DataUrlPattern();

    public static ResidencyProof? ParseResidencyProof(JsonElement? value)
    {
        if (value is not { ValueKind: JsonValueKind.String } element) return null;
        var dataUrl = JsonBody.ReadString(element);
        var match = DataUrlPattern().Match(dataUrl);
        if (!match.Success || match.Groups[2].Length % 4 != 0) return null;
        var base64 = match.Groups[2].Value;
        byte[] content;
        try { content = Convert.FromBase64String(base64); } catch (FormatException) { return null; }
        if (content.Length == 0 || content.Length > MaxResidencyProofBytes || Convert.ToBase64String(content) != base64) return null;
        var mime = match.Groups[1].Value;
        static bool Ascii(byte[] bytes, int start, string text) =>
            bytes.Length >= start + text.Length && System.Text.Encoding.ASCII.GetString(bytes, start, text.Length) == text;
        var valid = mime switch
        {
            "application/pdf" => Ascii(content, 0, "%PDF-"),
            "image/jpeg" => content.Length >= 3 && content[0] == 0xff && content[1] == 0xd8 && content[2] == 0xff,
            "image/png" => content.Length >= 8 && content.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a }),
            _ => Ascii(content, 0, "RIFF") && Ascii(content, 8, "WEBP"),
        };
        return valid ? new ResidencyProof(mime, content) : null;
    }

    // ---- notifications -------------------------------------------------------------------------
    public void NotifyUser(string? userId, Notification notification)
    {
        if (string.IsNullOrEmpty(userId)) return;
        Db.Run("INSERT INTO notifications (id, user_id, type, title, body, target_type, target_id, created_at) VALUES (?, ?, ?, ?, ?, ?, ?, ?)",
            "NTF-" + Ids.Uuid(), userId, notification.Type, notification.Title, notification.Body, notification.TargetType, notification.TargetId, NowIso());
    }

    public void NotifyApprovedRole(string role, Notification notification, string? barangay = null)
    {
        var rows = Db.All("SELECT id, profile FROM users WHERE role = ? AND status = 'APPROVED'", role);
        foreach (var row in rows)
        {
            var user = Profile(row);
            if (string.IsNullOrEmpty(barangay) || Str(user, "barangay") == barangay) NotifyUser(row.Str("id"), notification);
        }
    }

    public void NotifyRequestDonors(string requestId, Notification notification)
    {
        foreach (var donor in Db.All("SELECT DISTINCT donor_id FROM donations WHERE request_id = ?", requestId))
            NotifyUser(donor.Str("donor_id"), notification);
    }

    // ---- accounts ------------------------------------------------------------------------------
    private static readonly string[] AccountRoles = { "HOUSEHOLD", "DONOR", "BARANGAY_OFFICIAL" };

    public AccountInput AccountInput(JsonBody body, string? forcedRole = null)
    {
        var role = forcedRole ?? body.String("role");
        var name = body.String("name") is { } rawName ? Js.Trim(rawName) : "";
        var email = CleanEmail(body, "email");
        var contact = body.String("contact") is { } rawContact ? Js.Trim(rawContact) : "";
        var barangay = body.String("barangay");
        if (role is null || !AccountRoles.Contains(role)) return new("Select a valid account role.");
        if (name.Length == 0 || name.Length > 160 || !SecurityUtil.ValidEmail(email)) return new("Enter a valid name and email address.");
        if (!SecurityUtil.ValidPassword(body.String("password"))) return new("Use a password with 8 to 128 characters.");
        if (role != "DONOR" && !Barangays.Includes(barangay)) return new("Enter a valid barangay.");
        if (role != "DONOR" && !SecurityUtil.ValidPhilippineMobile(contact)) return new("Enter a Philippine mobile number in 09XXXXXXXXX or +639XXXXXXXXX format.");
        var proof = role == "HOUSEHOLD" ? ParseResidencyProof(body.Get("residencyProof")) : null;
        if (role == "HOUSEHOLD" && proof is null) return new("Upload a valid residency document (PDF, JPG, PNG, or WebP, up to 2 MB).");
        var user = new JsonObject
        {
            ["id"] = "ACC-" + Ids.Uuid(),
            ["name"] = name,
            ["email"] = email,
            ["role"] = role,
            ["barangay"] = role == "DONOR" ? null : barangay,
            ["contact"] = role == "DONOR" ? null : contact,
            ["status"] = role == "DONOR" || forcedRole is not null ? "APPROVED" : "PENDING",
            ["createdAt"] = NowIso(),
        };
        if (proof is not null) user["residencyProofSubmitted"] = true;
        return new(null, user, proof);
    }

    /// <summary>Hashes outside the gate (Node awaited scrypt), then inserts atomically. False when the email is taken.</summary>
    public async Task<bool> InsertAccount(JsonObject user, string password, ResidencyProof? proof = null)
    {
        var hash = await Loop.Yield(() => SecurityUtil.HashPassword(password));
        var email = Str(user, "email")!;
        // Recheck after the asynchronous hash to handle simultaneous registrations.
        if (UserByEmail(email) is not null) return false;
        Db.Exec("BEGIN IMMEDIATE");
        try
        {
            if (UserByEmail(email) is not null)
            {
                Db.Exec("ROLLBACK");
                return false;
            }
            Db.Run("INSERT INTO users (id, email, password_hash, profile) VALUES (?, ?, ?, ?)", Str(user, "id"), email, hash, Js.Stringify(user));
            if (proof is not null)
                Db.Run("INSERT INTO residency_documents (user_id, mime_type, content, uploaded_at) VALUES (?, ?, ?, ?)", Str(user, "id"), proof.MimeType, proof.Content, NowIso());
            Db.Exec("COMMIT");
        }
        catch
        {
            Db.Exec("ROLLBACK");
            throw;
        }
        return true;
    }

    // ---- requests and donations ------------------------------------------------------------------
    private static JsonNode? Value(object? value) => value switch
    {
        null => null,
        string s => JsonValue.Create(s),
        long l => JsonValue.Create((double)l),
        double d => JsonValue.Create(d),
        byte[] b => JsonValue.Create(System.Text.Encoding.UTF8.GetString(b)),
        _ => JsonValue.Create(value.ToString()),
    };

    /// <summary>JavaScript <c>value || fallback</c> for a column value.</summary>
    private static JsonNode? Or(object? value, JsonNode? fallback) => value switch
    {
        null => fallback,
        string s when s.Length == 0 => fallback,
        long l when l == 0 => fallback,
        double d when d == 0 || double.IsNaN(d) => fallback,
        _ => Value(value),
    };

    public static JsonArray ParsePhotos(object? photos)
    {
        try
        {
            var text = photos switch { string s when s.Length > 0 => s, null or "" => "[]", _ => Value(photos)!.ToString() };
            return Js.Parse(text) is JsonArray array ? array : new JsonArray();
        }
        catch (Exception) { return new JsonArray(); }
    }

    private static JsonNode? PhotosNode(object? photos)
    {
        try
        {
            var text = photos switch { string s when s.Length > 0 => s, null or "" => "[]", _ => Value(photos)!.ToString() };
            return Js.Parse(text);
        }
        catch (Exception) { return new JsonArray(); }
    }

    public static JsonObject? NormalizeRequest(Row? row)
    {
        if (row is null) return null;
        return new JsonObject
        {
            ["id"] = Value(row["id"]),
            ["referenceCode"] = Or(row["reference_code"], Value(row["id"])),
            ["householdId"] = Value(row["household_id"]),
            ["household"] = Value(row["household"]),
            ["barangayId"] = Value(row["barangay_id"]),
            ["barangay"] = Value(row["barangay"]),
            ["contact"] = Or(row["contact"], ""),
            ["category"] = Value(row["category"]),
            ["disaster"] = Value(row["disaster"]),
            ["urgency"] = Value(row["urgency"]),
            ["description"] = Value(row["description"]),
            ["location"] = Or(row["location"], "Not provided"),
            ["gps"] = Or(row["gps"], "Not provided"),
            ["gpsAccuracy"] = Value(row["gps_accuracy"]),
            ["gpsCapturedAt"] = Or(row["gps_captured_at"], null),
            ["status"] = Value(row["status"]),
            ["photos"] = PhotosNode(row["photos"]),
            ["rejectionReason"] = Or(row["rejection_reason"], null),
            ["approvedAt"] = Or(row["approved_at"], null),
            ["approvedBy"] = Or(row["approved_by"], null),
            ["reviewedBy"] = Or(row["reviewed_by"], null),
            ["pledgedAt"] = Or(row["pledged_at"], null),
            ["pledgedBy"] = Or(row["pledged_by"], null),
            ["fulfilledAt"] = Or(row["fulfilled_at"], null),
            ["fulfilledById"] = Or(row["fulfilled_by_id"], null),
            ["createdAt"] = Value(row["created_at"]),
            ["updatedAt"] = Value(row["updated_at"]),
        };
    }

    public static JsonObject? NormalizeDonation(Row? row)
    {
        if (row is null) return null;
        return new JsonObject
        {
            ["id"] = Value(row["id"]),
            ["referenceCode"] = Or(row["reference_code"], Value(row["id"])),
            ["donorId"] = Value(row["donor_id"]),
            ["requestId"] = Value(row["request_id"]),
            ["donor"] = Value(row["donor"]),
            ["barangayId"] = Value(row["barangay_id"]),
            ["barangay"] = Value(row["barangay"]),
            ["type"] = Value(row["type"]),
            ["amount"] = Value(row["amount"]),
            ["status"] = Value(row["status"]),
            ["createdAt"] = Value(row["created_at"]),
            ["expiresAt"] = Value(row["expires_at"]),
            ["reviewedBy"] = Value(row["reviewed_by"]),
            ["reviewedById"] = Value(row["reviewed_by_id"]),
            ["approvedAt"] = Value(row["approved_at"]),
            ["rejectedAt"] = Value(row["rejected_at"]),
            ["rejectionReason"] = Value(row["rejection_reason"]),
            ["completedAt"] = Value(row["completed_at"]),
            ["cancelledAt"] = Value(row["cancelled_at"]),
            ["expiredAt"] = Value(row["expired_at"]),
        };
    }

    public Row? RequestById(string? id) => Db.Get(RequestSelect + " WHERE requests.id = ?", id);

    public Row? DonationById(string? id) => Db.Get(DonationSelect + " WHERE donations.id = ?", id);

    /// <summary>Lazy 48-hour pledge expiry, run at the start of the same handlers as the original.</summary>
    public void ExpireServerPledges()
    {
        var timestamp = NowIso();
        Db.Run("UPDATE donations SET status_id = ?, expired_at = ? WHERE status_id = ? AND request_id IS NOT NULL AND expires_at <= ?",
            Statuses.DonationId.Expired, timestamp, Statuses.DonationId.Reserved, timestamp);
        var pledged = Db.All("SELECT id FROM requests WHERE status_id = ?", Statuses.RequestId.Pledged);
        foreach (var request in pledged)
        {
            var active = Db.All("SELECT created_at, donor FROM donations WHERE request_id = ? AND status_id = ? AND expires_at > ? ORDER BY created_at, id",
                request["id"], Statuses.DonationId.Reserved, timestamp);
            if (active.Count == 0)
                Db.Run("UPDATE requests SET status_id = ?, pledged_at = NULL, pledged_by = NULL, updated_at = ? WHERE id = ? AND status_id = ?",
                    Statuses.RequestId.Approved, timestamp, request["id"], Statuses.RequestId.Pledged);
            else
                Db.Run("UPDATE requests SET pledged_at = ?, pledged_by = ?, updated_at = ? WHERE id = ? AND status_id = ?",
                    active[0]["created_at"], active[0]["donor"], timestamp, request["id"], Statuses.RequestId.Pledged);
        }
    }

    private static readonly string[] Categories = { "Food", "Water", "Medical", "Shelter", "Utility" };
    private static readonly string[] Disasters = { "Typhoon", "Flood", "Fire", "Landslide", "Earthquake", "Other" };
    private static readonly string[] Urgencies = { "Low", "Medium", "Urgent" };

    [GeneratedRegex("^data:image/(?:jpeg|png|webp);base64,")]
    private static partial Regex PhotoPattern();

    public RequestInput RequestInput(JsonBody body, JsonObject actor, Row? existing = null, JsonArray? existingPhotos = null)
    {
        string Trimmed(string name) => body.String(name) is { } value ? Js.Trim(value) : "";
        var category = Trimmed("category");
        var disaster = Trimmed("disaster");
        var urgency = Trimmed("urgency");
        var description = Trimmed("description");
        var contact = Trimmed("contact");
        var requestedBarangay = Str(actor, "barangay");
        var location = body.String("location") is { } rawLocation ? Js.Slice(Js.Trim(rawLocation), 500) : "";
        var gps = body.String("gps") is { } rawGps ? Js.Slice(Js.Trim(rawGps), 200) : "";
        var gpsAccuracy = body.Number("gpsAccuracy") is { } accuracy && double.IsFinite(accuracy) ? accuracy : (double?)null;
        var gpsCapturedAt = body.String("gpsCapturedAt");
        JsonArray photos;
        if (body.Get("photos") is { ValueKind: JsonValueKind.Array } photoElement) photos = (JsonArray)JsonNode.Parse(photoElement.GetRawText())!;
        else photos = existingPhotos is not null ? (JsonArray)existingPhotos.DeepClone() : new JsonArray();
        if (Str(actor, "role") != "HOUSEHOLD" || Str(actor, "status") != "APPROVED") return new() { Error = "Only approved household accounts can submit requests." };
        if (!Barangays.Includes(requestedBarangay)) return new() { Error = "Select a valid barangay." };
        if (!Categories.Contains(category)) return new() { Error = "Select a valid assistance category." };
        if (!Disasters.Contains(disaster)) return new() { Error = "Select a valid incident type." };
        if (!Urgencies.Contains(urgency)) return new() { Error = "Select a valid urgency." };
        if (!SecurityUtil.ValidPhilippineMobile(contact) || description.Length == 0 || description.Length > 2000)
            return new() { Error = "Enter a Philippine mobile number in 09XXXXXXXXX or +639XXXXXXXXX format and a valid description." };
        if (location.Length > 500) return new() { Error = "Keep the location to 500 characters or fewer." };
        if (photos.Count > 3 || photos.Any(value => value is not JsonValue v || v.GetValueKind() != JsonValueKind.String
                || !PhotoPattern().IsMatch(v.GetValue<string>()) || v.GetValue<string>().Length > 1400000))
            return new() { Error = "Attach up to 3 images, each under 1 MB." };
        var createdAt = NowIso();
        return new()
        {
            Id = existing?.Str("id") ?? "REQ-" + Ids.Uuid(),
            HouseholdId = Str(actor, "id")!,
            Household = Str(actor, "name") ?? "",
            Barangay = requestedBarangay!,
            Contact = contact,
            Category = category,
            Disaster = disaster,
            Urgency = urgency,
            Description = description,
            Status = existing?.Str("status") ?? "Under Verification",
            Location = location.Length > 0 ? location : "Not provided",
            Gps = gps.Length > 0 ? gps : "Not provided",
            GpsAccuracy = gpsAccuracy,
            GpsCapturedAt = gpsCapturedAt,
            Photos = photos,
            CreatedAt = existing?.Str("created_at") is { Length: > 0 } existingCreated ? existingCreated : createdAt,
            UpdatedAt = createdAt,
        };
    }

    public void Dispose()
    {
        Geocoder.Dispose();
        Mailer.Close();
        Db.Dispose();
    }
}

/// <summary>Tracks background recovery-email jobs so shutdown can wait for them (the original <c>jobs</c> set).</summary>
public sealed class JobTracker
{
    private readonly HashSet<Task> _jobs = new();

    public void Add(Func<Task> work)
    {
        lock (_jobs)
        {
            Task? job = null;
            job = Task.Run(async () =>
            {
                try { await work().ConfigureAwait(false); }
                finally { lock (_jobs) _jobs.Remove(job!); }
            });
            _jobs.Add(job);
        }
    }

    public Task WhenAll()
    {
        Task[] pending;
        lock (_jobs) pending = _jobs.ToArray();
        return Task.WhenAll(pending.Select(task => task.ContinueWith(_ => { })));
    }
}
