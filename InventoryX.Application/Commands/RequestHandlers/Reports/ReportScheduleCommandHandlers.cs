using System.Net.Mail;
using System.Text.Json;
using AutoMapper;
using InventoryX.Application.Commands.Requests.Reports;
using InventoryX.Application.Exceptions;
using InventoryX.Application.Repository;
using InventoryX.Domain.Models.Auditing;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace InventoryX.Application.Commands.RequestHandlers.Reports;

public sealed class CreateReportScheduleCommandHandler(IAppDbContext context, IMapper mapper)
    : IRequestHandler<CreateReportScheduleCommand, ReportScheduleDto>
{
    private static readonly HashSet<string> SupportedReports =
        ["sales", "profit", "stock", "purchasing", "staff", "tax"];

    public async Task<ReportScheduleDto> Handle(CreateReportScheduleCommand request, CancellationToken cancellationToken)
    {
        if (request.Recipients.Count == 0 || request.Recipients.Any(recipient => !MailAddress.TryCreate(recipient, out _)))
            throw new FluentValidation.ValidationException("At least one valid report recipient is required.");
        var reportType = request.ReportType.Trim().ToLowerInvariant();
        var format = request.Format.Trim().ToLowerInvariant();
        if (!SupportedReports.Contains(reportType))
            throw new FluentValidation.ValidationException("Report type is invalid.");
        if (!Enum.IsDefined(request.Cadence) || !new[] { "csv", "xlsx", "pdf" }.Contains(format))
            throw new FluentValidation.ValidationException("Cadence or format is invalid.");
        if (!TryGetTimeZone(request.TimeZoneId, out var timeZone))
            throw new FluentValidation.ValidationException("Time zone is invalid.");
        var schedule = new ReportSchedule
        {
            ReportType = reportType,
            Cadence = request.Cadence,
            Format = format,
            RecipientsJson = JsonSerializer.Serialize(request.Recipients.Select(recipient => recipient.Trim()).Distinct(StringComparer.OrdinalIgnoreCase)),
            LocationId = request.LocationId,
            CategoryId = request.CategoryId,
            StaffId = request.StaffId,
            TimeZoneId = timeZone.Id,
            NextRunAt = CalculateNextRun(DateTime.UtcNow, request.Cadence, timeZone),
        };
        context.ReportSchedules.Add(schedule);
        await context.SaveChangesAsync(cancellationToken);
        return mapper.Map<ReportScheduleDto>(schedule);
    }

    public static DateTime CalculateNextRun(DateTime from, ReportCadence cadence) => CalculateNextRun(from, cadence, TimeZoneInfo.Utc);

    public static DateTime CalculateNextRun(DateTime from, ReportCadence cadence, TimeZoneInfo timeZone)
    {
        var localNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(from, DateTimeKind.Utc), timeZone);
        var localNext = cadence switch
        {
            ReportCadence.Daily => localNow.Date.AddDays(1),
            ReportCadence.Weekly => localNow.Date.AddDays(7),
            ReportCadence.Monthly => localNow.Date.AddMonths(1),
            _ => localNow.AddDays(1),
        };
        return TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(localNext, DateTimeKind.Unspecified), timeZone);
    }

    public static bool TryGetTimeZone(string? id, out TimeZoneInfo timeZone)
    {
        try { timeZone = TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(id) ? "UTC" : id); return true; }
        catch (TimeZoneNotFoundException) { timeZone = TimeZoneInfo.Utc; return false; }
        catch (InvalidTimeZoneException) { timeZone = TimeZoneInfo.Utc; return false; }
    }
}

public sealed class UpdateReportScheduleCommandHandler(IAppDbContext context, IMapper mapper)
    : IRequestHandler<UpdateReportScheduleCommand, ReportScheduleDto>
{
    public async Task<ReportScheduleDto> Handle(UpdateReportScheduleCommand request, CancellationToken cancellationToken)
    {
        var schedule = await context.ReportSchedules.SingleOrDefaultAsync(item => item.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("Report schedule not found.");
        if (schedule.Version != request.ExpectedVersion)
            throw new ConflictException("The report schedule changed. Reload it and review your edits.");
        var format = request.Format.Trim().ToLowerInvariant();
        var reportType = request.ReportType.Trim().ToLowerInvariant();
        if (!new[] { "sales", "profit", "stock", "purchasing", "staff", "tax" }.Contains(reportType)
            || !Enum.IsDefined(request.Cadence) || !new[] { "csv", "xlsx", "pdf" }.Contains(format)
            || request.Recipients.Count == 0 || request.Recipients.Any(recipient => !MailAddress.TryCreate(recipient, out _)))
            throw new FluentValidation.ValidationException("Review the report format, cadence, and recipient addresses.");
        if (!CreateReportScheduleCommandHandler.TryGetTimeZone(request.TimeZoneId, out var timeZone))
            throw new FluentValidation.ValidationException("Time zone is invalid.");
        schedule.Cadence = request.Cadence;
        schedule.ReportType = reportType;
        schedule.Format = format;
        schedule.RecipientsJson = JsonSerializer.Serialize(request.Recipients.Select(item => item.Trim()).Distinct(StringComparer.OrdinalIgnoreCase));
        schedule.TimeZoneId = timeZone.Id;
        schedule.IsActive = request.IsEnabled;
        schedule.NextRunAt = CreateReportScheduleCommandHandler.CalculateNextRun(DateTime.UtcNow, request.Cadence, timeZone);
        schedule.Version++;
        try { await context.SaveChangesAsync(cancellationToken); }
        catch (DbUpdateConcurrencyException)
        {
            throw new ConflictException("The report schedule changed. Reload it and review your edits.");
        }
        return mapper.Map<ReportScheduleDto>(schedule);
    }
}

public sealed class DeleteReportScheduleCommandHandler(IAppDbContext context) : IRequestHandler<DeleteReportScheduleCommand, bool>
{
    public async Task<bool> Handle(DeleteReportScheduleCommand request, CancellationToken cancellationToken)
    {
        var schedule = await context.ReportSchedules.SingleOrDefaultAsync(item => item.Id == request.Id, cancellationToken)
            ?? throw new NotFoundException("Report schedule not found.");
        schedule.IsActive = false;
        await context.SaveChangesAsync(cancellationToken);
        return true;
    }
}
