using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.Common.Services;
using DyeHouseERP.Application.StockAdjustments.DTOs;
using DyeHouseERP.Domain.Common;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.StockAdjustments.Commands;

/// <summary>
/// Cancels a posted stock adjustment (spec section 16).
///
/// The adjustment document is immutable once posted - its before/after figures stay
/// exactly as they were recorded - so a wrong adjustment is corrected by cancelling
/// it: the document is flipped to Cancelled and the opposite ledger movement is
/// appended, referencing the original row. Balances are never edited in place, and
/// the history keeps both the mistake and its reversal.
///
/// As with every other stock correction in this system, only a second cancellation
/// is refused. There is no guard on how much has since been consumed: reversing an
/// Increase takes the quantity back out, reversing a Decrease puts it back, and the
/// ledger - not a stored balance - is what the reports read.
/// </summary>
public record CancelStockAdjustmentCommand(Guid Id, string Reason) : IRequest<StockAdjustmentDto>;

public class CancelStockAdjustmentCommandValidator : AbstractValidator<CancelStockAdjustmentCommand>
{
    public CancelStockAdjustmentCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(1000);
    }
}

public class CancelStockAdjustmentCommandHandler : IRequestHandler<CancelStockAdjustmentCommand, StockAdjustmentDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTime _clock;
    private readonly IPeriodCloseService _periodClose;
    private readonly IAllocationLockService _stockLock;

    public CancelStockAdjustmentCommandHandler(
        IApplicationDbContext db, ICurrentUserService currentUser, IDateTime clock,
        IPeriodCloseService periodClose, IAllocationLockService stockLock)
    {
        _db = db;
        _currentUser = currentUser;
        _clock = clock;
        _periodClose = periodClose;
        _stockLock = stockLock;
    }

    public async Task<StockAdjustmentDto> Handle(CancelStockAdjustmentCommand request, CancellationToken cancellationToken)
    {
        var postingDate = _clock.UtcNow;
        await using var periodGuard = await _periodClose.BeginPostingAsync(postingDate, cancellationToken);

        var snapshot = await _db.StockAdjustments.AsNoTracking()
            .FirstOrDefaultAsync(a => a.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("StockAdjustment", request.Id);

        if (snapshot.IsCancelled)
            throw new DomainException("This stock adjustment is already cancelled.");

        // The reversal is a new movement, so the warehouse must still accept one; this is
        // checked before the document is touched so a refusal changes nothing.
        await WarehouseGuard.EnsureWarehouseKindForNewMovementAsync(
            _db, snapshot.WarehouseId, WarehouseKind.RawMaterial, cancellationToken,
            "to reverse this stock adjustment");

        await using (await _stockLock.AcquireAsync(
            StockLockKey.RawLot(snapshot.WarehouseId, snapshot.ItemId, snapshot.CustomerId, snapshot.RawMessageId),
            cancellationToken))
        {
            var adjustment = await _db.StockAdjustments.FirstOrDefaultAsync(a => a.Id == request.Id, cancellationToken)
                ?? throw new NotFoundException("StockAdjustment", request.Id);

            if (adjustment.IsCancelled)
                throw new DomainException("This stock adjustment is already cancelled.");

            var originalRows = await _db.InventoryTransactions.AsNoTracking()
                .Where(t => t.SourceDocumentType == DocumentType.StockAdjustment && t.SourceDocumentId == adjustment.Id)
                .ToListAsync(cancellationToken);

            if (originalRows.Count > 0)
            {
                foreach (var row in originalRows)
                {
                    _db.InventoryTransactions.Add(new InventoryTransaction(
                        row.SourceDocumentType, row.SourceDocumentNumber, row.SourceDocumentId,
                        postingDate, row.WarehouseId, row.CustomerId, row.ItemId,
                        row.RawMessageId, row.ProductionOrderId, row.QuantityKg, row.QuantityMeter,
                        row.Direction == TransactionDirection.In ? TransactionDirection.Out : TransactionDirection.In,
                        _currentUser.UserName, row.Id));
                }
            }
            else
            {
                // Legacy adjustment whose ledger row carries no document id: rebuild the
                // opposite movement from the document itself.
                _db.InventoryTransactions.Add(new InventoryTransaction(
                    DocumentType.StockAdjustment, adjustment.AdjustmentNumber, adjustment.Id, postingDate,
                    adjustment.WarehouseId, adjustment.CustomerId, adjustment.ItemId,
                    adjustment.RawMessageId, null,
                    adjustment.AdjustmentQuantityKg, adjustment.AdjustmentQuantityMeter,
                    adjustment.Type == AdjustmentType.Increase ? TransactionDirection.Out : TransactionDirection.In,
                    _currentUser.UserName));
            }

            adjustment.Cancel(request.Reason, _currentUser.UserName);

            await _db.SaveChangesAsync(cancellationToken);

            var customer = await _db.Customers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == adjustment.CustomerId, cancellationToken);
            var item = await _db.Items.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == adjustment.ItemId, cancellationToken);
            var message = await _db.RawMessages.AsNoTracking()
                .FirstOrDefaultAsync(m => m.Id == adjustment.RawMessageId, cancellationToken);

            return new StockAdjustmentDto
            {
                Id = adjustment.Id,
                AdjustmentNumber = adjustment.AdjustmentNumber,
                AdjustmentDate = adjustment.AdjustmentDate,
                CustomerId = adjustment.CustomerId,
                CustomerCode = customer?.Code ?? string.Empty,
                CustomerName = customer?.Name ?? string.Empty,
                ItemId = adjustment.ItemId,
                ItemCode = item?.Code ?? string.Empty,
                ItemName = item?.Name ?? string.Empty,
                RawMessageId = adjustment.RawMessageId,
                MessageNumber = message?.MessageNumber ?? string.Empty,
                Type = adjustment.Type,
                QuantityBeforeKg = adjustment.QuantityBeforeKg,
                QuantityBeforeMeter = adjustment.QuantityBeforeMeter,
                AdjustmentQuantityKg = adjustment.AdjustmentQuantityKg,
                AdjustmentQuantityMeter = adjustment.AdjustmentQuantityMeter,
                QuantityAfterKg = adjustment.QuantityAfterKg,
                QuantityAfterMeter = adjustment.QuantityAfterMeter,
                Reason = adjustment.Reason,
                Notes = adjustment.Notes,
                ApprovedBy = adjustment.ApprovedBy,
                CreatedBy = adjustment.CreatedBy,
                CreatedAtUtc = adjustment.CreatedAtUtc,
                IsCancelled = adjustment.IsCancelled,
                CancellationReason = adjustment.CancellationReason,
                CancelledBy = adjustment.CancelledBy,
                CancelledAtUtc = adjustment.CancelledAtUtc
            };
        }
    }
}
