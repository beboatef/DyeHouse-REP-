using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.CustomerTransfers.Commands;
using DyeHouseERP.Application.CustomerTransfers.DTOs;
using DyeHouseERP.Application.CustomerTransfers.Queries;
using DyeHouseERP.Application.StockAdjustments.Commands;
using DyeHouseERP.Application.StockAdjustments.DTOs;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using DyeHouseERP.Persistence;
using DyeHouseERP.Persistence.Services;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace DyeHouseERP.UnitTests;

/// <summary>
/// Customer-to-customer transfers and stock adjustments are posted stock documents:
/// there is no draft state, so a mistake can never be fixed by editing or deleting the
/// row. Both used to have NO correction path at all - a wrong transfer simply stayed on
/// the record forever. These tests pin the correction contract that now exists:
///
///   * cancelling posts the OPPOSITE ledger rows and never touches the originals,
///   * the document is kept and flipped to Cancelled (a second cancellation is refused),
///   * ownership and balances return exactly to where they were,
///   * a transfer's reversal puts the quantity back on the sender AND takes it off the
///     receiver,
///   * and the reason is mandatory.
/// </summary>
public class TransferAndAdjustmentCancellationTests
{
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public TransferAndAdjustmentCancellationTests()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"reversible-docs-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
    }

    private ApplicationDbContext NewDb() => new(_options);

    private static StubCurrentUser User() => new("tester");

    private static async Task<decimal> OwnerBalanceAsync(ApplicationDbContext db, RawMessage message, Item item, Customer owner)
    {
        var (kg, _) = await new InventoryLedgerService(db)
            .GetCustomerBalanceAsync(message.Id, item.Id, owner.Id, message.WarehouseId);
        return kg;
    }

    // --------------------------------------------------------------- seeding helpers

    private static async Task<(Customer sender, Customer receiver, Item item, RawMessage message)> SeedRawLotAsync(
        ApplicationDbContext db, decimal openingKg = 500m)
    {
        var sender = new Customer("C-1", "Sender", "seed");
        var receiver = new Customer("C-2", "Receiver", "seed");
        var item = new Item("IT-1", "Cotton", UnitOfMeasure.KG, "seed");
        var warehouse = new Warehouse("W-1", "Raw store", WarehouseKind.RawMaterial, "seed");
        var message = new RawMessage("RMSG-1", new FixedClock().UtcNow, sender.Id, warehouse.Id, "seed", "seed");
        message.AddLine(item.Id, openingKg, null, null, "red");

        db.Customers.AddRange(sender, receiver);
        db.Items.Add(item);
        db.Warehouses.Add(warehouse);
        db.RawMessages.Add(message);

        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.RawReceiptMessage, message.MessageNumber, message.Id, new FixedClock().UtcNow,
            warehouse.Id, sender.Id, item.Id, rawMessageId: message.Id, productionOrderId: null,
            quantityKg: openingKg, quantityMeter: null,
            direction: TransactionDirection.In, createdBy: "seed"));

        await db.SaveChangesAsync();
        return (sender, receiver, item, message);
    }

    private static Task<CustomerTransferDto> TransferAsync(
        ApplicationDbContext db, Customer sender, Customer receiver, Item item, RawMessage message, decimal kg)
        => new CreateCustomerTransferCommandHandler(db, User(), new FixedNumberGenerator(),
                new InventoryLedgerService(db), new FixedClock(), new OpenPeriod(), new RecordingStockLock())
            .Handle(new CreateCustomerTransferCommand(
                sender.Id, receiver.Id, message.Id, item.Id, kg, null, "ownership correction", null),
                CancellationToken.None);

    private static Task<CustomerTransferDto> CancelTransferAsync(
        ApplicationDbContext db, Guid id, string reason = "wrong customer")
        => new CancelCustomerTransferCommandHandler(
                db, User(), new FixedClock(), new OpenPeriod(), new RecordingStockLock())
            .Handle(new CancelCustomerTransferCommand(id, reason), CancellationToken.None);

    private static Task<StockAdjustmentDto> AdjustAsync(
        ApplicationDbContext db, Customer customer, Item item, RawMessage message, decimal kg)
        => new CreateStockAdjustmentCommandHandler(db, User(), new FixedNumberGenerator(),
                new InventoryLedgerService(db), new FixedClock(), new OpenPeriod(), new RecordingStockLock())
            .Handle(new CreateStockAdjustmentCommand(
                customer.Id, item.Id, message.Id, AdjustmentType.Decrease, kg, null, "stock count differs", null, null),
                CancellationToken.None);

    private static Task<StockAdjustmentDto> CancelAdjustmentAsync(
        ApplicationDbContext db, Guid id, string reason = "counted wrong")
        => new CancelStockAdjustmentCommandHandler(
                db, User(), new FixedClock(), new OpenPeriod(), new RecordingStockLock())
            .Handle(new CancelStockAdjustmentCommand(id, reason), CancellationToken.None);

    // --------------------------------------------------------------------- transfers

    [Fact]
    public async Task CancellingATransfer_ReversesBothLegs_AndReturnsOwnershipToTheSender()
    {
        using var db = NewDb();
        var (sender, receiver, item, message) = await SeedRawLotAsync(db);
        var transfer = await TransferAsync(db, sender, receiver, item, message, 200m);

        (await OwnerBalanceAsync(db, message, item, sender)).Should().Be(300m);
        (await OwnerBalanceAsync(db, message, item, receiver)).Should().Be(200m);

        var cancelled = await CancelTransferAsync(db, transfer.Id, "wrong receiver");

        cancelled.IsCancelled.Should().BeTrue();
        cancelled.CancellationReason.Should().Be("wrong receiver");
        cancelled.CancelledBy.Should().Be("tester");

        // Four rows: the transfer's two legs plus one reversal each. Nothing is deleted.
        var rows = await db.InventoryTransactions
            .Where(t => t.SourceDocumentType == DocumentType.CustomerTransfer)
            .ToListAsync();
        rows.Should().HaveCount(4, "two posted legs and two compensating rows");
        rows.Count(r => r.ReversesTransactionId != null).Should().Be(2,
            "each reversal points at the row it compensates");

        (await OwnerBalanceAsync(db, message, item, sender)).Should().Be(500m, "ownership is fully returned");
        (await OwnerBalanceAsync(db, message, item, receiver)).Should().Be(0m, "the receiver no longer holds it");

        (await db.CustomerTransfers.CountAsync()).Should().Be(1, "the document is kept, never deleted");
        (await db.CustomerTransfers.SingleAsync()).IsCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task CancellingATransferTwice_IsRefused_AndPostsNoSecondReversal()
    {
        using var db = NewDb();
        var (sender, receiver, item, message) = await SeedRawLotAsync(db);
        var transfer = await TransferAsync(db, sender, receiver, item, message, 100m);
        await CancelTransferAsync(db, transfer.Id);

        var act = () => CancelTransferAsync(db, transfer.Id, "again");

        await act.Should().ThrowAsync<DomainException>();
        (await db.InventoryTransactions.CountAsync(t => t.SourceDocumentType == DocumentType.CustomerTransfer))
            .Should().Be(4, "the refused second cancellation writes nothing");
        (await OwnerBalanceAsync(db, message, item, sender)).Should().Be(500m);
    }

    [Fact]
    public void ATransferCancellationWithoutAReason_IsRejected()
    {
        new CancelCustomerTransferCommandValidator()
            .Validate(new CancelCustomerTransferCommand(Guid.NewGuid(), "  "))
            .IsValid.Should().BeFalse("the reason is stored on the document and audited");
    }

    [Fact]
    public async Task ACancelledTransferStaysInTheList_WithItsCancellationRecord()
    {
        using var db = NewDb();
        var (sender, receiver, item, message) = await SeedRawLotAsync(db);
        var transfer = await TransferAsync(db, sender, receiver, item, message, 50m);
        await CancelTransferAsync(db, transfer.Id, "entered twice");

        var listed = await new GetCustomerTransfersQueryHandler(db)
            .Handle(new GetCustomerTransfersQuery(), CancellationToken.None);

        listed.Should().ContainSingle();
        listed[0].IsCancelled.Should().BeTrue();
        listed[0].CancellationReason.Should().Be("entered twice");
        listed[0].FromCustomerCode.Should().Be("C-1");
        listed[0].ToCustomerCode.Should().Be("C-2");
    }

    // ------------------------------------------------------------------- adjustments

    [Fact]
    public async Task CancellingADecreaseAdjustment_PostsTheOppositeMovement_AndRestoresTheBalance()
    {
        using var db = NewDb();
        var (sender, _, item, message) = await SeedRawLotAsync(db);
        var adjustment = await AdjustAsync(db, sender, item, message, 80m);

        (await OwnerBalanceAsync(db, message, item, sender)).Should().Be(420m, "the decrease removed 80 KG");

        var cancelled = await CancelAdjustmentAsync(db, adjustment.Id, "counted wrong");

        cancelled.IsCancelled.Should().BeTrue();
        cancelled.CancellationReason.Should().Be("counted wrong");

        var rows = await db.InventoryTransactions
            .Where(t => t.SourceDocumentType == DocumentType.StockAdjustment)
            .ToListAsync();
        rows.Should().HaveCount(2, "the adjustment and its reversal");
        rows.Should().ContainSingle(r => r.Direction == TransactionDirection.Out && r.QuantityKg == 80m);
        rows.Should().ContainSingle(r => r.Direction == TransactionDirection.In && r.QuantityKg == 80m);

        (await OwnerBalanceAsync(db, message, item, sender)).Should().Be(500m, "the balance is back to the counted figure");

        // The recorded before/after of the original adjustment is never rewritten.
        var stored = await db.StockAdjustments.SingleAsync();
        stored.QuantityBeforeKg.Should().Be(500m);
        stored.QuantityAfterKg.Should().Be(420m);
        stored.IsCancelled.Should().BeTrue();
    }

    [Fact]
    public async Task CancellingAnAdjustmentTwice_IsRefused()
    {
        using var db = NewDb();
        var (sender, _, item, message) = await SeedRawLotAsync(db);
        var adjustment = await AdjustAsync(db, sender, item, message, 10m);
        await CancelAdjustmentAsync(db, adjustment.Id);

        var act = () => CancelAdjustmentAsync(db, adjustment.Id);

        await act.Should().ThrowAsync<DomainException>();
        (await db.InventoryTransactions.CountAsync(t => t.SourceDocumentType == DocumentType.StockAdjustment))
            .Should().Be(2);
    }

    [Fact]
    public void AnAdjustmentCancellationWithoutAReason_IsRejected()
    {
        new CancelStockAdjustmentCommandValidator()
            .Validate(new CancelStockAdjustmentCommand(Guid.NewGuid(), ""))
            .IsValid.Should().BeFalse();
    }
}
