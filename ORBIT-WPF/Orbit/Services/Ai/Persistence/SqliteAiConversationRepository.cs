using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;
using Orbit.Core;

namespace Orbit.Services.Ai.Persistence;

/// <summary>
/// Production SQLite implementation of IAiConversationRepository.
/// Enforces WAL mode, single-writer asynchronous serialization, non-blocking concurrent reads,
/// crash recovery, secret redaction, and reversible legacy JSON migration.
/// </summary>
public sealed class SqliteAiConversationRepository : IAiConversationRepository
{
    private const string LogCategory = "SQLITE_AI_REPO";
    public const int CurrentSchemaVersion = 1;

    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly Channel<Func<SqliteConnection, Task>> _writeChannel;
    private readonly Task _writeLoopTask;
    private readonly CancellationTokenSource _loopCts = new();
    private readonly object _stateLock = new();

    private SqliteConnection? _writeConnection;
    private bool _isInitialized;
    private bool _isAvailable;
    private bool _isInMemoryFallback;
    private bool _disposed;

    public bool IsAvailable
    {
        get { lock (_stateLock) return _isAvailable; }
    }

    public bool IsInMemoryFallback
    {
        get { lock (_stateLock) return _isInMemoryFallback; }
    }

    public string DatabasePath => _dbPath;

    public SqliteAiConversationRepository(string? customDbPath = null)
    {
        if (!string.IsNullOrWhiteSpace(customDbPath))
        {
            _dbPath = customDbPath;
        }
        else
        {
            string orbitDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ORBIT");
            try
            {
                if (!Directory.Exists(orbitDir)) Directory.CreateDirectory(orbitDir);
            }
            catch { }
            _dbPath = Path.Combine(orbitDir, "orbit_chat.db");
        }

        if (_dbPath.Equals(":memory:", StringComparison.OrdinalIgnoreCase) ||
            _dbPath.StartsWith("Data Source=:memory:", StringComparison.OrdinalIgnoreCase))
        {
            _connectionString = "Data Source=:memory:;Mode=Memory;Cache=Shared;";
            _isInMemoryFallback = true;
        }
        else
        {
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = _dbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Shared
            };
            _connectionString = builder.ConnectionString;
        }

        // Bounded write queue for single-writer serialization
        _writeChannel = Channel.CreateBounded<Func<SqliteConnection, Task>>(new BoundedChannelOptions(2048)
        {
            SingleWriter = false,
            SingleReader = true,
            FullMode = BoundedChannelFullMode.Wait
        });

        _writeLoopTask = Task.Run(ProcessWriteQueueAsync);
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SqliteAiConversationRepository));
            if (_isInitialized) return;
        }

        try
        {
            // Open dedicated write connection
            _writeConnection = new SqliteConnection(_connectionString);
            await _writeConnection.OpenAsync(cancellationToken).ConfigureAwait(false);

            await ConfigureConnectionPragmasAsync(_writeConnection, cancellationToken).ConfigureAwait(false);

            // Schema version validation & creation
            int schemaVer = await GetSchemaVersionAsync(_writeConnection, cancellationToken).ConfigureAwait(false);
            if (schemaVer == 0)
            {
                await CreateSchemaAsync(_writeConnection, cancellationToken).ConfigureAwait(false);
                await SetSchemaVersionAsync(_writeConnection, CurrentSchemaVersion, cancellationToken).ConfigureAwait(false);
                OrbitLogger.Info(LogCategory, $"Initialized SQLite chat database schema v{CurrentSchemaVersion} at '{_dbPath}'");
            }
            else if (schemaVer > CurrentSchemaVersion)
            {
                OrbitLogger.Warn(LogCategory, $"Database schema version ({schemaVer}) is newer than application version ({CurrentSchemaVersion}).");
            }

            // Always run safe forward migrations for existing databases
            await EnsureSchemaMigrationsAsync(_writeConnection, cancellationToken).ConfigureAwait(false);

            lock (_stateLock)
            {
                _isInitialized = true;
                _isAvailable = true;
            }
        }
        catch (SqliteException ex) when (ex.SqliteErrorCode is 11 or 26 ||
                                         ex.Message.Contains("corrupt", StringComparison.OrdinalIgnoreCase) ||
                                         ex.Message.Contains("not a database", StringComparison.OrdinalIgnoreCase))
        {
            OrbitLogger.Error(LogCategory, $"SQLite database corruption detected at '{_dbPath}': {ex.Message}", ex);
            await HandleCorruptionRecoveryAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to initialize database at '{_dbPath}': {ex.Message}", ex);
            await FallbackToInMemoryAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task ConfigureConnectionPragmasAsync(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            PRAGMA foreign_keys = ON;
            PRAGMA busy_timeout = 5000;
        ";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);

        // WAL mode is only valid for file-backed databases
        if (!conn.DataSource.Equals(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            cmd.CommandText = @"
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
            ";
            await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<int> GetSchemaVersionAsync(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "PRAGMA user_version;";
        var result = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return result is long l ? (int)l : Convert.ToInt32(result);
    }

    private static async Task SetSchemaVersionAsync(SqliteConnection conn, int version, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA user_version = {version};";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task CreateSchemaAsync(SqliteConnection conn, CancellationToken ct)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            -- Conversations table
            CREATE TABLE IF NOT EXISTS conversations (
                id TEXT PRIMARY KEY NOT NULL,
                title TEXT NOT NULL,
                backend_id TEXT NOT NULL DEFAULT 'ollama-qwen',
                workspace_path TEXT,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                is_pinned INTEGER NOT NULL DEFAULT 0,
                is_archived INTEGER NOT NULL DEFAULT 0,
                is_deleted INTEGER NOT NULL DEFAULT 0,
                origin TEXT NOT NULL DEFAULT 'Desktop'
            );

            CREATE INDEX IF NOT EXISTS idx_conversations_active ON conversations(is_deleted, updated_at DESC);
            CREATE INDEX IF NOT EXISTS idx_conversations_workspace ON conversations(workspace_path);

            -- Messages table
            CREATE TABLE IF NOT EXISTS messages (
                id TEXT PRIMARY KEY NOT NULL,
                conversation_id TEXT NOT NULL,
                role TEXT NOT NULL CHECK(role IN ('user', 'assistant', 'system')),
                content TEXT NOT NULL,
                timestamp TEXT NOT NULL,
                generation_status TEXT NOT NULL DEFAULT 'completed' 
                    CHECK(generation_status IN ('completed', 'streaming', 'cancelled', 'interrupted', 'failed')),
                metadata_json TEXT,
                FOREIGN KEY(conversation_id) REFERENCES conversations(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_messages_lookup ON messages(conversation_id, timestamp ASC);
            CREATE INDEX IF NOT EXISTS idx_messages_status ON messages(generation_status);

            -- Tool activities table
            CREATE TABLE IF NOT EXISTS tool_activities (
                id TEXT PRIMARY KEY NOT NULL,
                message_id TEXT NOT NULL,
                tool_call_id TEXT NOT NULL,
                tool_name TEXT NOT NULL,
                description TEXT NOT NULL,
                status TEXT NOT NULL CHECK(status IN ('pending', 'running', 'completed', 'failed')),
                arguments_summary TEXT,
                result_summary TEXT,
                timestamp TEXT NOT NULL,
                FOREIGN KEY(message_id) REFERENCES messages(id) ON DELETE CASCADE
            );

            CREATE INDEX IF NOT EXISTS idx_tool_activities_message ON tool_activities(message_id);
            CREATE INDEX IF NOT EXISTS idx_tool_activities_tool_call ON tool_activities(tool_call_id);
        ";
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static async Task EnsureSchemaMigrationsAsync(SqliteConnection conn, CancellationToken ct)
    {
        try
        {
            using var alterCmd = conn.CreateCommand();
            alterCmd.CommandText = "ALTER TABLE conversations ADD COLUMN origin TEXT NOT NULL DEFAULT 'Desktop';";
            await alterCmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
        catch { /* Column already exists */ }
    }

    private async Task HandleCorruptionRecoveryAsync(CancellationToken ct)
    {
        try
        {
            if (_writeConnection != null)
            {
                try { _writeConnection.Dispose(); } catch { }
                _writeConnection = null;
                SqliteConnection.ClearAllPools();
            }

            if (File.Exists(_dbPath))
            {
                string corruptBackup = _dbPath + ".corrupt_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff");
                File.Move(_dbPath, corruptBackup);
                OrbitLogger.Warn(LogCategory, $"Corrupted database preserved at '{corruptBackup}'. Initializing fresh DB.");

                // Recreate clean database
                _writeConnection = new SqliteConnection(_connectionString);
                await _writeConnection.OpenAsync(ct).ConfigureAwait(false);
                await ConfigureConnectionPragmasAsync(_writeConnection, ct).ConfigureAwait(false);
                await CreateSchemaAsync(_writeConnection, ct).ConfigureAwait(false);
                await SetSchemaVersionAsync(_writeConnection, CurrentSchemaVersion, ct).ConfigureAwait(false);

                lock (_stateLock)
                {
                    _isInitialized = true;
                    _isAvailable = true;
                }
                return;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to preserve corrupted database: {ex.Message}", ex);
        }

        await FallbackToInMemoryAsync(ct).ConfigureAwait(false);
    }

    private async Task FallbackToInMemoryAsync(CancellationToken ct)
    {
        try
        {
            OrbitLogger.Warn(LogCategory, "Activating in-memory SQLite fallback mode. Data will NOT persist to disk.");
            _writeConnection = new SqliteConnection("Data Source=:memory:;Mode=Memory;Cache=Shared;");
            await _writeConnection.OpenAsync(ct).ConfigureAwait(false);
            await ConfigureConnectionPragmasAsync(_writeConnection, ct).ConfigureAwait(false);
            await CreateSchemaAsync(_writeConnection, ct).ConfigureAwait(false);
            await SetSchemaVersionAsync(_writeConnection, CurrentSchemaVersion, ct).ConfigureAwait(false);

            lock (_stateLock)
            {
                _isInitialized = true;
                _isAvailable = true;
                _isInMemoryFallback = true;
            }
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Critical error: Even in-memory SQLite fallback failed: {ex.Message}", ex);
            lock (_stateLock)
            {
                _isInitialized = true;
                _isAvailable = false;
            }
        }
    }

    #region Write Queue Processing & Retry

    private async Task ProcessWriteQueueAsync()
    {
        while (await _writeChannel.Reader.WaitToReadAsync().ConfigureAwait(false))
        {
            while (_writeChannel.Reader.TryRead(out var writeOp))
            {
                if (_writeConnection != null && _writeConnection.State == ConnectionState.Open)
                {
                    try
                    {
                        await writeOp(_writeConnection).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        OrbitLogger.Error(LogCategory, $"Write operation failed in serialized queue: {ex.Message}", ex);
                    }
                }
            }
        }
    }

    private Task EnqueueWriteAsync(Func<SqliteConnection, Task> operation, CancellationToken ct = default)
    {
        EnsureInitialized();
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        bool queued = _writeChannel.Writer.TryWrite(async conn =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                await ExecuteWithBusyRetryAsync(() => operation(conn), ct).ConfigureAwait(false);
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!queued)
        {
            tcs.TrySetException(new InvalidOperationException("SQLite write queue is closed or shutting down."));
        }

        return tcs.Task;
    }

    private Task<T> EnqueueWriteAsync<T>(Func<SqliteConnection, Task<T>> operation, CancellationToken ct = default)
    {
        EnsureInitialized();
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);

        bool queued = _writeChannel.Writer.TryWrite(async conn =>
        {
            if (ct.IsCancellationRequested)
            {
                tcs.TrySetCanceled(ct);
                return;
            }

            try
            {
                T result = await ExecuteWithBusyRetryAsync(() => operation(conn), ct).ConfigureAwait(false);
                tcs.TrySetResult(result);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });

        if (!queued)
        {
            tcs.TrySetException(new InvalidOperationException("SQLite write queue is closed or shutting down."));
        }

        return tcs.Task;
    }

    private static async Task ExecuteWithBusyRetryAsync(Func<Task> action, CancellationToken ct)
    {
        int retries = 0;
        int[] delays = [50, 150, 300];

        while (true)
        {
            try
            {
                await action().ConfigureAwait(false);
                return;
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode is 5 or 6) && retries < delays.Length)
            {
                retries++;
                OrbitLogger.Warn(LogCategory, $"SQLite busy/locked (attempt {retries}/{delays.Length}), retrying in {delays[retries - 1]}ms: {ex.Message}");
                await Task.Delay(delays[retries - 1], ct).ConfigureAwait(false);
            }
        }
    }

    private static async Task<T> ExecuteWithBusyRetryAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        int retries = 0;
        int[] delays = [50, 150, 300];

        while (true)
        {
            try
            {
                return await action().ConfigureAwait(false);
            }
            catch (SqliteException ex) when ((ex.SqliteErrorCode is 5 or 6) && retries < delays.Length)
            {
                retries++;
                OrbitLogger.Warn(LogCategory, $"SQLite busy/locked (attempt {retries}/{delays.Length}), retrying in {delays[retries - 1]}ms: {ex.Message}");
                await Task.Delay(delays[retries - 1], ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<SqliteConnection> CreateReadConnectionAsync(CancellationToken ct)
    {
        EnsureInitialized();
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(ct).ConfigureAwait(false);
        await ConfigureConnectionPragmasAsync(conn, ct).ConfigureAwait(false);
        return conn;
    }

    private void EnsureInitialized()
    {
        lock (_stateLock)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SqliteAiConversationRepository));
            if (!_isInitialized) throw new InvalidOperationException("Repository has not been initialized. Call InitializeAsync() first.");
        }
    }

    #endregion

    #region Conversation Operations

    public async Task<IReadOnlyList<AiConversationEntity>> GetActiveConversationsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        return await GetActiveConversationsAsync(origin: null, limit, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<AiConversationEntity>> GetActiveConversationsAsync(string? origin, int limit = 50, CancellationToken cancellationToken = default)
    {
        if (string.Equals(origin, "Desktop", StringComparison.OrdinalIgnoreCase))
        {
            return await GetDesktopConversationsAsync(limit, cancellationToken).ConfigureAwait(false);
        }
        if (string.Equals(origin, "Mobile", StringComparison.OrdinalIgnoreCase))
        {
            return await GetMobileConversationsAsync(limit, cancellationToken).ConfigureAwait(false);
        }

        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin
            FROM conversations
            WHERE is_deleted = 0
            ORDER BY is_pinned DESC, updated_at DESC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<AiConversationEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadConversationEntity(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<AiConversationEntity>> GetDesktopConversationsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin
            FROM conversations
            WHERE is_deleted = 0 AND (origin = 'Desktop' OR origin IS NULL OR origin = '')
            ORDER BY is_pinned DESC, updated_at DESC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<AiConversationEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadConversationEntity(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<AiConversationEntity>> GetMobileConversationsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin
            FROM conversations
            WHERE is_deleted = 0 AND origin = 'Mobile'
            ORDER BY is_pinned DESC, updated_at DESC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<AiConversationEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadConversationEntity(reader));
        }
        return list;
    }

    public async Task<IReadOnlyList<AiConversationEntity>> SearchConversationsAsync(string query, int limit = 50, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return await GetActiveConversationsAsync(limit, cancellationToken).ConfigureAwait(false);
        }

        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin
            FROM conversations
            WHERE is_deleted = 0 AND title LIKE @pattern ESCAPE '\'
            ORDER BY is_pinned DESC, updated_at DESC
            LIMIT @limit;
        ";
        string escaped = query.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
        cmd.Parameters.AddWithValue("@pattern", $"%{escaped}%");
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<AiConversationEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadConversationEntity(reader));
        }
        return list;
    }

    public async Task<AiConversationEntity?> GetConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin
            FROM conversations
            WHERE id = @id;
        ";
        cmd.Parameters.AddWithValue("@id", conversationId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            return ReadConversationEntity(reader);
        }
        return null;
    }

    public Task<AiConversationEntity> CreateConversationAsync(AiConversationEntity conversation, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT OR IGNORE INTO conversations (id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin)
                VALUES (@id, @title, @backendId, @workspacePath, @createdAt, @updatedAt, @isPinned, @isArchived, @isDeleted, @origin);
            ";
            cmd.Parameters.AddWithValue("@id", conversation.Id);
            cmd.Parameters.AddWithValue("@title", conversation.Title);
            cmd.Parameters.AddWithValue("@backendId", conversation.BackendId);
            cmd.Parameters.AddWithValue("@workspacePath", (object?)conversation.WorkspacePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@createdAt", conversation.CreatedAtUtc.ToString("o"));
            cmd.Parameters.AddWithValue("@updatedAt", conversation.UpdatedAtUtc.ToString("o"));
            cmd.Parameters.AddWithValue("@isPinned", conversation.IsPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("@isArchived", conversation.IsArchived ? 1 : 0);
            cmd.Parameters.AddWithValue("@isDeleted", conversation.IsDeleted ? 1 : 0);
            cmd.Parameters.AddWithValue("@origin", conversation.Origin ?? "Desktop");

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return conversation;
        }, cancellationToken);
    }

    public Task UpdateConversationTitleAsync(string conversationId, string title, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE conversations
                SET title = @title, updated_at = @updatedAt
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@title", title);
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task UpdateConversationBackendAsync(string conversationId, string backendId, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE conversations
                SET backend_id = @backendId, updated_at = @updatedAt
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@backendId", backendId);
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task UpdateConversationWorkspaceAsync(string conversationId, string? workspacePath, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE conversations
                SET workspace_path = @workspacePath, updated_at = @updatedAt
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@workspacePath", (object?)workspacePath ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task SoftDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE conversations
                SET is_deleted = 1, updated_at = @updatedAt
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task RestoreConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE conversations
                SET is_deleted = 0, updated_at = @updatedAt
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task SetConversationPinnedAsync(string conversationId, bool isPinned, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE conversations
                SET is_pinned = @isPinned, updated_at = @updatedAt
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@isPinned", isPinned ? 1 : 0);
            cmd.Parameters.AddWithValue("@updatedAt", DateTime.UtcNow.ToString("o"));
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public async Task<IReadOnlyList<AiConversationEntity>> GetDeletedConversationsAsync(int limit = 50, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted, origin
            FROM conversations
            WHERE is_deleted = 1
            ORDER BY updated_at DESC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<AiConversationEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadConversationEntity(reader));
        }
        return list;
    }

    public Task HardDeleteConversationAsync(string conversationId, CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "DELETE FROM conversations WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", conversationId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    private static AiConversationEntity ReadConversationEntity(SqliteDataReader reader)
    {
        return new AiConversationEntity(
            Id: reader.GetString(0),
            Title: reader.GetString(1),
            BackendId: reader.GetString(2),
            WorkspacePath: reader.IsDBNull(3) ? null : reader.GetString(3),
            CreatedAtUtc: DateTime.Parse(reader.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
            UpdatedAtUtc: DateTime.Parse(reader.GetString(5), null, System.Globalization.DateTimeStyles.RoundtripKind),
            IsPinned: reader.GetInt32(6) == 1,
            IsArchived: reader.GetInt32(7) == 1,
            IsDeleted: reader.GetInt32(8) == 1,
            Origin: reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetString(9) : "Desktop"
        );
    }

    #endregion

    #region Message Operations

    public async Task<IReadOnlyList<AiMessageEntity>> GetMessagesAsync(string conversationId, int limit = 200, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, conversation_id, role, content, timestamp, generation_status, metadata_json
            FROM messages
            WHERE conversation_id = @conversationId
            ORDER BY timestamp ASC
            LIMIT @limit;
        ";
        cmd.Parameters.AddWithValue("@conversationId", conversationId);
        cmd.Parameters.AddWithValue("@limit", limit);

        var list = new List<AiMessageEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(ReadMessageEntity(reader));
        }
        return list;
    }

    public Task<AiMessageEntity> AddMessageAsync(AiMessageEntity message, CancellationToken cancellationToken = default)
    {
        if (!AiGenerationStatus.IsValid(message.GenerationStatus))
        {
            throw new ArgumentException($"Invalid generation status: {message.GenerationStatus}");
        }

        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                INSERT INTO messages (id, conversation_id, role, content, timestamp, generation_status, metadata_json)
                SELECT @id, @conversationId, @role, @content, @timestamp, @status, @metadata
                WHERE EXISTS (SELECT 1 FROM conversations WHERE id = @conversationId AND is_deleted = 0);

                UPDATE conversations
                SET updated_at = @timestamp
                WHERE id = @conversationId AND is_deleted = 0;
            ";
            cmd.Parameters.AddWithValue("@id", message.Id);
            cmd.Parameters.AddWithValue("@conversationId", message.ConversationId);
            cmd.Parameters.AddWithValue("@role", message.Role);
            cmd.Parameters.AddWithValue("@content", message.Content);
            cmd.Parameters.AddWithValue("@timestamp", message.TimestampUtc.ToString("o"));
            cmd.Parameters.AddWithValue("@status", message.GenerationStatus);
            cmd.Parameters.AddWithValue("@metadata", (object?)RedactBestEffort(message.MetadataJson) ?? DBNull.Value);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return message;
        }, cancellationToken);
    }

    public Task UpdateMessageContentAndStatusAsync(string messageId, string content, string generationStatus, string? metadataJson = null, CancellationToken cancellationToken = default)
    {
        if (!AiGenerationStatus.IsValid(generationStatus))
        {
            throw new ArgumentException($"Invalid generation status: {generationStatus}");
        }

        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE messages
                SET content = @content,
                    generation_status = @status,
                    metadata_json = COALESCE(@metadata, metadata_json)
                WHERE id = @id;

                UPDATE conversations
                SET updated_at = @now
                WHERE id = (SELECT conversation_id FROM messages WHERE id = @id);
            ";
            cmd.Parameters.AddWithValue("@content", content);
            cmd.Parameters.AddWithValue("@status", generationStatus);
            cmd.Parameters.AddWithValue("@metadata", (object?)RedactBestEffort(metadataJson) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@id", messageId);
            cmd.Parameters.AddWithValue("@now", DateTime.UtcNow.ToString("o"));

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    public Task<int> RecoverInterruptedMessagesAsync(CancellationToken cancellationToken = default)
    {
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE messages
                SET generation_status = 'interrupted'
                WHERE generation_status = 'streaming';
            ";
            int count = await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            if (count > 0)
            {
                OrbitLogger.Warn(LogCategory, $"Recovered {count} interrupted message(s) left in streaming state.");
            }
            return count;
        }, cancellationToken);
    }

    private static AiMessageEntity ReadMessageEntity(SqliteDataReader reader)
    {
        return new AiMessageEntity(
            Id: reader.GetString(0),
            ConversationId: reader.GetString(1),
            Role: reader.GetString(2),
            Content: reader.GetString(3),
            TimestampUtc: DateTime.Parse(reader.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind),
            GenerationStatus: reader.GetString(5),
            MetadataJson: reader.IsDBNull(6) ? null : reader.GetString(6)
        );
    }

    #endregion

    #region Tool Activity Operations

    public async Task<IReadOnlyList<AiToolActivityEntity>> GetToolActivitiesAsync(string messageId, CancellationToken cancellationToken = default)
    {
        await using var conn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
            SELECT id, message_id, tool_call_id, tool_name, description, status, arguments_summary, result_summary, timestamp
            FROM tool_activities
            WHERE message_id = @messageId
            ORDER BY timestamp ASC;
        ";
        cmd.Parameters.AddWithValue("@messageId", messageId);

        var list = new List<AiToolActivityEntity>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            list.Add(new AiToolActivityEntity(
                Id: reader.GetString(0),
                MessageId: reader.GetString(1),
                ToolCallId: reader.GetString(2),
                ToolName: reader.GetString(3),
                Description: reader.GetString(4),
                Status: reader.GetString(5),
                ArgumentsSummary: reader.IsDBNull(6) ? null : reader.GetString(6),
                ResultSummary: reader.IsDBNull(7) ? null : reader.GetString(7),
                TimestampUtc: DateTime.Parse(reader.GetString(8), null, System.Globalization.DateTimeStyles.RoundtripKind)
            ));
        }
        return list;
    }

    public static string NormalizeToolActivityStatus(string? rawStatus)
    {
        if (string.IsNullOrWhiteSpace(rawStatus)) return "running";

        return rawStatus.Trim().ToLowerInvariant() switch
        {
            "pending" => "pending",
            "running" or "in_progress" or "started" or "executing" => "running",
            "completed" or "done" or "success" or "succeeded" => "completed",
            "failed" or "error" or "cancelled" or "canceled" => "failed",
            _ => "running"
        };
    }

    public Task AddToolActivityAsync(AiToolActivityEntity toolActivity, CancellationToken cancellationToken = default)
    {
        string normalizedStatus = NormalizeToolActivityStatus(toolActivity.Status);
        return EnqueueWriteAsync(async conn =>
        {
            await using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = "SELECT id, status FROM tool_activities WHERE message_id = @messageId AND tool_call_id = @toolCallId LIMIT 1;";
            checkCmd.Parameters.AddWithValue("@messageId", toolActivity.MessageId);
            checkCmd.Parameters.AddWithValue("@toolCallId", toolActivity.ToolCallId);

            string? existingId = null;
            string? existingStatus = null;
            await using (var reader = await checkCmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
            {
                if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    existingId = reader.GetString(0);
                    existingStatus = reader.GetString(1);
                }
            }

            var terminalStatuses = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "completed", "failed" };
            string resolvedStatus = normalizedStatus;
            if (!string.IsNullOrEmpty(existingStatus) && terminalStatuses.Contains(existingStatus) && !terminalStatuses.Contains(normalizedStatus))
            {
                resolvedStatus = existingStatus;
            }

            if (existingId != null)
            {
                await using var updateCmd = conn.CreateCommand();
                updateCmd.CommandText = @"
                    UPDATE tool_activities SET
                        tool_name = CASE WHEN @toolName != 'Tool' AND @toolName != '' THEN @toolName ELSE tool_name END,
                        description = @description,
                        status = @status,
                        arguments_summary = COALESCE(@args, arguments_summary),
                        result_summary = COALESCE(@result, result_summary),
                        timestamp = @timestamp
                    WHERE id = @id;
                ";
                updateCmd.Parameters.AddWithValue("@id", existingId);
                updateCmd.Parameters.AddWithValue("@toolName", toolActivity.ToolName);
                updateCmd.Parameters.AddWithValue("@description", toolActivity.Description);
                updateCmd.Parameters.AddWithValue("@status", resolvedStatus);
                updateCmd.Parameters.AddWithValue("@args", (object?)TruncateAndRedact(toolActivity.ArgumentsSummary, 1024) ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("@result", (object?)TruncateAndRedact(toolActivity.ResultSummary, 4096) ?? DBNull.Value);
                updateCmd.Parameters.AddWithValue("@timestamp", toolActivity.TimestampUtc.ToString("o"));
                await updateCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await using var insertCmd = conn.CreateCommand();
                insertCmd.CommandText = @"
                    INSERT INTO tool_activities (id, message_id, tool_call_id, tool_name, description, status, arguments_summary, result_summary, timestamp)
                    SELECT @id, @messageId, @toolCallId, @toolName, @description, @status, @args, @result, @timestamp
                    WHERE EXISTS (
                        SELECT 1 FROM messages m
                        JOIN conversations c ON m.conversation_id = c.id
                        WHERE m.id = @messageId AND c.is_deleted = 0
                    );
                ";
                insertCmd.Parameters.AddWithValue("@id", toolActivity.Id);
                insertCmd.Parameters.AddWithValue("@messageId", toolActivity.MessageId);
                insertCmd.Parameters.AddWithValue("@toolCallId", toolActivity.ToolCallId);
                insertCmd.Parameters.AddWithValue("@toolName", toolActivity.ToolName);
                insertCmd.Parameters.AddWithValue("@description", toolActivity.Description);
                insertCmd.Parameters.AddWithValue("@status", resolvedStatus);
                insertCmd.Parameters.AddWithValue("@args", (object?)TruncateAndRedact(toolActivity.ArgumentsSummary, 1024) ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("@result", (object?)TruncateAndRedact(toolActivity.ResultSummary, 4096) ?? DBNull.Value);
                insertCmd.Parameters.AddWithValue("@timestamp", toolActivity.TimestampUtc.ToString("o"));

                await insertCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            }
        }, cancellationToken);
    }

    public Task UpdateToolActivityStatusAsync(string toolActivityId, string status, string? argumentsSummary = null, string? resultSummary = null, CancellationToken cancellationToken = default)
    {
        string normalizedStatus = NormalizeToolActivityStatus(status);
        return EnqueueWriteAsync(async conn =>
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
                UPDATE tool_activities
                SET status = @status,
                    arguments_summary = COALESCE(@args, arguments_summary),
                    result_summary = COALESCE(@result, result_summary)
                WHERE id = @id;
            ";
            cmd.Parameters.AddWithValue("@status", normalizedStatus);
            cmd.Parameters.AddWithValue("@args", (object?)TruncateAndRedact(argumentsSummary, 1024) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@result", (object?)TruncateAndRedact(resultSummary, 4096) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@id", toolActivityId);

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }, cancellationToken);
    }

    #endregion

    #region Legacy JSON Migration (Fail-Safe & Reversible)

    public async Task<bool> MigrateLegacyJsonAsync(string jsonFilePath, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();

        if (string.IsNullOrWhiteSpace(jsonFilePath) || !File.Exists(jsonFilePath))
        {
            return false;
        }

        OrbitLogger.Info(LogCategory, $"Beginning legacy migration from '{jsonFilePath}'...");

        // Step 1: Read and parse JSON
        string jsonContent;
        try
        {
            jsonContent = await File.ReadAllTextAsync(jsonFilePath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Failed to read legacy JSON file '{jsonFilePath}': {ex.Message}");
            return false;
        }

        if (string.IsNullOrWhiteSpace(jsonContent))
        {
            OrbitLogger.Warn(LogCategory, "Legacy JSON file is empty. Skipping migration.");
            return false;
        }

        // Step 2: Validate all records
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(jsonContent);
        }
        catch (Exception ex)
        {
            OrbitLogger.Error(LogCategory, $"Legacy JSON parsing failed: {ex.Message}");
            return false;
        }

        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                OrbitLogger.Error(LogCategory, "Legacy JSON root is not an array. Aborting migration.");
                return false;
            }

            var expectedSessions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            foreach (var elem in doc.RootElement.EnumerateArray())
            {
                if (!elem.TryGetProperty("Id", out var idProp) || string.IsNullOrWhiteSpace(idProp.GetString()))
                {
                    OrbitLogger.Error(LogCategory, "Invalid conversation element: missing or empty 'Id'. Aborting migration.");
                    return false;
                }
                string convId = idProp.GetString()!;
                int msgCount = 0;

                if (elem.TryGetProperty("Messages", out var msgsProp) && msgsProp.ValueKind == JsonValueKind.Array)
                {
                    msgCount = msgsProp.GetArrayLength();
                }

                // Handle any duplicate IDs in legacy JSON by keeping the larger message count
                if (expectedSessions.TryGetValue(convId, out int existingCount))
                {
                    expectedSessions[convId] = Math.Max(existingCount, msgCount);
                }
                else
                {
                    expectedSessions[convId] = msgCount;
                }
            }

            if (expectedSessions.Count == 0)
            {
                OrbitLogger.Info(LogCategory, "Legacy JSON contains 0 conversations.");
                return true;
            }

            // Step 3 & 4: Import inside an atomic transaction
            int importedConversations = 0;
            int importedMessages = 0;

            bool transactionCommitted = await EnqueueWriteAsync(async conn =>
            {
                await using var transaction = (SqliteTransaction)await conn.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    foreach (var elem in doc.RootElement.EnumerateArray())
                    {
                        string convId = elem.GetProperty("Id").GetString()!;
                        string title = elem.TryGetProperty("Title", out var t) ? t.GetString() ?? "Imported Chat" : "Imported Chat";
                        string backendId = elem.TryGetProperty("BackendId", out var b) ? b.GetString() ?? "ollama-qwen" : "ollama-qwen";
                        DateTime createdAt = elem.TryGetProperty("CreatedAt", out var c) && c.TryGetDateTime(out var dtC) ? dtC.ToUniversalTime() : DateTime.UtcNow;
                        DateTime updatedAt = elem.TryGetProperty("LastUpdatedAt", out var u) && u.TryGetDateTime(out var dtU) ? dtU.ToUniversalTime() : createdAt;

                        // Check if conversation already exists (idempotency check)
                        bool convExists;
                        await using (var checkCmd = conn.CreateCommand())
                        {
                            checkCmd.Transaction = transaction;
                            checkCmd.CommandText = "SELECT COUNT(*) FROM conversations WHERE id = @id;";
                            checkCmd.Parameters.AddWithValue("@id", convId);
                            long exists = (long)(await checkCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                            convExists = exists > 0;
                        }

                        if (!convExists)
                        {
                            // Insert conversation
                            await using var insertConvCmd = conn.CreateCommand();
                            insertConvCmd.Transaction = transaction;
                            insertConvCmd.CommandText = @"
                                INSERT INTO conversations (id, title, backend_id, workspace_path, created_at, updated_at, is_pinned, is_archived, is_deleted)
                                VALUES (@id, @title, @backendId, NULL, @createdAt, @updatedAt, 0, 0, 0);
                            ";
                            insertConvCmd.Parameters.AddWithValue("@id", convId);
                            insertConvCmd.Parameters.AddWithValue("@title", title);
                            insertConvCmd.Parameters.AddWithValue("@backendId", backendId);
                            insertConvCmd.Parameters.AddWithValue("@createdAt", createdAt.ToString("o"));
                            insertConvCmd.Parameters.AddWithValue("@updatedAt", updatedAt.ToString("o"));
                            await insertConvCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                            importedConversations++;
                        }

                        // Insert messages if not already present
                        if (elem.TryGetProperty("Messages", out var msgs) && msgs.ValueKind == JsonValueKind.Array)
                        {
                            // Check existing message count for this conversation
                            long existingMsgCount = 0;
                            await using (var countMsgCmd = conn.CreateCommand())
                            {
                                countMsgCmd.Transaction = transaction;
                                countMsgCmd.CommandText = "SELECT COUNT(*) FROM messages WHERE conversation_id = @convId;";
                                countMsgCmd.Parameters.AddWithValue("@convId", convId);
                                existingMsgCount = (long)(await countMsgCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                            }

                            // If messages are already present in DB for this conversation, preserve them and skip insertion
                            if (existingMsgCount < msgs.GetArrayLength())
                            {
                                foreach (var m in msgs.EnumerateArray())
                                {
                                    bool isUser = m.TryGetProperty("IsUser", out var iu) && iu.GetBoolean();
                                    string content = m.TryGetProperty("Content", out var ctProp) ? ctProp.GetString() ?? string.Empty : string.Empty;
                                    DateTime msgTime = m.TryGetProperty("Timestamp", out var ts) && ts.TryGetDateTime(out var dtM) ? dtM.ToUniversalTime() : createdAt;
                                    string msgId = Guid.NewGuid().ToString("N");

                                    await using var insertMsgCmd = conn.CreateCommand();
                                    insertMsgCmd.Transaction = transaction;
                                    insertMsgCmd.CommandText = @"
                                        INSERT INTO messages (id, conversation_id, role, content, timestamp, generation_status, metadata_json)
                                        VALUES (@id, @convId, @role, @content, @timestamp, 'completed', NULL);
                                    ";
                                    insertMsgCmd.Parameters.AddWithValue("@id", msgId);
                                    insertMsgCmd.Parameters.AddWithValue("@convId", convId);
                                    insertMsgCmd.Parameters.AddWithValue("@role", isUser ? "user" : "assistant");
                                    insertMsgCmd.Parameters.AddWithValue("@content", content);
                                    insertMsgCmd.Parameters.AddWithValue("@timestamp", msgTime.ToString("o"));
                                    await insertMsgCmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                                    importedMessages++;
                                }
                            }
                        }
                    }

                    // Step 5: Strengthened Verification - verify EVERY expected conversation ID and message count
                    foreach (var kvp in expectedSessions)
                    {
                        string expectedId = kvp.Key;
                        int expectedMsgCount = kvp.Value;

                        await using var verifyConvCmd = conn.CreateCommand();
                        verifyConvCmd.Transaction = transaction;
                        verifyConvCmd.CommandText = "SELECT COUNT(*) FROM conversations WHERE id = @id;";
                        verifyConvCmd.Parameters.AddWithValue("@id", expectedId);
                        long cCount = (long)(await verifyConvCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                        if (cCount != 1)
                        {
                            throw new InvalidOperationException($"Verification failed: expected conversation '{expectedId}' missing in DB.");
                        }

                        await using var verifyMsgCmd = conn.CreateCommand();
                        verifyMsgCmd.Transaction = transaction;
                        verifyMsgCmd.CommandText = "SELECT COUNT(*) FROM messages WHERE conversation_id = @id;";
                        verifyMsgCmd.Parameters.AddWithValue("@id", expectedId);
                        long mCount = (long)(await verifyMsgCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                        if (mCount < expectedMsgCount)
                        {
                            throw new InvalidOperationException($"Verification failed: conversation '{expectedId}' has {mCount} messages, expected at least {expectedMsgCount}.");
                        }
                    }

                    // Step 6: Commit
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex)
                {
                    OrbitLogger.Error(LogCategory, $"Rolling back migration due to error: {ex.Message}", ex);
                    await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
                    return false;
                }
            }, cancellationToken).ConfigureAwait(false);

            if (!transactionCommitted)
            {
                OrbitLogger.Error(LogCategory, "Migration transaction was rolled back. Preserving original JSON.");
                return false;
            }

            // Step 7 & 8: Verify database by test-querying back every expected conversation ID via read connection
            try
            {
                await using var readConn = await CreateReadConnectionAsync(cancellationToken).ConfigureAwait(false);
                foreach (var kvp in expectedSessions)
                {
                    string expectedId = kvp.Key;
                    int expectedMsgCount = kvp.Value;

                    await using var testConvCmd = readConn.CreateCommand();
                    testConvCmd.CommandText = "SELECT COUNT(*) FROM conversations WHERE id = @id;";
                    testConvCmd.Parameters.AddWithValue("@id", expectedId);
                    long cCount = (long)(await testConvCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                    if (cCount != 1)
                    {
                        OrbitLogger.Error(LogCategory, $"Database reopen verification failed: conversation '{expectedId}' not found.");
                        return false;
                    }

                    await using var testMsgCmd = readConn.CreateCommand();
                    testMsgCmd.CommandText = "SELECT COUNT(*) FROM messages WHERE conversation_id = @id;";
                    testMsgCmd.Parameters.AddWithValue("@id", expectedId);
                    long mCount = (long)(await testMsgCmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) ?? 0L);
                    if (mCount < expectedMsgCount)
                    {
                        OrbitLogger.Error(LogCategory, $"Database reopen verification failed: conversation '{expectedId}' message count ({mCount}) < expected ({expectedMsgCount}).");
                        return false;
                    }
                }
            }
            catch (Exception ex)
            {
                OrbitLogger.Error(LogCategory, $"Database reopen verification threw exception: {ex.Message}. Preserving original JSON.");
                return false;
            }

            // Step 9: Rename original JSON to ai_chat_sessions.json.bak
            try
            {
                string backupPath = jsonFilePath + ".bak";
                if (File.Exists(backupPath))
                {
                    File.Delete(backupPath);
                }
                File.Move(jsonFilePath, backupPath);
                OrbitLogger.Info(LogCategory, $"Migration succeeded ({importedConversations} conversations, {importedMessages} messages). Renamed original to '{backupPath}'.");
                return true;
            }
            catch (Exception ex)
            {
                OrbitLogger.Warn(LogCategory, $"Data imported successfully, but renaming JSON file failed: {ex.Message}. Migration remains valid.");
                return true;
            }
        }
    }

    #endregion

    #region Redaction & Truncation (Best-Effort)

    private static string? TruncateAndRedact(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string redacted = RedactBestEffort(text);
        if (redacted.Length > maxChars)
        {
            return redacted.Substring(0, maxChars) + $"\n... [truncated {redacted.Length - maxChars} characters]";
        }
        return redacted;
    }

    private static string RedactBestEffort(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        // Best-effort redaction for common secret patterns:
        // 1. Bearer tokens
        text = Regex.Replace(text, @"Bearer\s+[A-Za-z0-9\-\._~+/]+=*", "Bearer [REDACTED]", RegexOptions.IgnoreCase);
        // 2. Common API keys (sk-..., key-..., token-...)
        text = Regex.Replace(text, @"\b(?:sk|key|token|auth)-[A-Za-z0-9_\-]{16,}\b", "[REDACTED_API_KEY]", RegexOptions.IgnoreCase);
        // 3. Password fields
        text = Regex.Replace(text, @"(?i)(password|secret|pwd)\s*[:=]\s*[""']?[^""'\s&]+[""']?", "$1=[REDACTED]");

        return text;
    }

    #endregion

    #region Disposal & Checkpoint

    public async ValueTask DisposeAsync()
    {
        lock (_stateLock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        // Close write queue writer so background task drains remaining work
        _writeChannel.Writer.TryComplete();
        try
        {
            await _writeLoopTask.ConfigureAwait(false);
        }
        catch { }

        _loopCts.Cancel();
        _loopCts.Dispose();

        if (_writeConnection != null)
        {
            try
            {
                if (_writeConnection.State == ConnectionState.Open && !_isInMemoryFallback)
                {
                    // Clean WAL checkpoint on close
                    using var cmd = _writeConnection.CreateCommand();
                    cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                    cmd.ExecuteNonQuery();
                }
                _writeConnection.Dispose();
            }
            catch { }
            _writeConnection = null;
        }
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    #endregion
}
