using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Application.Materials.DTOs;
using DyeHouseERP.Application.Materials.Queries;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.Materials.Commands;

/// <summary>
/// Edits a material/chemical master record (spec sections 23 + 27).
///
/// Only descriptive and costing fields are editable: the CODE is the key every
/// document and every ledger row already refers to, and the KIND decides which
/// store the material's movements were classified into, so neither is offered
/// here - the domain refuses a kind change outright.
/// </summary>
public record UpdateMaterialCommand(
    Guid Id, string Name, decimal PurchasePrice, decimal? ReorderLevel) : IRequest<MaterialDto>;

public class UpdateMaterialCommandValidator : AbstractValidator<UpdateMaterialCommand>
{
    public UpdateMaterialCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.Name).NotEmpty().MaximumLength(200);
        RuleFor(x => x.PurchasePrice).GreaterThanOrEqualTo(0);
        RuleFor(x => x.ReorderLevel).GreaterThanOrEqualTo(0).When(x => x.ReorderLevel is not null);
    }
}

public class UpdateMaterialCommandHandler : IRequestHandler<UpdateMaterialCommand, MaterialDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public UpdateMaterialCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<MaterialDto> Handle(UpdateMaterialCommand request, CancellationToken cancellationToken)
    {
        var material = await _db.Materials
            .FirstOrDefaultAsync(m => m.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("Material", request.Id);

        material.SetName(request.Name, _currentUser.UserName);
        material.SetPurchasePrice(request.PurchasePrice, _currentUser.UserName);
        // Null is meaningful here ("low-stock tracking not configured"), so it is
        // written through rather than treated as "leave unchanged".
        material.SetReorderLevel(request.ReorderLevel, _currentUser.UserName);

        await _db.SaveChangesAsync(cancellationToken);

        return await MaterialDtoLookup.GetAsync(_db, material.Id, cancellationToken);
    }
}

/// <summary>
/// Activates or deactivates a material. Deactivation is the delete substitute:
/// a material that documents and ledger rows already reference must stay
/// resolvable, so it is retired from the pickers instead of being removed.
/// </summary>
public record SetMaterialActiveCommand(Guid Id, bool IsActive) : IRequest<MaterialDto>;

public class SetMaterialActiveCommandValidator : AbstractValidator<SetMaterialActiveCommand>
{
    public SetMaterialActiveCommandValidator() => RuleFor(x => x.Id).NotEmpty();
}

public class SetMaterialActiveCommandHandler : IRequestHandler<SetMaterialActiveCommand, MaterialDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public SetMaterialActiveCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser)
    {
        _db = db;
        _currentUser = currentUser;
    }

    public async Task<MaterialDto> Handle(SetMaterialActiveCommand request, CancellationToken cancellationToken)
    {
        var material = await _db.Materials
            .FirstOrDefaultAsync(m => m.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("Material", request.Id);

        if (request.IsActive) material.Activate(_currentUser.UserName);
        else material.Deactivate(_currentUser.UserName);

        await _db.SaveChangesAsync(cancellationToken);

        return await MaterialDtoLookup.GetAsync(_db, material.Id, cancellationToken);
    }
}

/// <summary>
/// Reads one material directly, carrying the same live ledger balance the list
/// shows instead of re-running the whole list query for a single row.
/// </summary>
internal static class MaterialDtoLookup
{
    public static async Task<MaterialDto> GetAsync(IApplicationDbContext db, Guid id, CancellationToken cancellationToken)
    {
        var material = await db.Materials.AsNoTracking()
            .Where(m => m.Id == id)
            .Select(m => new MaterialDto
            {
                Id = m.Id, Code = m.Code, Name = m.Name, Unit = m.Unit,
                PurchasePrice = m.PurchasePrice, IsActive = m.IsActive, Kind = m.Kind,
                ReorderLevel = m.ReorderLevel
            })
            .FirstOrDefaultAsync(cancellationToken)
            ?? throw new NotFoundException("Material", id);

        var balance = await db.MaterialTransactions.AsNoTracking()
            .Where(t => t.MaterialId == id)
            .SumAsync(t => t.Direction == Domain.Enums.MaterialTransactionDirection.In ? t.Quantity : -t.Quantity, cancellationToken);

        material.CurrentBalance = balance;
        return material;
    }
}
