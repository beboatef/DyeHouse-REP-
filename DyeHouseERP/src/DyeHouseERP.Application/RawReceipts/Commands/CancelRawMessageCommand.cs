using System.Text.Json;
using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.Common.Services;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.RawReceipts.Commands;

/// <summary>
/// Cancels a raw receipt message that was entered in error - the wrong customer, the
/// wrong item or the wrong warehouse (spec sections 10-11 and 49).
///
/// A raw receipt is a POSTED stock document with no draft state, so its correction is a
/// cancellation, never an edit and never a delete:
///   * the document and its original IN ledger rows are preserved,
///   * the stock it brought in is reversed with an equal-and-opposite OUT row per line,
///   * the receipt keeps who cancelled it, when and why,
///   * balances are never edited in place, and a second cancellation is refused.
///
/// A Job Order that consumed the material is no longer a wall in front of the cancellation:
/// the handler unwinds the chain automatically, from the customer back to the raw warehouse -
/// deliveries, ready goods (including the separates lot), the order's stage progress and its
/// outstanding raw issue - and cancels the receipt in the same save (see
/// <see cref="RawReceiptConsumptionReversal"/>). Nothing is deleted, every step is the same
/// append-only reversal the individual screens already use.
///
/// Safety gate: the reversal is only unambiguous once the whole lot is accounted for. The handler
/// therefore refuses - before touching anything - when the live balance plus what the dependent
/// orders still hold is NOT the quantity the receipt actually accepted, i.e. material left the lot
/// through a document outside that chain (a transfer, a sale, an external release, an adjustment).
/// The refusal states exactly what stands in the way rather than guessing a business rule.
/// </summary>
public record CancelRawMessageCommand(Guid Id, string Reason) : IRequest<Unit>;

public class CancelRawMessageCommandValidator : AbstractValidator<CancelRawMessageCommand>
{
    public CancelRawMessageCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Reason)
            .NotEmpty().WithMessage("A cancellation reason is required - it is part of the audit trail.")
            .MaximumLength(1000);
    }
}

public class CancelRawMessageCommandHandler : IRequestHandler<CancelRawMessageCommand, Unit>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTime _clock;
    private readonly IPeriodCloseService _periodClose;
    private readonly IAllocationLockService _stockLock;

    public CancelRawMessageCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser, IDateTime clock,
        IPeriodCloseService periodClose, IAllocationLockService stockLock)
    {
        _db = db; _currentUser = currentUser; _clock = clock; _periodClose = periodClose; _stockLock = stockLock;
    }

    public async Task<Unit> Handle(CancelRawMessageCommand request, CancellationToken cancellationToken)
    {
        // The reversal row is dated today (spec section 43), so only a period covering today blocks it.
        var postingDate = _clock.UtcNow;
        await using var periodGuard = await _periodClose.BeginPostingAsync(postingDate, cancellationToken);

        var snapshot = await _db.RawMessages.AsNoTracking()
            .Include(m => m.Lines)
            .FirstOrDefaultAsync(m => m.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("RawMessage", request.Id);

        if (snapshot.IsCancelled)
            throw new DomainException($"Raw receipt {snapshot.MessageNumber} is already cancelled.");

        // 1. A receipt held by a Job Order is not refused any more: the order is unwound first
        //    (deliveries, ready goods, separates, stage progress and its raw issue), because a
        //    cancellation that asks the operator to reverse five documents by hand is a broken
        //    workflow. Every step is an append-only reversal and all of it lands in this one save.
        var dependentOrderIds = await RawReceiptConsumptionReversal.DiscoverOrderIdsAsync(
            _db, snapshot.Id, cancellationToken);

        // The reversal posts a new OUT row, so the warehouse must still accept movements.
        await WarehouseGuard.EnsureUsableForNewMovementAsync(
            _db, snapshot.WarehouseId, cancellationToken, "to reverse its stock movements");

        // H6: the reversal and any concurrent allocation/issue share the same lot locks, so a
        // receipt can never be cancelled on a balance another session has already spent. The
        // ready-goods lots of every order being unwound are locked with the exact key shape the
        // delivery and ready-goods paths use, so a delivery cannot interleave with its reversal.
        var lockKeys = snapshot.Lines
            .Select(l => StockLockKey.RawLot(snapshot.WarehouseId, l.ItemId, snapshot.CustomerId, snapshot.Id))
            .Distinct()
            .ToList();

        if (dependentOrderIds.Count > 0)
        {
            var dependentOrders = await _db.ProductionOrders.AsNoTracking()
                .Where(o => dependentOrderIds.Contains(o.Id))
                .Select(o => new { o.Id, o.ItemId })
                .ToListAsync(cancellationToken);

            lockKeys.AddRange(dependentOrders.Select(o => StockLockKey.ReadyLot(o.ItemId, o.Id)));
            lockKeys = lockKeys.Distinct().ToList();
        }

        await using (await _stockLock.AcquireManyAsync(lockKeys, cancellationToken))
        {
            var message = await _db.RawMessages.Include(m => m.Lines)
                .FirstOrDefaultAsync(m => m.Id == request.Id, cancellationToken)
                ?? throw new NotFoundException("RawMessage", request.Id);

            if (message.IsCancelled)
                throw new DomainException($"Raw receipt {message.MessageNumber} is already cancelled.");

            // What the unwinding job orders give back to this receipt's lots. Previewed BEFORE any
            // row is written, so a receipt that still cannot be reversed is refused with nothing
            // posted - not refused after its orders were already unwound.
            var rawReturnPreview = await RawReceiptConsumptionReversal.PreviewRawReturnAsync(
                _db, dependentOrderIds, cancellationToken);

            // Read under the lock, then compare each line's live balance plus what the dependent
            // orders still hold with what the receipt actually accepted. Equality means the whole
            // lot is accounted for - only then is the reversal of the receipt unambiguous.
            var reversals = new List<InventoryTransaction>();
            foreach (var line in message.Lines)
            {
                var rows = await _db.InventoryTransactions.AsNoTracking()
                    .Where(t => t.RawMessageId == message.Id && t.ItemId == line.ItemId &&
                        t.CustomerId == message.CustomerId && t.WarehouseId == message.WarehouseId)
                    .Select(t => new { t.Id, t.QuantityKg, t.QuantityMeter, t.Direction, t.SourceDocumentType })
                    .ToListAsync(cancellationToken);

                var persistedIds = rows.Select(t => t.Id).ToHashSet();
                var pending = _db.InventoryTransactions.Local
                    .Where(t => t.RawMessageId == message.Id && t.ItemId == line.ItemId &&
                        t.CustomerId == message.CustomerId && t.WarehouseId == message.WarehouseId &&
                        !persistedIds.Contains(t.Id))
                    .ToList();

                var remainingKg = rows.Sum(t => (t.QuantityKg ?? 0m) * (int)t.Direction)
                    + pending.Sum(t => (t.QuantityKg ?? 0m) * (int)t.Direction);
                var remainingMeter = rows.Sum(t => (t.QuantityMeter ?? 0m) * (int)t.Direction)
                    + pending.Sum(t => (t.QuantityMeter ?? 0m) * (int)t.Direction);

                var acceptedKg = line.AcceptedQuantityKg ?? 0m;
                var acceptedMeter = line.AcceptedQuantityMeter ?? 0m;

                // The dependent orders are about to return what they still hold from this lot, so
                // the balance they will leave behind is what must match the accepted quantity.
                var released = rawReturnPreview.GetValueOrDefault((message.Id, line.ItemId));
                var settledKg = remainingKg + released.Kg;
                var settledMeter = remainingMeter + released.Meter;

                if (settledKg != acceptedKg || settledMeter != acceptedMeter)
                {
                    var consumers = rows.Where(t => t.Direction == TransactionDirection.Out)
                        .Select(t => t.SourceDocumentType)
                        .Distinct()
                        .Where(t => t != DocumentType.RawReceiptMessage)
                        .Select(t => t.ToString())
                        .ToList();

                    throw new DomainException(
                        $"Raw receipt {message.MessageNumber} cannot be cancelled: material from it has already " +
                        $"left the lot. Remaining balance is {remainingKg} KG / {remainingMeter} M, the related " +
                        $"Job Orders still hold {released.Kg} KG / {released.Meter} M, and the receipt accepted " +
                        $"{acceptedKg} KG / {acceptedMeter} M" +
                        (consumers.Count > 0 ? $" (used by: {string.Join(", ", consumers)})" : "") +
                        ". Reverse that consuming document first, then cancel the receipt.");
                }

                if (acceptedKg == 0m && acceptedMeter == 0m)
                    continue;

                // The compensating row references the receipt's own IN row for each line, so the
                // reversal is traceable to the movement it reverses (spec section 18).
                var original = rows.FirstOrDefault(t => t.Direction == TransactionDirection.In &&
                    t.SourceDocumentType == DocumentType.RawReceiptMessage);

                reversals.Add(new InventoryTransaction(
                    DocumentType.RawReceiptMessage, message.MessageNumber, message.Id, postingDate,
                    message.WarehouseId, message.CustomerId, line.ItemId,
                    rawMessageId: message.Id, productionOrderId: null,
                    quantityKg: acceptedKg > 0m ? acceptedKg : null,
                    quantityMeter: acceptedMeter > 0m ? acceptedMeter : null,
                    direction: TransactionDirection.Out,
                    createdBy: _currentUser.UserName,
                    reversesTransactionId: original?.Id));
            }

            // The chain is unwound from the customer back to the raw warehouse, and the receipt is
            // reversed in the same unit of work: a cancellation can never leave production half-undone.
            var unwound = await RawReceiptConsumptionReversal.ReverseAsync(
                _db, dependentOrderIds, request.Reason, _currentUser.UserName, postingDate, cancellationToken);

            message.Cancel(request.Reason, _currentUser.UserName);

            foreach (var reversal in reversals)
                _db.InventoryTransactions.Add(reversal);

            _db.AuditLogEntries.Add(new AuditLogEntry(
                postingDate, _currentUser.UserName, "Cancel", "RawMessage", message.Id.ToString(),
                JsonSerializer.Serialize(new { status = RawMessageStatus.Open.ToString() }),
                JsonSerializer.Serialize(new
                {
                    status = RawMessageStatus.Cancelled.ToString(),
                    reversedLines = reversals.Count,
                    warehouseId = message.WarehouseId,
                    reversedOrders = unwound.ReversedOrders,
                    reversedDeliveries = unwound.ReversedDeliveries,
                    reversedReadyGoodsTransfers = unwound.ReversedReadyGoodsTransfers,
                    releasedSeparates = unwound.ReleasedSeparates,
                    returnedToReceiptKg = unwound.ReturnedKg,
                    returnedToReceiptMeter = unwound.ReturnedMeter
                }),
                ipAddress: null,
                reason: request.Reason));

            await _db.SaveChangesAsync(cancellationToken);
        }

        return Unit.Value;
    }
}
