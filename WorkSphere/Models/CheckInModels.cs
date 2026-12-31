using System.Text.Json.Serialization;

namespace WorkSphere.Models;

public class IntegrationsOptions
{
    public const string SectionName = "Integrations";

    /// <summary>
    /// Shared secret required in X-Api-Key or Authorization: Bearer header for integration endpoints.
    /// Leave empty to keep the integration API disabled.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Default nearest-minute rounding interval for check-in timestamps (0 disables rounding).
    /// </summary>
    public int DefaultRoundToMinutes { get; set; } = 5;

    /// <summary>
    /// Optional fallback employee (Id, Initials, or Name) when a check-in request omits Employee.
    /// </summary>
    public string? DefaultEmployee { get; set; }
}

public class CheckInIntegrationState
{
    private readonly object _lock = new();

    public DateTime? LastCheckInUtc { get; private set; }
    public string? LastEmployee { get; private set; }
    public string? LastOutcome { get; private set; }
    public string? LastSubCategory { get; private set; }
    public string? LastMessage { get; private set; }

    public void Record(string employeeName, string outcome, string? subCategory, string message)
    {
        lock (_lock)
        {
            LastCheckInUtc = DateTime.UtcNow;
            LastEmployee = employeeName;
            LastOutcome = outcome;
            LastSubCategory = subCategory;
            LastMessage = message;
        }
    }
}

public record CheckInRequest
{
    /// <summary>
    /// Employee identifier: database Id, Initials, or Name (case-insensitive).
    /// Falls back to Integrations:DefaultEmployee if omitted.
    /// </summary>
    public string? Employee { get; init; }

    /// <summary>
    /// Status to record: In-Office (default), Work From Home (wfh), Remote Location,
    /// or leave shortcuts (PTO, Sick Day, Comp Day, FMLA Day).
    /// </summary>
    public string? Status { get; init; }

    /// <summary>
    /// Optional custom details text. Uses sensible defaults per status when omitted.
    /// </summary>
    public string? Details { get; init; }

    /// <summary>
    /// Optional explicit timestamp (useful for delayed actionable notification confirmations).
    /// Defaults to current local time via IUserTimeService.
    /// </summary>
    public DateTimeOffset? Timestamp { get; init; }

    /// <summary>
    /// Optional nearest-minute rounding interval (e.g. 5 for :00, :05, :10...).
    /// Defaults to Integrations:DefaultRoundToMinutes (5). Set to 0 to disable rounding.
    /// </summary>
    public int? RoundToMinutes { get; init; }

    /// <summary>
    /// When true (default), avoids duplicate logs for the same employee and category on the same day.
    /// </summary>
    public bool SkipIfLoggedToday { get; init; } = true;

    /// <summary>
    /// When true (default), skips Work check-ins if the employee already has a Leave/Holiday entry today.
    /// </summary>
    public bool SkipIfOnLeave { get; init; } = true;

    /// <summary>
    /// When true, skips check-ins on Saturdays and Sundays.
    /// </summary>
    public bool SkipWeekends { get; init; } = false;

    /// <summary>
    /// When true, evaluates all guards and time rounding without writing to the database.
    /// </summary>
    public bool DryRun { get; init; } = false;
}

public enum CheckInErrorCode
{
    None = 0,
    InvalidRequest = 1,
    EmployeeNotFound = 2
}

public record CheckInResult
{
    public bool Success { get; init; }
    [JsonIgnore]
    public CheckInErrorCode ErrorCode { get; init; } = CheckInErrorCode.None;

    /// <summary>
    /// Outcome token: created, dry_run, skipped_duplicate, skipped_leave, skipped_weekend, or error.
    /// </summary>
    public string Outcome { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public int? WorkLogId { get; init; }
    public int? EmployeeId { get; init; }
    public string? EmployeeName { get; init; }
    public DateOnly? LogDate { get; init; }
    public TimeOnly? LogTime { get; init; }
    public string? MainCategory { get; init; }
    public string? SubCategory { get; init; }
    public string? Details { get; init; }
    public int? ExistingLogId { get; init; }
    public string? ExistingSubCategory { get; init; }

    public static CheckInResult Fail(CheckInErrorCode errorCode, string message) => new()
    {
        Success = false,
        ErrorCode = errorCode,
        Outcome = "error",
        Message = message
    };
}

public record CheckInLogSummary(
    int Id,
    TimeOnly? LogTime,
    string MainCategory,
    string SubCategory,
    string? Details);

public record CheckInStatusResult
{
    public bool Success { get; init; }
    [JsonIgnore]
    public CheckInErrorCode ErrorCode { get; init; } = CheckInErrorCode.None;
    public string? Message { get; init; }
    public int EmployeeId { get; init; }
    public string EmployeeName { get; init; } = string.Empty;
    public DateOnly Date { get; init; }
    public bool HasLoggedToday { get; init; }
    public bool HasWorkLog { get; init; }
    public bool IsOnLeave { get; init; }
    public string? CurrentStatus { get; init; }
    public List<CheckInLogSummary> Logs { get; init; } = [];

    public static CheckInStatusResult Fail(CheckInErrorCode errorCode, string message) => new()
    {
        Success = false,
        ErrorCode = errorCode,
        Message = message
    };
}
