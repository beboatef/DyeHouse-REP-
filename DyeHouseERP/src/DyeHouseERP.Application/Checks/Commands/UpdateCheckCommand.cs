using DyeHouseERP.Application.Checks.DTOs;
using DyeHouseERP.Application.Checks.Queries;
using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.Checks.Commands;

/// <summary>
/// Corrects a check's descriptive data after registration (bank, amount, dates, issuer, reference,
/// notes). Refused once the instrument is final (cleared or cancelled) - the correction path for a
/// posted check is its cancellation plus re-registration. The check's movement history is never
/// rewritten; only the instrument's master data is corrected.
/// </summary>
public record UpdateCheckCommand(
    Guid Id,
    string CheckNumber,
    string BankName,
    decimal Amount,
    DateTime IssueDate,
    DateTime DueDate,
    string Issuer,
    string Currency = "EGP",
    string? BranchName = null,
    string? CustomerReference = null,
    string? Notes = null) : IRequest<CheckDto>;

public class UpdateCheckCommandValidator : AbstractValidator<UpdateCheckCommand>
{
    public UpdateCheckCommandValidator()
    {
        RuleFor(x => x.Id).NotEmpty();
        RuleFor(x => x.CheckNumber).NotEmpty().MaximumLength(50);
        RuleFor(x => x.BankName).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Issuer).NotEmpty().MaximumLength(200);
        RuleFor(x => x.Amount).GreaterThan(0);
    }
}

public class UpdateCheckCommandHandler : IRequestHandler<UpdateCheckCommand, CheckDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ICurrentUserService _currentUser;

    public UpdateCheckCommandHandler(IApplicationDbContext db, ICurrentUserService currentUser)
    {
        _db = db; _currentUser = currentUser;
    }

    public async Task<CheckDto> Handle(UpdateCheckCommand request, CancellationToken cancellationToken)
    {
        var entity = await _db.Checks.Include(c => c.Movements)
            .FirstOrDefaultAsync(c => c.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("Check", request.Id);

        entity.UpdateDetails(
            request.CheckNumber, request.BankName, request.BranchName, request.Amount,
            request.IssueDate, request.DueDate, request.Issuer, request.Currency,
            request.CustomerReference, request.Notes);

        await _db.SaveChangesAsync(cancellationToken);

        var list = await CheckDtoBuilder.BuildManyAsync(_db, new List<Check> { entity }, true, cancellationToken);
        return list[0];
    }
}
