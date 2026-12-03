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
/// One line of a raw receipt as the operator wants it to read now. <see cref="LineId"/>
/// identifies the line that already exists on the receipt - an edit never invents or
/// deletes a line, and every unit left empty is dropped from the line's measurement.
/// </summary>
public record RawMessageLineEditInput(
    Guid LineId,
    decimal? QuantityKg,
    decimal? QuantityMeter,
    int? PieceCount = null,
    string? Color = null,
    string? Notes = null);

/// <summary>
/// Edits a raw receipt that was already posted (spec sections 10-11).
///
/// A receipt is a stock posting with no draft state, so this is a CORRECTION and it is
/// built exactly like every other correction in the system:
///   * the receipt keeps its number, its original IN ledger rows and its history,
///   * the difference between the old and the new quantity is posted as ONE adjusting
///     ledger row per unit and per line (IN when the receipt grows, OUT when it shrinks),
///   * the customer, the warehouse and the item of a line are never changed - those are
///     the dimensions of the stock that was physically received, and moving them is a
///     transfer, not an edit,
///   * a reduction can never take a lot below zero: the rows are posted under the same
///     lot lock every allocation takes, and the refusal states how much is actually left.
///
/// The receipt date may be corrected too. Both the old and the new date must fall outside
/// a closed accounting period, because the receipt is what the warehouse balances and the
/// reports are dated by.
/// </summary>
public record UpdateRawMessageCommand(
    Guid Id,
    DateTime ReceiptDate,
    string? Notes,
    List<RawMessageLineEditInput> Lines) : IRequest<Unit>;

public class UpdateRawMessageCommandValidator : AbstractValidator<UpdateRawMessageCommand>
{
    public UpdateRawMessageCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.ReceiptDate).NotEmpty();
        RuleFor(x => x.Lines).NotEmpty().WithMessage("Send the receipt lines you want to save.");
        RuleForEach(x => x.Lines).ChildRules(line =>
        {
            line.RuleFor(l => l.LineId).NotEmpty();
            line.RuleFor(l => l.Color).MaximumLength(100);
            line.RuleFor(l => l)
                .Must(l => l.QuantityKg is > 0 || l.QuantityMeter is > 0)
                .WithMessage("Each line needs a KG quantity and/or a Meter quantity greater than zero.");
        });
    }
}

public class UpdateRawMessageCommandHandler : IRequestHandler<UpdateRawMessageCommand, Unit>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTime _clock;
    private readonly IPeriodCloseService _periodClose;
    private readonly IAllocationLockService _stockLock;
    private readonly IInventoryLedgerService _ledger;

    public UpdateRawMessageCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser, IDateTime clock,
        IPeriodCloseService periodClose, IAllocationLockService stockLock, IInventoryLedgerService ledger)
    {
        _db = db; _currentUser = currentUser; _clock = clock;
        _periodClose = periodClose; _stockLock = stockLock; _ledger = ledger;
    }

    public async Task<Unit> Handle(UpdateRawMessageCommand request, CancellationToken cancellationToken)
    {
        // The adjusting rows are dated today, so today's period must be open...
        var postingDate = _clock.UtcNow;
        await using var periodGuard = await _periodClose.BeginPostingAsync(postingDate, cancellationToken);

        var snapshot = await _db.RawMessages.AsNoTracking()
            .Include(m => m.Lines)
            .FirstOrDefaultAsync(m => m.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("RawMessage", request.Id);

        if (snapshot.IsCancelled)
            throw new DomainException(
                $"Raw receipt {snapshot.MessageNumber} is cancelled - a cancelled receipt is never edited.");

        // ...and so must the receipt date the document is (re)dated by.
        if (request.ReceiptDate.Date != snapshot.ReceiptDate.Date)
        {
            await using var receiptPeriodGuard = await _periodClose.BeginPostingAsync(request.ReceiptDate, cancellationToken);
        }

        var linesById = snapshot.Lines.ToDictionary(l => l.Id);
        foreach (var input in request.Lines)
        {
            if (!linesById.ContainsKey(input.LineId))
                throw new DomainException(
                    $"Line '{input.LineId}' does not belong to raw receipt {snapshot.MessageNumber}.");
        }

        // The warehouse must still accept stock rows: a correction posts one.
        await WarehouseGuard.EnsureUsableForNewMovementAsync(
            _db, snapshot.WarehouseId, cancellationToken, "to correct its stock movements");

        // Spec section 5: an edited line may only use the units its item is configured for.
        await ItemUnitGuard.EnsureValidQuantitiesAsync(
            _db,
            request.Lines.Select(l => (linesById[l.LineId].ItemId, l.QuantityKg, l.QuantityMeter)),
            cancellationToken, "on this raw receipt correction");

        var lockKeys = snapshot.Lines
            .Select(l => StockLockKey.RawLot(snapshot.WarehouseId, l.ItemId, snapshot.CustomerId, snapshot.Id))
            .Distinct()
            .ToList();

        await using (await _stockLock.AcquireManyAsync(lockKeys, cancellationToken))
        {
            var message = await _db.RawMessages.Include(m => m.Lines)
                .FirstOrDefaultAsync(m => m.Id == request.Id, cancellationToken)
                ?? throw new NotFoundException("RawMessage", request.Id);

            if (message.IsCancelled)
                throw new DomainException(
                    $"Raw receipt {message.MessageNumber} is cancelled - a cancelled receipt is never edited.");

            message.UpdateDetails(request.ReceiptDate, request.Notes);

            // The deltas are worked out per item first, because two lines of the same item
            // share one lot balance and a single line's delta alone cannot prove the lot
            // stays non-negative.
            var deltas = new Dictionary<Guid, (decimal Kg, decimal Meter)>();
            var perLine = new List<(RawMessageLine Line, decimal? Kg, decimal? Meter)>();

            foreach (var input in request.Lines)
            {
                var line = message.Lines.FirstOrDefault(l => l.Id == input.LineId)
                    ?? throw new DomainException(
                        $"Line '{input.LineId}' does not belong to raw receipt {message.MessageNumber}.");

                var (deltaKg, deltaMeter) = line.Update(
                    input.QuantityKg, input.QuantityMeter, input.PieceCount, input.Color, input.Notes);

                perLine.Add((line, deltaKg, deltaMeter));

                var current = deltas.GetValueOrDefault(line.ItemId);
                deltas[line.ItemId] = (current.Kg + (deltaKg ?? 0m), current.Meter + (deltaMeter ?? 0m));
            }

            // The status describes the WHOLE receipt, so every item it carries is measured - not
            // only the items whose lines were sent. Reading just the edited lines would mark a
            // receipt Depleted while another of its lines still holds stock.
            var hasRemaining = false;
            foreach (var itemId in message.Lines.Select(l => l.ItemId).Distinct())
            {
                var delta = deltas.GetValueOrDefault(itemId);
                var (balanceKg, balanceMeter) = await _ledger.GetCustomerBalanceAsync(
                    message.Id, itemId, message.CustomerId, message.WarehouseId, cancellationToken);

                if (balanceKg + delta.Kg < 0)
                    throw new DomainException(
                        $"Item on receipt {message.MessageNumber} has only {balanceKg} KG left - " +
                        $"the reduction of {Math.Abs(delta.Kg)} KG would take the lot below zero. " +
                        "Reduce it by the remaining quantity or reverse the document that consumed it.");

                if (balanceMeter + delta.Meter < 0)
                    throw new DomainException(
                        $"Item on receipt {message.MessageNumber} has only {balanceMeter} Meter left - " +
                        $"the reduction of {Math.Abs(delta.Meter)} Meter would take the lot below zero. " +
                        "Reduce it by the remaining quantity or reverse the document that consumed it.");

                if (balanceKg + delta.Kg > 0 || balanceMeter + delta.Meter > 0) hasRemaining = true;
            }

            // One adjusting row per line and per unit - never a rewrite of the original IN rows.
            foreach (var (line, deltaKg, deltaMeter) in perLine)
            {
                if (deltaKg is > 0 || deltaMeter is > 0)
                    _db.InventoryTransactions.Add(new InventoryTransaction(
                        DocumentType.RawReceiptMessage, message.MessageNumber, message.Id,
                        postingDate, message.WarehouseId, message.CustomerId, line.ItemId,
                        rawMessageId: message.Id, productionOrderId: null,
                        quantityKg: deltaKg is > 0 ? deltaKg : null,
                        quantityMeter: deltaMeter is > 0 ? deltaMeter : null,
                        direction: TransactionDirection.In, createdBy: _currentUser.UserName));

                if (deltaKg is < 0 || deltaMeter is < 0)
                    _db.InventoryTransactions.Add(new InventoryTransaction(
                        DocumentType.RawReceiptMessage, message.MessageNumber, message.Id,
                        postingDate, message.WarehouseId, message.CustomerId, line.ItemId,
                        rawMessageId: message.Id, productionOrderId: null,
                        quantityKg: deltaKg is < 0 ? Math.Abs(deltaKg.Value) : null,
                        quantityMeter: deltaMeter is < 0 ? Math.Abs(deltaMeter.Value) : null,
                        direction: TransactionDirection.Out, createdBy: _currentUser.UserName));
            }

            // A receipt that grows back from Depleted becomes allocatable again, so the
            // status is re-derived from the live balances rather than left stale.
            // "Used" means material actually left this lot through a DOWNSTREAM document
            // (a transfer, sale, release, production issue, ...). The adjusting OUT rows this
            // very command posts are corrections of the receipt's own quantity, not consumption,
            // so they must never flip the receipt to PartiallyUsed/Depleted on their own.
            var used = await _db.RawAllocations.AnyAsync(a => a.RawMessageId == message.Id, cancellationToken)
                || await _db.InventoryTransactions.AnyAsync(t => t.RawMessageId == message.Id
                    && t.Direction == TransactionDirection.Out
                    && t.SourceDocumentType != DocumentType.RawReceiptMessage, cancellationToken);

            message.RecalculateStatus(hasRemaining, used);

            await _db.SaveChangesAsync(cancellationToken);
        }

        return Unit.Value;
    }
}
