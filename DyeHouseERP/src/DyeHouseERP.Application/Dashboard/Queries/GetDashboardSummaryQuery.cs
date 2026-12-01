using DyeHouseERP.Application.Approvals.Queries;
using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.Dashboard.DTOs;
using DyeHouseERP.Domain.Entities;
using DyeHouseERP.Domain.Enums;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace DyeHouseERP.Application.Dashboard.Queries;

public record GetDashboardSummaryQuery : IRequest<DashboardSummaryDto>;

public class GetDashboardSummaryQueryHandler : IRequestHandler<GetDashboardSummaryQuery, DashboardSummaryDto>
{
    private readonly IApplicationDbContext _db;
    private readonly ISender _mediator;

    public GetDashboardSummaryQueryHandler(IApplicationDbContext db, ISender mediator)
    { _db = db; _mediator = mediator; }

    public async Task<DashboardSummaryDto> Handle(GetDashboardSummaryQuery request, CancellationToken cancellationToken)
    {
        var activeCustomers = await _db.Customers.AsNoTracking().CountAsync(c => c.IsActive, cancellationToken);

        var activeOrders = await _db.ProductionOrders.AsNoTracking()
            .CountAsync(o => o.Status == ProductionOrderStatus.InProduction || o.Status == ProductionOrderStatus.RawAllocated, cancellationToken);

        var pendingInspections = await _db.RawMessages.AsNoTracking()
            .CountAsync(m => m.InspectionStatus == InspectionStatus.PendingInspection, cancellationToken);

        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1);
        var overridesThisMonth = await _db.NegativeStockOverrides.AsNoTracking()
            .CountAsync(o => o.ApprovedAtUtc >= monthStart, cancellationToken);

        var readyGoodsKg = await _db.InventoryTransactions.AsNoTracking()
            .Where(t => t.RawMessageId == null && t.ProductionOrderId != null)
            .SumAsync(t => (decimal?)(t.Direction == TransactionDirection.In ? (t.QuantityKg ?? 0) : -(t.QuantityKg ?? 0)), cancellationToken) ?? 0;

        var pendingFormationRequests = await _db.FormationRequests.AsNoTracking()
            .CountAsync(r => r.Status == FormationRequestStatus.Submitted, cancellationToken);

        var formationRequestsInProgress = await _db.FormationRequests.AsNoTracking()
            .CountAsync(r => r.Status == FormationRequestStatus.InProgress ||
                r.Status == FormationRequestStatus.PartiallyCompleted, cancellationToken);

        var activeSuppliers = await _db.Suppliers.AsNoTracking().CountAsync(s => s.IsActive, cancellationToken);

        // ---- Spec section 51 operational KPIs ----

        // CUSTOMER-OWNED raw material still held: the raw-material ledger only
        // (RawMessageId set), never mixed with factory material or ready goods.
        var customerRawMaterialKg = await _db.InventoryTransactions.AsNoTracking()
            .Where(t => t.RawMessageId != null)
            .SumAsync(t => (decimal?)(t.Direction == TransactionDirection.In ? (t.QuantityKg ?? 0) : -(t.QuantityKg ?? 0)), cancellationToken) ?? 0;

        var workInProgress = await _db.ProductionOrders.AsNoTracking()
            .CountAsync(o => o.Status == ProductionOrderStatus.InProduction, cancellationToken);

        var externalProcessingOutstanding = await _db.RawExternalReleases.AsNoTracking()
            .CountAsync(r => r.Reason == RawReleaseReason.ExternalProcessing &&
                (r.Status == ExternalProcessingStatus.AwaitingReturn || r.Status == ExternalProcessingStatus.PartiallyReturned),
                cancellationToken);

        // Same query the Approval Center uses, so the two can never disagree.
        var approvals = await _mediator.Send(new GetApprovalCenterQuery(), cancellationToken);

        var recentTransactions = await BuildRecentTransactionsAsync(cancellationToken);

        var statusCounts = await _db.ProductionOrders.AsNoTracking()
            .GroupBy(o => o.Status)
            .Select(g => new StatusCountDto { Status = g.Key.ToString(), Count = g.Count() })
            .ToListAsync(cancellationToken);

        var since = DateTime.UtcNow.Date.AddDays(-13);
        var recentMessages = await _db.RawMessages.AsNoTracking()
            .Include(m => m.Lines)
            .Where(m => m.ReceiptDate >= since)
            .ToListAsync(cancellationToken);

        var dailyReceipts = recentMessages
            .GroupBy(m => m.ReceiptDate.Date)
            .Select(g => new DailyReceiptDto { Date = g.Key, TotalKg = g.SelectMany(m => m.Lines).Sum(l => l.QuantityKg ?? 0) })
            .OrderBy(x => x.Date)
            .ToList();

        return new DashboardSummaryDto
        {
            ActiveCustomers = activeCustomers,
            ActiveProductionOrders = activeOrders,
            PendingInspections = pendingInspections,
            PendingNegativeStockRisk = overridesThisMonth,
            ReadyGoodsBalanceKg = readyGoodsKg,
            OpenInvoicesCount = openInvoices.Count,
            OpenInvoicesTotal = openInvoicesTotal,
            PendingFormationRequests = pendingFormationRequests,
            FormationRequestsInProgress = formationRequestsInProgress,
            ChecksInHandAmount = checksInHand,
            ChecksDueSoonCount = checksDueSoon,
            OverdueChecksCount = overdueChecks,
            ActiveSuppliers = activeSuppliers,
            CustomerRawMaterialKg = customerRawMaterialKg,
            MaterialStockKg = materialStockKg,
            LowStockMaterialCount = lowStockCount,
            OperatingSupplyStockKg = operatingSupplyStockKg,
            WorkInProgressOrders = workInProgress,
            ExternalProcessingOutstandingCount = externalProcessingOutstanding,
            OutstandingSupplierBalance = outstandingSupplierBalance,
            OutstandingCustomerBalance = outstandingCustomerBalance,
            PendingApprovalsCount = approvals.TotalPending,
            RecentTransactions = recentTransactions,
            ProductionOrdersByStatus = statusCounts,
            RawReceiptsLast14Days = dailyReceipts
        };
    }

    /// <summary>
    /// The dashboard's "recent transactions" feed (spec section 51). Reads real
    /// posted documents only - receipts, invoices, goods receipts and material
    /// sales - each linking back to the screen that owns it.
    /// </summary>
    private async Task<List<RecentTransactionDto>> BuildRecentTransactionsAsync(CancellationToken ct)
    {
        var feed = new List<RecentTransactionDto>();

        feed.AddRange(await _db.RawMessages.AsNoTracking()
            .OrderByDescending(m => m.ReceiptDate).Take(5)
            .Select(m => new RecentTransactionDto
            {
                DocumentType = "RawReceiptMessage",
                DocumentNumber = m.MessageNumber,
                Date = m.ReceiptDate,
                Summary = m.Status.ToString(),
                LinkPath = "/raw-messages"
            }).ToListAsync(ct));

        feed.AddRange(await _db.ProductionOrders.AsNoTracking()
            .OrderByDescending(o => o.OrderDate).Take(5)
            .Select(o => new RecentTransactionDto
            {
                DocumentType = "ProductionOrder",
                DocumentNumber = o.OrderNumber,
                Date = o.OrderDate,
                Summary = o.Status.ToString(),
                LinkPath = "/production-orders"
            }).ToListAsync(ct));

        return feed.OrderByDescending(r => r.Date).Take(10).ToList();
    }
}
