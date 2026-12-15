using System.Text.Json;
using System.Text.RegularExpressions;
using Ayuda.Infrastructure;

namespace Ayuda.Data;

/// <summary>server/statuses.cjs</summary>
public static class Statuses
{
    public static readonly (int Id, string Name)[] Request =
    {
        (1, "Under Verification"), (2, "Approved"), (3, "Pledged"), (4, "Fulfilled"), (5, "Rejected"),
    };

    public static readonly (int Id, string Name)[] Donation =
    {
        (1, "Pending Approval"), (2, "Approved"), (3, "Rejected"), (4, "Reserved"), (5, "Completed"), (6, "Cancelled"), (7, "Expired"),
    };

    public static class RequestId
    {
        public const int UnderVerification = 1, Approved = 2, Pledged = 3, Fulfilled = 4, Rejected = 5;
        public static int Of(string name) => Request.First(status => status.Name == name).Id;
    }

    public static class DonationId
    {
        public const int PendingApproval = 1, Approved = 2, Rejected = 3, Reserved = 4, Completed = 5, Cancelled = 6, Expired = 7;
        public static int Of(string name) => Donation.First(status => status.Name == name).Id;
    }
}

/// <summary>server/barangays.json — the 80 Cebu City barangays, in file order.</summary>
public static class Barangays
{
    private static IReadOnlyList<string>? _all;

    public static IReadOnlyList<string> All => _all ??= Load();

    public static bool Includes(string? name) => name is not null && All.Contains(name, StringComparer.Ordinal);

    private static IReadOnlyList<string> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Data", "barangays.json");
        return JsonSerializer.Deserialize<string[]>(File.ReadAllText(path)) ?? Array.Empty<string>();
    }
}

/// <summary>server/transaction-references.cjs</summary>
public static class TransactionReferences
{
    private static readonly TimeZoneInfo Manila = TimeZoneInfo.FindSystemTimeZoneById("Asia/Manila");

    /// <summary>YYYYMMDD of the timestamp in Asia/Manila, or "19700101" when the timestamp is invalid.</summary>
    public static string ReferenceDate(string? timestamp)
    {
        var parsed = Js.ParseDate(timestamp);
        if (parsed is null) return "19700101";
        return TimeZoneInfo.ConvertTime(parsed.Value, Manila).ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
    }

    public static string ReferenceDate(long epochMilliseconds) => ReferenceDate(Js.IsoString(epochMilliseconds));

    public static string Format(string prefix, string date, long sequence) =>
        $"{prefix}-{date}-{sequence.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(3, '0')}";

    public static string Next(Db db, string table, string prefix, string date)
    {
        if (table is not ("requests" or "donations")) throw new InvalidOperationException("Unsupported transaction reference table.");
        var references = db.All($"SELECT reference_code FROM {table} WHERE reference_code LIKE ?", $"{prefix}-{date}-%");
        var pattern = new Regex($"^{prefix}-{date}-([0-9]+)\\z");
        double max = 0;
        foreach (var row in references)
        {
            var match = pattern.Match(row.Str("reference_code") ?? "");
            if (match.Success) max = Math.Max(max, double.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture));
        }
        return Format(prefix, date, (long)max + 1);
    }
}
