using System.Net;
using System.Net.Http.Json;
using DyeHouseERP.API.Controllers;
using DyeHouseERP.Domain.Enums;
using DyeHouseERP.Domain.Entities;
using FluentAssertions;
using Xunit;

namespace DyeHouseERP.IntegrationTests;

/// <summary>
/// SQL Server integration checks for the narrowed fabric-only warehouse scope.
/// Chemicals, materials, operating supplies and spare parts are not warehouse
/// categories in this application; only raw and ready fabric stores are accepted.
/// </summary>
[Trait("Category", "WarehouseScope")]
[Collection("IntegrationDatabase")]
public class WarehouseScopeSqlTests : SqlServerConcurrencyTestBase
{
    [Theory]
    [InlineData("Materials")]
    [InlineData("OperatingSupplies")]
    public async Task OutOfScopeWarehouseKindsAreRejected(string kind)
    {
        var response = await Client.PostAsJsonAsync("/api/warehouses", new
        {
            code = $"OUT{Guid.NewGuid():N}"[..10],
            name = "Out of scope",
            kind
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadAsStringAsync();
        body.Should().Contain("Only the RawMaterial and ReadyGoods warehouses are available");
    }

    [Fact]
    public async Task OnlyRawAndReadyFabricWarehouseKindsCanBeCreated()
    {
        var raw = await Client.PostAsJsonAsync("/api/warehouses", new
        {
            code = $"RAW{Guid.NewGuid():N}"[..10],
            name = "Raw fabric",
            kind = WarehouseKind.RawMaterial
        });
        raw.StatusCode.Should().Be(HttpStatusCode.Created);

        var ready = await Client.PostAsJsonAsync("/api/warehouses", new
        {
            code = $"RDY{Guid.NewGuid():N}"[..10],
            name = "Ready fabric",
            kind = WarehouseKind.ReadyGoods
        });
        ready.StatusCode.Should().Be(HttpStatusCode.Created);

        var warehouses = await Client.GetFromJsonAsync<List<WarehouseDto>>("/api/warehouses", Json);
        warehouses.Should().NotBeNull();
        warehouses!.Select(w => w.Kind).Should().BeEquivalentTo(
            new[] { WarehouseKind.RawMaterial, WarehouseKind.ReadyGoods });
    }
}
