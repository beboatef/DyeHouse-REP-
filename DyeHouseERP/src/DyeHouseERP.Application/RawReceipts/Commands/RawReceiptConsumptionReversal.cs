using System.Text.Json;
using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.ProductionOrders.Commands;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.RawReceipts.Commands;

/// <summary>
/// Unwinds everything a Job Order built on top of a raw receipt, so the receipt itself can be
/// corrected without asking the operator to reverse five documents by hand (spec sections 9,
/// 18 and 24). It is the chain the factory itself describes, reversed from the customer back
/// to the raw warehouse:
///
///   التسليم (deliveries)  ->  الجاهز والمنفصل (ready-goods transfers, incl. the separates lot)
///   ->  المراحل (the order's recorded stage progress)  ->  صرف الخام (the outstanding raw issue)
///
/// Every step is already an append-only reversal elsewhere in the system, and this helper keeps
/// that rule: nothing is deleted or edited, each step posts the equal-and-opposite ledger row
/// (keyed to the row it reverses) and cancels the document it belongs to. All of it is written
/// through the SAME unit of work as the receipt cancellation, so the chain can never be left
/// half-reversed.
///
/// The order is reversed in dependency order: a reprocessing order that draws a parent's
/// separates is unwound BEFORE the parent, so the separates stock is back in the parent's lot
/// by the time the parent's own ready-goods lot is unwound.
///
/// Refusals are limited to genuine, non-stock documents: ready goods that have already left the
/// lot through a document OUTSIDE this chain (a sale, a return to raw, another order's delivery)
/// cannot be pulled back by guessing, and the refusal names the shortfall. Everything that hangs
/// off the order itself is reversed automatically.
/// </summary>
internal static class RawReceiptConsumptionReversal
{
    internal sealed class ReversalResult(
        List<string> reversedOrders,
        List<string> reversedDeliveries,
        List<string> reversedReadyGoodsTransfers,
        Dictionary<(Guid MessageId, Guid ItemId), (decimal Kg, decimal Meter)> rawReturned)
    {
        public List<string> ReversedOrders { get; } = reversedOrders;
        public List<string> ReversedDeliveries { get; } = reversedDeliveries;
        public List<string> ReversedReadyGoodsTransfers { get; } = reversedReadyGoodsTransfers;
        public int ReleasedSeparates { get; set; }
        public Dictionary<(Guid MessageId, Guid ItemId), (decimal Kg, decimal Meter)> RawReturned { get; } = rawReturned;

        public decimal ReturnedKg => RawReturned.Values.Sum(v => v.Kg);
        public decimal ReturnedMeter => RawReturned.Values.Sum(v => v.Meter);
    }

    /// <summary>
    /// Every order that ever claimed this receipt, plus every reprocessing order raised from the
    /// separates of those orders. Discovery only reads: the reversal itself re-reads every document
    /// under the stock locks so a document cancelled while this request queued is never reversed twice.
    /// </summary>
    internal static async Task<List<Guid>> DiscoverOrderIdsAsync(
        IApplicationDbContext db, Guid rawMessageId, CancellationToken cancellationToken)
    {
        var direct = await db.RawAllocations.AsNoTracking()
            .Where(a => a.RawMessageId == rawMessageId)
            .Select(a => a.ProductionOrderId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var seen = direct.ToHashSet();
        var queue = new Queue<Guid>(direct);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            var children = await db.Separates.AsNoTracking()
                .Where(s => s.OriginalProductionOrderId == current && s.ReprocessingProductionOrderId != null)
                .Select(s => s.ReprocessingProductionOrderId!.Value)
                .Distinct()
                .ToListAsync(cancellationToken);

            foreach (var child in children)
            {
                if (seen.Add(child))
                    queue.Enqueue(child);
            }
        }

        return seen.ToList();
    }

    /// <summary>
    /// The raw quantity each lot will get back once the chain is reversed - derived exactly as the
    /// reversal derives it (the outstanding issue per lot of every live order), so the receipt's
    /// balance check can be made BEFORE a single row is written.
    /// </summary>
    internal static async Task<Dictionary<(Guid MessageId, Guid ItemId), (decimal Kg, decimal Meter)>>
        PreviewRawReturnAsync(
            IApplicationDbContext db, IReadOnlyCollection<Guid> orderIds, CancellationToken cancellationToken)
    {
        var returned = new Dictionary<(Guid, Guid), (decimal Kg, decimal Meter)>();
        if (orderIds.Count == 0)
            return returned;

        var liveOrderIds = await db.ProductionOrders.AsNoTracking()
            .Where(o => orderIds.Contains(o.Id) && o.Status != ProductionOrderStatus.Cancelled)
            .Select(o => o.Id)
            .ToListAsync(cancellationToken);

        foreach (var orderId in liveOrderIds)
        {
            var outstanding = await ProductionOrderIssueLedger.GetOutstandingIssuePerLotAsync(db, orderId, cancellationToken);

            foreach (var lot in outstanding)
            {
                var current = returned.GetValueOrDefault(lot.Key);
                returned[lot.Key] = (current.Kg + lot.Value.Kg, current.Meter + lot.Value.Meter);
            }
        }

        return returned;
    }

    /// <summary>
    /// Reverses the given orders, deepest dependency first, and returns what was reversed plus the
    /// raw quantity each receipt lot gets back. Caller owns the stock locks and the single SaveChanges.
    /// </summary>
    internal static async Task<ReversalResult> ReverseAsync(
        IApplicationDbContext db, IReadOnlyCollection<Guid> orderIds,
        string reason, string userName, DateTime postingDate, CancellationToken cancellationToken)
    {
        var result = new ReversalResult(new List<string>(), new List<string>(), new List<string>(),
            new Dictionary<(Guid, Guid), (decimal, decimal)>());

        if (orderIds.Count == 0)
            return result;

        var orders = await db.ProductionOrders
            .Where(o => orderIds.Contains(o.Id))
            .ToListAsync(cancellationToken);

        if (orders.Count == 0)
            return result;

        // Every ready-goods row of these orders, so the availability check below sees stock as it
        // stands right now. Rows posted by this very reversal are folded into the same dictionary
        // as they are written, so a parent's lot already reflects its reprocessing child's return.
        var readyWarehouseIds = await db.Warehouses.AsNoTracking()
            .Where(w => w.Kind == WarehouseKind.ReadyGoods)
            .Select(w => w.Id)
            .ToListAsync(cancellationToken);

        var readyRows = await db.InventoryTransactions.AsNoTracking()
            .Where(t => t.ProductionOrderId != null && orderIds.Contains(t.ProductionOrderId.Value)
                && readyWarehouseIds.Contains(t.WarehouseId))
            .Select(t => new
            {
                t.WarehouseId, t.ItemId, OrderId = t.ProductionOrderId!.Value,
                t.ReadyGoodsCategory, t.QuantityKg, t.QuantityMeter, t.Direction
            })
            .ToListAsync(cancellationToken);

        var readyBalances = new Dictionary<(Guid Warehouse, Guid Item, Guid Order, ReadyGoodsCategory? Category), (decimal Kg, decimal Meter)>();
        foreach (var row in readyRows)
        {
            var key = (row.WarehouseId, row.ItemId, row.OrderId, row.ReadyGoodsCategory);
            var current = readyBalances.GetValueOrDefault(key);
            readyBalances[key] = (
                current.Kg + (row.QuantityKg ?? 0m) * (int)row.Direction,
                current.Meter + (row.QuantityMeter ?? 0m) * (int)row.Direction);
        }

        void ApplyRow(InventoryTransaction row, int sign)
        {
            var key = (row.WarehouseId, row.ItemId, row.ProductionOrderId ?? Guid.Empty, row.ReadyGoodsCategory);
            var current = readyBalances.GetValueOrDefault(key);
            readyBalances[key] = (
                current.Kg + sign * (row.QuantityKg ?? 0m),
                current.Meter + sign * (row.QuantityMeter ?? 0m));
        }

        // Deepest first: a reprocessing order is unwound before the order whose separates it took.
        var ordered = orders
            .OrderByDescending(o => Depth(o, orders))
            .ToList();

        foreach (var order in ordered)
        {
            if (order.Status == ProductionOrderStatus.Cancelled)
                continue;

            var statusBefore = order.Status;

            // ---- 1. Deliveries ------------------------------------------------------------
            // A delivered permit emptied a ready lot; cancelling it credits the same lot back, so
            // the ready-goods step below can then reverse the transfer that filled it.
            var deliveryIds = await db.DeliveryLines.AsNoTracking()
                .Where(l => l.ProductionOrderId == order.Id)
                .Select(l => l.DeliveryId)
                .Distinct()
                .ToListAsync(cancellationToken);

            var deliveries = await db.Deliveries.Include(d => d.Lines)
                .Where(d => deliveryIds.Contains(d.Id))
                .ToListAsync(cancellationToken);

            foreach (var delivery in deliveries.Where(d => d.Status != DeliveryStatus.Cancelled).ToList())
            {
                // Sub-customer permits own no movement, but they describe a hand-over of the very
                // permit being cancelled - they go first, exactly as the cancel workflow requires.
                var subPermits = await db.Deliveries
                    .Where(d => d.PrimaryDeliveryId == delivery.Id && d.Status != DeliveryStatus.Cancelled)
                    .ToListAsync(cancellationToken);

                foreach (var subPermit in subPermits)
                {
                    subPermit.Cancel(reason, userName);
                    result.ReversedDeliveries.Add(subPermit.DeliveryNumber);
                }

                var rows = await db.InventoryTransactions
                    .Where(t => t.SourceDocumentType == DocumentType.Delivery && t.SourceDocumentId == delivery.Id)
                    .ToListAsync(cancellationToken);

                foreach (var row in rows)
                {
                    db.InventoryTransactions.Add(Reversal(row, postingDate, userName));
                    // A delivered row is OUT, so its reversal credits the ready lot back.
                    ApplyRow(row, -(int)row.Direction);
                }

                delivery.Cancel(reason, userName);
                result.ReversedDeliveries.Add(delivery.DeliveryNumber);
            }

            // ---- 2. Ready goods (first grade, second grade and the separates lot) ----------
            var transfers = await db.ReadyGoodsTransfers
                .Where(t => t.ProductionOrderId == order.Id && t.Status != ReadyGoodsTransferStatus.Cancelled)
                .ToListAsync(cancellationToken);

            foreach (var transfer in transfers)
            {
                var rows = await db.InventoryTransactions
                    .Where(t => t.SourceDocumentType == DocumentType.ReadyGoodsTransfer && t.SourceDocumentId == transfer.Id)
                    .ToListAsync(cancellationToken);

                var requiredByLot = rows
                    .Where(r => r.Direction == TransactionDirection.In)
                    .GroupBy(r => (r.WarehouseId, r.ItemId, r.ProductionOrderId ?? Guid.Empty, r.ReadyGoodsCategory))
                    .Select(g => new
                    {
                        Key = g.Key,
                        Kg = g.Sum(r => r.QuantityKg ?? 0m),
                        Meter = g.Sum(r => r.QuantityMeter ?? 0m)
                    })
                    .ToList();

                foreach (var required in requiredByLot)
                {
                    var available = readyBalances.GetValueOrDefault(required.Key);
                    if (available.Kg + 0.0001m < required.Kg || available.Meter + 0.0001m < required.Meter)
                        throw new DomainException(
                            $"Ready goods lot of production order {order.OrderNumber} holds {available.Kg} KG / " +
                            $"{available.Meter} M, but transfer {transfer.TransferNumber} posted {required.Kg} KG / " +
                            $"{required.Meter} M into it. The rest has left the lot through another document " +
                            "(a sale, a return to raw stock or another order's delivery), so it cannot be pulled " +
                            "back automatically. Reverse that document first.");
                }

                foreach (var row in rows)
                {
                    db.InventoryTransactions.Add(Reversal(row, postingDate, userName));
                    ApplyRow(row, -(int)row.Direction);
                }

                transfer.Cancel(reason, userName);
                result.ReversedReadyGoodsTransfers.Add(transfer.TransferNumber);
            }

            // ---- 3. Separates this order was reprocessing ---------------------------------
            // The parent's separates lot is credited back to PendingReprocessing so the material it
            // describes is not left pointing at an order that no longer exists.
            var linkedSeparates = await db.Separates
                .Where(s => s.ReprocessingProductionOrderId == order.Id)
                .ToListAsync(cancellationToken);

            foreach (var separate in linkedSeparates)
            {
                separate.CancelReprocessing(order.Id, userName);
                result.ReleasedSeparates++;
            }

            // ---- 4. المراحل: the order's recorded stage progress -------------------------
            // Stage rows are the manufacturing record itself - no stock is posted by them (the ready
            // goods they produced were reversed in step 2), so they stay readable as history while the
            // reversal is recorded against each of them.
            var stages = await db.ProductionOrderStageExecutions.AsNoTracking()
                .Where(s => s.ProductionOrderId == order.Id)
                .Select(s => s.Id)
                .ToListAsync(cancellationToken);

            // ---- 5. صرف الخام: the outstanding raw issue ----------------------------------
            var outstanding = await ProductionOrderIssueLedger.GetOutstandingIssuePerLotAsync(db, order.Id, cancellationToken);

            foreach (var lot in outstanding.Where(l => l.Value.Kg > 0 || l.Value.Meter > 0))
            {
                var message = await db.RawMessages.AsNoTracking()
                    .FirstOrDefaultAsync(m => m.Id == lot.Key.MessageId, cancellationToken)
                    ?? throw new NotFoundException("RawMessage", lot.Key.MessageId);

                var (kg, meter) = lot.Value;

                db.InventoryTransactions.Add(new InventoryTransaction(
                    DocumentType.ProductionOrder, order.OrderNumber, order.Id, postingDate,
                    message.WarehouseId, order.CustomerId, lot.Key.ItemId,
                    rawMessageId: lot.Key.MessageId, productionOrderId: order.Id,
                    quantityKg: kg > 0 ? kg : null, quantityMeter: meter > 0 ? meter : null,
                    direction: TransactionDirection.In, createdBy: userName));

                var returned = result.RawReturned.GetValueOrDefault((lot.Key.MessageId, lot.Key.ItemId));
                result.RawReturned[(lot.Key.MessageId, lot.Key.ItemId)] = (returned.Kg + kg, returned.Meter + meter);
            }

            order.ReverseProduction(reason, userName);
            result.ReversedOrders.Add(order.OrderNumber);

            db.AuditLogEntries.Add(new AuditLogEntry(
                postingDate, userName, "Reverse", "ProductionOrder", order.Id.ToString(),
                JsonSerializer.Serialize(new { status = statusBefore.ToString() }),
                JsonSerializer.Serialize(new
                {
                    status = ProductionOrderStatus.Cancelled.ToString(),
                    automatic = true,
                    reversedStages = stages.Count,
                    reversedSeparates = linkedSeparates.Count
                }),
                ipAddress: null,
                reason: reason));
        }

        return result;
    }

    /// <summary>The equal-and-opposite row for a posted movement, keyed to the row it reverses.</summary>
    private static InventoryTransaction Reversal(InventoryTransaction row, DateTime postingDate, string userName) =>
        new(row.SourceDocumentType, row.SourceDocumentNumber, row.SourceDocumentId, postingDate,
            row.WarehouseId, row.CustomerId, row.ItemId, row.RawMessageId, row.ProductionOrderId,
            row.QuantityKg, row.QuantityMeter,
            direction: row.Direction == TransactionDirection.Out ? TransactionDirection.In : TransactionDirection.Out,
            createdBy: userName, reversesTransactionId: row.Id,
            readyGoodsCategory: row.ReadyGoodsCategory);

    /// <summary>How many reprocessing links sit between this order and the root of the set.</summary>
    private static int Depth(ProductionOrder order, IReadOnlyCollection<ProductionOrder> orders)
    {
        var depth = 0;
        var current = order;
        var guard = new HashSet<Guid> { order.Id };

        while (current.ReprocessingOfProductionOrderId is { } parentId)
        {
            var parent = orders.FirstOrDefault(o => o.Id == parentId);
            if (parent is null || !guard.Add(parentId))
                break;

            depth++;
            current = parent;
        }

        return depth;
    }
}
