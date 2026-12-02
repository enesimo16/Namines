using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Namines.API.Controllers;
using Namines.API.Filters;
using Namines.Core.Models;
using Namines.Core.Models.Auth;
using Namines.Desk.Application;
using Namines.Desk.Services;
using Namines.Infrastructure.Services;
using Namines.Tests.TestSupport;
using Xunit;

namespace Namines.Tests.Security;

/// <summary>
/// Zip-Slip temizliği (<c>ArchivePathSanitizer</c>), M-15 Desk proje kapsamlı
/// devir jetonu, <c>DeskProjectScopeFilter</c> ve <c>ProjectWorkspaceService</c>
/// rol yansıtması için regresyon testleri.
/// </summary>
public sealed class SecurityAndCollabHardeningTests
{
    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("a/../../b.cs")]
    [InlineData("dir\\..\\..\\evil")]
    [InlineData("/etc/passwd")]
    [InlineData("\\Windows\\System32\\cmd.exe")]
    [InlineData("C:\\temp\\a.txt")]
    [InlineData("foo\0bar.cs")]
    public void ArchivePathSanitizer_rejects_traversal_and_unsafe_paths(string unsafePath)
    {
        Assert.Throws<ArgumentException>(() => ArchivePathSanitizer.SanitizeEntryPath(unsafePath));
    }

    [Fact]
    public async Task ScaffolderService_neutralizes_malicious_table_name_and_produces_safe_zip_entries()
    {
        var scaffolder = new ScaffolderService();
        var schema = new DatabaseSchema
        {
            Name = "../../evil:schema",
            Tables =
            {
                new SchemaTable
                {
                    Id = "t1",
                    Name = "../../cron/pwn",
                    Columns =
                    {
                        new SchemaColumn { Id = "c1", Name = "id", Type = "INT", IsPK = true },
                    },
                },
            },
        };

        var zipBytes = await scaffolder.GenerateFullStackProjectAsync(schema);
        using var ms = new MemoryStream(zipBytes);
        using var archive = new ZipArchive(ms, ZipArchiveMode.Read);

        Assert.NotEmpty(archive.Entries);
        foreach (var entry in archive.Entries)
        {
            Assert.DoesNotContain("..", entry.FullName, StringComparison.Ordinal);
            Assert.DoesNotContain("\\", entry.FullName, StringComparison.Ordinal);
            Assert.False(entry.FullName.StartsWith('/'));
        }
    }

    [Fact]
    public async Task Desk_handoff_token_binds_project_scope_and_rejects_tampering()
    {
        using var db = new ModuleTestDb();
        var desk = new DeskApplicationService(db.Kit.Desk, new DeskHandoffTokenValidator());

        var token = await desk.CreateHandoffTokenAsync(ModuleTestDb.Owner, ModuleTestDb.ProjectId);
        Assert.StartsWith("p1.", token, StringComparison.Ordinal);

        // Proje kimliği parçası kurcalanırsa veritabanındaki SHA-256 özeti eşleşmemeli.
        var parts = token.Split('.');
        Assert.Equal(3, parts.Length);
        var tampered = $"p1.b3RoZXItcHJvamVjdA.{parts[2]}";
        Assert.Null(await desk.ExchangeHandoffTokenWithScopeAsync(tampered));

        // Orijinal jeton yalnızca bir kez ve doğru (UserId, ProjectId) çiftiyle bozdurulmalı.
        var exchanged = await desk.ExchangeHandoffTokenWithScopeAsync(token);
        Assert.NotNull(exchanged);
        Assert.Equal(ModuleTestDb.Owner, exchanged!.UserId);
        Assert.Equal(ModuleTestDb.ProjectId, exchanged.ProjectId);

        Assert.Null(await desk.ExchangeHandoffTokenWithScopeAsync(token));
    }

    [Fact]
    public async Task DeskProjectScopeFilter_blocks_cross_project_access_and_allows_bound_project()
    {
        var filter = new DeskProjectScopeFilter();

        ActionExecutingContext BuildContext(ClaimsPrincipal principal, string routeProjectId)
        {
            var httpContext = new DefaultHttpContext { User = principal };
            var routeData = new RouteData();
            routeData.Values["projectId"] = routeProjectId;
            var actionContext = new ActionContext(httpContext, routeData, new ActionDescriptor());
            return new ActionExecutingContext(
                actionContext,
                new List<IFilterMetadata>(),
                new Dictionary<string, object?> { ["projectId"] = routeProjectId },
                controller: new object());
        }

        var deskPrincipal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, ModuleTestDb.Owner),
            new Claim(AuthController.TokenPurposeClaimType, "desk-handoff"),
            new Claim(AuthController.DeskProjectClaimType, "proj-A"),
        }, "TestAuth"));

        var blockedCtx = BuildContext(deskPrincipal, "proj-B");
        var nextCalled = false;
        await filter.OnActionExecutionAsync(blockedCtx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(blockedCtx, new List<IFilterMetadata>(), new object()));
        });

        Assert.False(nextCalled);
        var objResult = Assert.IsType<ObjectResult>(blockedCtx.Result);
        Assert.Equal(StatusCodes.Status403Forbidden, objResult.StatusCode);

        var allowedCtx = BuildContext(deskPrincipal, "proj-A");
        nextCalled = false;
        await filter.OnActionExecutionAsync(allowedCtx, () =>
        {
            nextCalled = true;
            return Task.FromResult(new ActionExecutedContext(allowedCtx, new List<IFilterMetadata>(), new object()));
        });

        Assert.True(nextCalled);
        Assert.Null(allowedCtx.Result);
    }

    [Fact]
    public async Task ProjectWorkspaceService_projects_exact_OrgRole_for_Viewer_and_Owner()
    {
        using var db = new ModuleTestDb();

        var ownerList = await db.Kit.Workspace.ListForUserAsync(ModuleTestDb.Owner);
        var viewerList = await db.Kit.Workspace.ListForUserAsync(ModuleTestDb.Viewer);

        var ownerProj = Assert.Single(ownerList, p => p.Project.Id == ModuleTestDb.ProjectId);
        Assert.Equal(OrgRole.Owner, ownerProj.Role);
        Assert.True(ownerProj.IsOwner);

        var viewerProj = Assert.Single(viewerList, p => p.Project.Id == ModuleTestDb.ProjectId);
        Assert.Equal(OrgRole.Viewer, viewerProj.Role);
        Assert.False(viewerProj.IsOwner);
    }
}
