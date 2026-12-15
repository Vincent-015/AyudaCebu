using System.Text.RegularExpressions;
using Ayuda.Infrastructure;

namespace Ayuda.Data;

/// <summary>
/// Port of server/database.cjs: creates the schema, seeds lookup data and runs the legacy
/// migrations in the same order with the same SQL, so an existing data/ayuda.sqlite opens unchanged.
/// </summary>
public static class Database
{
    public static string NewBarangayId() => "brg_" + Ids.Uuid().Replace("-", "");

    public static Db Open(string filename)
    {
        if (filename != ":memory:")
        {
            var directory = Path.GetDirectoryName(Path.GetFullPath(filename));
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        }
        var db = new Db(filename);
        try
        {
            Migrate(db);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static HashSet<string> Columns(Db db, string table) =>
        db.All($"PRAGMA table_info({table})").Select(column => column.Str("name")!).ToHashSet(StringComparer.Ordinal);

    private static void Migrate(Db db)
    {
        db.Exec("""
            PRAGMA foreign_keys = ON;
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;
            CREATE TABLE IF NOT EXISTS users (
              id TEXT PRIMARY KEY,
              email TEXT NOT NULL UNIQUE COLLATE NOCASE,
              password_hash TEXT NOT NULL,
              profile TEXT NOT NULL,
              role TEXT CHECK (role IS NULL OR role IN ('HOUSEHOLD', 'BARANGAY_OFFICIAL', 'DONOR', 'DSWS_ADMIN')),
              status TEXT CHECK (status IS NULL OR status IN ('PENDING', 'APPROVED', 'REJECTED'))
            );
            CREATE TABLE IF NOT EXISTS barangays (
              id TEXT PRIMARY KEY,
              name TEXT NOT NULL UNIQUE
            );
            CREATE TABLE IF NOT EXISTS request_statuses (
              id INTEGER PRIMARY KEY,
              name TEXT NOT NULL UNIQUE
            );
            CREATE TABLE IF NOT EXISTS donation_statuses (
              id INTEGER PRIMARY KEY,
              name TEXT NOT NULL UNIQUE
            );
            CREATE TABLE IF NOT EXISTS sessions (
              token_hash TEXT PRIMARY KEY,
              user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              expires_at INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS sessions_user ON sessions(user_id);
            CREATE TABLE IF NOT EXISTS password_resets (
              email TEXT PRIMARY KEY COLLATE NOCASE,
              challenge_id TEXT NOT NULL,
              code_hash TEXT NOT NULL,
              expires_at INTEGER NOT NULL,
              attempts INTEGER NOT NULL DEFAULT 0,
              created_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS residency_documents (
              user_id TEXT PRIMARY KEY REFERENCES users(id) ON DELETE CASCADE,
              mime_type TEXT NOT NULL,
              content BLOB NOT NULL,
              uploaded_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS rate_limits (
              key TEXT PRIMARY KEY,
              count INTEGER NOT NULL,
              expires_at INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS requests (
              id TEXT PRIMARY KEY,
              reference_code TEXT UNIQUE,
              household_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              household TEXT NOT NULL,
              barangay_id TEXT NOT NULL REFERENCES barangays(id),
              contact TEXT,
              category TEXT NOT NULL,
              disaster TEXT NOT NULL,
              urgency TEXT NOT NULL,
              description TEXT NOT NULL,
              status_id INTEGER NOT NULL REFERENCES request_statuses(id),
              location TEXT DEFAULT '',
              gps TEXT DEFAULT '',
              gps_accuracy REAL,
              gps_captured_at TEXT,
              photos TEXT NOT NULL DEFAULT '[]',
              rejection_reason TEXT,
              approved_at TEXT,
              approved_by TEXT,
              reviewed_by TEXT,
              pledged_at TEXT,
              pledged_by TEXT,
              fulfilled_at TEXT,
              fulfilled_by_id TEXT,
              created_at TEXT NOT NULL,
              updated_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS requests_household ON requests(household_id);
            CREATE TABLE IF NOT EXISTS request_messages (
              id TEXT PRIMARY KEY,
              request_id TEXT NOT NULL REFERENCES requests(id) ON DELETE CASCADE,
              sender_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              sender_name TEXT NOT NULL,
              sender_role TEXT NOT NULL,
              message TEXT NOT NULL,
              created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS request_messages_thread ON request_messages(request_id, created_at, id);
            CREATE TABLE IF NOT EXISTS donations (
              id TEXT PRIMARY KEY,
              reference_code TEXT UNIQUE,
              donor_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              request_id TEXT REFERENCES requests(id) ON DELETE CASCADE,
              donor TEXT NOT NULL,
              barangay_id TEXT NOT NULL REFERENCES barangays(id),
              type TEXT NOT NULL,
              amount TEXT NOT NULL,
              status_id INTEGER NOT NULL REFERENCES donation_statuses(id),
              created_at TEXT NOT NULL,
              expires_at TEXT,
              reviewed_by TEXT,
              reviewed_by_id TEXT,
              approved_at TEXT,
              rejected_at TEXT,
              rejection_reason TEXT,
              completed_at TEXT,
              cancelled_at TEXT,
              expired_at TEXT
            );
            CREATE TABLE IF NOT EXISTS donation_messages (
              id TEXT PRIMARY KEY,
              donation_id TEXT NOT NULL REFERENCES donations(id) ON DELETE CASCADE,
              sender_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              sender_name TEXT NOT NULL,
              sender_role TEXT NOT NULL,
              message TEXT NOT NULL,
              created_at TEXT NOT NULL
            );
            CREATE INDEX IF NOT EXISTS donation_messages_thread ON donation_messages(donation_id, created_at, id);
            CREATE TABLE IF NOT EXISTS notifications (
              id TEXT PRIMARY KEY,
              user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
              type TEXT NOT NULL,
              title TEXT NOT NULL,
              body TEXT NOT NULL,
              target_type TEXT NOT NULL,
              target_id TEXT NOT NULL,
              created_at TEXT NOT NULL,
              read_at TEXT
            );
            CREATE INDEX IF NOT EXISTS notifications_user_unread ON notifications(user_id, read_at, created_at);
        """);
        foreach (var (id, name) in Statuses.Request) db.Run("INSERT OR IGNORE INTO request_statuses (id, name) VALUES (?, ?)", id, name);
        foreach (var (id, name) in Statuses.Donation) db.Run("INSERT OR IGNORE INTO donation_statuses (id, name) VALUES (?, ?)", id, name);
        foreach (var name in Barangays.All) db.Run("INSERT OR IGNORE INTO barangays (id, name) VALUES (?, ?)", NewBarangayId(), name);

        var donationColumns = Columns(db, "donations");
        if (donationColumns.Contains("barangay") || donationColumns.Contains("status"))
        {
            if (donationColumns.Contains("barangay") && donationColumns.Contains("barangay_id")) throw new InvalidOperationException("Donations schema contains both barangay and barangay_id columns.");
            if (donationColumns.Contains("status") && donationColumns.Contains("status_id")) throw new InvalidOperationException("Donations schema contains both status and status_id columns.");
            if (!donationColumns.Contains("reference_code")) db.Exec("ALTER TABLE donations ADD COLUMN reference_code TEXT");
            if (donationColumns.Contains("barangay"))
            {
                var unknown = db.All("""
                    SELECT DISTINCT donations.barangay
                            FROM donations LEFT JOIN barangays ON barangays.name = donations.barangay
                            WHERE barangays.id IS NULL
                    """);
                if (unknown.Count > 0) throw new InvalidOperationException($"Cannot migrate donations with unknown barangays: {string.Join(", ", unknown.Select(row => JsString(row["barangay"])))}");
            }
            if (donationColumns.Contains("status"))
            {
                var unknown = db.All("""
                    SELECT DISTINCT donations.status
                            FROM donations LEFT JOIN donation_statuses ON donation_statuses.name = donations.status
                            WHERE donation_statuses.id IS NULL
                    """);
                if (unknown.Count > 0) throw new InvalidOperationException($"Cannot migrate donations with unknown statuses: {string.Join(", ", unknown.Select(row => JsString(row["status"])))}");
            }
            var barangayExpression = donationColumns.Contains("barangay_id") ? "donations.barangay_id" : "barangays.id";
            var statusExpression = donationColumns.Contains("status_id") ? "donations.status_id" : "donation_statuses.id";
            var joins = string.Join("\n", new[]
            {
                donationColumns.Contains("barangay_id") ? "" : "JOIN barangays ON barangays.name = donations.barangay",
                donationColumns.Contains("status_id") ? "" : "JOIN donation_statuses ON donation_statuses.name = donations.status",
            }.Where(part => part.Length > 0));
            db.Exec("PRAGMA foreign_keys = OFF; BEGIN IMMEDIATE;");
            try
            {
                db.Exec($"""
                    CREATE TABLE donations_new (
                      id TEXT PRIMARY KEY,
                      reference_code TEXT UNIQUE,
                      donor_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                      request_id TEXT REFERENCES requests(id) ON DELETE CASCADE,
                      donor TEXT NOT NULL,
                      barangay_id TEXT NOT NULL REFERENCES barangays(id),
                      type TEXT NOT NULL,
                      amount TEXT NOT NULL,
                      status_id INTEGER NOT NULL REFERENCES donation_statuses(id),
                      created_at TEXT NOT NULL,
                      expires_at TEXT,
                      reviewed_by TEXT,
                      reviewed_by_id TEXT,
                      approved_at TEXT,
                      rejected_at TEXT,
                      rejection_reason TEXT,
                      completed_at TEXT,
                      cancelled_at TEXT,
                      expired_at TEXT
                    );
                    INSERT INTO donations_new (
                      id, reference_code, donor_id, request_id, donor, barangay_id, type, amount, status_id,
                      created_at, expires_at, reviewed_by, reviewed_by_id, approved_at, rejected_at,
                      rejection_reason, completed_at, cancelled_at, expired_at
                    )
                    SELECT donations.id, donations.reference_code, donations.donor_id, donations.request_id,
                      donations.donor, {barangayExpression}, donations.type, donations.amount, {statusExpression},
                      donations.created_at, donations.expires_at, donations.reviewed_by, donations.reviewed_by_id,
                      donations.approved_at, donations.rejected_at, donations.rejection_reason,
                      donations.completed_at, donations.cancelled_at, donations.expired_at
                    FROM donations {joins};
                    DROP TABLE donations;
                    ALTER TABLE donations_new RENAME TO donations;
                    COMMIT;
            """);
            }
            catch
            {
                try { db.Exec("ROLLBACK"); } catch { }
                throw;
            }
            finally { db.Exec("PRAGMA foreign_keys = ON;"); }
        }

        var readableBarangayIds = db.All("SELECT id FROM barangays WHERE id LIKE 'BRG-%'");
        if (readableBarangayIds.Count > 0)
        {
            db.Exec("PRAGMA foreign_keys = OFF; BEGIN IMMEDIATE;");
            try
            {
                var requestColumnsForIds = Columns(db, "requests");
                foreach (var row in readableBarangayIds)
                {
                    var id = NewBarangayId();
                    var oldId = row.Str("id");
                    db.Run("UPDATE donations SET barangay_id = ? WHERE barangay_id = ?", id, oldId);
                    if (requestColumnsForIds.Contains("barangay_id")) db.Run("UPDATE requests SET barangay_id = ? WHERE barangay_id = ?", id, oldId);
                    db.Run("UPDATE barangays SET id = ? WHERE id = ?", id, oldId);
                }
                db.Exec("COMMIT;");
            }
            catch
            {
                try { db.Exec("ROLLBACK"); } catch { }
                throw;
            }
            finally { db.Exec("PRAGMA foreign_keys = ON;"); }
        }

        var requestColumns = Columns(db, "requests");
        if (requestColumns.Contains("barangay") || requestColumns.Contains("status"))
        {
            if (requestColumns.Contains("barangay") && requestColumns.Contains("barangay_id")) throw new InvalidOperationException("Requests schema contains both barangay and barangay_id columns.");
            if (requestColumns.Contains("status") && requestColumns.Contains("status_id")) throw new InvalidOperationException("Requests schema contains both status and status_id columns.");
            if (!requestColumns.Contains("reference_code")) db.Exec("ALTER TABLE requests ADD COLUMN reference_code TEXT");
            foreach (var (name, type) in new[] { ("pledged_at", "TEXT"), ("pledged_by", "TEXT"), ("fulfilled_by_id", "TEXT") })
            {
                if (!requestColumns.Contains(name)) db.Exec($"ALTER TABLE requests ADD COLUMN {name} {type}");
            }
            if (requestColumns.Contains("barangay"))
            {
                var unknown = db.All("""
                    SELECT DISTINCT requests.barangay
                            FROM requests LEFT JOIN barangays ON barangays.name = requests.barangay
                            WHERE barangays.id IS NULL
                    """);
                if (unknown.Count > 0) throw new InvalidOperationException($"Cannot migrate requests with unknown barangays: {string.Join(", ", unknown.Select(row => JsString(row["barangay"])))}");
            }
            if (requestColumns.Contains("status"))
            {
                var unknown = db.All("""
                    SELECT DISTINCT requests.status
                            FROM requests LEFT JOIN request_statuses ON request_statuses.name = requests.status
                            WHERE request_statuses.id IS NULL
                    """);
                if (unknown.Count > 0) throw new InvalidOperationException($"Cannot migrate requests with unknown statuses: {string.Join(", ", unknown.Select(row => JsString(row["status"])))}");
            }
            var barangayExpression = requestColumns.Contains("barangay_id") ? "requests.barangay_id" : "barangays.id";
            var statusExpression = requestColumns.Contains("status_id") ? "requests.status_id" : "request_statuses.id";
            var joins = string.Join("\n", new[]
            {
                requestColumns.Contains("barangay_id") ? "" : "JOIN barangays ON barangays.name = requests.barangay",
                requestColumns.Contains("status_id") ? "" : "JOIN request_statuses ON request_statuses.name = requests.status",
            }.Where(part => part.Length > 0));
            db.Exec("PRAGMA foreign_keys = OFF; BEGIN IMMEDIATE;");
            try
            {
                db.Exec($"""
                    CREATE TABLE requests_new (
                      id TEXT PRIMARY KEY,
                      reference_code TEXT UNIQUE,
                      household_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                      household TEXT NOT NULL,
                      barangay_id TEXT NOT NULL REFERENCES barangays(id),
                      contact TEXT,
                      category TEXT NOT NULL,
                      disaster TEXT NOT NULL,
                      urgency TEXT NOT NULL,
                      description TEXT NOT NULL,
                      status_id INTEGER NOT NULL REFERENCES request_statuses(id),
                      location TEXT DEFAULT '',
                      gps TEXT DEFAULT '',
                      gps_accuracy REAL,
                      gps_captured_at TEXT,
                      photos TEXT NOT NULL DEFAULT '[]',
                      rejection_reason TEXT,
                      approved_at TEXT,
                      approved_by TEXT,
                      reviewed_by TEXT,
                      pledged_at TEXT,
                      pledged_by TEXT,
                      fulfilled_at TEXT,
                      fulfilled_by_id TEXT,
                      created_at TEXT NOT NULL,
                      updated_at TEXT NOT NULL
                    );
                    INSERT INTO requests_new (
                      id, reference_code, household_id, household, barangay_id, contact, category, disaster,
                      urgency, description, status_id, location, gps, gps_accuracy, gps_captured_at, photos,
                      rejection_reason, approved_at, approved_by, reviewed_by, pledged_at, pledged_by,
                      fulfilled_at, fulfilled_by_id, created_at, updated_at
                    )
                    SELECT requests.id, requests.reference_code, requests.household_id, requests.household,
                      {barangayExpression}, requests.contact, requests.category, requests.disaster, requests.urgency,
                      requests.description, {statusExpression}, requests.location, requests.gps, requests.gps_accuracy,
                      requests.gps_captured_at, requests.photos, requests.rejection_reason, requests.approved_at,
                      requests.approved_by, requests.reviewed_by, requests.pledged_at, requests.pledged_by,
                      requests.fulfilled_at, requests.fulfilled_by_id, requests.created_at, requests.updated_at
                    FROM requests {joins};
                    DROP TABLE requests;
                    ALTER TABLE requests_new RENAME TO requests;
                    COMMIT;
            """);
            }
            catch
            {
                try { db.Exec("ROLLBACK"); } catch { }
                throw;
            }
            finally { db.Exec("PRAGMA foreign_keys = ON;"); }
        }

        db.Exec("""
            CREATE INDEX IF NOT EXISTS donations_donor ON donations(donor_id);
            CREATE INDEX IF NOT EXISTS donations_request ON donations(request_id);
            CREATE INDEX IF NOT EXISTS donations_barangay_status ON donations(barangay_id, status_id);
            CREATE INDEX IF NOT EXISTS requests_household ON requests(household_id);
            CREATE INDEX IF NOT EXISTS requests_barangay ON requests(barangay_id);
            CREATE INDEX IF NOT EXISTS requests_status ON requests(status_id);
            """);
        if (db.All("PRAGMA foreign_key_check(requests)").Count > 0) throw new InvalidOperationException("Request migration produced invalid foreign-key references.");
        if (db.All("PRAGMA foreign_key_check(donations)").Count > 0) throw new InvalidOperationException("Donation migration produced invalid foreign-key references.");

        var userColumns = Columns(db, "users");
        if (!userColumns.Contains("role"))
            db.Exec("ALTER TABLE users ADD COLUMN role TEXT CHECK (role IS NULL OR role IN ('HOUSEHOLD', 'BARANGAY_OFFICIAL', 'DONOR', 'DSWS_ADMIN'))");
        if (!userColumns.Contains("status"))
            db.Exec("ALTER TABLE users ADD COLUMN status TEXT CHECK (status IS NULL OR status IN ('PENDING', 'APPROVED', 'REJECTED'))");
        db.Exec("""
            UPDATE users SET
              role = COALESCE(role, json_extract(profile, '$.role')),
              status = COALESCE(status, json_extract(profile, '$.status'));
            CREATE INDEX IF NOT EXISTS users_role_status ON users(role, status);
            CREATE TRIGGER IF NOT EXISTS users_profile_role_status_insert
            AFTER INSERT ON users
            BEGIN
              UPDATE users SET
                role = COALESCE(json_extract(NEW.profile, '$.role'), NEW.role),
                status = COALESCE(json_extract(NEW.profile, '$.status'), NEW.status)
              WHERE id = NEW.id;
            END;
            CREATE TRIGGER IF NOT EXISTS users_profile_role_status_update
            AFTER UPDATE OF profile ON users
            BEGIN
              UPDATE users SET
                role = COALESCE(json_extract(NEW.profile, '$.role'), NEW.role),
                status = COALESCE(json_extract(NEW.profile, '$.status'), NEW.status)
              WHERE id = NEW.id;
            END;
        """);

        var currentRequestColumns = Columns(db, "requests");
        foreach (var (name, type) in new[] { ("pledged_at", "TEXT"), ("pledged_by", "TEXT"), ("fulfilled_by_id", "TEXT") })
        {
            if (!currentRequestColumns.Contains(name)) db.Exec($"ALTER TABLE requests ADD COLUMN {name} {type}");
        }
        foreach (var table in new[] { "requests", "donations" })
        {
            var columns = Columns(db, table);
            if (!columns.Contains("reference_code")) db.Exec($"ALTER TABLE {table} ADD COLUMN reference_code TEXT");
            var prefix = table == "requests" ? "REQ" : "DON";
            var rows = db.All($"SELECT id, created_at, reference_code FROM {table} ORDER BY created_at, id");
            var sequences = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var row in rows)
            {
                var date = TransactionReferences.ReferenceDate(row.Str("created_at"));
                var code = row.Str("reference_code");
                var current = Regex.Match(code ?? "", $"^{prefix}-{date}-([0-9]+)\\z");
                if (current.Success)
                {
                    sequences[date] = Math.Max(sequences.GetValueOrDefault(date), double.Parse(current.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
                }
                else if (string.IsNullOrEmpty(code))
                {
                    var sequence = sequences.GetValueOrDefault(date) + 1;
                    sequences[date] = sequence;
                    db.Run($"UPDATE {table} SET reference_code = ? WHERE id = ?", TransactionReferences.Format(prefix, date, (long)sequence), row["id"]);
                }
            }
            db.Exec($"CREATE UNIQUE INDEX IF NOT EXISTS {table}_reference_code ON {table}(reference_code)");
        }
    }

    /// <summary>Template-literal conversion of an arbitrary SQLite value (String(value) in JavaScript).</summary>
    private static string JsString(object? value) => value switch
    {
        null => "null",
        string s => s,
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => Js.Number(d),
        _ => value.ToString() ?? "",
    };
}
