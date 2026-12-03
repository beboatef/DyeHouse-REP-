using System.Text.Json;
using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.Common.Services;
using DyeHouseERP.Application.CustomerReturns.DTOs;
using DyeHouseERP.Application.CustomerReturns.Queries;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.CustomerReturns.Commands;

/// <summary>
/// Edits a posted customer return's descriptive data and quantities (spec sections 32-33 + 49).
/// A return posts real IN ledger rows the moment it is created, so it is never rewritten:
/// descriptive fields are updated on the document, and quantity changes are posted as
/// compensating ledger rows (OUT for a shrink, IN for a grow) that reference the original rows.
/// The original IN rows stay untouched - append-only.
/// </summary>
public record UpdateCustomerReturnCommand(
    Guid Id,
    DateTime ReturnDate,
    string? Reason,
    string? Notes,
    string? ReferenceDocument,
    ReturnOwnership Ownership,
    List<UpdateCustomerReturnLineInput> Lines) : IRequest<CustomerReturnDto>;

public record UpdateCustomerReturnLineInput(
    Guid LineId,
    decimal? QuantityKg,
    decimal? QuantityMeter,
    string? Notes);

public class UpdateCustomerReturnCommandValidator : AbstractValidator<UpdateCustomerReturnCommand>
{
    public UpdateCustomerReturnCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Lines).NotNull().NotEmpty();
        RuleForEach(x => x.Lines).ChildRules(l =>
        {
            l.RuleFor(x => x.LineId).NotEmpty();
        });
    }
}

public class UpdateCustomerReturnCommandHandler : IRequestHandler<UpdateCustomerReturnCommand, CustomerReturnDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;
    private readonly IDateTime _clock;
    private readonly IPeriodCloseService _periodClose;
    private readonly IAllocationLockService _stockLock;

    public UpdateCustomerReturnCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser, IDateTime clock,
        IPeriodCloseService periodClose, IAllocationLockService stockLock)
    {
        _db = db; _currentUser = currentUser; _clock = clock; _periodClose = periodClose; _stockLock = stockLock;
    }

    public async Task<CustomerReturnDto> Handle(UpdateCustomerReturnCommand request, CancellationToken cancellationToken)
    {
        var postingDate = _clock.UtcNow;
        await using var periodGuard = await _periodClose.BeginPostingAsync(postingDate, cancellationToken);

        var snapshot = await _db.CustomerReturns.AsNoTracking()
            .Include(r => r.Lines)
            .FirstOrDefaultAsync(r => r.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("CustomerReturn", request.Id);

        if (snapshot.IsCancelled)
            throw new DomainException($"Customer return {snapshot.ReturnNumber} is cancelled - a cancelled return is never edited.");

        var lotIds = snapshot.Lines.Select(l => l.RawMessageId).Distinct().ToList();
        var lots = await _db.RawMessages.AsNoTracking()
            .Where(m => lotIds.Contains(m.Id))
            .Select(m => new { m.Id, m.WarehouseId, m.MessageNumber })
            .ToDictionaryAsync(m => m.Id, cancellationToken);

        foreach (var warehouseId in lots.Values.Select(l => l.WarehouseId).Distinct())
            await WarehouseGuard.EnsureUsableForNewMovementAsync(_db, warehouseId, cancellationToken, "to edit the return's stock movements");

        var lockKeys = snapshot.Lines
            .Where(l => lots.ContainsKey(l.RawMessageId))
            .Select(l => StockLockKey.RawLot(lots[l.RawMessageId].WarehouseId, l.ItemId, snapshot.CustomerId, l.RawMessageId))
            .Distinct()
            .ToList();

        await using (await _stockLock.AcquireManyAsync(lockKeys, cancellationToken))
        {
            var customerReturn = await _db.CustomerReturns.Include(r => r.Lines)
                .FirstOrDefaultAsync(r => r.Id == request.Id, cancellationToken)
                ?? throw new NotFoundException("CustomerReturn", request.Id);

            if (customerReturn.IsCancelled)
                throw new DomainException($"Customer return {customerReturn.ReturnNumber} is cancelled - a cancelled return is never edited.");

            customerReturn.UpdateDetails(request.ReturnDate, request.Reason, request.Notes, request.ReferenceDocument, request.Ownership);

            // Deltas per (raw lot, item) - two lines may share a lot.
            var deltas = new Dictionary<(Guid RawMessageId, Guid ItemId), (decimal Kg, decimal Meter)>();

            foreach (var input in request.Lines)
            {
                var line = customerReturn.Lines.FirstOrDefault(l => l.Id == input.LineId)
                    ?? throw new DomainException($"Line '{input.LineId}' does not belong to customer return {customerReturn.ReturnNumber}.");

                var (deltaKg, deltaMeter) = line.Update(input.QuantityKg, input.QuantityMeter, input.Notes);

                var key = (line.RawMessageId, line.ItemId);
                var current = deltas.GetValueOrDefault(key);
                deltas[key] = (current.Kg + (deltaKg ?? 0m), current.Meter + (deltaMeter ?? 0m));
            }

            // Lot-safety guard: a shrink must never drive a lot negative.
            foreach (var ((rawMessageId, itemId), delta) in deltas)
            {
                if (!lots.TryGetValue(rawMessageId, out var lot)) continue;

                var rows = await _db.InventoryTransactions.AsNoTracking()
                    .Where(t => t.RawMessageId == rawMessageId && t.ItemId == itemId &&
                        t.CustomerId == customerReturn.CustomerId && t.WarehouseId == lot.WarehouseId)
                    .Select(t => new { t.QuantityKg, t.QuantityMeter, t.Direction })
                    .ToListAsync(cancellationToken);

                var balanceKg = rows.Sum(t => (t.QuantityKg ?? 0m) * (int)t.Direction);
                var balanceMeter = rows.Sum(t => (t.QuantityMeter ?? 0m) * (int)t.Direction);

                if (delta.Kg < 0 && balanceKg + delta.Kg < 0)
                    throw new DomainException(
                        $"Customer return {customerReturn.ReturnNumber}: the reduction of {Math.Abs(delta.Kg)} KG would take lot " +
                        $"{lot.MessageNumber} below zero. Reverse the dependent document first.");
                if (delta.Meter < 0 && balanceMeter + delta.Meter < 0)
                    throw new DomainException(
                        $"Customer return {customerReturn.ReturnNumber}: the reduction of {Math.Abs(delta.Meter)} Meter would take lot " +
                        $"{lot.MessageNumber} below zero. Reverse the dependent document first.");
            }

            // Compensating rows - one per changed line, never a rewrite of the original IN rows.
            foreach (var input in request.Lines)
            {
                var line = customerReturn.Lines.First(l => l.Id == input.LineId);
                var snapLine = snapshot.Lines.First(l => l.Id == input.LineId);
                var dKg = (input.QuantityKg ?? 0m) - (snapLine.QuantityKg ?? 0m);
                var dMeter = (input.QuantityMeter ?? 0m) - (snapLine.QuantityMeter ?? 0m);

                if (dKg == 0m && dMeter == 0m) continue;

                if (!lots.TryGetValue(line.RawMessageId, out var lot)) continue;

                if (dKg != 0m)
                    _db.InventoryTransactions.Add(new InventoryTransaction(
                        DocumentType.CustomerReturn, customerReturn.ReturnNumber, customerReturn.Id, postingDate,
                        lot.WarehouseId, customerReturn.CustomerId, line.ItemId,
                        rawMessageId: line.RawMessageId, productionOrderId: line.ProductionOrderId,
                        quantityKg: Math.Abs(dKg),
                        quantityMeter: null,
                        direction: dKg > 0 ? TransactionDirection.In : TransactionDirection.Out,
                        createdBy: _currentUser.UserName));

                if (dMeter != 0m)
                    _db.InventoryTransactions.Add(new InventoryTransaction(
                        DocumentType.CustomerReturn, customerReturn.ReturnNumber, customerReturn.Id, postingDate,
                        lot.WarehouseId, customerReturn.CustomerId, line.ItemId,
                        rawMessageId: line.RawMessageId, productionOrderId: line.ProductionOrderId,
                        quantityKg: null,
                        quantityMeter: Math.Abs(dMeter),
                        direction: dMeter > 0 ? TransactionDirection.In : TransactionDirection.Out,
                        createdBy: _currentUser.UserName));
            }

            await _db.SaveChangesAsync(cancellationToken);
        }

        return await GetCustomerReturnsQueryHandler.LoadDtoAsync(_db, request.Id, cancellationToken);
    }
}
