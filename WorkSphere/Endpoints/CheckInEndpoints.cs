using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using WorkSphere.Models;
using WorkSphere.Services;

namespace WorkSphere.Endpoints;

public static class CheckInEndpoints
{
    public const string ApiKeyHeaderName = "X-Api-Key";

    public static RouteGroupBuilder MapCheckInEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/checkin")
            .DisableAntiforgery()
            .AddEndpointFilter<ApiKeyEndpointFilter>();

        group.MapPost(string.Empty, async (CheckInRequest request, ICheckInService checkInService) =>
        {
            var result = await checkInService.CheckInAsync(request);
            if (!result.Success)
            {
                return result.ErrorCode switch
                {
                    CheckInErrorCode.EmployeeNotFound => Results.NotFound(result),
                    _ => Results.BadRequest(result)
                };
            }

            if (string.Equals(result.Outcome, "created", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Created($"/api/checkin/status?employee={result.EmployeeId}", result);
            }

            return Results.Ok(result);
        });

        group.MapGet("/status", async (string? employee, string? date, ICheckInService checkInService) =>
        {
            DateOnly? parsedDate = null;
            if (!string.IsNullOrWhiteSpace(date))
            {
                if (!DateOnly.TryParse(date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                {
                    return Results.BadRequest(CheckInStatusResult.Fail(
                        CheckInErrorCode.InvalidRequest,
                        $"Invalid date '{date}'. Expected ISO format YYYY-MM-DD."));
                }

                parsedDate = d;
            }

            var result = await checkInService.GetStatusAsync(employee, parsedDate);
            if (!result.Success)
            {
                return result.ErrorCode switch
                {
                    CheckInErrorCode.EmployeeNotFound => Results.NotFound(result),
                    _ => Results.BadRequest(result)
                };
            }

            return Results.Ok(result);
        });

        return group;
    }

    public static bool IsValidApiKey(HttpRequest request, string? configuredApiKey)
    {
        if (string.IsNullOrWhiteSpace(configuredApiKey))
        {
            return false;
        }

        string? providedKey = null;

        if (request.Headers.TryGetValue(ApiKeyHeaderName, out var apiKeyHeader) &&
            !string.IsNullOrWhiteSpace(apiKeyHeader.ToString()))
        {
            providedKey = apiKeyHeader.ToString().Trim();
        }
        else if (request.Headers.TryGetValue("Authorization", out var authHeader))
        {
            var rawAuth = authHeader.ToString().Trim();
            const string bearerPrefix = "Bearer ";
            if (rawAuth.StartsWith(bearerPrefix, StringComparison.OrdinalIgnoreCase))
            {
                providedKey = rawAuth[bearerPrefix.Length..].Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(providedKey))
        {
            return false;
        }

        var expectedHash = SHA256.HashData(Encoding.UTF8.GetBytes(configuredApiKey.Trim()));
        var providedHash = SHA256.HashData(Encoding.UTF8.GetBytes(providedKey));
        return CryptographicOperations.FixedTimeEquals(expectedHash, providedHash);
    }
}

public sealed class ApiKeyEndpointFilter(IOptions<IntegrationsOptions> options) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var configuredApiKey = options.Value.ApiKey;
        if (string.IsNullOrWhiteSpace(configuredApiKey))
        {
            return Results.Json(
                new { success = false, outcome = "error", message = "Integration API is disabled. Set Integrations:ApiKey to enable it." },
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (!CheckInEndpoints.IsValidApiKey(context.HttpContext.Request, configuredApiKey))
        {
            return Results.Json(
                new { success = false, outcome = "error", message = "Invalid or missing API key." },
                statusCode: StatusCodes.Status401Unauthorized);
        }

        return await next(context);
    }
}
