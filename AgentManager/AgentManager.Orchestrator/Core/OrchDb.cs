using System.Text;
using Microsoft.Data.Sqlite;

namespace AgentManager.Orchestrator.Core;

/// <summary>
/// orch.db in autocommit mode (Python's isolation_level=None): statements outside Tx commit on their own,
/// Tx is BEGIN IMMEDIATE ... COMMIT, or ROLLBACK when the body throws. Not reentrant, like orch.py's Tx.
/// </summary>
public sealed class OrchDb : IDisposable
{
    private readonly SqliteConnection _connection;

    public OrchDb(string path)
    {
        _connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            DefaultTimeout = 20,
            Pooling = false,
        }.ToString());
        _connection.Open();
    }

    public void Dispose()
    {
        _connection.Dispose();
    }

    public int Execute(string sql, params object?[] args)
    {
        using var command = Prepare(sql, args);
        return command.ExecuteNonQuery();
    }

    public void ExecuteScript(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    public List<DbRow> Query(string sql, params object?[] args)
    {
        using var command = Prepare(sql, args);
        using var reader = command.ExecuteReader();
        var rows = new List<DbRow>();
        while (reader.Read())
        {
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                values[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            }
            rows.Add(new DbRow(values));
        }
        return rows;
    }

    public DbRow? QueryOne(string sql, params object?[] args)
    {
        var rows = Query(sql, args);
        return rows.Count > 0 ? rows[0] : null;
    }

    public T Tx<T>(Func<T> body)
    {
        Execute("BEGIN IMMEDIATE");
        T result;
        try
        {
            result = body();
        }
        catch
        {
            Execute("ROLLBACK");
            throw;
        }
        Execute("COMMIT");
        return result;
    }

    public void Tx(Action body)
    {
        Tx(() =>
        {
            body();
            return true;
        });
    }

    public string? MetaGet(string key, string? fallback = null)
    {
        var row = QueryOne("SELECT value FROM meta WHERE key=?", key);
        return row is null ? fallback : (string?)row["value"];
    }

    public void MetaSet(string key, string value)
    {
        Execute("INSERT INTO meta(key, value) VALUES(?, ?) ON CONFLICT(key) DO UPDATE SET value=excluded.value", key, value);
    }

    private SqliteCommand Prepare(string sql, object?[] args)
    {
        var command = _connection.CreateCommand();
        var text = new StringBuilder(sql.Length + 16);
        var index = 0;
        var quote = '\0';
        foreach (var c in sql)
        {
            if (quote != '\0')
            {
                text.Append(c);
                if (c == quote)
                {
                    quote = '\0';
                }
                continue;
            }
            if (c is '\'' or '"')
            {
                quote = c;
                text.Append(c);
                continue;
            }
            if (c == '?')
            {
                text.Append("@p").Append(index++);
                continue;
            }
            text.Append(c);
        }
        if (index != args.Length)
        {
            throw new ArgumentException("SQL has " + index + " parameters, " + args.Length + " given: " + sql);
        }
        command.CommandText = text.ToString();
        for (var i = 0; i < args.Length; i++)
        {
            command.Parameters.AddWithValue("@p" + i, Bindable(args[i]));
        }
        return command;
    }

    private static object Bindable(object? value)
    {
        return value switch
        {
            null => DBNull.Value,
            bool b => b ? 1L : 0L,
            int i => (long)i,
            _ => value,
        };
    }
}
