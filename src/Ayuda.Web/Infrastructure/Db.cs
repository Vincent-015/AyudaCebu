using System.Text;
using Microsoft.Data.Sqlite;

namespace Ayuda.Infrastructure;

/// <summary>One result row, keyed by column name (like node:sqlite's row objects).</summary>
public sealed class Row
{
    private readonly Dictionary<string, object?> _values;

    public Row(Dictionary<string, object?> values) => _values = values;

    public object? this[string column] => _values.TryGetValue(column, out var value) ? value : null;

    public bool Has(string column) => _values.ContainsKey(column);

    public string? Str(string column) => this[column] switch
    {
        null => null,
        string s => s,
        long l => l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => Js.Number(d),
        byte[] b => Encoding.UTF8.GetString(b),
        var other => other.ToString(),
    };

    public long Long(string column) => this[column] switch
    {
        long l => l,
        double d => (long)d,
        string s when long.TryParse(s, out var parsed) => parsed,
        _ => 0,
    };

    public double? Double(string column) => this[column] switch
    {
        null => null,
        long l => l,
        double d => d,
        _ => null,
    };

    public byte[]? Bytes(string column) => this[column] as byte[];
}

/// <summary>
/// Thin synchronous wrapper over one SQLite connection, mirroring node:sqlite's
/// <c>prepare(sql).get/all/run</c> and <c>exec</c>. Statements keep the original SQL text;
/// each <c>?</c> placeholder is bound positionally. Callers hold the <see cref="EventLoop"/> gate.
/// </summary>
public sealed class Db : IDisposable
{
    public SqliteConnection Connection { get; }

    public Db(string filename)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = filename,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
        };
        Connection = new SqliteConnection(builder.ToString());
        Connection.Open();
    }

    public Row? Get(string sql, params object?[] args)
    {
        using var command = Prepare(sql, args);
        using var reader = command.ExecuteReader();
        return reader.Read() ? ReadRow(reader) : null;
    }

    public List<Row> All(string sql, params object?[] args)
    {
        using var command = Prepare(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<Row>();
        while (reader.Read()) rows.Add(ReadRow(reader));
        return rows;
    }

    /// <summary>Runs a statement and returns the number of changed rows (node:sqlite <c>run().changes</c>).</summary>
    public int Run(string sql, params object?[] args)
    {
        using var command = Prepare(sql, args);
        command.ExecuteNonQuery();
        using var changes = Connection.CreateCommand();
        changes.CommandText = "SELECT changes()";
        return Convert.ToInt32(changes.ExecuteScalar());
    }

    /// <summary>Executes one or more statements without parameters (node:sqlite <c>exec</c>).</summary>
    public void Exec(string sql)
    {
        using var command = Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private SqliteCommand Prepare(string sql, object?[] args)
    {
        var command = Connection.CreateCommand();
        var text = new StringBuilder(sql.Length + 16);
        var index = 0;
        var inString = false;
        foreach (var c in sql)
        {
            if (c == '\'') inString = !inString;
            if (c == '?' && !inString)
            {
                index++;
                text.Append("$p").Append(index);
                continue;
            }
            text.Append(c);
        }
        if (index != args.Length) throw new InvalidOperationException($"Expected {index} parameters but received {args.Length}.");
        command.CommandText = text.ToString();
        for (var i = 0; i < args.Length; i++)
        {
            command.Parameters.AddWithValue("$p" + (i + 1), args[i] switch
            {
                null => DBNull.Value,
                bool b => b ? 1L : 0L,
                int n => (long)n,
                var other => other,
            });
        }
        return command;
    }

    private static Row ReadRow(SqliteDataReader reader)
    {
        var values = new Dictionary<string, object?>(reader.FieldCount, StringComparer.Ordinal);
        for (var i = 0; i < reader.FieldCount; i++)
        {
            // Later columns with the same name win, as in node:sqlite (e.g. "requests.*, barangays.name AS barangay").
            values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
        }
        return new Row(values);
    }

    public void Dispose() => Connection.Dispose();
}
