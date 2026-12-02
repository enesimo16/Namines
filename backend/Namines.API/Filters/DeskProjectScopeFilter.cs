using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Namines.API.Controllers;

namespace Namines.API.Filters;

/// <summary>
/// M-15 (docs/last-review): Bir Desk devir teslim jetonu belirli bir projeye
/// bağlandıysa (<c>namines:desk_project</c> claim), o oturumun farklı bir
/// <c>projectId</c> hedefine erişmesini uygulama genelinde reddeder.
/// </summary>
public sealed class DeskProjectScopeFilter : IAsyncActionFilter
{
    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var user = context.HttpContext.User;
        if (user?.Identity?.IsAuthenticated == true &&
            user.HasClaim(AuthController.TokenPurposeClaimType, "desk-handoff"))
        {
            var scopedProjectId = user.FindFirstValue(AuthController.DeskProjectClaimType);
            if (!string.IsNullOrWhiteSpace(scopedProjectId))
            {
                var requestedProjectId = ExtractRequestedProjectId(context);
                if (!string.IsNullOrWhiteSpace(requestedProjectId) &&
                    !string.Equals(requestedProjectId, scopedProjectId, StringComparison.Ordinal))
                {
                    context.Result = new ObjectResult(new
                    {
                        error = "This Desk session is scoped to a single project and cannot access another project."
                    })
                    {
                        StatusCode = StatusCodes.Status403Forbidden
                    };
                    return;
                }
            }
        }

        await next().ConfigureAwait(false);
    }

    private static string? ExtractRequestedProjectId(ActionExecutingContext context)
    {
        if (context.RouteData.Values.TryGetValue("projectId", out var routeObj) &&
            routeObj is string routePid && !string.IsNullOrWhiteSpace(routePid))
        {
            return routePid.Trim();
        }

        var queryPid = context.HttpContext.Request.Query["projectId"].ToString();
        if (!string.IsNullOrWhiteSpace(queryPid))
            return queryPid.Trim();

        if (context.ActionArguments.TryGetValue("projectId", out var argObj) &&
            argObj is string argPid && !string.IsNullOrWhiteSpace(argPid))
        {
            return argPid.Trim();
        }

        foreach (var value in context.ActionArguments.Values)
        {
            if (value is null || value is string) continue;
            var prop = value.GetType().GetProperty("ProjectId");
            if (prop?.PropertyType == typeof(string) &&
                prop.GetValue(value) is string dtoPid &&
                !string.IsNullOrWhiteSpace(dtoPid))
            {
                return dtoPid.Trim();
            }
        }

        return null;
    }
}
