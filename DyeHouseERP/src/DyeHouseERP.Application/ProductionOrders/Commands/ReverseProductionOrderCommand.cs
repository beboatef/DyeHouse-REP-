using System.Text.Json;
using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.Common.Services;
using DyeHouseERP.Application.ProductionOrders.DTOs;
using DyeHouseERP.Application.ProductionOrders.Queries;
using DyeHouseERP.Application.RawReceipts.Commands;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.ProductionOrders.Commands;

/// <summary>
/// Reverses a Job Order AFTER production has started (spec sections 9, 18 and 24):
/// unwinds its stage output, ready goods (first/second grade and the separates lot),
/// the linked deliveries, the reprocessing links and the outstanding raw issue as
/// append-only compensating rows, then cancels the order. Nothing is ever edited or
/// deleted - every original row stays exactly as posted.
///
/// This is the explicit counterpart to <see cref="CancelProductionOrderCommand"/>,
/// which is deliberately refused once production has started: processed material is
/// not unused raw material. Use this when a started order must be unwound in full.
///
/// Idempotency: an already-cancelled order is refused before any lock is taken,
/// and re-read inside the stock locks (R3). The reversal amounts are re-derived
/// inside those locks, so a repeated or concurrent reversal can never post a
/// second set.
/// </summary>
public record ReverseProductionOrderCommand(Guid ProductionOrderId, string Reason) : IRequest<ProductionOrderDto>;

public class ReverseProductionOrderCommandValidator : AbstractValidator<ReverseProductionOrderCommand>
{
    public ReverseProductionOrderCommandValidator()
    {
        RuleFor(x => x.ProductionOrderId).NotEmpty();
        RuleFor(x => x.Reason).NotEmpty()
            .WithMessage("Reversing a production order requires a reason.")
            .MaximumLength(1000);
    }
}

public class ReverseProductionOrderCommandHandler : IRequestHandler<ReverseProductionOrderCommand, ProductionOrderDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTime _clock;
    private readonly IPeriodCloseService _periodClose;
    private readonly IAllocationLockService _stockLock;

    public ReverseProductionOrderCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser,
        IDateTime clock, IPeriodCloseService periodClose, IAllocationLockService stockLock)
    {
        _db = db; _currentUser = currentUser; _clock = clock; _periodClose = periodClose; _stockLock = stockLock;
    }

    public async Task<ProductionOrderDto> Handle(ReverseProductionOrderCommand request, CancellationToken cancellationToken)
    {
        var postingDate = _clock.UtcNow;
        await using var periodGuard = await _periodClose.BeginPostingAsync(postingDate, cancellationToken);

        var order = await _db.ProductionOrders.FirstOrDefaultAsync(o => o.Id == request.ProductionOrderId, cancellationToken)
            ?? throw new NotFoundException("ProductionOrder", request.ProductionOrderId);

        if (order.Status == ProductionOrderStatus.Cancelled)
            throw new DomainException($"Production order {order.OrderNumber} is already cancelled.");

        // Discover this order plus every reprocessing order raised from its separates,
        // so a parent is unwound only after its children (deepest first) - exactly the
        // dependency order RawReceiptConsumptionReversal already implements.
        var orderIds = await DiscoverOrderIdsAsync(_db, order.Id, cancellationToken);

        // Invoice barrier: an issued invoice against any delivery/order of this set
        // makes the reversal financially ambiguous, so refuse before touching stock.
        await EnsureNoInvoicedDeliveryAsync(_db, orderIds, cancellationToken);

        // ---- Lock every lot this set could still touch ----
        var allocations = await _db.RawAllocations.AsNoTracking()
            .Where(a => orderIds.Contains(a.ProductionOrderId))
            .Select(a => new { a.RawMessageId, a.ItemId, a.ProductionOrderId })
            .ToListAsync(cancellationToken);

        // Compute outstanding issue per order first, so the lock set covers every lot
        // the reversal will actually touch (not only the original allocations).
        var outstandingByOrder = new Dictionary<Guid, Dictionary<(Guid MessageId, Guid ItemId), (decimal Kg, decimal Meter)>>();
        foreach (var oid in orderIds)
        {
            var st = await _db.ProductionOrders.AsNoTracking()
                .Where(o => o.Id == oid).Select(o => o.Status).FirstOrDefaultAsync(cancellationToken);
            if (st == ProductionOrderStatus.Cancelled) continue;
            outstandingByOrder[oid] = await ProductionOrderIssueLedger.GetOutstandingIssuePerLotAsync(_db, oid, cancellationToken);
        }

        var messageIds = allocations.Select(a => a.RawMessageId)
            .Concat(outstandingByOrder.Values.SelectMany(d => d.Keys.Select(k => k.MessageId)))
            .Distinct().ToList();
        var messages = messageIds.Count == 0
            ? new Dictionary<Guid, RawMessage>()
            : await _db.RawMessages.AsNoTracking()
                .Where(m => messageIds.Contains(m.Id))
                .ToDictionaryAsync(m => m.Id, cancellationToken);

        var lockKeys = new List<StockLockKey>();

        // Map order -> customer for lock keys.
        var orderCustomers = await _db.ProductionOrders.AsNoTracking()
            .Where(o => orderIds.Contains(o.Id))
            .ToDictionaryAsync(o => o.Id, o => o.CustomerId, cancellationToken);

        foreach (var a in allocations)
        {
            if (messages.TryGetValue(a.RawMessageId, out var m) &&
                orderCustomers.TryGetValue(a.ProductionOrderId, out var cust))
                lockKeys.Add(StockLockKey.RawLot(m.WarehouseId, a.ItemId, cust, a.RawMessageId));
        }

        // Outstanding issue lots (superset of allocations).
        foreach (var (oid, outstanding) in outstandingByOrder)
        {
            foreach (var lot in outstanding)
            {
                if (!messages.TryGetValue(lot.Key.MessageId, out var m)) continue;
                if (!orderCustomers.TryGetValue(oid, out var cust)) continue;
                lockKeys.Add(StockLockKey.RawLot(m.WarehouseId, lot.Key.ItemId, cust, lot.Key.MessageId));
            }
        }

        // Ready-goods lots of every order in the set.
        var liveOrders = await _db.ProductionOrders.AsNoTracking()
            .Where(o => orderIds.Contains(o.Id))
            .Select(o => new { o.Id, o.ItemId })
            .ToListAsync(cancellationToken);
        foreach (var o in liveOrders)
            lockKeys.Add(StockLockKey.ReadyLot(o.ItemId, o.Id));

        lockKeys = lockKeys.Distinct().ToList();

        await using (await _stockLock.AcquireManyAsync(lockKeys, cancellationToken))
        {
            // R3: re-read status inside the lock.
            var liveStatus = await _db.ProductionOrders.AsNoTracking()
                .Where(o => o.Id == order.Id)
                .Select(o => (ProductionOrderStatus?)o.Status)
                .FirstOrDefaultAsync(cancellationToken);

            if (liveStatus == ProductionOrderStatus.Cancelled)
                throw new DomainException($"Production order {order.OrderNumber} is already cancelled.");
            if (liveStatus is null)
                throw new NotFoundException("ProductionOrder", order.Id);

            // Warehouse guard: every raw warehouse that will receive a compensating IN row must still be usable.
            var outstandingByOrder2 = new Dictionary<Guid, Dictionary<(Guid MessageId, Guid ItemId), (decimal Kg, decimal Meter)>>();
            foreach (var oid in orderIds)
            {
                var st = await _db.ProductionOrders.AsNoTracking()
                    .Where(o => o.Id == oid).Select(o => o.Status).FirstOrDefaultAsync(cancellationToken);
                if (st == ProductionOrderStatus.Cancelled) continue;
                outstandingByOrder2[oid] = await ProductionOrderIssueLedger.GetOutstandingIssuePerLotAsync(_db, oid, cancellationToken);
            }

            // refresh messages under lock for warehouse ids
            var allMsgIds = outstandingByOrder2.Values
                .SelectMany(d => d.Keys.Select(k => k.MessageId)).Distinct().ToList();
            var msgMap = allMsgIds.Count == 0
                ? new Dictionary<Guid, RawMessage>()
                : await _db.RawMessages.AsNoTracking()
                    .Where(m => allMsgIds.Contains(m.Id))
                    .ToDictionaryAsync(m => m.Id, cancellationToken);

            foreach (var d in outstandingByOrder2.Values)
            {
                foreach (var lot in d.Where(l => l.Value.Kg > 0 || l.Value.Meter > 0))
                {
                    if (!msgMap.TryGetValue(lot.Key.MessageId, out var m)) continue;
                    await WarehouseGuard.EnsureUsableForNewMovementAsync(
                        _db, m.WarehouseId, cancellationToken, "to reverse outstanding raw material back into it");
                }
            }

            // Invoice barrier re-check under lock.
            await EnsureNoInvoicedDeliveryAsync(_db, orderIds, cancellationToken);

            var unwound = await RawReceiptConsumptionReversal.ReverseAsync(
                _db, orderIds, request.Reason, _currentUser.UserName, postingDate, cancellationToken);

            await _db.SaveChangesAsync(cancellationToken);
        }

        return await GetProductionOrderByIdQueryHandler.LoadDtoAsync(_db, order.Id, cancellationToken);
    }

    private static async Task<List<Guid>> DiscoverOrderIdsAsync(IApplicationDbContext db, Guid rootId, CancellationToken cancellationToken)
    {
        var result = new List<Guid> { rootId };
        var seen = new HashSet<Guid>(result);
        var queue = new Queue<Guid>(result);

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
                {
                    result.Add(child);
                    queue.Enqueue(child);
                }
            }
        }

        return result;
    }

    private static async Task EnsureNoInvoicedDeliveryAsync(IApplicationDbContext db, IReadOnlyCollection<Guid> orderIds, CancellationToken cancellationToken)
    {
        var deliveryIds = await db.DeliveryLines.AsNoTracking()
            .Where(l => orderIds.Contains(l.ProductionOrderId))
            .Select(l => l.DeliveryId)
            .Distinct()
            .ToListAsync(cancellationToken);

        var blocking = new List<string>();

        if (deliveryIds.Count > 0)
        {
            var invoicedDeliveries = await db.Invoices.AsNoTracking()
                .Where(i => i.DeliveryId != null && deliveryIds.Contains(i.DeliveryId.Value)
                    && i.Status != InvoiceStatus.Cancelled)
                .Select(i => i.InvoiceNumber)
                .ToListAsync(cancellationToken);
            blocking.AddRange(invoicedDeliveries);
        }

        var invoicedOrders = await db.Invoices.AsNoTracking()
            .Where(i => i.Lines.Any(l => l.ProductionOrderId != null && orderIds.Contains(l.ProductionOrderId.Value))
                && i.Status != InvoiceStatus.Cancelled)
            .Select(i => i.InvoiceNumber)
            .ToListAsync(cancellationToken);
        blocking.AddRange(invoicedOrders);

        if (blocking.Count > 0)
            throw new DomainException(
                $"Production order cannot be reversed: issued invoice(s) reference it or its deliveries ({string.Join(", ", blocking.Distinct())}). Cancel those invoices first.");
    }
}
