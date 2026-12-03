using DyeHouseERP.Application.Common.Interfaces;
using DyeHouseERP.Application.RawReceipts.Commands;
using DyeHouseERP.Application.RawReceipts.DTOs;
using DyeHouseERP.Application.RawReceipts.Queries;
using DyeHouseERP.API.Authorization;
using DyeHouseERP.API.Common;
using DyeHouseERP.Domain.Common;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace DyeHouseERP.API.Controllers;

[ApiController]
[Route("api/raw-messages")]
[Authorize]
public class RawMessagesController : ControllerBase
{
    private readonly ISender _mediator;
    public RawMessagesController(ISender mediator) => _mediator = mediator;

    /// <summary>
    /// List raw receipt messages with their ledger-derived remaining balance
    /// per line. This is what feeds the manual "choose message(s) to
    /// allocate from" picker (spec section 4 - explicitly NO FIFO).
    /// </summary>
    [HttpGet]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.RawReceive)]
    [ProducesResponseType(typeof(List<RawMessageDto>), StatusCodes.Status200OK)]
    public async Task<ActionResult<List<RawMessageDto>>> Get(
        [FromQuery] Guid? customerId, [FromQuery] Guid? itemId, [FromQuery] bool onlyWithBalance = false)
        => Ok(await _mediator.Send(new GetRawMessagesQuery(customerId, itemId, onlyWithBalance)));

    /// <summary>
    /// Raw receipt messages ("warehouse receipts") as Excel or PDF. Honours the same
    /// filters as GET, and with onlyWithBalance=true it becomes the warehouse
    /// balances report: one row per message line with its live remaining KG/Meter.
    /// </summary>
    [HttpGet("export")]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.ReportsExport)]
    public async Task<IActionResult> Export([FromQuery] Guid? customerId, [FromQuery] Guid? itemId,
        [FromQuery] bool onlyWithBalance = false, [FromQuery] string format = "excel",
        [FromServices] IReportExportService export = null!)
    {
        var messages = await _mediator.Send(new GetRawMessagesQuery(customerId, itemId, onlyWithBalance));

        var headers = new[] { "Message", "Date", "Customer", "Warehouse", "Item", "Color / اللون", "Received KG", "Received M", "Remaining KG", "Remaining M", "Inspection", "Status" };
        var rows = messages
            .SelectMany(m => m.Lines.Select(l => new object?[]
            {
                m.MessageNumber, m.ReceiptDate.ToString("yyyy-MM-dd"), $"{m.CustomerCode} - {m.CustomerName}",
                m.WarehouseName, $"{l.ItemCode} - {l.ItemName}", l.Color, l.QuantityKg, l.QuantityMeter,
                l.RemainingKg, l.RemainingMeter, m.InspectionStatus.ToString(), m.Status.ToString()
            }))
            .ToList();

        var title = onlyWithBalance ? "Warehouse Balances (raw material)" : "Raw Receipt Messages";
        return ExportFileHelper.ToFile(export, format, title, null, headers, rows, onlyWithBalance ? "warehouse-balances" : "raw-messages", "Receipts");
    }

    /// <summary>Single-message lookup - feeds the print-preview screen and the QR scan view (spec sections 39-40).</summary>
    [HttpGet("{id:guid}")]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.RawReceive)]
    public async Task<ActionResult<RawMessageDto>> GetById(Guid id) => Ok(await _mediator.Send(new GetRawMessageByIdQuery(id)));

    /// <summary>
    /// Create a raw receipt message. The message number is always
    /// system-generated (spec section 6) - never accepted from the client.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.RawReceive)]
    [ProducesResponseType(typeof(RawMessageDto), StatusCodes.Status201Created)]
    public async Task<ActionResult<RawMessageDto>> Create([FromBody] CreateRawMessageCommand command)
    {
        var result = await _mediator.Send(command);
        return CreatedAtAction(nameof(Get), new { }, result);
    }

    /// <summary>
    /// Correct an already posted raw receipt - its date, notes and line quantities
    /// (spec sections 10-11). Nothing is rewritten: the difference is posted as one
    /// adjusting ledger row per line and unit, under the same lot lock allocations take,
    /// and the receipt keeps its number and its original IN rows.
    /// </summary>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.RawEdit)]
    [ProducesResponseType(typeof(RawMessageDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<RawMessageDto>> Update(Guid id, [FromBody] UpdateRawMessageRequest body)
    {
        await _mediator.Send(new UpdateRawMessageCommand(id, body.ReceiptDate, body.Notes, body.Lines));
        return Ok(await _mediator.Send(new GetRawMessageByIdQuery(id)));
    }

    /// <summary>Record the receiving inspection result for a message (spec section 11).</summary>
    [HttpPost("{id:guid}/inspection")]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.RawInspect)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> RecordInspection(Guid id, [FromBody] RecordInspectionRequest request)
    {
        await _mediator.Send(new RecordInspectionCommand(id, request.Result, request.Notes, request.Rejections));
        return NoContent();
    }

    /// <summary>
    /// Cancel a raw receipt that was entered in error - wrong customer, wrong item or wrong
    /// warehouse (spec sections 10-11 + 49). A posted stock document is never edited or deleted:
    /// the receipt and its original ledger rows are preserved and the stock it brought in is
    /// reversed with an equal-and-opposite OUT row, recorded with the reason and the user.
    /// Refused while any Job Order holds the receipt or its balance is no longer intact.
    /// </summary>
    [HttpPost("{id:guid}/cancel")]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.RawReceiptCancel)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Cancel(Guid id, [FromBody] CancelRawMessageRequest request)
    {
        await _mediator.Send(new CancelRawMessageCommand(id, request.Reason));
        return NoContent();
    }

    /// <summary>Printable raw receipt/message PDF (spec section 39) - the central traceability document for this batch of customer-owned fabric.</summary>
    [HttpGet("{id:guid}/pdf")]
    [Authorize(Policy = PermissionPolicy.Prefix + Permissions.ReportsExport)]
    public async Task<IActionResult> GetPdf(Guid id, [FromServices] DyeHouseERP.Application.Common.Interfaces.IReportExportService export)
    {
        var message = await _mediator.Send(new GetRawMessageByIdQuery(id));

        var headers = new List<string> { "Item", "Color / اللون", "Qty KG", "Qty Meter", "Remaining KG", "Remaining Meter", "Pieces" };
        var rows = message.Lines.Select(l => new object?[]
        {
            $"{l.ItemCode} - {l.ItemName}", l.Color, l.QuantityKg, l.QuantityMeter, l.RemainingKg, l.RemainingMeter, l.PieceCount
        }).ToList();

        var subtitle = $"{message.CustomerCode} - {message.CustomerName}  |  {message.WarehouseName}  |  {message.ReceiptDate:yyyy-MM-dd}  |  {message.InspectionStatus}";
        var bytes = export.GeneratePdf($"إذن استلام خام رقم {message.MessageNumber}", subtitle, headers, rows);
        return File(bytes, "application/pdf", $"raw-message-{message.MessageNumber}.pdf");
    }
}

/// <summary>
/// Optional receiving-inspection information (spec section 9 - recorded, never a
/// blocking approval step). Rejections carry the per-line rejected quantity that
/// must stop being allocatable while staying traceable to this receipt.
/// </summary>
public record RecordInspectionRequest(
    Domain.Enums.InspectionStatus Result,
    string? Notes,
    List<DyeHouseERP.Application.RawReceipts.DTOs.RawMessageLineRejectionInput>? Rejections = null);

/// <summary>
/// A cancellation always carries a reason: it is stored on the receipt and written to the
/// audit trail, so a corrected mistake is explainable later.
/// </summary>
public record CancelRawMessageRequest(string Reason);

/// <summary>
/// A correction carries the receipt date, the general notes and the lines as they should
/// read now. Lines are identified by their existing id - an edit never renames the customer,
/// the warehouse or the item of a line, it only corrects quantities and descriptive data.
/// </summary>
public record UpdateRawMessageRequest(
    DateTime ReceiptDate,
    string? Notes,
    List<DyeHouseERP.Application.RawReceipts.Commands.RawMessageLineEditInput> Lines);
