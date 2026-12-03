using DyeHouseERP.Application.RawReceipts.Commands;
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
/// A raw receipt is a POSTED stock document with no draft state, and it used to have no
/// correction path other than cancelling the whole thing. These tests pin the edit contract:
///
///   * the receipt keeps its number and its original IN rows - nothing is rewritten,
///   * the difference is posted as one adjusting ledger row per unit and per line,
///   * balances and the derived status follow immediately,
///   * a reduction can never take a lot below zero (the refusal says what is left),
///   * descriptive data (colour, pieces, notes, date) changes without touching the ledger,
///   * and a cancelled receipt is never edited.
/// </summary>
public class RawMessageEditTests
{
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public RawMessageEditTests()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"raw-edit-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
    }

    private ApplicationDbContext NewDb() => new(_options);

    private static StubCurrentUser User() => new("tester");

    private static async Task<decimal> BalanceAsync(ApplicationDbContext db, RawMessage message, Item item, Customer owner)
    {
        var (kg, _) = await new InventoryLedgerService(db)
            .GetCustomerBalanceAsync(message.Id, item.Id, owner.Id, message.WarehouseId);
        return kg;
    }

    private static async Task<(Customer customer, Item item, RawMessage message)> SeedReceiptAsync(
        ApplicationDbContext db, decimal openingKg = 500m)
    {
        var customer = new Customer("C-1", "Owner", "seed");
        var item = new Item("IT-1", "Cotton", UnitOfMeasure.KG, "seed");
        var warehouse = new Warehouse("W-1", "Raw store", WarehouseKind.RawMaterial, "seed");
        var message = new RawMessage("RMSG-1", new FixedClock().UtcNow, customer.Id, warehouse.Id, "seed", "seed", "original notes");
        message.AddLine(item.Id, openingKg, null, 10, null, "red");

        db.Customers.Add(customer);
        db.Items.Add(item);
        db.Warehouses.Add(warehouse);
        db.RawMessages.Add(message);

        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.RawReceiptMessage, message.MessageNumber, message.Id, new FixedClock().UtcNow,
            warehouse.Id, customer.Id, item.Id, rawMessageId: message.Id, productionOrderId: null,
            quantityKg: openingKg, quantityMeter: null,
            direction: TransactionDirection.In, createdBy: "seed"));

        await db.SaveChangesAsync();
        return (customer, item, message);
    }

    private static Task UpdateAsync(ApplicationDbContext db, Guid id, DateTime receiptDate, string? notes,
        params RawMessageLineEditInput[] lines)
        => new UpdateRawMessageCommandHandler(db, User(), new FixedClock(), new OpenPeriod(),
                new RecordingStockLock(), new InventoryLedgerService(db))
            .Handle(new UpdateRawMessageCommand(id, receiptDate, notes, lines.ToList()), CancellationToken.None);

    private static DateTime Today => new FixedClock().UtcNow;

    [Fact]
    public async Task IncreasingAQuantity_PostsOneInAdjustingRow_AndRaisesTheBalance()
    {
        using var db = NewDb();
        var (customer, item, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        await UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, 650m, null));

        (await BalanceAsync(db, message, item, customer)).Should().Be(650m);

        var rows = await db.InventoryTransactions.Where(t => t.RawMessageId == message.Id).ToListAsync();
        rows.Should().HaveCount(2, "the original IN row is kept and exactly one adjusting row is posted");
        rows.Count(r => r.Direction == TransactionDirection.In && r.QuantityKg == 150m).Should().Be(1,
            "the adjusting row carries the DIFFERENCE, never the new total");
        rows.Count(r => r.Direction == TransactionDirection.Out).Should().Be(0);

        db.ChangeTracker.Clear();
        var reloaded = await db.RawMessages.Include(m => m.Lines).SingleAsync(m => m.Id == message.Id);
        reloaded.Lines.Single().QuantityKg.Should().Be(650m);
    }

    [Fact]
    public async Task DecreasingWithinTheRemainingBalance_PostsAnOutAdjustingRow()
    {
        using var db = NewDb();
        var (customer, item, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        await UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, 400m, null, 8, "blue", "short delivery"));

        (await BalanceAsync(db, message, item, customer)).Should().Be(400m);

        var adjust = await db.InventoryTransactions.SingleAsync(t =>
            t.RawMessageId == message.Id && t.Direction == TransactionDirection.Out);
        adjust.QuantityKg.Should().Be(100m);
    }

    [Fact]
    public async Task ReducingBelowWhatIsLeft_IsRefused_AndNothingChanges()
    {
        using var db = NewDb();
        var (customer, item, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        // 450 of the 500 has already left the lot.
        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.CustomerTransfer, "TRF-1", Guid.NewGuid(), Today, message.WarehouseId, customer.Id, item.Id,
            rawMessageId: message.Id, productionOrderId: null, quantityKg: 450m, quantityMeter: null,
            direction: TransactionDirection.Out, createdBy: "seed"));
        await db.SaveChangesAsync();

        var act = () => UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, 100m, null));

        var error = await act.Should().ThrowAsync<DomainException>();
        error.Which.Message.Should().Contain("only 50");

        (await BalanceAsync(db, message, item, customer)).Should().Be(50m);
        (await db.InventoryTransactions.CountAsync(t => t.RawMessageId == message.Id)).Should().Be(2,
            "a refused edit posts nothing");
    }

    [Fact]
    public async Task EditingDescriptiveData_DoesNotTouchTheLedger()
    {
        using var db = NewDb();
        var (_, _, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        await UpdateAsync(db, message.Id, Today, "counted again",
            new RawMessageLineEditInput(line.Id, 500m, null, 12, "green", "bale torn"));

        db.ChangeTracker.Clear();
        var reloaded = await db.RawMessages.Include(m => m.Lines).SingleAsync(m => m.Id == message.Id);
        reloaded.Notes.Should().Be("counted again");
        reloaded.Lines.Single().Color.Should().Be("green");
        reloaded.Lines.Single().PieceCount.Should().Be(12);
        reloaded.Lines.Single().Notes.Should().Be("bale torn");

        (await db.InventoryTransactions.CountAsync(t => t.RawMessageId == message.Id)).Should().Be(1,
            "an unchanged quantity posts nothing");
    }

    [Fact]
    public async Task GrowingADepletedReceipt_MakesItAllocatableAgain()
    {
        using var db = NewDb();
        var (customer, item, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.CustomerTransfer, "TRF-1", Guid.NewGuid(), Today, message.WarehouseId, customer.Id, item.Id,
            rawMessageId: message.Id, productionOrderId: null, quantityKg: 500m, quantityMeter: null,
            direction: TransactionDirection.Out, createdBy: "seed"));
        await db.SaveChangesAsync();

        db.ChangeTracker.Clear();
        var depleted = await db.RawMessages.Include(m => m.Lines).SingleAsync(m => m.Id == message.Id);
        depleted.RecalculateStatus(false, true);
        await db.SaveChangesAsync();
        depleted.Status.Should().Be(RawMessageStatus.Depleted);

        await UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, 700m, null));

        db.ChangeTracker.Clear();
        var reloaded = await db.RawMessages.SingleAsync(m => m.Id == message.Id);
        reloaded.Status.Should().Be(RawMessageStatus.PartiallyUsed);
        reloaded.IsAvailableForAllocation.Should().BeTrue();
        (await BalanceAsync(db, reloaded, item, customer)).Should().Be(200m);
    }

    [Fact]
    public async Task EditingOneLine_KeepsTheReceiptOpen_WhenAnotherLineStillHasStock()
    {
        using var db = NewDb();
        var customer = new Customer("C-1", "Owner", "seed");
        var item = new Item("IT-1", "Cotton", UnitOfMeasure.KG, "seed");
        var secondItem = new Item("IT-2", "Linen", UnitOfMeasure.KG, "seed");
        var warehouse = new Warehouse("W-1", "Raw store", WarehouseKind.RawMaterial, "seed");
        var message = new RawMessage("RMSG-1", Today, customer.Id, warehouse.Id, "seed", "seed");
        message.AddLine(item.Id, 500m, null, 10, null, "red");
        message.AddLine(secondItem.Id, 300m, null, null, null);

        db.Customers.Add(customer);
        db.Items.Add(item);
        db.Items.Add(secondItem);
        db.Warehouses.Add(warehouse);
        db.RawMessages.Add(message);

        foreach (var receiptLine in message.Lines)
            db.InventoryTransactions.Add(new InventoryTransaction(
                DocumentType.RawReceiptMessage, message.MessageNumber, message.Id, Today,
                warehouse.Id, customer.Id, receiptLine.ItemId, rawMessageId: message.Id, productionOrderId: null,
                quantityKg: receiptLine.QuantityKg, quantityMeter: null,
                direction: TransactionDirection.In, createdBy: "seed"));

        // The first line's stock has already left the lot, so only the sent line reads empty.
        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.CustomerTransfer, "TRF-1", Guid.NewGuid(), Today, warehouse.Id, customer.Id, item.Id,
            rawMessageId: message.Id, productionOrderId: null, quantityKg: 500m, quantityMeter: null,
            direction: TransactionDirection.Out, createdBy: "seed"));
        await db.SaveChangesAsync();

        var lineId = message.Lines.Single(l => l.ItemId == item.Id).Id;
        db.ChangeTracker.Clear();

        // A descriptive edit of the depleted line only.
        await UpdateAsync(db, message.Id, Today, "checked",
            new RawMessageLineEditInput(lineId, 500m, null, 10, "red", "bale checked"));

        db.ChangeTracker.Clear();
        var reloaded = await db.RawMessages.SingleAsync(m => m.Id == message.Id);
        reloaded.Status.Should().Be(RawMessageStatus.PartiallyUsed,
            "the untouched line still holds 300 KG, so the receipt is not depleted");
        reloaded.IsAvailableForAllocation.Should().BeTrue();
        (await BalanceAsync(db, reloaded, secondItem, customer)).Should().Be(300m);
    }

    [Fact]
    public async Task ReducingBelowARejection_IsRefused()
    {
        using var db = NewDb();
        var (_, _, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        message.RecordLineRejection(line.Id, 40m, null);
        await db.SaveChangesAsync();

        var act = () => UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, 20m, null));

        var error = await act.Should().ThrowAsync<DomainException>();
        error.Which.Message.Should().Contain("rejected");
    }

    [Fact]
    public async Task ACancelledReceipt_IsNeverEdited()
    {
        using var db = NewDb();
        var (_, _, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        message.Cancel("received twice", "tester");
        await db.SaveChangesAsync();

        var act = () => UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, 600m, null));

        await act.Should().ThrowAsync<DomainException>();
    }

    [Fact]
    public async Task ALineFromAnotherReceipt_IsRefused()
    {
        using var db = NewDb();
        var (_, _, message) = await SeedReceiptAsync(db);

        var act = () => UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(Guid.NewGuid(), 100m, null));

        await act.Should().ThrowAsync<DomainException>();
    }

    [Fact]
    public async Task ClearingBothUnits_IsRefused()
    {
        using var db = NewDb();
        var (_, _, message) = await SeedReceiptAsync(db);
        var line = message.Lines.Single();

        var act = () => UpdateAsync(db, message.Id, Today, null,
            new RawMessageLineEditInput(line.Id, null, null));

        await act.Should().ThrowAsync<DomainException>();
    }

    [Fact]
    public async Task EditingASingleLine_KeepsStatusWhenAnotherLineStillHasStock()
    {
        using var db = NewDb();
        var customer = new Customer("C-1", "Owner", "seed");
        var item = new Item("IT-1", "Cotton", UnitOfMeasure.KG, "seed");
        var secondItem = new Item("IT-2", "Linen", UnitOfMeasure.KG, "seed");
        var warehouse = new Warehouse("W-1", "Raw store", WarehouseKind.RawMaterial, "seed");
        var message = new RawMessage("RMSG-1", Today, customer.Id, warehouse.Id, "seed", "seed");
        message.AddLine(item.Id, 500m, null, 10, null, "red");
        message.AddLine(secondItem.Id, 300m, null, null, null);

        db.Customers.Add(customer);
        db.Items.Add(item);
        db.Items.Add(secondItem);
        db.Warehouses.Add(warehouse);
        db.RawMessages.Add(message);

        foreach (var receiptLine in message.Lines)
            db.InventoryTransactions.Add(new InventoryTransaction(
                DocumentType.RawReceiptMessage, message.MessageNumber, message.Id, Today,
                warehouse.Id, customer.Id, receiptLine.ItemId, rawMessageId: message.Id, productionOrderId: null,
                quantityKg: receiptLine.QuantityKg, quantityMeter: null,
                direction: TransactionDirection.In, createdBy: "seed"));

        // The first line's stock has already left the lot, so its balance is zero.
        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.CustomerTransfer, "TRF-1", Guid.NewGuid(), Today, warehouse.Id, customer.Id, item.Id,
            rawMessageId: message.Id, productionOrderId: null, quantityKg: 500m, quantityMeter: null,
            direction: TransactionDirection.Out, createdBy: "seed"));
        await db.SaveChangesAsync();

        var depletedLineId = message.Lines.Single(l => l.ItemId == item.Id).Id;
        db.ChangeTracker.Clear();

        // Edit ONLY the depleted line (a single-line request). The other line still holds
        // 300 KG, so the receipt must NOT be classified as Depleted.
        await UpdateAsync(db, message.Id, Today, "checked",
            new RawMessageLineEditInput(depletedLineId, 500m, null, 10, "red", "bale checked"));

        db.ChangeTracker.Clear();
        var reloaded = await db.RawMessages.SingleAsync(m => m.Id == message.Id);
        reloaded.Status.Should().NotBe(RawMessageStatus.Depleted,
            "the calculation must read every line of the receipt, not only the single line sent");
        reloaded.IsAvailableForAllocation.Should().BeTrue();
        (await BalanceAsync(db, reloaded, secondItem, customer)).Should().Be(300m);
    }
}
