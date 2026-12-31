using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using WorkSphere.Endpoints;
using WorkSphere.Models;
using WorkSphere.Services;
using Xunit;

namespace WorkSphere.Tests;

public class CheckInServiceTests
{
    private static readonly Employee Joshua = new() { Id = 1, Name = "Joshua", Initials = "J" };
    private static readonly Employee Darin = new() { Id = 2, Name = "Darin", Initials = "D" };

    private static (CheckInService Service, Mock<IWorkLogService> WorkLogMock, Mock<IUserTimeService> TimeMock, CheckInIntegrationState State)
        CreateSut(IntegrationsOptions? options = null, DateTime? currentLocalTime = null, TimeZoneInfo? timeZone = null)
    {
        var workLogMock = new Mock<IWorkLogService>();
        workLogMock.Setup(s => s.GetEmployeesAsync()).ReturnsAsync([Joshua, Darin]);
        workLogMock.Setup(s => s.GetWorkLogsByDateRangeAsync(It.IsAny<DateOnly>(), It.IsAny<DateOnly>()))
            .ReturnsAsync([]);
        workLogMock.Setup(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()))
            .Callback<WorkLog>(log => log.Id = 99)
            .Returns(Task.CompletedTask);

        var now = currentLocalTime ?? new DateTime(2026, 12, 31, 8, 13, 20);
        var tz = timeZone ?? TimeZoneInfo.Utc;

        var timeMock = new Mock<IUserTimeService>();
        timeMock.Setup(t => t.GetNow()).Returns(now);
        timeMock.Setup(t => t.GetToday()).Returns(DateOnly.FromDateTime(now));
        timeMock.Setup(t => t.GetTimeZone()).Returns(tz);

        var state = new CheckInIntegrationState();
        var opts = Options.Create(options ?? new IntegrationsOptions { ApiKey = "test-secret", DefaultRoundToMinutes = 5 });
        var service = new CheckInService(
            workLogMock.Object,
            timeMock.Object,
            opts,
            state,
            Mock.Of<ILogger<CheckInService>>());

        return (service, workLogMock, timeMock, state);
    }

    [Theory]
    [InlineData(8, 12, 29, 5, 2026, 12, 31, 8, 10)]
    [InlineData(8, 12, 30, 5, 2026, 12, 31, 8, 15)]
    [InlineData(8, 13, 0, 5, 2026, 12, 31, 8, 15)]
    [InlineData(8, 15, 0, 5, 2026, 12, 31, 8, 15)]
    [InlineData(8, 17, 0, 5, 2026, 12, 31, 8, 15)]
    [InlineData(8, 18, 0, 5, 2026, 12, 31, 8, 20)]
    [InlineData(8, 13, 45, 0, 2026, 12, 31, 8, 13)]
    [InlineData(23, 58, 0, 5, 2027, 1, 1, 0, 0)]
    public void RoundToNearestMinutes_RoundsExpectedTimeAndRollover(
        int hour, int minute, int second, int interval,
        int expYear, int expMonth, int expDay, int expHour, int expMinute)
    {
        var input = new DateTime(2026, 12, 31, hour, minute, second);
        var rounded = CheckInService.RoundToNearestMinutes(input, interval);

        Assert.Equal(new DateTime(expYear, expMonth, expDay, expHour, expMinute, 0), rounded);
    }

    [Theory]
    [InlineData("Joshua")]
    [InlineData("joshua")]
    [InlineData("J")]
    [InlineData("j")]
    [InlineData("1")]
    public async Task CheckInAsync_ResolvesEmployeeByNameInitialsOrId_AndCreatesRoundedInOfficeLog(string identifier)
    {
        var (service, workLogMock, _, state) = CreateSut(currentLocalTime: new DateTime(2026, 12, 31, 8, 17, 45));
        WorkLog? captured = null;
        workLogMock.Setup(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()))
            .Callback<WorkLog>(log =>
            {
                log.Id = 42;
                captured = log;
            })
            .Returns(Task.CompletedTask);

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = identifier,
            Status = "In-Office"
        });

        Assert.True(result.Success);
        Assert.Equal("created", result.Outcome);
        Assert.Equal(42, result.WorkLogId);
        Assert.Equal(Joshua.Id, result.EmployeeId);
        Assert.Equal(new DateOnly(2026, 12, 31), result.LogDate);
        Assert.Equal(new TimeOnly(8, 20), result.LogTime);
        Assert.Equal("Work", result.MainCategory);
        Assert.Equal("In-Office", result.SubCategory);
        Assert.Equal("Work Arrival", result.Details);

        Assert.NotNull(captured);
        Assert.Equal("Work Arrival", captured.OriginalDetails);
        Assert.Equal("created", state.LastOutcome);
        Assert.Equal("Joshua", state.LastEmployee);
    }

    [Fact]
    public async Task CheckInAsync_WfhWithExplicitTimestamp_ConvertsToConfiguredTimeZoneAndRounds()
    {
        var easternTz = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");
        var (service, workLogMock, _, _) = CreateSut(timeZone: easternTz);

        // 13:23:10 UTC = 08:23:10 EST -> rounds to 08:25
        var detectedUtc = new DateTimeOffset(2026, 12, 31, 13, 23, 10, TimeSpan.Zero);

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = "Joshua",
            Status = "wfh",
            Timestamp = detectedUtc
        });

        Assert.True(result.Success);
        Assert.Equal("created", result.Outcome);
        Assert.Equal("Work", result.MainCategory);
        Assert.Equal("Work From Home", result.SubCategory);
        Assert.Equal("Working From Home", result.Details);
        Assert.Equal(new DateOnly(2026, 12, 31), result.LogDate);
        Assert.Equal(new TimeOnly(8, 25), result.LogTime);
        workLogMock.Verify(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()), Times.Once);
    }

    [Fact]
    public async Task CheckInAsync_LeaveShortcut_CreatesAllDayLeaveEntry()
    {
        var (service, workLogMock, _, _) = CreateSut();
        WorkLog? captured = null;
        workLogMock.Setup(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()))
            .Callback<WorkLog>(log => { log.Id = 77; captured = log; })
            .Returns(Task.CompletedTask);

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = "Joshua",
            Status = "Comp Day"
        });

        Assert.True(result.Success);
        Assert.Equal("created", result.Outcome);
        Assert.Equal("Leave", result.MainCategory);
        Assert.Equal("Comp Day", result.SubCategory);
        Assert.Null(result.LogTime);
        Assert.NotNull(captured);
        Assert.Null(captured.LogTime);
        Assert.True(captured.UsesCompTime);
    }

    [Fact]
    public async Task CheckInAsync_SkipsDuplicateWhenEmployeeAlreadyLoggedWorkToday()
    {
        var (service, workLogMock, _, _) = CreateSut(currentLocalTime: new DateTime(2026, 12, 31, 12, 42, 0));
        var date = new DateOnly(2026, 12, 31);

        workLogMock.Setup(s => s.GetWorkLogsByDateRangeAsync(date, date))
            .ReturnsAsync([
                new WorkLog
                {
                    Id = 10,
                    EmployeeId = Joshua.Id,
                    LogDate = date,
                    LogTime = new TimeOnly(8, 15),
                    MainCategory = "Work",
                    SubCategory = "In-Office"
                }
            ]);

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = "Joshua",
            Status = "In-Office"
        });

        Assert.True(result.Success);
        Assert.Equal("skipped_duplicate", result.Outcome);
        Assert.Equal(10, result.ExistingLogId);
        Assert.Equal("In-Office", result.ExistingSubCategory);
        workLogMock.Verify(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()), Times.Never);
    }

    [Fact]
    public async Task CheckInAsync_SkipsWorkCheckInWhenEmployeeHasLeaveOrHolidayToday()
    {
        var (service, workLogMock, _, _) = CreateSut(currentLocalTime: new DateTime(2026, 12, 31, 8, 30, 0));
        var date = new DateOnly(2026, 12, 31);

        workLogMock.Setup(s => s.GetWorkLogsByDateRangeAsync(date, date))
            .ReturnsAsync([
                new WorkLog
                {
                    Id = 20,
                    EmployeeId = Joshua.Id,
                    LogDate = date,
                    MainCategory = "Leave",
                    SubCategory = "Holiday",
                    Details = "New Year's Eve"
                }
            ]);

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = "Joshua",
            Status = "wfh"
        });

        Assert.True(result.Success);
        Assert.Equal("skipped_leave", result.Outcome);
        Assert.Equal(20, result.ExistingLogId);
        Assert.Equal("Holiday", result.ExistingSubCategory);
        workLogMock.Verify(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()), Times.Never);
    }

    [Fact]
    public async Task CheckInAsync_SkipsWeekendWhenConfigured()
    {
        // 2027-01-02 is a Saturday
        var (service, workLogMock, _, _) = CreateSut(currentLocalTime: new DateTime(2027, 1, 2, 8, 30, 0));

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = "Joshua",
            Status = "wfh",
            SkipWeekends = true
        });

        Assert.True(result.Success);
        Assert.Equal("skipped_weekend", result.Outcome);
        workLogMock.Verify(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()), Times.Never);
    }

    [Fact]
    public async Task CheckInAsync_DryRun_DoesNotWriteOrMutateIntegrationState()
    {
        var (service, workLogMock, _, state) = CreateSut(currentLocalTime: new DateTime(2026, 12, 31, 8, 14, 0));

        var result = await service.CheckInAsync(new CheckInRequest
        {
            Employee = "Joshua",
            Status = "In-Office",
            DryRun = true
        });

        Assert.True(result.Success);
        Assert.Equal("dry_run", result.Outcome);
        Assert.Equal(new TimeOnly(8, 15), result.LogTime);
        Assert.Null(state.LastCheckInUtc);
        workLogMock.Verify(s => s.AddWorkLogAsync(It.IsAny<WorkLog>()), Times.Never);
    }

    [Fact]
    public async Task CheckInAsync_UsesDefaultEmployeeWhenOmitted()
    {
        var (service, _, _, _) = CreateSut(options: new IntegrationsOptions
        {
            ApiKey = "secret",
            DefaultEmployee = "J",
            DefaultRoundToMinutes = 5
        });

        var result = await service.CheckInAsync(new CheckInRequest { Status = "In-Office" });

        Assert.True(result.Success);
        Assert.Equal("Joshua", result.EmployeeName);
    }

    [Fact]
    public async Task CheckInAsync_ReturnsErrorForUnknownEmployeeOrUnsupportedStatus()
    {
        var (service, _, _, _) = CreateSut();

        var missingEmp = await service.CheckInAsync(new CheckInRequest { Employee = "Nobody" });
        Assert.False(missingEmp.Success);
        Assert.Equal(CheckInErrorCode.EmployeeNotFound, missingEmp.ErrorCode);

        var badStatus = await service.CheckInAsync(new CheckInRequest { Employee = "Joshua", Status = "On Mars" });
        Assert.False(badStatus.Success);
        Assert.Equal(CheckInErrorCode.InvalidRequest, badStatus.ErrorCode);
    }

    [Fact]
    public async Task GetStatusAsync_ReturnsTodaysStatusSummary()
    {
        var (service, workLogMock, _, _) = CreateSut(currentLocalTime: new DateTime(2026, 12, 31, 9, 0, 0));
        var date = new DateOnly(2026, 12, 31);

        workLogMock.Setup(s => s.GetWorkLogsByDateRangeAsync(date, date))
            .ReturnsAsync([
                new WorkLog
                {
                    Id = 55,
                    EmployeeId = Joshua.Id,
                    LogDate = date,
                    LogTime = new TimeOnly(8, 20),
                    MainCategory = "Work",
                    SubCategory = "Work From Home",
                    Details = "Working From Home"
                },
                new WorkLog
                {
                    Id = 56,
                    EmployeeId = Darin.Id,
                    LogDate = date,
                    LogTime = new TimeOnly(8, 30),
                    MainCategory = "Work",
                    SubCategory = "In-Office"
                }
            ]);

        var status = await service.GetStatusAsync("Joshua");

        Assert.True(status.Success);
        Assert.Equal(Joshua.Id, status.EmployeeId);
        Assert.True(status.HasLoggedToday);
        Assert.True(status.HasWorkLog);
        Assert.False(status.IsOnLeave);
        Assert.Equal("Work From Home", status.CurrentStatus);
        Assert.Single(status.Logs);
    }

    [Fact]
    public void IsValidApiKey_ValidatesXApiKeyAndBearerHeaders()
    {
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Headers[CheckInEndpoints.ApiKeyHeaderName] = "super-secret-key";
        Assert.True(CheckInEndpoints.IsValidApiKey(httpContext.Request, "super-secret-key"));
        Assert.False(CheckInEndpoints.IsValidApiKey(httpContext.Request, "wrong-key"));

        var bearerContext = new DefaultHttpContext();
        bearerContext.Request.Headers["Authorization"] = "Bearer super-secret-key";
        Assert.True(CheckInEndpoints.IsValidApiKey(bearerContext.Request, "super-secret-key"));

        var emptyContext = new DefaultHttpContext();
        Assert.False(CheckInEndpoints.IsValidApiKey(emptyContext.Request, "super-secret-key"));
        Assert.False(CheckInEndpoints.IsValidApiKey(httpContext.Request, ""));
    }

    [Fact]
    public async Task ApiKeyEndpointFilter_Returns503WhenDisabledAnd401WhenUnauthorized()
    {
        var disabledFilter = new ApiKeyEndpointFilter(Options.Create(new IntegrationsOptions { ApiKey = "" }));
        var context = new DefaultEndpointFilterInvocationContext(new DefaultHttpContext());
        var disabledResult = await disabledFilter.InvokeAsync(context, _ => ValueTask.FromResult<object?>("ok"));
        var disabledStatus = Assert.IsAssignableFrom<IStatusCodeHttpResult>(disabledResult);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, disabledStatus.StatusCode);

        var enabledFilter = new ApiKeyEndpointFilter(Options.Create(new IntegrationsOptions { ApiKey = "expected-key" }));
        var unauthorizedResult = await enabledFilter.InvokeAsync(context, _ => ValueTask.FromResult<object?>("ok"));
        var unauthorizedStatus = Assert.IsAssignableFrom<IStatusCodeHttpResult>(unauthorizedResult);
        Assert.Equal(StatusCodes.Status401Unauthorized, unauthorizedStatus.StatusCode);

        var authedHttpContext = new DefaultHttpContext();
        authedHttpContext.Request.Headers[CheckInEndpoints.ApiKeyHeaderName] = "expected-key";
        var authedContext = new DefaultEndpointFilterInvocationContext(authedHttpContext);
        var okResult = await enabledFilter.InvokeAsync(authedContext, _ => ValueTask.FromResult<object?>("ok"));
        Assert.Equal("ok", okResult);
    }
}
