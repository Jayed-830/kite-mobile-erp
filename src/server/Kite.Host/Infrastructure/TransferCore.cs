using System.Text.Json;
using Kite.Accounting;
using Kite.Host.Features;
using Kite.Persistence;
using Kite.Platform;

namespace Kite.Host.Infrastructure;

public sealed record TransferLineInput(Guid VariantId, decimal Qty);
public sealed record TransferInput(Guid Id, Guid ToBranchId, Guid? FromBranchId, string? Note, List<TransferLineInput>? Lines, List<string>? Scans);
public sealed record TransferReceiveLineInput(Guid LineId, decimal Qty);
public sealed record TransferReceiveInput(Guid Id, Guid? WarehouseId, List<TransferReceiveLineInput>? Lines, List<string>? Scans, bool Final, string? Note);
public sealed record TransferWriteOffInput(Guid Id, Guid LineId, decimal Qty, string Side, string Reason);

/// <summary>
/// Interbranch transfers at cost (blueprint 16.4). The sending branch dispatches (stock out at cost into goods in transit,
/// phones in transit); the transfer reaches the receiving branch through head office; the receiving branch takes in what
/// arrived (stock in at the sender's cost, owed to the sender); when the sender sees the receipt it closes what was taken
/// (owed by the receiver, out of transit). What never arrives is written off by the branch that bears it. Each branch
/// writes only its own rows and its own journals, so the interbranch accounts eliminate when consolidated.
/// Lock order: … supplier → transfer (kite:transfer:id) → document numbers → stock → journals (ADR 78).
/// </summary>
public static class TransferCore
{
    private static Task LockAsync(DbTx t, Guid id) =>
        t.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended('kite:transfer:' || @id, 0))", new { id = id.ToString("D") });

    private sealed record Stocked(Guid VariantId, string Sku, string NameEn, string ProductType, string Tracking);
    private sealed record UnitRow(Guid Id, Guid VariantId, Guid BranchId, Guid WarehouseId, string Status, string Condition, decimal AccumulatedCost, string ProductType);

    private static async Task<Guid> ShopWarehouseAsync(DbTx t, Guid branchId, Guid? warehouseId = null) =>
        await t.ExecuteScalarAsync<Guid?>("""
            SELECT id FROM core.warehouse WHERE branch_id = @branchId AND status = 'active' AND (@warehouseId::uuid IS NULL OR id = @warehouseId)
             ORDER BY (kind = 'shop') DESC, (code = 'SHOP') DESC, created_at LIMIT 1
            """, new { branchId, warehouseId })
        ?? throw new KiteException(ErrorCodes.Validation, "That warehouse is not at the branch.", 400, "warehouseId");

    private static async Task RequireLocalAsync(DbTx t, Guid branchId, string what)
    {
        if (!(await SyncStore.LocalBranchesAsync(t)).Contains(branchId))
            throw new KiteException(ErrorCodes.TransferBranch, $"{what} on that branch's own server.", 409);
    }

    // ------------------------------------------------------------------------------------------ dispatch
    public static async Task<Guid> DispatchAsync(DbTx t, TransferInput req, Guid userId, Guid? actingBranch)
    {
        if (req.Id == Guid.Empty) throw new KiteException(ErrorCodes.Validation, "The transfer needs its id (the idempotency key).", 400, "id");
        await LockAsync(t, req.Id);
        if (await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM inv.transfer WHERE id = @Id)", new { req.Id })) return req.Id;
        var from = req.FromBranchId ?? actingBranch ?? throw new KiteException(ErrorCodes.Validation, "Choose the branch the stock leaves from.", 400, "fromBranchId");
        await RequireLocalAsync(t, from, "Stock is sent");
        if (req.ToBranchId == from) throw new KiteException(ErrorCodes.TransferBranch, "A transfer goes to another branch.", 400, "toBranchId");
        if (!await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM core.branch WHERE id = @ToBranchId AND status = 'active')", new { req.ToBranchId }))
            throw new KiteException(ErrorCodes.TransferBranch, "The receiving branch is not active.", 400, "toBranchId");
        var lines = (req.Lines ?? []).Where(l => l.Qty != 0).ToList();
        var scans = (req.Scans ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (lines.Count == 0 && scans.Count == 0) throw new KiteException(ErrorCodes.Validation, "Add the items to send.", 400, "lines");
        if (lines.Any(l => l.Qty < 0 || l.Qty != Math.Round(l.Qty, 3))) throw new KiteException(ErrorCodes.Validation, "Quantities are positive.", 400, "lines");
        if (lines.GroupBy(l => l.VariantId).Any(g => g.Count() > 1)) throw new KiteException(ErrorCodes.Validation, "Each item once; add up its quantity.", 400, "lines");

        var biz = await BusinessInfo.LoadAsync(t);
        var date = BusinessDay.Today(biz.TimeZone, t.Clock);
        var warehouse = await ShopWarehouseAsync(t, from);
        var plan = new List<(Guid VariantId, Guid? Unit, string Class, decimal Qty, decimal UnitCost, decimal Value, string? Snapshot)>();
        foreach (var l in lines)
        {
            var item = await t.QuerySingleOrDefaultAsync<Stocked>("""
                SELECT v.id AS VariantId, v.sku, p.name_en AS NameEn, p.product_type AS ProductType, p.tracking FROM catalog.variant v JOIN catalog.product p ON p.id = v.product_id
                 WHERE v.id = @VariantId
                """, new { l.VariantId }) ?? throw new KiteException(ErrorCodes.NotFound, "Item not found.", 404, "lines");
            if (item.ProductType == "service") throw new KiteException(ErrorCodes.Validation, $"{item.NameEn} is a service: it is not stocked.", 400, "lines");
            if (item.Tracking != "none") throw new KiteException(ErrorCodes.TransferUnit, $"{item.NameEn} is sent phone by phone: scan each one.", 400, "lines");
            var b = await t.QuerySingleOrDefaultAsync<(decimal Qty, decimal Reserved)>("""
                SELECT qty, reserved FROM inv.stock_balance WHERE branch_id = @from AND warehouse_id = @warehouse AND variant_id = @VariantId
                """, new { from, warehouse, l.VariantId });
            if (b.Qty - b.Reserved < l.Qty)
                throw new KiteException(ErrorCodes.TransferQuantity, $"{item.NameEn}: {l.Qty:0.###} to send but {Math.Max(0, b.Qty - b.Reserved):0.###} free in stock.", 409, "lines");
            plan.Add((l.VariantId, null, item.ProductType, l.Qty, 0, 0, null));   // valued by the stock ledger when it goes out
        }
        foreach (var code in scans)
        {
            var unit = await t.QuerySingleOrDefaultAsync<UnitRow>("""
                SELECT u.id, u.variant_id AS VariantId, u.branch_id AS BranchId, u.warehouse_id AS WarehouseId, u.status, u.condition, u.accumulated_cost AS AccumulatedCost,
                       p.product_type AS ProductType
                  FROM device.device_unit u JOIN catalog.variant v ON v.id = u.variant_id JOIN catalog.product p ON p.id = v.product_id
                 WHERE u.id IN (SELECT device_unit_id FROM device.imei_registry WHERE value = @code AND status = 'active')
                   AND u.branch_id = @from
                """, new { code, from })
                ?? throw new KiteException(ErrorCodes.TransferUnit, $"{code} is not a phone in stock at this branch.", 409, "scans");
            if (unit.Status != "in_stock") throw new KiteException(ErrorCodes.TransferUnit, $"{code} is {unit.Status.Replace('_', ' ')}: only phones in stock are sent.", 409, "scans");
            if (plan.Any(p => p.Unit == unit.Id)) continue;
            if (await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM device.reservation WHERE device_unit_id = @Id AND expires_at > now())", new { unit.Id }))
                throw new KiteException(ErrorCodes.TransferUnit, $"{code} is in a cart at a till.", 409, "scans");
            var snapshot = await t.ExecuteScalarAsync<string>("""
                SELECT jsonb_build_object(
                  'identifiers', coalesce((SELECT jsonb_agg(to_jsonb(i)) FROM device.imei_registry i WHERE i.device_unit_id = @Id), '[]'),
                  'events', coalesce((SELECT jsonb_agg(to_jsonb(e) ORDER BY e.seq) FROM device.device_event e WHERE e.device_unit_id = @Id), '[]'))::text
                """, new { unit.Id });
            plan.Add((unit.VariantId, unit.Id, PostingRuleTemplates.ClassOf(unit.ProductType, unit.Condition), 1, unit.AccumulatedCost, unit.AccumulatedCost, snapshot));
        }

        var fy = await FiscalPeriods.FiscalYearOfAsync(t, biz.Id, date);
        var number = await DocNumbers.NextAsync(t, biz.Id, from, "transfer", fy, "TR");
        // Out of stock first: the stock ledger values each line (its exact share of the valuation, or the phone's own cost) under its
        // own lock; the transfer and its lines are written with those values, then the phones go in transit.
        var lineIds = plan.Select(_ => t.NewId()).ToList();
        for (var i = 0; i < plan.Count; i++)
        {
            var p = plan[i];
            var moved = await t.ExecuteScalarAsync<decimal>("""
                INSERT INTO inv.stock_movement (id, business_id, branch_id, warehouse_id, variant_id, movement_type, qty, unit_cost, device_unit_id, source_doc_type, source_doc_id,
                                                source_line_id, created_by, origin_server_id)
                VALUES (@mid, @biz, @from, @warehouse, @VariantId, 'transfer_out', @neg, NULL, @Unit, 'transfer', @Id, @lineId, @userId, @server)
                RETURNING value
                """, new { mid = t.NewId(), biz = biz.Id, from, warehouse, p.VariantId, neg = -p.Qty, p.Unit, req.Id, lineId = lineIds[i], userId, server = t.Server.ServerId });
            plan[i] = p with { Value = -moved, UnitCost = Math.Round(-moved / p.Qty, 6) };
        }
        var total = plan.Sum(p => p.Value);
        await t.ExecuteAsync("""
            INSERT INTO inv.transfer (id, business_id, branch_id, to_branch_id, peer_branch_id, from_warehouse_id, number, note, total_cost, dispatched_by, origin_server_id)
            VALUES (@Id, @biz, @from, @ToBranchId, @ToBranchId, @warehouse, @number, @note, @total, @userId, @server)
            """, new { req.Id, biz = biz.Id, from, req.ToBranchId, warehouse, number, note = Clean(req.Note), total, userId, server = t.Server.ServerId });
        var facts = new PostingFacts();
        for (var i = 0; i < plan.Count; i++)
        {
            var p = plan[i];
            await t.ExecuteAsync("""
                INSERT INTO inv.transfer_line (id, transfer_id, business_id, branch_id, peer_branch_id, line_no, variant_id, device_unit_id, posting_class, qty, unit_cost, value, snapshot)
                VALUES (@lineId, @Id, @biz, @from, @ToBranchId, @no, @VariantId, @Unit, @Class, @Qty, @UnitCost, @Value, @Snapshot::jsonb)
                """, new { lineId = lineIds[i], req.Id, biz = biz.Id, from, req.ToBranchId, no = i + 1, p.VariantId, p.Unit, p.Class, p.Qty, p.UnitCost, p.Value, p.Snapshot });
            facts.Add("stock_by_class", p.Class, p.Value);
        }
        foreach (var unitId in plan.Where(p => p.Unit is not null).Select(p => p.Unit!.Value))
        {
            await t.ExecuteAsync("""
                SELECT device.apply_event(@ev, @unitId, 'transferred_out', 'in_transit', NULL, NULL, NULL, NULL, 'transfer', @Id, @details::jsonb, @userId, 0)
                """, new { ev = t.NewId(), unitId, req.Id, details = JsonSerializer.Serialize(new { to = req.ToBranchId, number }), userId });
            if (t.Server.IsHeadOffice) await CentralRegistry.SyncOwnUnitAsync(t, unitId);
        }
        var journal = await Posting.PostAsync(t, biz.Id, from, PostingRuleTemplates.TransferDispatch, facts, date, "transfer", req.Id, $"Transfer {number} sent");
        if (journal is { } j) await t.ExecuteAsync("UPDATE inv.transfer SET journal_id = @j WHERE id = @Id", new { j, req.Id });
        await t.AuditAsync(new AuditEntry("transfer.dispatched", "transfer", req.Id,
            After: Json.Obj(new { number, from, to = req.ToBranchId, lines = plan.Count, total }), BranchId: from));
        return req.Id;
    }

    // ------------------------------------------------------------------------------------------ receipt
    private sealed record TransferRow(Guid Id, Guid BusinessId, Guid BranchId, Guid ToBranchId, string Number, string Status);
    private sealed record LineRow(Guid Id, int LineNo, Guid VariantId, Guid? DeviceUnitId, string PostingClass, decimal Qty, decimal Value, string? Snapshot, decimal Open,
        decimal TakenValue);

    private static async Task<TransferRow> TransferAsync(DbTx t, Guid id) =>
        await t.QuerySingleOrDefaultAsync<TransferRow>("""
            SELECT id, business_id AS BusinessId, branch_id AS BranchId, to_branch_id AS ToBranchId, number, status FROM inv.transfer WHERE id = @id
            """, new { id }) ?? throw new KiteException(ErrorCodes.NotFound, "Transfer not found. If it was just sent, wait for the next sync with head office.", 404);

    private static async Task<List<LineRow>> LinesAsync(DbTx t, Guid id) =>
        (await t.QueryAsync<LineRow>("""
            SELECT l.id, l.line_no AS LineNo, l.variant_id AS VariantId, l.device_unit_id AS DeviceUnitId, l.posting_class AS PostingClass, l.qty, l.value,
                   l.snapshot::text AS Snapshot, inv.transfer_line_open(l.id) AS Open,
                   coalesce((SELECT sum(value) FROM inv.transfer_receipt_line r WHERE r.transfer_line_id = l.id), 0)
                 + coalesce((SELECT sum(value) FROM inv.transfer_write_off w WHERE w.transfer_line_id = l.id), 0) AS TakenValue
              FROM inv.transfer_line l WHERE l.transfer_id = @id ORDER BY l.line_no
            """, new { id })).ToList();

    /// <summary>The value of <paramref name="qty"/> of a line: its share, and the exact remainder for the last of it, so nothing is lost to rounding.</summary>
    public static decimal ShareOf(decimal lineQty, decimal lineValue, decimal open, decimal takenValue, decimal qty) =>
        qty == open ? lineValue - takenValue : Math.Round(lineValue * qty / lineQty, 3, MidpointRounding.AwayFromZero);

    public static async Task<Guid> ReceiveAsync(DbTx t, Guid transferId, TransferReceiveInput req, Guid userId)
    {
        if (req.Id == Guid.Empty) throw new KiteException(ErrorCodes.Validation, "The receipt needs its id (the idempotency key).", 400, "id");
        await LockAsync(t, transferId);
        if (await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM inv.transfer_receipt WHERE id = @Id)", new { req.Id })) return req.Id;
        var tr = await TransferAsync(t, transferId);
        await RequireLocalAsync(t, tr.ToBranchId, "A transfer is received");
        var lines = await LinesAsync(t, transferId);
        var warehouse = await ShopWarehouseAsync(t, tr.ToBranchId, req.WarehouseId);
        var take = new List<(LineRow Line, decimal Qty, decimal Value)>();
        foreach (var r in (req.Lines ?? []).Where(x => x.Qty != 0))
        {
            var line = lines.FirstOrDefault(l => l.Id == r.LineId) ?? throw new KiteException(ErrorCodes.Validation, "That line is not on this transfer.", 400, "lines");
            if (line.DeviceUnitId is not null) throw new KiteException(ErrorCodes.TransferUnit, "Phones are received by scanning them.", 400, "lines");
            if (r.Qty < 0 || r.Qty != Math.Round(r.Qty, 3)) throw new KiteException(ErrorCodes.Validation, "Quantities are positive.", 400, "lines");
            if (r.Qty > line.Open) throw new KiteException(ErrorCodes.TransferQuantity, $"Line {line.LineNo}: {r.Qty:0.###} received but {line.Open:0.###} still on the way.", 409, "lines");
            take.Add((line, r.Qty, ShareOf(line.Qty, line.Value, line.Open, line.TakenValue, r.Qty)));
        }
        foreach (var code in (req.Scans ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var line = lines.FirstOrDefault(l => l.DeviceUnitId is not null && l.Open > 0 && l.Snapshot is not null && SnapshotHas(l.Snapshot, code))
                ?? throw new KiteException(ErrorCodes.TransferUnit, $"{code} is not a phone on this transfer still on the way.", 409, "scans");
            if (take.Any(x => x.Line.Id == line.Id)) continue;
            take.Add((line, 1, line.Value));
        }
        if (take.Count == 0 && !req.Final) throw new KiteException(ErrorCodes.Validation, "Enter what arrived.", 400, "lines");

        var biz = await BusinessInfo.LoadAsync(t);
        var date = BusinessDay.Today(biz.TimeZone, t.Clock);
        var number = await DocNumbers.NextAsync(t, biz.Id, tr.ToBranchId, "transfer_receipt", await FiscalPeriods.FiscalYearOfAsync(t, biz.Id, date), "TRR");
        var total = take.Sum(x => x.Value);
        await t.ExecuteAsync("""
            INSERT INTO inv.transfer_receipt (id, transfer_id, business_id, branch_id, peer_branch_id, warehouse_id, number, final, value, note, received_by, origin_server_id)
            VALUES (@Id, @transferId, @biz, @to, @from, @warehouse, @number, @Final, @total, @note, @userId, @server)
            """, new { req.Id, transferId, biz = biz.Id, to = tr.ToBranchId, from = tr.BranchId, warehouse, number, req.Final, total, note = Clean(req.Note), userId, server = t.Server.ServerId });
        var facts = new PostingFacts();
        foreach (var (line, qty, value) in take)
        {
            await t.ExecuteAsync("""
                INSERT INTO inv.transfer_receipt_line (id, receipt_id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, qty, value)
                VALUES (@rowId, @receiptId, @transferId, @lineId, @biz, @to, @from, @qty, @value)
                """, new { rowId = t.NewId(), receiptId = req.Id, transferId, lineId = line.Id, biz = biz.Id, to = tr.ToBranchId, from = tr.BranchId, qty, value });
            if (line.DeviceUnitId is { } unit)
            {
                // The phone's identifiers and history come with the line; then it is in stock here, at the sender's cost.
                await t.ExecuteAsync("SELECT inv.adopt_unit_history(@unit, @snap::jsonb)", new { unit, snap = line.Snapshot });
                await t.ExecuteAsync("SELECT inv.receive_unit(@unit, @transferId, @to, @warehouse, @Id, @userId)",
                    new { unit, transferId, to = tr.ToBranchId, warehouse, req.Id, userId });
                await t.ExecuteAsync("""
                    INSERT INTO device.central_check (device_unit_id, business_id, branch_id, state) VALUES (@unit, @biz, @to, 'pending')
                    ON CONFLICT (device_unit_id) DO UPDATE SET state = 'pending', branch_id = EXCLUDED.branch_id, pushed_seq = 0, attempts = 0, last_error = NULL, updated_at = now()
                    """, new { unit, biz = biz.Id, to = tr.ToBranchId });
            }
            var moved = await t.ExecuteScalarAsync<decimal>("""
                INSERT INTO inv.stock_movement (id, business_id, branch_id, warehouse_id, variant_id, movement_type, qty, value, device_unit_id, source_doc_type, source_doc_id,
                                                source_line_id, created_by, origin_server_id)
                VALUES (@mid, @biz, @to, @warehouse, @variant, 'transfer_in', @qty, @value, @unit, 'transfer_receipt', @Id, @lineId, @userId, @server)
                RETURNING value
                """, new { mid = t.NewId(), biz = biz.Id, to = tr.ToBranchId, warehouse, variant = line.VariantId, qty, value, unit = line.DeviceUnitId, req.Id, lineId = line.Id,
                           userId, server = t.Server.ServerId });
            if (moved != value) throw new KiteException(ErrorCodes.TransferQuantity, $"Line {line.LineNo}: the phone's cost here ({moved}) is not the cost it was sent at ({value}).", 409);
            if (line.DeviceUnitId is { } u2 && t.Server.IsHeadOffice) await CentralRegistry.SyncOwnUnitAsync(t, u2);
            facts.Add("stock_by_class", line.PostingClass, value);
        }
        facts.Set("value", total);
        var journal = total > 0
            ? await Posting.PostAsync(t, biz.Id, tr.ToBranchId, PostingRuleTemplates.TransferReceipt, facts, date, "transfer_receipt", req.Id, $"Transfer {tr.Number} received ({number})")
            : null;
        if (journal is { } j) await t.ExecuteAsync("UPDATE inv.transfer_receipt SET journal_id = @j WHERE id = @Id", new { j, req.Id });
        await t.AuditAsync(new AuditEntry("transfer.received", "transfer", transferId,
            After: Json.Obj(new { number, transfer = tr.Number, lines = take.Count, total, req.Final }), BranchId: tr.ToBranchId));
        await CloseReceivedAsync(t);
        return req.Id;
    }

    private static bool SnapshotHas(string snapshot, string code)
    {
        using var doc = JsonDocument.Parse(snapshot);
        if (!doc.RootElement.TryGetProperty("identifiers", out var ids)) return false;
        foreach (var i in ids.EnumerateArray())
            if (i.TryGetProperty("value", out var v) && string.Equals(v.GetString(), code, StringComparison.OrdinalIgnoreCase)
                && (!i.TryGetProperty("status", out var s) || s.GetString() == "active"))
                return true;
        return false;
    }

    // ------------------------------------------------------------------------------------------ write-off
    public static async Task<Guid> WriteOffAsync(DbTx t, Guid transferId, TransferWriteOffInput req, Guid userId)
    {
        if (req.Id == Guid.Empty) throw new KiteException(ErrorCodes.Validation, "The write-off needs its id (the idempotency key).", 400, "id");
        if (req.Side is not ("sender" or "receiver")) throw new KiteException(ErrorCodes.Validation, "Say which branch bears the loss: sender or receiver.", 400, "side");
        if (string.IsNullOrWhiteSpace(req.Reason)) throw new KiteException(ErrorCodes.Validation, "Give the reason.", 400, "reason");
        await LockAsync(t, transferId);
        if (await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM inv.transfer_write_off WHERE id = @Id)", new { req.Id })) return req.Id;
        var tr = await TransferAsync(t, transferId);
        var branch = req.Side == "sender" ? tr.BranchId : tr.ToBranchId;
        var peer = req.Side == "sender" ? tr.ToBranchId : tr.BranchId;
        await RequireLocalAsync(t, branch, req.Side == "sender" ? "The sender writes off" : "The receiving branch writes off");
        if (!await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM inv.transfer_receipt WHERE transfer_id = @transferId AND final)", new { transferId }))
            throw new KiteException(ErrorCodes.TransferState, "Write off only what the receiving branch said is missing (its last receipt says nothing more is coming).", 409);
        var line = (await LinesAsync(t, transferId)).FirstOrDefault(l => l.Id == req.LineId) ?? throw new KiteException(ErrorCodes.Validation, "That line is not on this transfer.", 400, "lineId");
        if (req.Qty <= 0 || req.Qty > line.Open) throw new KiteException(ErrorCodes.TransferQuantity, $"Line {line.LineNo}: {line.Open:0.###} is missing.", 409, "qty");
        if (line.DeviceUnitId is not null && req.Side != "sender")
            throw new KiteException(ErrorCodes.TransferUnit, "A phone that never arrived is the sender's: the sender writes it off.", 409, "side");
        var value = ShareOf(line.Qty, line.Value, line.Open, line.TakenValue, req.Qty);
        var biz = await BusinessInfo.LoadAsync(t);
        var date = BusinessDay.Today(biz.TimeZone, t.Clock);
        await t.ExecuteAsync("""
            INSERT INTO inv.transfer_write_off (id, transfer_id, transfer_line_id, business_id, branch_id, peer_branch_id, side, qty, value, reason, written_by, origin_server_id)
            VALUES (@Id, @transferId, @LineId, @biz, @branch, @peer, @Side, @Qty, @value, @reason, @userId, @server)
            """, new { req.Id, transferId, req.LineId, biz = biz.Id, branch, peer, req.Side, req.Qty, value, reason = req.Reason.Trim(), userId, server = t.Server.ServerId });
        if (line.DeviceUnitId is { } unit)
        {
            await t.ExecuteAsync("""
                SELECT device.apply_event(@ev, @unit, 'written_off', 'written_off', NULL, NULL, NULL, NULL, 'transfer_write_off', @Id, @details::jsonb, @userId, 0)
                """, new { ev = t.NewId(), unit, req.Id, details = JsonSerializer.Serialize(new { transfer = tr.Number, reason = req.Reason.Trim() }), userId });
            if (t.Server.IsHeadOffice) await CentralRegistry.SyncOwnUnitAsync(t, unit);
        }
        var facts = new PostingFacts().Set("loss", value).Set(req.Side == "sender" ? "sender_loss" : "receiver_loss", value);
        var journal = value > 0
            ? await Posting.PostAsync(t, biz.Id, branch, PostingRuleTemplates.TransferWriteOff, facts, date, "transfer_write_off", req.Id, $"Transfer {tr.Number}: missing written off")
            : null;
        if (journal is { } j) await t.ExecuteAsync("UPDATE inv.transfer_write_off SET journal_id = @j WHERE id = @Id", new { j, req.Id });
        await t.AuditAsync(new AuditEntry("transfer.written_off", "transfer", transferId,
            After: Json.Obj(new { transfer = tr.Number, line = line.LineNo, req.Qty, value, req.Side, reason = req.Reason.Trim() }), BranchId: branch));
        await CloseReceivedAsync(t);
        return req.Id;
    }

    // ------------------------------------------------------------------------------------------ the sender closes
    /// <summary>
    /// On the sender's server: for every receipt (and every write-off the receiver bore) not yet closed, posts what the
    /// receiver now owes (Dr due from branches, Cr goods in transit), and closes a transfer when everything on it is
    /// received or written off. Runs after a receipt here and after head office's or a branch's events are applied.
    /// </summary>
    public static async Task<int> CloseReceivedAsync(DbTx t)
    {
        var local = await SyncStore.LocalBranchesAsync(t);
        if (local.Length == 0) return 0;
        var open = (await t.QueryAsync<(Guid TransferId, string Number, Guid BranchId, Guid ToBranchId, Guid? ReceiptId, Guid? WriteOffId, decimal Value, string Doc)>("""
            SELECT t.id, t.number, t.branch_id, t.to_branch_id, r.id, NULL::uuid, r.value, r.number
              FROM inv.transfer_receipt r JOIN inv.transfer t ON t.id = r.transfer_id
             WHERE t.branch_id = ANY(@local) AND NOT EXISTS (SELECT 1 FROM inv.transfer_close c WHERE c.receipt_id = r.id)
            UNION ALL
            SELECT t.id, t.number, t.branch_id, t.to_branch_id, NULL, w.id, w.value, 'write-off'
              FROM inv.transfer_write_off w JOIN inv.transfer t ON t.id = w.transfer_id
             WHERE w.side = 'receiver' AND t.branch_id = ANY(@local) AND NOT EXISTS (SELECT 1 FROM inv.transfer_close c WHERE c.write_off_id = w.id)
            """, new { local })).ToList();
        if (open.Count == 0 && !await t.ExecuteScalarAsync<bool>("SELECT EXISTS (SELECT 1 FROM inv.transfer WHERE status = 'dispatched' AND branch_id = ANY(@local))", new { local }))
            return 0;
        var biz = await BusinessInfo.LoadAsync(t);
        var date = BusinessDay.Today(biz.TimeZone, t.Clock);
        foreach (var o in open)
        {
            await LockAsync(t, o.TransferId);
            var id = t.NewId();
            Guid? journal = null;
            if (o.Value > 0)
                journal = await Posting.PostAsync(t, biz.Id, o.BranchId, PostingRuleTemplates.TransferClose, new PostingFacts().Set("value", o.Value), date,
                    "transfer_close", id, $"Transfer {o.Number}: taken by the receiving branch ({o.Doc})");
            if (journal is null) continue;   // nothing of value moved (a receipt that only said the rest is missing)
            await t.ExecuteAsync("""
                INSERT INTO inv.transfer_close (id, transfer_id, business_id, branch_id, peer_branch_id, receipt_id, write_off_id, value, journal_id, origin_server_id)
                VALUES (@id, @TransferId, @biz, @BranchId, @ToBranchId, @ReceiptId, @WriteOffId, @Value, @journal, @server)
                ON CONFLICT DO NOTHING
                """, new { id, o.TransferId, biz = biz.Id, o.BranchId, o.ToBranchId, o.ReceiptId, o.WriteOffId, o.Value, journal, server = t.Server.ServerId });
        }
        // A transfer is closed when nothing is on the way and everything the receiver took is closed.
        return await t.ExecuteAsync("""
            UPDATE inv.transfer t SET status = 'closed', closed_at = now()
             WHERE t.status = 'dispatched' AND t.branch_id = ANY(@local)
               AND NOT EXISTS (SELECT 1 FROM inv.transfer_line l WHERE l.transfer_id = t.id AND inv.transfer_line_open(l.id) > 0)
               AND NOT EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.transfer_id = t.id AND r.value > 0 AND NOT EXISTS (SELECT 1 FROM inv.transfer_close c WHERE c.receipt_id = r.id))
               AND NOT EXISTS (SELECT 1 FROM inv.transfer_write_off w WHERE w.transfer_id = t.id AND w.side = 'receiver' AND w.value > 0
                                  AND NOT EXISTS (SELECT 1 FROM inv.transfer_close c WHERE c.write_off_id = w.id))
            """, new { local });
    }

    // ------------------------------------------------------------------------------------------ reading
    public static async Task<IReadOnlyList<Dictionary<string, object?>>> ListAsync(DbTx t, string? direction, string? status, Guid? branchId) =>
        await t.RowsAsync("""
            SELECT t.id, t.number, t.status, t.branch_id AS "fromBranchId", fb.code AS "fromBranchCode", fb.name_en AS "fromBranchNameEn", fb.name_ar AS "fromBranchNameAr",
                   t.to_branch_id AS "toBranchId", tb.code AS "toBranchCode", tb.name_en AS "toBranchNameEn", tb.name_ar AS "toBranchNameAr",
                   t.total_cost AS "totalCost", t.dispatched_at AS "dispatchedAt", t.closed_at AS "closedAt", t.note,
                   (SELECT count(*) FROM inv.transfer_line l WHERE l.transfer_id = t.id) AS "lines",
                   (SELECT coalesce(sum(inv.transfer_line_open(l.id)), 0) FROM inv.transfer_line l WHERE l.transfer_id = t.id) AS "openQty",
                   (SELECT coalesce(sum(r.value), 0) FROM inv.transfer_receipt r WHERE r.transfer_id = t.id) AS "receivedValue",
                   EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.transfer_id = t.id AND r.final) AS "final",
                   CASE WHEN t.status = 'closed' THEN 'closed'
                        WHEN EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.transfer_id = t.id AND r.final)
                         AND EXISTS (SELECT 1 FROM inv.transfer_line l WHERE l.transfer_id = t.id AND inv.transfer_line_open(l.id) > 0) THEN 'short'
                        WHEN NOT EXISTS (SELECT 1 FROM inv.transfer_line l WHERE l.transfer_id = t.id AND inv.transfer_line_open(l.id) > 0) THEN 'received'
                        WHEN EXISTS (SELECT 1 FROM inv.transfer_receipt r WHERE r.transfer_id = t.id) THEN 'partly_received'
                        ELSE 'in_transit' END AS "stage"
              FROM inv.transfer t JOIN core.branch fb ON fb.id = t.branch_id JOIN core.branch tb ON tb.id = t.to_branch_id
             WHERE (@direction::text IS NULL OR (@direction = 'out' AND (@branchId::uuid IS NULL OR t.branch_id = @branchId))
                                             OR (@direction = 'in' AND (@branchId::uuid IS NULL OR t.to_branch_id = @branchId)))
               AND (@status::text IS NULL OR t.status = @status)
             ORDER BY t.dispatched_at DESC LIMIT 300
            """, new { direction, status, branchId });

    public static async Task<object> DetailAsync(DbTx t, Guid id)
    {
        var head = (await ListAsync(t, null, null, null)).FirstOrDefault(r => (Guid)r["id"]! == id)
            ?? throw new KiteException(ErrorCodes.NotFound, "Transfer not found. If it was just sent, wait for the next sync with head office.", 404);
        var lines = await t.RowsAsync("""
            SELECT l.id, l.line_no AS "lineNo", l.variant_id AS "variantId", v.sku, p.name_en AS "nameEn", p.name_ar AS "nameAr", l.device_unit_id AS "deviceUnitId",
                   (SELECT string_agg(x->>'value', ' / ' ORDER BY (x->>'slot')) FROM jsonb_array_elements(l.snapshot->'identifiers') x WHERE x->>'status' = 'active') AS "identifiers",
                   l.qty, l.unit_cost AS "unitCost", l.value, inv.transfer_line_open(l.id) AS "open",
                   coalesce((SELECT sum(qty) FROM inv.transfer_receipt_line r WHERE r.transfer_line_id = l.id), 0) AS "received",
                   coalesce((SELECT sum(qty) FROM inv.transfer_write_off w WHERE w.transfer_line_id = l.id), 0) AS "writtenOff"
              FROM inv.transfer_line l JOIN catalog.variant v ON v.id = l.variant_id JOIN catalog.product p ON p.id = v.product_id
             WHERE l.transfer_id = @id ORDER BY l.line_no
            """, new { id });
        var receipts = await t.RowsAsync("""
            SELECT r.id, r.number, r.value, r.final, r.received_at AS "receivedAt", r.note, u.display_name_en AS "byEn", u.display_name_ar AS "byAr",
                   j.number AS "journalNumber"
              FROM inv.transfer_receipt r LEFT JOIN iam."user" u ON u.id = r.received_by LEFT JOIN acct.journal j ON j.id = r.journal_id
             WHERE r.transfer_id = @id ORDER BY r.received_at
            """, new { id });
        var writeOffs = await t.RowsAsync("""
            SELECT w.id, w.transfer_line_id AS "lineId", w.side, w.qty, w.value, w.reason, w.written_at AS "writtenAt", j.number AS "journalNumber"
              FROM inv.transfer_write_off w LEFT JOIN acct.journal j ON j.id = w.journal_id WHERE w.transfer_id = @id ORDER BY w.written_at
            """, new { id });
        var closes = await t.RowsAsync("""
            SELECT c.id, c.value, c.closed_at AS "closedAt", c.receipt_id AS "receiptId", c.write_off_id AS "writeOffId", j.number AS "journalNumber"
              FROM inv.transfer_close c LEFT JOIN acct.journal j ON j.id = c.journal_id WHERE c.transfer_id = @id ORDER BY c.closed_at
            """, new { id });
        var journal = await t.ExecuteScalarAsync<string?>("SELECT j.number FROM inv.transfer t JOIN acct.journal j ON j.id = t.journal_id WHERE t.id = @id", new { id });
        var local = await SyncStore.LocalBranchesAsync(t);
        return new
        {
            transfer = head, journalNumber = journal, lines, receipts, writeOffs, closes,
            canReceive = local.Contains((Guid)head["toBranchId"]!), canSend = local.Contains((Guid)head["fromBranchId"]!),
        };
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
