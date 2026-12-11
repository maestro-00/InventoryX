using System.ComponentModel.DataAnnotations;
using InventoryX.Application.Commands.Requests.Reports;
using InventoryX.Application.DTOs.Common;
using InventoryX.Application.Queries.Requests.Reports;
using InventoryX.Application.Services.IServices;
using InventoryX.Domain.Models.Tenancy;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryX.Presentation.Controllers.v1;

[Route("api/v1/reports")]
[Authorize(Roles = "Owner,Administrator,Manager,Accountant")]
public sealed class ReportsController(ISender sender, IPosAccess access) : ApiControllerBase
{
    [HttpGet("sales")]
    public Task<SalesReportDto> Sales([FromQuery] ReportFilter filter, CancellationToken ct) => sender.Send(new GetSalesReportQuery(filter), ct);

    [HttpGet("profit")]
    [Authorize(Roles = "Owner,Administrator,Manager,Accountant")]
    public async Task<ProfitReportDto> Profit([FromQuery] ReportFilter filter, CancellationToken ct)
    {
        await access.RequireAsync(Permission.ViewProfit, ct);
        return await sender.Send(new GetProfitReportQuery(filter), ct);
    }

    [HttpGet("stock")]
    public Task<StockReportDto> Stock([FromQuery] ReportFilter filter, CancellationToken ct) => sender.Send(new GetStockReportQuery(filter), ct);

    [HttpGet("purchasing")]
    public Task<PurchasingReportDto> Purchasing([FromQuery] ReportFilter filter, CancellationToken ct) => sender.Send(new GetPurchasingReportQuery(filter), ct);

    [HttpGet("staff")]
    public Task<StaffReportDto> Staff([FromQuery] ReportFilter filter, CancellationToken ct) => sender.Send(new GetStaffReportQuery(filter), ct);

    [HttpGet("tax")]
    public Task<TaxReportDto> Tax([FromQuery] ReportFilter filter, CancellationToken ct) =>
        sender.Send(new GetTaxReportQuery(filter.From, filter.To, filter.LocationId, filter.CategoryId, filter.StaffId), ct);

    [HttpPost("schedules")]
    public async Task<ReportScheduleDto> CreateSchedule(CreateReportScheduleCommand command, CancellationToken ct)
    {
        if (string.Equals(command.ReportType, "profit", StringComparison.OrdinalIgnoreCase)) await access.RequireAsync(Permission.ViewProfit, ct);
        return await sender.Send(command, ct);
    }

    [HttpGet("schedules")]
    public Task<PagedResult<ReportScheduleDto>> ListSchedules(
        [FromQuery, Range(1, int.MaxValue)] int page = 1,
        [FromQuery, Range(1, PageRequest.MaxPageSize)] int pageSize = PageRequest.DefaultPageSize,
        CancellationToken ct = default) =>
        sender.Send(new GetReportSchedulesQuery { Page = page, PageSize = pageSize }, ct);

    [HttpGet("schedules/{id:guid}")]
    public Task<ReportScheduleDto> GetSchedule(Guid id, CancellationToken ct) =>
        sender.Send(new GetReportScheduleQuery(id), ct);

    [HttpPatch("schedules/{id:guid}")]
    public async Task<ReportScheduleDto> UpdateSchedule(Guid id, UpdateReportScheduleCommand command, CancellationToken ct)
    {
        if (string.Equals(command.ReportType, "profit", StringComparison.OrdinalIgnoreCase)) await access.RequireAsync(Permission.ViewProfit, ct);
        return await sender.Send(command with { Id = id }, ct);
    }

    [HttpDelete("schedules/{id:guid}")]
    public Task<bool> DeleteSchedule(Guid id, CancellationToken ct) => sender.Send(new DeleteReportScheduleCommand(id), ct);

    [HttpGet("{reportType}/export")]
    public async Task<IActionResult> Export(string reportType, string format, [FromQuery] ReportFilter filter, CancellationToken ct)
    {
        if (string.Equals(reportType, "profit", StringComparison.OrdinalIgnoreCase)) await access.RequireAsync(Permission.ViewProfit, ct);
        var result = await sender.Send(new ExportReportCommand(reportType, format, filter), ct);
        if (result.Accepted) return AcceptedAtAction(nameof(PollExport), new { id = result.JobId }, new { jobId = result.JobId, status = result.Status.ToString(), expiresAt = result.ExpiresAt });
        return File(result.Content!, result.ContentType!, result.FileName);
    }

    [HttpGet("export-jobs/{id:guid}")]
    [ProducesResponseType(typeof(ReportExportJobStatusDto), StatusCodes.Status202Accepted)]
    [ProducesResponseType(typeof(ReportExportJobStatusDto), StatusCodes.Status410Gone)]
    public async Task<IActionResult> PollExport(Guid id, CancellationToken ct)
    {
        var result = await sender.Send(new GetReportExportJobQuery(id), ct);
        if (result.Status == Domain.Models.Auditing.ReportExportStatus.Expired)
            return StatusCode(StatusCodes.Status410Gone, new ReportExportJobStatusDto(id, result.Status, result.ExpiresAt, result.Error));
        if (result.Status == Domain.Models.Auditing.ReportExportStatus.Pending) return Accepted(new ReportExportJobStatusDto(id, result.Status, result.ExpiresAt));
        if (result.Status == Domain.Models.Auditing.ReportExportStatus.Failed) return Problem(result.Error, statusCode: 500);
        return File(result.Content!, result.ContentType!, result.FileName);
    }
}
