using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using Dapper;
using Kite.Platform;
using Npgsql;

namespace Kite.Persistence;

/// <summary>Who is acting, for provenance, audit and outbox columns.</summary>
public sealed record ActorContext(Guid? UserId, Guid? BranchId, Guid? TerminalId, string? Ip)
{
    public static readonly ActorContext System = new(null, null, null, null);
}

/// <summary>Identity of this server installation (core.server where is_self).</summary>
public sealed class ServerContext
{
    public Guid? ServerId { get; private set; }
    public Guid? BusinessId { get; private set; }
    public Guid? BranchId { get; private set; }
    public string Role { get; private set; } = "combined";
    /// <summary>The Machine ID Nextdab knows this installation by (blueprint 24.5).</summary>
    public string? InstallationId { get; private set; }
    public bool IsConfigured => ServerId is not null && BusinessId is not null;
    /// <summary>Main or combined: holds the business CA, talks to Nextdab, receives branch heartbeats.</summary>
    public bool IsHeadOffice => Role is "combined" or "main";

    /// <summary>KITE was moved to another PC by restoring a backup there: this PC stops (0.13.1).</summary>
    public DateTimeOffset? RetiredAt { get; private set; }
    /// <summary>"nextdab" (a head office or single shop) or "head_office" (a branch server).</summary>
    public string? RetiredReason { get; private set; }
    public bool IsRetired => RetiredAt is not null;
    /// <summary>A backup is being restored on this PC: background work waits.</summary>
    public bool Restoring { get; set; }
    /// <summary>A branch server restored from a backup that has not reached head office yet (new certificate, its own events back).</summary>
    public bool MoveUnfinished { get; private set; }
    /// <summary>Set up, not being restored and not moved away: background work runs.</summary>
    public bool IsWorking => IsConfigured && !IsRetired && !Restoring;

    public void Set(Guid serverId, Guid businessId, Guid? branchId, string role, string? installationId = null)
    {
        ServerId = serverId; BusinessId = businessId; BranchId = branchId; Role = role; InstallationId = installationId;
    }

    /// <summary>Used if a setup transaction fails after Set was called.</summary>
    public void Reset()
    {
        ServerId = null; BusinessId = null; BranchId = null; Role = "combined"; InstallationId = null;
        RetiredAt = null; RetiredReason = null; MoveUnfinished = false;
    }

    public void MarkRetired(DateTimeOffset at, string reason) { RetiredAt = at; RetiredReason = reason; }
    public void MarkMoveUnfinished(bool unfinished) => MoveUnfinished = unfinished;

    public async Task LoadAsync(NpgsqlDataSource dataSource, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        var row = await conn.QuerySingleOrDefaultAsync<(Guid Id, Guid? BusinessId, Guid? BranchId, string Role, string? InstallationId)>(
            new CommandDefinition("SELECT id, business_id, branch_id, role, installation_id FROM core.server WHERE is_self", cancellationToken: ct));
        if (row.Id == Guid.Empty || row.BusinessId is null) { Reset(); return; }
        Set(row.Id, row.BusinessId.Value, row.BranchId, row.Role, row.InstallationId);
        RetiredAt = null; RetiredReason = null; MoveUnfinished = false;
        try
        {
            var move = await conn.QuerySingleOrDefaultAsync<(DateTime? RetiredAt, string? RetiredReason, bool RekeyPending)>(new CommandDefinition(
                "SELECT retired_at, retired_reason, rekey_pending FROM ops.relocation WHERE server_id = @id", new { id = row.Id }, cancellationToken: ct));
            if (move.RetiredAt is { } at) { RetiredAt = new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)); RetiredReason = move.RetiredReason; }
            MoveUnfinished = move.RekeyPending && RetiredAt is null;
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.UndefinedTable) { /* a database from before 0.13.1, not migrated yet */ }
    }
}

/// <summary>
/// Unit of work over one PostgreSQL transaction. Applies the caller's branch scope to the
/// database (row-level security) and offers audit and outbox writes inside the same
/// transaction, so a business change, its audit row and its sync event commit together.
/// </summary>
public sealed class KiteDb(NpgsqlDataSource dataSource, ServerContext server, IIdGenerator ids, IClock clock)
{
    public NpgsqlDataSource DataSource => dataSource;

    public async Task<T> InTransactionAsync<T>(AccessScope scope, ActorContext actor, Func<DbTx, Task<T>> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        await ApplyScope(conn, tx, scope, actor, ct);
        var t = new DbTx(conn, tx, actor, server, ids, clock, ct);
        var result = await work(t);
        // The audit log and the outbox each take one server-wide lock (their chains are in order). Written last, just before
        // the commit, those locks are always the last a transaction takes, so no transaction holding them waits for anything
        // else and they can never be part of a deadlock (ADR 61).
        await t.FlushAsync();
        await tx.CommitAsync(ct);
        return result;
    }

    public Task InTransactionAsync(AccessScope scope, ActorContext actor, Func<DbTx, Task> work, CancellationToken ct = default) =>
        InTransactionAsync<bool>(scope, actor, async t => { await work(t); return true; }, ct);

    /// <summary>
    /// Row-level security scope, and for a configured server who it is and who is acting: the sync capture trigger
    /// (V0021) writes the transaction's changes as one event for this server only when these are set.
    /// </summary>
    private async Task ApplyScope(NpgsqlConnection conn, NpgsqlTransaction tx, AccessScope scope, ActorContext actor, CancellationToken ct)
    {
        var configured = server.IsConfigured;
        await conn.ExecuteAsync(new CommandDefinition(
            "SELECT set_config('kite.all_branches', @all, true), set_config('kite.branch_ids', @ids, true), " +
            "set_config('kite.capture_server', @srv, true), set_config('kite.capture_role', @role, true), " +
            "set_config('kite.capture_business', @biz, true), set_config('kite.capture_branch', @branch, true), " +
            "set_config('kite.actor_user', @user, true), set_config('kite.actor_terminal', @terminal, true)",
            new
            {
                all = scope.AllBranches ? "on" : "", ids = scope.AllBranches || scope.BranchIds.Count == 0 ? "" : scope.ToPgArray(),
                srv = configured ? server.ServerId!.Value.ToString("D") : "", role = configured ? server.Role : "",
                biz = configured ? server.BusinessId!.Value.ToString("D") : "", branch = configured ? server.BranchId?.ToString("D") ?? "" : "",
                user = actor.UserId?.ToString("D") ?? "", terminal = actor.TerminalId?.ToString("D") ?? "",
            },
            tx, cancellationToken: ct));
    }

    /// <summary>
    /// A read-only, repeatable-read transaction: every query sees the same committed state. Sync snapshots use it, so the
    /// rows and the outbox position they are taken at agree (7.7).
    /// </summary>
    public async Task<T> InSnapshotAsync<T>(Func<DbTx, Task<T>> work, CancellationToken ct = default)
    {
        await using var conn = await dataSource.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await conn.ExecuteAsync(new CommandDefinition("SET TRANSACTION READ ONLY", transaction: tx, cancellationToken: ct));
        await ApplyScope(conn, tx, AccessScope.System, ActorContext.System, ct);
        var t = new DbTx(conn, tx, ActorContext.System, server, ids, clock, ct);
        var result = await work(t);
        await tx.CommitAsync(ct);
        return result;
    }
}

public sealed class DbTx(NpgsqlConnection conn, NpgsqlTransaction tx, ActorContext actor, ServerContext server, IIdGenerator ids, IClock clock, CancellationToken ct)
{
    public NpgsqlConnection Connection => conn;
    public NpgsqlTransaction Transaction => tx;
    public ActorContext Actor => actor;
    public ServerContext Server => server;
    public CancellationToken Cancellation => ct;
    public IClock Clock => clock;
    public Guid NewId() => ids.NewId();

    private readonly List<object> _audits = [];
    private readonly List<object> _events = [];

    public Task<int> ExecuteAsync(string sql, object? param = null) =>
        conn.ExecuteAsync(new CommandDefinition(sql, param, tx, cancellationToken: ct));

    public Task<IEnumerable<T>> QueryAsync<T>(string sql, object? param = null) =>
        conn.QueryAsync<T>(new CommandDefinition(sql, param, tx, cancellationToken: ct));

    /// <summary>Rows as name/value dictionaries, for read-only lists returned as JSON (column aliases are the JSON names).</summary>
    public async Task<IReadOnlyList<Dictionary<string, object?>>> RowsAsync(string sql, object? param = null) =>
        (await conn.QueryAsync(new CommandDefinition(sql, param, tx, cancellationToken: ct)))
            .Select(r => new Dictionary<string, object?>((IDictionary<string, object?>)r, StringComparer.Ordinal)).ToList();

    public Task<T?> QuerySingleOrDefaultAsync<T>(string sql, object? param = null) =>
        conn.QuerySingleOrDefaultAsync<T>(new CommandDefinition(sql, param, tx, cancellationToken: ct));

    public Task<T> ExecuteScalarAsync<T>(string sql, object? param = null) =>
        conn.ExecuteScalarAsync<T>(new CommandDefinition(sql, param, tx, cancellationToken: ct))!;

    /// <summary>
    /// Runs business-wide bookkeeping (rows with no branch, such as the customer number series or fiscal periods) with
    /// all-branches scope inside a branch-scoped transaction, then restores the caller's scope. Server code only.
    /// </summary>
    public async Task<T> WithAllBranchesAsync<T>(Func<Task<T>> work)
    {
        ArgumentNullException.ThrowIfNull(work);
        var previous = await ExecuteScalarAsync<string?>("SELECT current_setting('kite.all_branches', true)");
        if (previous == "on") return await work();
        await ExecuteAsync("SELECT set_config('kite.all_branches', 'on', true)");
        var result = await work();
        await ExecuteAsync("SELECT set_config('kite.all_branches', '', true)");
        return result;
    }

    /// <summary>
    /// Appends to the hash-chained audit log (the database computes seq and hashes). The row is written, in order, when the
    /// work of the transaction is done, just before it commits; a transaction that fails writes none.
    /// </summary>
    public Task AuditAsync(AuditEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _audits.Add(new
        {
            id = ids.NewId(),
            business = server.BusinessId,
            branch = entry.BranchId ?? actor.BranchId,
            user = actor.UserId,
            terminal = actor.TerminalId,
            action = entry.Action,
            entityType = entry.EntityType,
            entityId = entry.EntityId,
            before = entry.Before?.ToJsonString(),
            after = entry.After?.ToJsonString(),
            reason = entry.Reason,
            ip = actor.Ip,
            server = server.ServerId,
        });
        return Task.CompletedTask;
    }

    /// <summary>Writes the audit entries, then the outbox events, of this transaction (called once, before the commit).</summary>
    internal async Task FlushAsync()
    {
        foreach (var a in _audits)
            await ExecuteAsync("""
                INSERT INTO audit.audit_log (id, business_id, branch_id, user_id, terminal_id, action, entity_type, entity_id,
                                             before, after, reason, ip, origin_server_id)
                VALUES (@id, @business, @branch, @user, @terminal, @action, @entityType, @entityId,
                        @before::jsonb, @after::jsonb, @reason, @ip::inet, @server)
                """, a);
        foreach (var e in _events)
            await ExecuteAsync("""
                INSERT INTO sync.outbox (event_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version,
                                         business_id, origin_branch_id, origin_server_id, origin_device_id, actor_user_id,
                                         occurred_at, causation_id, correlation_id, payload)
                VALUES (@EventId, @EventType, @SchemaVersion, @AggregateType, @AggregateId, @AggregateVersion,
                        @BusinessId, @OriginBranchId, @OriginServerId, @OriginDeviceId, @ActorUserId,
                        @OccurredAt, @CausationId, @CorrelationId, @payload::jsonb)
                """, e);
        _audits.Clear();
        _events.Clear();
    }

    /// <summary>
    /// Writes a sync event to the transactional outbox (blueprint 7.2), after the audit entries, just before the commit.
    /// Requires a configured server; during setup the server row is created first in the same transaction.
    /// </summary>
    public Task<Guid> PublishAsync(string eventType, string aggregateType, Guid aggregateId, int aggregateVersion, JsonObject payload, Guid? branchId = null)
    {
        var envelope = new EventEnvelope(
            ids.NewId(), eventType, 1, aggregateType, aggregateId, aggregateVersion,
            server.BusinessId ?? throw new InvalidOperationException("Business is not configured."),
            branchId ?? actor.BranchId,
            server.ServerId ?? throw new InvalidOperationException("Server is not configured."),
            actor.TerminalId, actor.UserId, clock.UtcNow, null, null, payload);
        envelope.Validate();
        _events.Add(new
        {
            envelope.EventId, envelope.EventType, envelope.SchemaVersion, envelope.AggregateType, envelope.AggregateId,
            envelope.AggregateVersion, envelope.BusinessId, envelope.OriginBranchId, envelope.OriginServerId,
            envelope.OriginDeviceId, envelope.ActorUserId, envelope.OccurredAt, envelope.CausationId, envelope.CorrelationId,
            payload = envelope.Payload.ToJsonString(),
        });
        return Task.FromResult(envelope.EventId);
    }
}

public static class Json
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    /// <summary>Serialises any object to a JsonObject for audit and outbox payloads.</summary>
    public static JsonObject Obj(object value) =>
        JsonSerializer.SerializeToNode(value, Web)?.AsObject() ?? [];
}
