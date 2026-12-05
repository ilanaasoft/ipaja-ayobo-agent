using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using ServerBot.Configuration;

namespace ServerBot.Filters;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
public sealed class RequireAdminSecretAttribute : Attribute, IAsyncActionFilter
{
    public Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var options = context.HttpContext.RequestServices.GetRequiredService<ServerBotOptions>();

        if (string.IsNullOrWhiteSpace(options.AdminSecretToken))
        {
            context.Result = new ObjectResult(new ProblemDetails
            {
                Title = "Admin secret token is not configured",
                Detail = "Set ADMIN_SECRET_TOKEN in .env or AdminSecretToken in appsettings.json.",
                Status = StatusCodes.Status503ServiceUnavailable
            })
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable
            };
            return Task.CompletedTask;
        }

        if (!IsAuthorized(context.HttpContext.Request, options.AdminSecretToken))
        {
            context.Result = new UnauthorizedResult();
            return Task.CompletedTask;
        }

        return next();
    }

    private static bool IsAuthorized(HttpRequest request, string configuredSecret)
    {
        string? provided = null;

        if (request.Headers.TryGetValue("X-Secret-Token", out var headerVal))
        {
            provided = headerVal.ToString().Trim();
        }
        else if (request.Headers.TryGetValue("Authorization", out var authVal))
        {
            var raw = authVal.ToString().Trim();
            if (raw.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            {
                provided = raw["Bearer ".Length..].Trim();
            }
        }

        if (string.IsNullOrEmpty(provided))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(configuredSecret);
        var providedBytes = Encoding.UTF8.GetBytes(provided);
        return CryptographicOperations.FixedTimeEquals(expectedBytes, providedBytes);
    }
}
