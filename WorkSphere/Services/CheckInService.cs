using Microsoft.Extensions.Options;
using WorkSphere.Models;

namespace WorkSphere.Services;

public class CheckInService(
    IWorkLogService workLogService,
    IUserTimeService userTimeService,
    IOptions<IntegrationsOptions> options,
    CheckInIntegrationState integrationState,
    ILogger<CheckInService> logger) : ICheckInService
{
    private sealed record ResolvedStatus(
        string MainCategory,
        string SubCategory,
        string DefaultDetails,
        bool IncludeTime,
        bool UsesCompTime);

    public async Task<CheckInResult> CheckInAsync(CheckInRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var integrationsOptions = options.Value;
        var employeeKey = string.IsNullOrWhiteSpace(request.Employee)
            ? integrationsOptions.DefaultEmployee
            : request.Employee;

        if (string.IsNullOrWhiteSpace(employeeKey))
        {
            return CheckInResult.Fail(
                CheckInErrorCode.InvalidRequest,
                "Employee is required (provide employee id, initials, or name, or configure Integrations:DefaultEmployee).");
        }

        if (!TryResolveStatus(request.Status, out var resolvedStatus))
        {
            return CheckInResult.Fail(
                CheckInErrorCode.InvalidRequest,
                $"Unsupported status '{request.Status}'. Supported values: In-Office, Work From Home (wfh), Remote Location, PTO, Sick Day, Comp Day, FMLA Day.");
        }

        var roundToMinutes = request.RoundToMinutes ?? integrationsOptions.DefaultRoundToMinutes;
        if (roundToMinutes is < 0 or > 60)
        {
            return CheckInResult.Fail(
                CheckInErrorCode.InvalidRequest,
                "RoundToMinutes must be between 0 and 60.");
        }

        var employee = await FindEmployeeAsync(employeeKey);
        if (employee is null)
        {
            return CheckInResult.Fail(
                CheckInErrorCode.EmployeeNotFound,
                $"Employee '{employeeKey.Trim()}' was not found.");
        }

        var localDateTime = ResolveLocalDateTime(request.Timestamp);
        var roundedDateTime = resolvedStatus.IncludeTime
            ? RoundToNearestMinutes(localDateTime, roundToMinutes)
            : localDateTime;

        var logDate = DateOnly.FromDateTime(roundedDateTime);
        TimeOnly? logTime = resolvedStatus.IncludeTime
            ? TimeOnly.FromDateTime(roundedDateTime)
            : null;

        var details = string.IsNullOrWhiteSpace(request.Details)
            ? resolvedStatus.DefaultDetails
            : request.Details.Trim();

        if (request.SkipWeekends && logDate.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday)
        {
            var weekendMessage = $"Skipped {resolvedStatus.SubCategory} check-in for {employee.Name} on weekend ({logDate:yyyy-MM-dd}).";
            if (!request.DryRun)
            {
                integrationState.Record(employee.Name, "skipped_weekend", resolvedStatus.SubCategory, weekendMessage);
            }

            return new CheckInResult
            {
                Success = true,
                Outcome = "skipped_weekend",
                Message = weekendMessage,
                EmployeeId = employee.Id,
                EmployeeName = employee.Name,
                LogDate = logDate,
                LogTime = logTime,
                MainCategory = resolvedStatus.MainCategory,
                SubCategory = resolvedStatus.SubCategory,
                Details = details
            };
        }

        var existingLogs = (await workLogService.GetWorkLogsByDateRangeAsync(logDate, logDate))
            .Where(l => l.EmployeeId == employee.Id)
            .ToList();

        if (request.SkipIfOnLeave && string.Equals(resolvedStatus.MainCategory, "Work", StringComparison.OrdinalIgnoreCase))
        {
            var existingLeave = existingLogs.FirstOrDefault(l =>
                string.Equals(l.MainCategory, "Leave", StringComparison.OrdinalIgnoreCase));

            if (existingLeave is not null)
            {
                var leaveMessage = $"Skipped {resolvedStatus.SubCategory} check-in for {employee.Name} on {logDate:yyyy-MM-dd}: already marked as {existingLeave.SubCategory}.";
                if (!request.DryRun)
                {
                    integrationState.Record(employee.Name, "skipped_leave", existingLeave.SubCategory, leaveMessage);
                }

                return new CheckInResult
                {
                    Success = true,
                    Outcome = "skipped_leave",
                    Message = leaveMessage,
                    EmployeeId = employee.Id,
                    EmployeeName = employee.Name,
                    LogDate = logDate,
                    LogTime = logTime,
                    MainCategory = resolvedStatus.MainCategory,
                    SubCategory = resolvedStatus.SubCategory,
                    Details = details,
                    ExistingLogId = existingLeave.Id,
                    ExistingSubCategory = existingLeave.SubCategory
                };
            }
        }

        if (request.SkipIfLoggedToday)
        {
            var existingDuplicate = string.Equals(resolvedStatus.MainCategory, "Work", StringComparison.OrdinalIgnoreCase)
                ? existingLogs.FirstOrDefault(l => string.Equals(l.MainCategory, "Work", StringComparison.OrdinalIgnoreCase))
                : existingLogs.FirstOrDefault(l =>
                    string.Equals(l.MainCategory, resolvedStatus.MainCategory, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(l.SubCategory, resolvedStatus.SubCategory, StringComparison.OrdinalIgnoreCase));

            if (existingDuplicate is not null)
            {
                var duplicateMessage = $"Skipped duplicate check-in for {employee.Name} on {logDate:yyyy-MM-dd}: already logged as {existingDuplicate.SubCategory}.";
                if (!request.DryRun)
                {
                    integrationState.Record(employee.Name, "skipped_duplicate", existingDuplicate.SubCategory, duplicateMessage);
                }

                return new CheckInResult
                {
                    Success = true,
                    Outcome = "skipped_duplicate",
                    Message = duplicateMessage,
                    EmployeeId = employee.Id,
                    EmployeeName = employee.Name,
                    LogDate = logDate,
                    LogTime = existingDuplicate.LogTime ?? logTime,
                    MainCategory = resolvedStatus.MainCategory,
                    SubCategory = resolvedStatus.SubCategory,
                    Details = details,
                    ExistingLogId = existingDuplicate.Id,
                    ExistingSubCategory = existingDuplicate.SubCategory
                };
            }
        }

        if (request.DryRun)
        {
            var timeDisplay = logTime.HasValue ? $" at {logTime.Value:HH:mm}" : string.Empty;
            return new CheckInResult
            {
                Success = true,
                Outcome = "dry_run",
                Message = $"Dry run: would log {resolvedStatus.SubCategory} for {employee.Name} on {logDate:yyyy-MM-dd}{timeDisplay}.",
                EmployeeId = employee.Id,
                EmployeeName = employee.Name,
                LogDate = logDate,
                LogTime = logTime,
                MainCategory = resolvedStatus.MainCategory,
                SubCategory = resolvedStatus.SubCategory,
                Details = details
            };
        }

        var newLog = new WorkLog
        {
            LogDate = logDate,
            LogTime = logTime,
            EmployeeId = employee.Id,
            MainCategory = resolvedStatus.MainCategory,
            SubCategory = resolvedStatus.SubCategory,
            Details = details,
            OriginalDetails = details,
            EarnsCompTime = false,
            UsesCompTime = resolvedStatus.UsesCompTime,
            Hours = 0
        };

        await workLogService.AddWorkLogAsync(newLog);

        var createdTimeDisplay = logTime.HasValue ? $" at {logTime.Value:HH:mm}" : string.Empty;
        var createdMessage = $"Logged {resolvedStatus.SubCategory} for {employee.Name} on {logDate:yyyy-MM-dd}{createdTimeDisplay}.";
        logger.LogInformation("Integration check-in created: {Message} (WorkLogId={WorkLogId})", createdMessage, newLog.Id);
        integrationState.Record(employee.Name, "created", resolvedStatus.SubCategory, createdMessage);

        return new CheckInResult
        {
            Success = true,
            Outcome = "created",
            Message = createdMessage,
            WorkLogId = newLog.Id > 0 ? newLog.Id : null,
            EmployeeId = employee.Id,
            EmployeeName = employee.Name,
            LogDate = logDate,
            LogTime = logTime,
            MainCategory = resolvedStatus.MainCategory,
            SubCategory = resolvedStatus.SubCategory,
            Details = details
        };
    }

    public async Task<CheckInStatusResult> GetStatusAsync(string? employeeIdentifier, DateOnly? targetDate = null)
    {
        var employeeKey = string.IsNullOrWhiteSpace(employeeIdentifier)
            ? options.Value.DefaultEmployee
            : employeeIdentifier;

        if (string.IsNullOrWhiteSpace(employeeKey))
        {
            return CheckInStatusResult.Fail(
                CheckInErrorCode.InvalidRequest,
                "Employee query parameter is required (or configure Integrations:DefaultEmployee).");
        }

        var employee = await FindEmployeeAsync(employeeKey);
        if (employee is null)
        {
            return CheckInStatusResult.Fail(
                CheckInErrorCode.EmployeeNotFound,
                $"Employee '{employeeKey.Trim()}' was not found.");
        }

        var date = targetDate ?? userTimeService.GetToday();
        var logs = (await workLogService.GetWorkLogsByDateRangeAsync(date, date))
            .Where(l => l.EmployeeId == employee.Id)
            .OrderByDescending(l => l.LogTime)
            .ThenByDescending(l => l.Id)
            .ToList();

        var hasWorkLog = logs.Any(l => string.Equals(l.MainCategory, "Work", StringComparison.OrdinalIgnoreCase));
        var isOnLeave = logs.Any(l => string.Equals(l.MainCategory, "Leave", StringComparison.OrdinalIgnoreCase));
        var currentStatus = logs.FirstOrDefault()?.SubCategory;

        return new CheckInStatusResult
        {
            Success = true,
            EmployeeId = employee.Id,
            EmployeeName = employee.Name,
            Date = date,
            HasLoggedToday = logs.Count > 0,
            HasWorkLog = hasWorkLog,
            IsOnLeave = isOnLeave,
            CurrentStatus = currentStatus,
            Logs = logs
                .Select(l => new CheckInLogSummary(l.Id, l.LogTime, l.MainCategory, l.SubCategory, l.Details))
                .ToList()
        };
    }

    public static DateTime RoundToNearestMinutes(DateTime localDateTime, int roundToMinutes)
    {
        if (roundToMinutes <= 0)
        {
            return new DateTime(
                localDateTime.Year,
                localDateTime.Month,
                localDateTime.Day,
                localDateTime.Hour,
                localDateTime.Minute,
                0,
                localDateTime.Kind);
        }

        var intervalSeconds = roundToMinutes * 60.0;
        var totalSeconds = localDateTime.TimeOfDay.TotalSeconds;
        var roundedIntervals = Math.Round(totalSeconds / intervalSeconds, MidpointRounding.AwayFromZero);
        var roundedMinutes = roundedIntervals * roundToMinutes;

        return localDateTime.Date.AddMinutes(roundedMinutes);
    }

    private DateTime ResolveLocalDateTime(DateTimeOffset? requestedTimestamp)
    {
        if (!requestedTimestamp.HasValue)
        {
            return userTimeService.GetNow();
        }

        return TimeZoneInfo.ConvertTime(requestedTimestamp.Value, userTimeService.GetTimeZone()).DateTime;
    }

    private async Task<Employee?> FindEmployeeAsync(string identifier)
    {
        var trimmed = identifier.Trim();
        var employees = (await workLogService.GetEmployeesAsync()).ToList();

        if (int.TryParse(trimmed, out var id))
        {
            var byId = employees.FirstOrDefault(e => e.Id == id);
            if (byId is not null)
            {
                return byId;
            }
        }

        return employees.FirstOrDefault(e => string.Equals(e.Initials, trimmed, StringComparison.OrdinalIgnoreCase))
            ?? employees.FirstOrDefault(e => string.Equals(e.Name, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    private static bool TryResolveStatus(string? rawStatus, out ResolvedStatus resolved)
    {
        var normalized = string.IsNullOrWhiteSpace(rawStatus)
            ? "in-office"
            : rawStatus.Trim().ToLowerInvariant();

        switch (normalized)
        {
            case "in-office":
            case "in office":
            case "inoffice":
            case "office":
            case "at work":
            case "at-work":
            case "work":
                resolved = new ResolvedStatus("Work", "In-Office", "Work Arrival", IncludeTime: true, UsesCompTime: false);
                return true;

            case "work from home":
            case "work-from-home":
            case "wfh":
            case "home":
                resolved = new ResolvedStatus("Work", "Work From Home", "Working From Home", IncludeTime: true, UsesCompTime: false);
                return true;

            case "remote":
            case "remote location":
            case "remote-location":
                resolved = new ResolvedStatus("Work", "Remote Location", "Working Remotely", IncludeTime: true, UsesCompTime: false);
                return true;

            case "pto":
            case "vacation":
                resolved = new ResolvedStatus("Leave", "PTO", "PTO", IncludeTime: false, UsesCompTime: false);
                return true;

            case "sick":
            case "sick day":
            case "sick-day":
                resolved = new ResolvedStatus("Leave", "Sick Day", "Sick Day", IncludeTime: false, UsesCompTime: false);
                return true;

            case "comp":
            case "comp day":
            case "comp-day":
                resolved = new ResolvedStatus("Leave", "Comp Day", "Comp Day", IncludeTime: false, UsesCompTime: true);
                return true;

            case "fmla":
            case "fmla day":
            case "fmla-day":
                resolved = new ResolvedStatus("Leave", "FMLA Day", "FMLA Day", IncludeTime: false, UsesCompTime: false);
                return true;

            default:
                resolved = default!;
                return false;
        }
    }
}
