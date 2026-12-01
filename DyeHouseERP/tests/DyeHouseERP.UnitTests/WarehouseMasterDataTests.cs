using DyeHouseERP.Application.Common.Exceptions;
using DyeHouseERP.Application.Common.Services;
using DyeHouseERP.Application.Warehouses.Commands;
using DyeHouseERP.Application.Warehouses.Queries;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Exceptions;
using DyeHouseERP.Persistence;
using DyeHouseERP.Persistence.Services;
using DyeHouseERP.Persistence.Seeding;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Xunit;

namespace DyeHouseERP.UnitTests;

/// <summary>
/// Warehouse master data is DYNAMIC (spec section 15): an administrator creates, renames,
/// and deactivates warehouses at runtime, with no code change and no fixed
/// list anywhere. These are handler-level tests against a real DbContext, because the
/// list/search filtering and the "deactivation is a flag, never a removal" rule are both
/// decided in the application and persistence layers.
/// </summary>
public class WarehouseMasterDataTests
{
    private readonly DbContextOptions<ApplicationDbContext> _options;

    public WarehouseMasterDataTests()
    {
        _options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"warehouse-master-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
    }

    private ApplicationDbContext NewDb() => new(_options);

    private static CreateWarehouseCommandHandler CreateHandler(ApplicationDbContext db)
        => new(db, new StubCurrentUser("tester"));

    private static UpdateWarehouseCommandHandler UpdateHandler(ApplicationDbContext db)
        => new(db, new StubCurrentUser("tester"));

    private static SetWarehouseActiveCommandHandler ActiveHandler(ApplicationDbContext db)
        => new(db, new StubCurrentUser("tester"));

    private static GetWarehousesQueryHandler ListHandler(ApplicationDbContext db) => new(db);

    [Fact]
    public async Task CreatingAWarehouse_PersistsItAndFindsItThroughTheListQuery()
    {
        using var db = NewDb();

        var created = await CreateHandler(db).Handle(
            new CreateWarehouseCommand("RAW-01", "Raw material store", WarehouseKind.RawMaterial), CancellationToken.None);

        created.Id.Should().NotBe(Guid.Empty);
        created.IsActive.Should().BeTrue("a warehouse is usable the moment it is created");

        var warehouses = await ListHandler(db).Handle(new GetWarehousesQuery(), CancellationToken.None);
        warehouses.Should().ContainSingle();
        warehouses[0].Id.Should().Be(created.Id);
        warehouses[0].Code.Should().Be("RAW-01");
        warehouses[0].Name.Should().Be("Raw material store");
        warehouses[0].Kind.Should().Be(WarehouseKind.RawMaterial);
    }

    [Fact]
    public async Task Search_FindsPartialCodeAndPartialName_AndTheKindFilterIsHonoured()
    {
        using var db = NewDb();
        await CreateHandler(db).Handle(new CreateWarehouseCommand("RAW-01", "Raw material store", WarehouseKind.RawMaterial), CancellationToken.None);
        await CreateHandler(db).Handle(new CreateWarehouseCommand("RDY-01", "Ready goods store", WarehouseKind.ReadyGoods), CancellationToken.None);

        var byPartialCode = await ListHandler(db).Handle(new GetWarehousesQuery(Search: "rdy-"), CancellationToken.None);
        byPartialCode.Should().ContainSingle().Which.Code.Should().Be("RDY-01");

        var byPartialName = await ListHandler(db).Handle(new GetWarehousesQuery(Search: "READY GOODS"), CancellationToken.None);
        byPartialName.Should().ContainSingle().Which.Code.Should().Be("RDY-01");

        var byKind = await ListHandler(db).Handle(new GetWarehousesQuery(Kind: WarehouseKind.ReadyGoods), CancellationToken.None);
        byKind.Should().ContainSingle().Which.Code.Should().Be("RDY-01");

        var everything = await ListHandler(db).Handle(new GetWarehousesQuery(), CancellationToken.None);
        everything.Should().HaveCount(2, "the application has exactly the raw and ready fabric warehouses");
    }

    [Fact]
    public async Task ActiveOnly_SeparatesDeactivatedWarehousesFromActiveOnes()
    {
        using var db = NewDb();
        var kept = await CreateHandler(db).Handle(new CreateWarehouseCommand("RAW-01", "Raw", WarehouseKind.RawMaterial), CancellationToken.None);
        var retired = await CreateHandler(db).Handle(new CreateWarehouseCommand("RAW-02", "Old raw", WarehouseKind.RawMaterial), CancellationToken.None);

        await ActiveHandler(db).Handle(new SetWarehouseActiveCommand(retired.Id, false), CancellationToken.None);

        var active = await ListHandler(db).Handle(new GetWarehousesQuery(ActiveOnly: true), CancellationToken.None);
        active.Should().ContainSingle().Which.Id.Should().Be(kept.Id);

        var inactive = await ListHandler(db).Handle(new GetWarehousesQuery(ActiveOnly: false), CancellationToken.None);
        inactive.Should().ContainSingle().Which.Id.Should().Be(retired.Id);
    }

    [Fact]
    public async Task UpdatingAWarehouse_RenamesItButRefusesKindChanges()
    {
        using var db = NewDb();
        var created = await CreateHandler(db).Handle(
            new CreateWarehouseCommand("WRH-01", "Raw store", WarehouseKind.RawMaterial), CancellationToken.None);

        var updated = await UpdateHandler(db).Handle(
            new UpdateWarehouseCommand(created.Id, "Main raw fabric store", WarehouseKind.RawMaterial), CancellationToken.None);

        updated.Name.Should().Be("Main raw fabric store");
        updated.Kind.Should().Be(WarehouseKind.RawMaterial);
        updated.Code.Should().Be("WRH-01");

        var reloaded = await db.Warehouses.AsNoTracking().SingleAsync(w => w.Id == created.Id);
        reloaded.Name.Should().Be("Main raw fabric store");
        reloaded.Kind.Should().Be(WarehouseKind.RawMaterial);
        reloaded.ModifiedBy.Should().Be("tester");

        var changeKind = () => UpdateHandler(db).Handle(
            new UpdateWarehouseCommand(created.Id, "Wrong classification", WarehouseKind.ReadyGoods), CancellationToken.None);
        await changeKind.Should().ThrowAsync<DomainException>();
        (await db.Warehouses.AsNoTracking().SingleAsync(w => w.Id == created.Id)).Kind.Should().Be(WarehouseKind.RawMaterial);
    }

    [Theory]
    [InlineData(WarehouseKind.Materials)]
    [InlineData(WarehouseKind.OperatingSupplies)]
    public async Task CreatingOutOfScopeWarehouseKinds_IsRejected(WarehouseKind kind)
    {
        using var db = NewDb();

        var create = () => CreateHandler(db).Handle(
            new CreateWarehouseCommand("OUT-01", "Out of scope", kind), CancellationToken.None);

        await create.Should().ThrowAsync<DomainException>();
        (await db.Warehouses.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task DeactivatingThenActivating_AWarehouseFlipsOnlyTheFlag()
    {
        using var db = NewDb();
        var created = await CreateHandler(db).Handle(
            new CreateWarehouseCommand("RAW-01", "Raw store", WarehouseKind.RawMaterial), CancellationToken.None);

        var deactivated = await ActiveHandler(db).Handle(new SetWarehouseActiveCommand(created.Id, false), CancellationToken.None);
        deactivated.IsActive.Should().BeFalse();

        var reloaded = await db.Warehouses.AsNoTracking().SingleAsync(w => w.Id == created.Id);
        reloaded.IsActive.Should().BeFalse();
        reloaded.Code.Should().Be("RAW-01", "deactivation never rewrites or deletes the row");
        reloaded.Name.Should().Be("Raw store");

        var reactivated = await ActiveHandler(db).Handle(new SetWarehouseActiveCommand(created.Id, true), CancellationToken.None);
        reactivated.IsActive.Should().BeTrue();
    }

    [Fact]
    public async Task AnUnknownWarehouse_CannotBeUpdatedOrDeactivated()
    {
        using var db = NewDb();
        var missing = Guid.NewGuid();

        var update = () => UpdateHandler(db).Handle(
            new UpdateWarehouseCommand(missing, "Anything", WarehouseKind.RawMaterial), CancellationToken.None);
        await update.Should().ThrowAsync<NotFoundException>();

        var deactivate = () => ActiveHandler(db).Handle(new SetWarehouseActiveCommand(missing, false), CancellationToken.None);
        await deactivate.Should().ThrowAsync<NotFoundException>();
    }

    [Fact]
    public async Task CreatingAProductionWipWarehouse_IsRefused()
    {
        using var db = NewDb();
        var create = () => CreateHandler(db).Handle(
            new CreateWarehouseCommand("WIP-01", "Under production", WarehouseKind.ProductionWip), CancellationToken.None);

        await create.Should().ThrowAsync<DomainException>();
        (await db.Warehouses.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task CreatingAWarehouseWithADuplicateCode_IsRefused()
    {
        using var db = NewDb();
        await CreateHandler(db).Handle(new CreateWarehouseCommand("RAW-01", "First", WarehouseKind.RawMaterial), CancellationToken.None);

        var duplicate = () => CreateHandler(db).Handle(
            new CreateWarehouseCommand("RAW-01", "Second", WarehouseKind.Materials), CancellationToken.None);

        await duplicate.Should().ThrowAsync<DuplicateCodeException>();
        (await db.Warehouses.CountAsync()).Should().Be(1, "the refused create must not leave a second row behind");
    }

    [Fact]
    public async Task FreshWarehouseSeed_CreatesOnlyTheTwoFabricWarehouseKinds()
    {
        using var db = NewDb();

        await WarehouseSeeder.SeedAsync(db, CancellationToken.None);

        var warehouses = await db.Warehouses.AsNoTracking().OrderBy(w => w.Code).ToListAsync();
        warehouses.Select(w => w.Code).Should().BeEquivalentTo(new[] { "WH-RAW", "WH-RDY" });
        warehouses.Should().NotContain(w => w.Kind == WarehouseKind.ProductionWip);
    }

    [Fact]
    public void WarehouseDomainEntity_RejectsProductionWipAsANewWarehouse()
    {
        Action create = () => { _ = new Warehouse("WIP-01", "Under production", WarehouseKind.ProductionWip, "tester"); };
        create.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void WarehouseDomainEntity_DoesNotAllowReclassification()
    {
        var warehouse = new Warehouse("MAT-01", "Chemicals", WarehouseKind.Materials, "tester");
        Action changeKind = () => warehouse.SetKind(WarehouseKind.OperatingSupplies, "tester");

        changeKind.Should().Throw<InvalidOperationException>();
        warehouse.Kind.Should().Be(WarehouseKind.Materials);
    }

    [Fact]
    public void MaterialWarehouseCompatibility_SeparatesChemicalsAndOperatingSupplies()
    {
        var materials = new Warehouse("MAT-01", "Chemicals", WarehouseKind.Materials, "tester");
        var supplies = new Warehouse("SUP-01", "Operating supplies", WarehouseKind.OperatingSupplies, "tester");

        WarehouseGuard.EnsureMaterialWarehouseCompatibility(MaterialKind.Chemical, materials);
        WarehouseGuard.EnsureMaterialWarehouseCompatibility(MaterialKind.OperatingSupply, supplies);

        var chemicalInSupplies = () => WarehouseGuard.EnsureMaterialWarehouseCompatibility(MaterialKind.Chemical, supplies);
        var supplyInMaterials = () => WarehouseGuard.EnsureMaterialWarehouseCompatibility(MaterialKind.OperatingSupply, materials);

        chemicalInSupplies.Should().Throw<DomainException>();
        supplyInMaterials.Should().Throw<DomainException>();
    }

    [Fact]
    public void MaterialDomainEntity_DoesNotAllowKindChanges()
    {
        var material = new Material("MAT-01", "Dye", MaterialUnit.KG, 10m, "tester", MaterialKind.Chemical);
        Action changeKind = () => material.SetKind(MaterialKind.OperatingSupply, "tester");

        changeKind.Should().Throw<InvalidOperationException>();
        material.Kind.Should().Be(MaterialKind.Chemical);
    }

    [Fact]
    public void OnlyTheFourApprovedWarehouseKindsCanBeCreated()
    {
        WarehouseGuard.EnsureAllowedWarehouseKind(WarehouseKind.RawMaterial);
        WarehouseGuard.EnsureAllowedWarehouseKind(WarehouseKind.ReadyGoods);
        WarehouseGuard.EnsureAllowedWarehouseKind(WarehouseKind.Materials);
        WarehouseGuard.EnsureAllowedWarehouseKind(WarehouseKind.OperatingSupplies);

        var wip = () => WarehouseGuard.EnsureAllowedWarehouseKind(WarehouseKind.ProductionWip);
        var invalid = () => WarehouseGuard.EnsureAllowedWarehouseKind((WarehouseKind)999);

        wip.Should().Throw<DomainException>();
        invalid.Should().Throw<DomainException>();
    }

    [Fact]
    public void ABlankCodeOrName_IsRejectedByTheValidator()
    {
        var validator = new CreateWarehouseCommandValidator();

        validator.Validate(new CreateWarehouseCommand("", "Raw store", WarehouseKind.RawMaterial)).IsValid.Should().BeFalse();
        validator.Validate(new CreateWarehouseCommand("RAW-01", "   ", WarehouseKind.RawMaterial)).IsValid.Should().BeFalse();
        validator.Validate(new CreateWarehouseCommand("RAW-01", "Raw store", WarehouseKind.RawMaterial)).IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task DeactivatingAWarehouse_KeepsItsStockHistoryAndBalanceReadable()
    {
        using var db = NewDb();
        var warehouse = await CreateHandler(db).Handle(
            new CreateWarehouseCommand("RAW-01", "Raw store", WarehouseKind.RawMaterial), CancellationToken.None);

        var material = new Material("MAT-1", "Caustic soda", MaterialUnit.KG, 10m, "tester");
        db.Materials.Add(material);
        db.MaterialTransactions.Add(new MaterialTransaction(
            DocumentType.PurchaseOrder, "PO-1", Guid.NewGuid(), DateTime.UtcNow,
            material.Id, warehouse.Id, null, 50m, MaterialTransactionDirection.In, 5m, "tester"));
        await db.SaveChangesAsync();

        var ledger = new MaterialLedgerService(db);
        (await ledger.GetBalanceAsync(material.Id, warehouse.Id)).Should().Be(50m);

        await ActiveHandler(db).Handle(new SetWarehouseActiveCommand(warehouse.Id, false), CancellationToken.None);

        // The warehouse is out of use for NEW documents, but nothing about its past changed:
        // the row, its ledger rows and its balance are all still there and still readable.
        (await db.Warehouses.CountAsync(w => w.Id == warehouse.Id)).Should().Be(1, "deactivation never deletes the warehouse");
        (await db.MaterialTransactions.CountAsync(t => t.WarehouseId == warehouse.Id)).Should().Be(1, "its stock history is untouched");
        (await ledger.GetBalanceAsync(material.Id, warehouse.Id)).Should().Be(50m, "its balance is derived from the ledger and unchanged");

        var retired = await ListHandler(db).Handle(new GetWarehousesQuery(ActiveOnly: false), CancellationToken.None);
        retired.Should().ContainSingle().Which.Code.Should().Be("RAW-01", "a retired warehouse is still listed, just not active");
    }
}
