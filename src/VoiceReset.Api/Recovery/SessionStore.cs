using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace VoiceReset.Api.Recovery;

public sealed class StoreOptions
{
    public const string Section = "Store";

    /// <summary>SQLite file holding recovery sessions and the processed-event list.</summary>
    public string Path { get; set; } = "data/voicereset.db";
}

public sealed class SessionConflictException(string sessionId)
    : Exception($"Session {sessionId} was changed by another writer.");

public interface ISessionStore
{
    /// <summary>Returns the session for a call, creating it once. A duplicate incoming-call event gets the existing one.</summary>
    Task<RecoverySession> GetOrCreateForCallAsync(string callKey, Func<RecoverySession> factory, CancellationToken ct);

    Task<RecoverySession?> GetAsync(string sessionId, CancellationToken ct);

    /// <summary>Writes the session if nobody else has since it was read; otherwise throws <see cref="SessionConflictException"/>.</summary>
    Task SaveAsync(RecoverySession session, CancellationToken ct);

    /// <summary>Sessions that are not finished, or finished without their ticket recorded.</summary>
    Task<IReadOnlyList<RecoverySession>> ListOpenAsync(CancellationToken ct);

    /// <summary>True the first time an event id is seen, false for every redelivery.</summary>
    Task<bool> TryMarkEventProcessedAsync(string eventId, CancellationToken ct);

    /// <summary>Records that this session's challenge is now the newest one for the identifier.</summary>
    Task ClaimChallengeAsync(string accountIdentifier, string sessionId, int ordinal, CancellationToken ct);

    /// <summary>True while no later challenge, from any session, has been claimed for the identifier.</summary>
    Task<bool> HoldsChallengeAsync(string accountIdentifier, string sessionId, int ordinal, CancellationToken ct);
}

/// <summary>
/// Durable store on one SQLite file. It survives a process restart, which is what the
/// reconciler relies on. It is a single-node store: several instances need a shared database,
/// and the version check in <see cref="SaveAsync"/> is the contract such a store must keep.
/// </summary>
public sealed class SqliteSessionStore : ISessionStore
{
    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _connectionString;

    public SqliteSessionStore(IOptions<StoreOptions> options)
    {
        var path = System.IO.Path.GetFullPath(options.Value.Path);
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
        _connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

        using var connection = Open();
        Execute(connection, "PRAGMA journal_mode=WAL;");
        Execute(connection, """
            CREATE TABLE IF NOT EXISTS sessions (
                id         TEXT PRIMARY KEY,
                call_key   TEXT NOT NULL UNIQUE,
                json       TEXT NOT NULL,
                is_open    INTEGER NOT NULL,
                version    INTEGER NOT NULL
            );
            CREATE INDEX IF NOT EXISTS ix_sessions_open ON sessions (is_open);
            CREATE TABLE IF NOT EXISTS processed_events (
                id      TEXT PRIMARY KEY,
                seen_at TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS challenges (
                account    TEXT PRIMARY KEY,
                session_id TEXT NOT NULL,
                ordinal    INTEGER NOT NULL
            );
            """);
    }

    public Task<RecoverySession> GetOrCreateForCallAsync(string callKey, Func<RecoverySession> factory, CancellationToken ct)
    {
        using var connection = Open();
        var candidate = factory();
        using (var insert = connection.CreateCommand())
        {
            insert.CommandText = "INSERT OR IGNORE INTO sessions (id, call_key, json, is_open, version) VALUES ($id, $key, $json, $open, 1);";
            insert.Parameters.AddWithValue("$id", candidate.Id);
            insert.Parameters.AddWithValue("$key", callKey);
            insert.Parameters.AddWithValue("$json", JsonSerializer.Serialize(candidate, Json));
            insert.Parameters.AddWithValue("$open", candidate.IsOpen ? 1 : 0);
            insert.ExecuteNonQuery();
        }

        using var select = connection.CreateCommand();
        select.CommandText = "SELECT json, version FROM sessions WHERE call_key = $key;";
        select.Parameters.AddWithValue("$key", callKey);
        using var reader = select.ExecuteReader();
        reader.Read();
        return Task.FromResult(Materialize(reader) ?? throw new InvalidOperationException("The session row for this call cannot be read."));
    }

    public Task<RecoverySession?> GetAsync(string sessionId, CancellationToken ct)
    {
        using var connection = Open();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT json, version FROM sessions WHERE id = $id;";
        select.Parameters.AddWithValue("$id", sessionId);
        using var reader = select.ExecuteReader();
        return Task.FromResult(reader.Read() ? Materialize(reader) : null);
    }

    public Task SaveAsync(RecoverySession session, CancellationToken ct)
    {
        using var connection = Open();
        using var update = connection.CreateCommand();
        update.CommandText = """
            UPDATE sessions SET json = $json, is_open = $open, version = version + 1
            WHERE id = $id AND version = $version;
            """;
        update.Parameters.AddWithValue("$json", JsonSerializer.Serialize(session, Json));
        update.Parameters.AddWithValue("$open", session.IsOpen ? 1 : 0);
        update.Parameters.AddWithValue("$id", session.Id);
        update.Parameters.AddWithValue("$version", session.Version);
        if (update.ExecuteNonQuery() != 1)
        {
            throw new SessionConflictException(session.Id);
        }

        session.Version++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<RecoverySession>> ListOpenAsync(CancellationToken ct)
    {
        using var connection = Open();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT json, version FROM sessions WHERE is_open = 1;";
        using var reader = select.ExecuteReader();
        var sessions = new List<RecoverySession>();
        while (reader.Read())
        {
            if (Materialize(reader) is { } session)
            {
                sessions.Add(session);
            }
        }

        return Task.FromResult<IReadOnlyList<RecoverySession>>(sessions);
    }

    public Task<bool> TryMarkEventProcessedAsync(string eventId, CancellationToken ct)
    {
        using var connection = Open();
        using var insert = connection.CreateCommand();
        insert.CommandText = "INSERT OR IGNORE INTO processed_events (id, seen_at) VALUES ($id, $at);";
        insert.Parameters.AddWithValue("$id", eventId);
        insert.Parameters.AddWithValue("$at", DateTimeOffset.UtcNow.ToString("O"));
        return Task.FromResult(insert.ExecuteNonQuery() == 1);
    }

    public Task ClaimChallengeAsync(string accountIdentifier, string sessionId, int ordinal, CancellationToken ct)
    {
        using var connection = Open();
        using var upsert = connection.CreateCommand();
        upsert.CommandText = """
            INSERT INTO challenges (account, session_id, ordinal) VALUES ($account, $session, $ordinal)
            ON CONFLICT (account) DO UPDATE SET session_id = excluded.session_id, ordinal = excluded.ordinal;
            """;
        upsert.Parameters.AddWithValue("$account", accountIdentifier);
        upsert.Parameters.AddWithValue("$session", sessionId);
        upsert.Parameters.AddWithValue("$ordinal", ordinal);
        upsert.ExecuteNonQuery();
        return Task.CompletedTask;
    }

    public Task<bool> HoldsChallengeAsync(string accountIdentifier, string sessionId, int ordinal, CancellationToken ct)
    {
        using var connection = Open();
        using var select = connection.CreateCommand();
        select.CommandText = "SELECT 1 FROM challenges WHERE account = $account AND session_id = $session AND ordinal = $ordinal;";
        select.Parameters.AddWithValue("$account", accountIdentifier);
        select.Parameters.AddWithValue("$session", sessionId);
        select.Parameters.AddWithValue("$ordinal", ordinal);
        return Task.FromResult(select.ExecuteScalar() is not null);
    }

    private SqliteConnection Open()
    {
        var connection = new SqliteConnection(_connectionString);
        connection.Open();
        Execute(connection, "PRAGMA busy_timeout=5000;");
        return connection;
    }

    private static void Execute(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    /// <summary>Null for a row that cannot be read: one damaged row must not stop the others being served.</summary>
    private static RecoverySession? Materialize(SqliteDataReader reader)
    {
        RecoverySession? session;
        try
        {
            session = JsonSerializer.Deserialize<RecoverySession>(reader.GetString(0), Json);
        }
        catch (JsonException)
        {
            return null;
        }

        if (session is null || string.IsNullOrEmpty(session.Id))
        {
            return null;
        }

        session.Version = reader.GetInt64(1);
        return session;
    }
}
