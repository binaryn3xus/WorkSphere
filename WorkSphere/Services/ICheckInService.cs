using WorkSphere.Models;

namespace WorkSphere.Services;

public interface ICheckInService
{
    Task<CheckInResult> CheckInAsync(CheckInRequest request);
    Task<CheckInStatusResult> GetStatusAsync(string? employeeIdentifier, DateOnly? targetDate = null);
}
