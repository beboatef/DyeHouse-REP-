using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.ProductionOrders.Commands;
using DyeHouseERP.Domain.Common;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using DyeHouseERP.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace DyeHouseERP.UnitTests;

public class ReverseProductionOrderSliceTests
{
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public ReverseProductionOrderSliceTests()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"reverse-po-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
    }

    private ApplicationDbContext NewDb() => new(_options);

    [Fact]
    public async Task Reverse_FullChain_StagesReadyDelivery_ReversesAll()
    {
        using var db = NewDb();
        var customer = new Customer("C-1", "Customer", "seed");
        var item = new Item("IT-1", "Item", UnitOfMeasure.KG, "seed");
        var raw = new Warehouse("RAW", "Raw Material", WarehouseKind.RawMaterial, "seed");
        var ready = new Warehouse("READY", "Ready Goods", WarehouseKind.ReadyGoods, "seed");
        db.AddRange(customer, item, raw, ready);

        var message = new RawMessage("RMSG-1", DateTime.UtcNow, customer.Id, raw.Id, "seed", "seed");
        message.AddLine(item.Id, 100m, null, null, null);
        db.RawMessages.Add(message);
        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.RawReceiptMessage, message.MessageNumber, message.Id, DateTime.UtcNow,
            raw.Id, customer.Id, item.Id, rawMessageId: message.Id, productionOrderId: null,
            quantityKg: 100m, quantityMeter: null, direction: TransactionDirection.In, createdBy: "seed"));

        var order = new ProductionOrder("PRD-2026-000001", customer.Id, item.Id, DateTime.UtcNow, "seed",
            requestedQuantityKg: 100m, requestedQuantityMeter: null);
        db.ProductionOrders.Add(order);
        db.RawAllocations.Add(order.AllocateRaw(message.Id, item.Id, 100m, null, "seed"));
        order.MarkInProduction();

        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.ProductionOrder, order.OrderNumber, order.Id, DateTime.UtcNow,
            raw.Id, customer.Id, item.Id, rawMessageId: message.Id, productionOrderId: order.Id,
            quantityKg: 100m, quantityMeter: null, direction: TransactionDirection.Out, createdBy: "seed"));

        var formation = new ProductionStageDefinition("PS002", "التشكيل", 2, "seed", isFormationStage: true);
        db.ProductionStageDefinitions.Add(formation);
        order.BuildStageRoute(new[] { formation }, "seed");

        var transfer = new ReadyGoodsTransfer("RGT-1", DateTime.UtcNow, order.Id, customer.Id, item.Id,
            ready.Id, 80m, null, "seed", category: ReadyGoodsCategory.FirstGrade);
        db.ReadyGoodsTransfers.Add(transfer);
        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.ReadyGoodsTransfer, transfer.TransferNumber, transfer.Id, DateTime.UtcNow,
            ready.Id, customer.Id, item.Id, rawMessageId: null, productionOrderId: order.Id,
            quantityKg: 80m, quantityMeter: null, direction: TransactionDirection.In, createdBy: "seed",
            readyGoodsCategory: ReadyGoodsCategory.FirstGrade));

        var delivery = new Delivery("DLV-1", DateTime.UtcNow, customer.Id, "seed");
        delivery.AddLine(order.Id, item.Id, null, 50m, null, null, null, null,
            category: ReadyGoodsCategory.FirstGrade);
        delivery.MarkPrepared();
        delivery.MarkDelivered();
        db.Deliveries.Add(delivery);
        db.InventoryTransactions.Add(new InventoryTransaction(
            DocumentType.Delivery, delivery.DeliveryNumber, delivery.Id, DateTime.UtcNow,
            ready.Id, customer.Id, item.Id, rawMessageId: null, productionOrderId: order.Id,
            quantityKg: 50m, quantityMeter: null, direction: TransactionDirection.Out, createdBy: "seed",
            readyGoodsCategory: ReadyGoodsCategory.FirstGrade));

        // close formation stage output 100
        order.StageExecutions.Single().CloseWithOutput(100m, null, null, null, null, "seed");
        order.Complete();
        await db.SaveChangesAsync();

        var handler = new ReverseProductionOrderCommandHandler(
            db, new StubCurrentUser("supervisor"), new FixedClock(), new OpenPeriod(), new RecordingStockLock());
        var dto = await handler.Handle(
            new ReverseProductionOrderCommand(order.Id, "reverse test"), CancellationToken.None);

        dto.Status.Should().Be(ProductionOrderStatus.Cancelled);
        (await db.Deliveries.AsNoTracking().SingleAsync(d => d.Id == delivery.Id)).Status
            .Should().Be(DeliveryStatus.Cancelled);
        (await db.ReadyGoodsTransfers.AsNoTracking().SingleAsync(t => t.Id == transfer.Id)).Status
            .Should().Be(ReadyGoodsTransferStatus.Cancelled);
    }
}
