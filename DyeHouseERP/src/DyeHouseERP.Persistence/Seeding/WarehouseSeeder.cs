using DyeHouseERP.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Persistence.Seeding;

/// <summary>
/// Seeds the two fabric warehouses in the current system scope:
///   1. Raw Material Warehouse (customer-owned raw fabric, as received)
///   2. Ready Goods (finished customer-owned fabric, awaiting delivery)
///
/// Safe to run on every startup: only inserts a default warehouse when a
/// warehouse with that code does not already exist, so renaming, deactivating
/// or restructuring warehouses in the admin screen is never overwritten.
/// </summary>
public static class WarehouseSeeder
{
    private static readonly (string Code, string Name, WarehouseKind Kind)[] Defaults =
    {
        ("WH-RAW",  "مخزن الخام",       WarehouseKind.RawMaterial),
        ("WH-RDY",  "مخزن القماش الجاهز", WarehouseKind.ReadyGoods)
    };

    public static async Task SeedAsync(ApplicationDbContext context, CancellationToken cancellationToken = default)
    {
        var existingCodes = await context.Warehouses
            .Select(w => w.Code)
            .ToListAsync(cancellationToken);

        var added = false;
        foreach (var (code, name, kind) in Defaults)
        {
            if (existingCodes.Contains(code)) continue;
            context.Warehouses.Add(new Warehouse(code, name, kind, "system"));
            added = true;
        }

        if (added)
            await context.SaveChangesAsync(cancellationToken);
    }
}
