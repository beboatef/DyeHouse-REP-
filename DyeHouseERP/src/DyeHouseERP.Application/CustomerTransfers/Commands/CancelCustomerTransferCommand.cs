using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.Common.Services;
using DyeHouseERP.Application.CustomerTransfers.DTOs;
using DyeHouseERP.Domain.Common;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.CustomerTransfers.Commands;

/// <summary>
/// Cancels a posted customer-to-customer transfer (spec section 15).
///
/// A transfer is a posted stock document, so it is never deleted and never edited
/// in place: the document is flipped to Cancelled and BOTH legs it posted are
/// reversed with new, equal-and-opposite ledger rows that reference the originals.
/// The net effect on the lot's total quantity is exactly zero again, while the
/// ownership history keeps the transfer, its reason, its cancellation and the
/// reversal - which is what the lists, reports and stock traceability read.
///
/// There is deliberately no "the receiver has already used the material" gate:
/// reversing the transfer puts the quantity back on the sender and takes it off
/// the receiver, which is the correct accounting for a correction. The movement
/// is posted inside the same stock locks the create path takes, so a concurrent
/// movement cannot interleave with the reversal.
/// </summary>
public record CancelCustomerTransferCommand(Guid Id, string Reason) : IRequest<CustomerTransferDto>;

public class CancelCustomerTransferCommandValidator : AbstractValidator<CancelCustomerTransferCommand>
{
    public CancelCustomerTransferCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Reason).NotEmpty().MaximumLength(1000);
    }
}

public class CancelCustomerTransferCommandHandler : IRequestHandler<CancelCustomerTransferCommand, CustomerTransferDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTime _clock;
    private readonly IPeriodCloseService _periodClose;
    private readonly IAllocationLockService _stockLock;

    public CancelCustomerTransferCommandHandler(
        IApplicationDbContext db, ICurrentUserService currentUser, IDateTime clock,
        IPeriodCloseService periodClose, IAllocationLockService stockLock)
    {
        _db = db;
        _currentUser = currentUser;
        _clock = clock;
        _periodClose = periodClose;
        _stockLock = stockLock;
    }

    public async Task<CustomerTransferDto> Handle(CancelCustomerTransferCommand request, CancellationToken cancellationToken)
    {
        // The reversal is dated today, so only a period covering today can block it:
        // a transfer posted last month must still be cancellable (spec section 43).
        var postingDate = _clock.UtcNow;
        await using var periodGuard = await _periodClose.BeginPostingAsync(postingDate, cancellationToken);

        var snapshot = await _db.CustomerTransfers.AsNoTracking()
            .FirstOrDefaultAsync(t => t.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("CustomerTransfer", request.Id);

        if (snapshot.IsCancelled)
            throw new DomainException("This customer transfer is already cancelled.");

        var message = await _db.RawMessages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.Id == snapshot.RawMessageId, cancellationToken)
            ?? throw new NotFoundException("RawMessage", snapshot.RawMessageId);

        // The reversal rows are new movements against the lot's warehouse, so the same
        // guard the create path uses applies - and it runs BEFORE anything is touched,
        // so a refusal leaves both the document and the ledger exactly as they were.
        await WarehouseGuard.EnsureWarehouseKindForNewMovementAsync(
            _db, message.WarehouseId, WarehouseKind.RawMaterial, cancellationToken,
            "to reverse this customer transfer");

        // Same two ownership locks the create path takes (sender and receiver).
        await using (await _stockLock.AcquireManyAsync(new[]
        {
            StockLockKey.RawLot(message.WarehouseId, snapshot.ItemId, snapshot.FromCustomerId, message.Id),
            StockLockKey.RawLot(message.WarehouseId, snapshot.ItemId, snapshot.ToCustomerId, message.Id)
        }, cancellationToken))
        {
            var transfer = await _db.CustomerTransfers.FirstOrDefaultAsync(t => t.Id == request.Id, cancellationToken)
                ?? throw new NotFoundException("CustomerTransfer", request.Id);

            // Re-checked inside the lock: two concurrent cancellations must post the
            // reversal once, not twice.
            if (transfer.IsCancelled)
                throw new DomainException("This customer transfer is already cancelled.");

            var originalRows = await _db.InventoryTransactions.AsNoTracking()
                .Where(t => t.SourceDocumentType == DocumentType.CustomerTransfer && t.SourceDocumentId == transfer.Id)
                .ToListAsync(cancellationToken);

            if (originalRows.Count > 0)
            {
                // Reverse exactly what was posted, row by row, so the reversal references
                // the original movement and traceability points both ways.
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
                // Legacy rows posted before the document id was carried on the ledger row:
                // rebuild the pair from the document itself (OUT of the receiver, IN to the sender).
                _db.InventoryTransactions.Add(new InventoryTransaction(
                    DocumentType.CustomerTransfer, transfer.TransferNumber, transfer.Id, postingDate,
                    message.WarehouseId, transfer.ToCustomerId, transfer.ItemId,
                    transfer.RawMessageId, null, transfer.QuantityKg, transfer.QuantityMeter,
                    TransactionDirection.Out, _currentUser.UserName));

                _db.InventoryTransactions.Add(new InventoryTransaction(
                    DocumentType.CustomerTransfer, transfer.TransferNumber, transfer.Id, postingDate,
                    message.WarehouseId, transfer.FromCustomerId, transfer.ItemId,
                    transfer.RawMessageId, null, transfer.QuantityKg, transfer.QuantityMeter,
                    TransactionDirection.In, _currentUser.UserName));
            }

            transfer.Cancel(request.Reason, _currentUser.UserName);

            await _db.SaveChangesAsync(cancellationToken);

            var fromCustomer = await _db.Customers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == transfer.FromCustomerId, cancellationToken);
            var toCustomer = await _db.Customers.AsNoTracking()
                .FirstOrDefaultAsync(c => c.Id == transfer.ToCustomerId, cancellationToken);
            var item = await _db.Items.AsNoTracking()
                .FirstOrDefaultAsync(i => i.Id == transfer.ItemId, cancellationToken);

            return new CustomerTransferDto
            {
                Id = transfer.Id,
                TransferNumber = transfer.TransferNumber,
                TransferDate = transfer.TransferDate,
                FromCustomerId = transfer.FromCustomerId,
                FromCustomerCode = fromCustomer?.Code ?? string.Empty,
                FromCustomerName = fromCustomer?.Name ?? string.Empty,
                ToCustomerId = transfer.ToCustomerId,
                ToCustomerCode = toCustomer?.Code ?? string.Empty,
                ToCustomerName = toCustomer?.Name ?? string.Empty,
                RawMessageId = transfer.RawMessageId,
                MessageNumber = message.MessageNumber,
                ItemId = transfer.ItemId,
                ItemCode = item?.Code ?? string.Empty,
                ItemName = item?.Name ?? string.Empty,
                QuantityKg = transfer.QuantityKg,
                QuantityMeter = transfer.QuantityMeter,
                Reason = transfer.Reason,
                Notes = transfer.Notes,
                CreatedBy = transfer.CreatedBy,
                CreatedAtUtc = transfer.CreatedAtUtc,
                IsCancelled = transfer.IsCancelled,
                CancellationReason = transfer.CancellationReason,
                CancelledBy = transfer.CancelledBy,
                CancelledAtUtc = transfer.CancelledAtUtc
            };
        }
    }
}
