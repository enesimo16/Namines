using System;
using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Namines.API.Services;
using Namines.Core.Interfaces;
using Namines.Core.Models;
using Namines.Infrastructure.Services;
using Namines.Infrastructure.Data;
using Namines.Core.Models.Auth;
using Microsoft.EntityFrameworkCore;
using System.Linq;

namespace Namines.API.Controllers;

[ApiController]
[Route("api/[controller]")]
// Kimlik doğrulaması artık AIQuotaMiddleware'in YAN ETKİSİNE bırakılmıyor: middleware
// yol önekine bakıyor, bir yeniden adlandırma bu kapıyı sessizce kaldırırdı.
[Authorize]
public class CoderAIController : ControllerBase
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly DockerJobManager _jobManager;
    private readonly ILogger<CoderAIController> _logger;

    private string? CurrentUserId => User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    // jobId yalnızca sunucu üretimi bir GUID olabilir (bkz. DockerController.IsValidJobId).
    // Doğrulanmazsa değer Path.Combine'a ham girer ve `..%5C..%5Cappsettings.json`
    // Outputs/ klasöründen kaçarak diskteki rastgele dosyaları okutur.
    private static bool IsValidJobId(string jobId) => Guid.TryParse(jobId, out _);

    public CoderAIController(
        IServiceScopeFactory scopeFactory,
        DockerJobManager jobManager,
        ILogger<CoderAIController> logger)
    {
        _scopeFactory = scopeFactory;
        _jobManager = jobManager;
        _logger = logger;
    }

    [HttpPost("generate")]
    public IActionResult GenerateSandbox([FromBody] CoderAIRequest request)
    {
        if (request?.Schema == null)
        {
            _logger.LogWarning("CoderAI: Invalid request - Schema is null");
            return BadRequest(new { error = "Schema cannot be empty" });
        }

        _logger.LogInformation("CoderAI: Generate request received. Schema: {Name}, DbType: {DbType}", request.Schema.Name, request.DbType);

        // Capture HttpContext items and claims before spawning background thread
        bool fallbackToLocal = HttpContext.Items.ContainsKey("FallbackToLocal") && HttpContext.Items["FallbackToLocal"] is true;
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        var jobId = Guid.NewGuid().ToString();
        // userId ile açılmazsa StreamLogs/DownloadZip sahiplik kontrolü herkes için geçerdi.
        _jobManager.CreateJob(jobId, userId);
        var claimsPrincipal = HttpContext.User;

        // Run background packaging task (no docker container startup)
        Task.Run(async () =>
        {
            using var scope = _scopeFactory.CreateScope();
            var sp = scope.ServiceProvider;

            // Arka plan iş parçacığında DI üzerinden çözümlenen servislerin (UnifiedAiService gibi) kullanıcı bağlamını okuyabilmesi için HttpContext kur.
            var httpContextAccessor = sp.GetRequiredService<IHttpContextAccessor>();
            var mockContext = new DefaultHttpContext
            {
                User = claimsPrincipal,
                RequestServices = sp
            };
            if (fallbackToLocal) mockContext.Items["FallbackToLocal"] = true;

            httpContextAccessor.HttpContext = mockContext;

            var packager = sp.GetRequiredService<ICoderAIPackager>();
            var ddlFactory = sp.GetRequiredService<Namines.Core.Interfaces.IDdlGeneratorFactory>();

            try
            {
                var cacheService = sp.GetRequiredService<SemanticCacheService>();

                _jobManager.AddLog(jobId, "CoderAI: Generating DDL Script...");
                var generator = ddlFactory.GetGenerator(request.DbType);
                var sqlContent = generator.Generate(request.Schema);
                _logger.LogInformation("CoderAI [{JobId}]: DDL generated ({Len} chars)", jobId, sqlContent.Length);

                string appPyContent = "";
                bool cacheHit = false;

                bool forceLocal = fallbackToLocal;
                if (!forceLocal && !string.IsNullOrEmpty(userId))
                {
                    var policy = await sp.GetRequiredService<Namines.BuildingBlocks.Contracts.IAiPolicies>().FindAsync(userId);
                    if (policy != null && policy.Scaffolding == AIMode.DefaultNamines)
                    {
                        forceLocal = true;
                    }
                }

                if (request.EnhanceWithAI && !forceLocal)
                {
                    try
                    {
                        var cached = await cacheService.TryGetAsync("coderai", request.Schema, new { dbType = request.DbType.ToString(), promptVersion = StreamlitPromptVersion }, userId);
                        if (cached != null)
                        {
                            _jobManager.AddLog(jobId, "CoderAI: Cache HIT. Reusing cached Streamlit app code.");
                            appPyContent = cached;
                            cacheHit = true;
                        }
                    }
                    catch (Exception cacheEx)
                    {
                        _logger.LogWarning(cacheEx, "CoderAI [{JobId}]: Cache lookup failed", jobId);
                    }

                    if (!cacheHit)
                    {
                        try
                        {
                            _jobManager.AddLog(jobId, "CoderAI: Coding Streamlit application with AI...");
                            var aiService = sp.GetRequiredService<IAIService>();
                            appPyContent = await aiService.GenerateStreamlitAppAsync(request.Schema, request.DbType);
                            
                            try
                            {
                                await cacheService.SetAsync("coderai", request.Schema, new { dbType = request.DbType.ToString(), promptVersion = StreamlitPromptVersion }, appPyContent, TimeSpan.FromHours(2), userId);
                            }
                            catch (Exception cacheEx)
                            {
                                _logger.LogWarning(cacheEx, "CoderAI [{JobId}]: Failed to save cache", jobId);
                            }
                        }
                        catch (Exception aiEx)
                        {
                            _logger.LogWarning(aiEx, "CoderAI [{JobId}]: AI Streamlit code generation failed. Falling back to programmatic template engine...", jobId);
                            var fallbackWarning = aiEx is AiRateLimitException
                                ? "WARNING: AI rate limit / quota exceeded. Generating Streamlit app with C# template engine for your developer package..."
                                : "WARNING: AI generation unavailable; falling back to C# template engine for your developer package...";
                            _jobManager.AddLog(jobId, fallbackWarning);
                            appPyContent = GenerateStreamlitAppProgrammatically(request.Schema, request.DbType.ToString());
                        }
                    }
                }
                else
                {
                    _jobManager.AddLog(jobId, "CoderAI: Generating Streamlit application with programmatic template engine...");
                    appPyContent = GenerateStreamlitAppProgrammatically(request.Schema, request.DbType.ToString());
                }

                _logger.LogInformation("CoderAI [{JobId}]: app.py generated ({Len} chars)", jobId, appPyContent.Length);

                _jobManager.AddLog(jobId, "CoderAI: Packaging project (.zip)...");
                var tempZipPath = await packager.PackageAsZipAsync(appPyContent, sqlContent, request.DbType, request.Schema.Name);

                // Copy generated ZIP to outputs directory under target controller's jobId
                var outputsDir = Path.Combine(Directory.GetCurrentDirectory(), "Outputs");
                Directory.CreateDirectory(outputsDir);
                var targetPath = Path.Combine(outputsDir, $"coderai_{jobId}.zip");
                if (System.IO.File.Exists(targetPath))
                {
                    System.IO.File.Delete(targetPath);
                }
                System.IO.File.Move(tempZipPath, targetPath);

                _jobManager.CompleteJob(jobId, $"/api/coderai/download/{jobId}");
                _logger.LogInformation("CoderAI [{JobId}]: Completed.", jobId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "CoderAI [{JobId}]: ERROR occurred", jobId);
                _jobManager.CompleteJob(jobId, "", ex.Message);
            }
        });

        return Ok(new { jobId });
    }

    [HttpGet("stream/{jobId}")]
    public async Task StreamLogs(string jobId)
    {
        if (!IsValidJobId(jobId))
        {
            Response.StatusCode = 400;
            return;
        }

        Response.Headers.Append("Content-Type", "text/event-stream");
        Response.Headers.Append("Cache-Control", "no-cache");
        Response.Headers.Append("Connection", "keep-alive");
        Response.Headers.Append("X-Accel-Buffering", "no");

        var job = _jobManager.GetJob(jobId);
        if (job == null)
        {
            Response.StatusCode = 404;
            return;
        }

        if (string.IsNullOrEmpty(job.UserId) ||
            !string.Equals(job.UserId, CurrentUserId, StringComparison.Ordinal))
        {
            Response.StatusCode = 403;
            return;
        }

        var ct = HttpContext.RequestAborted;
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var writeLock = new SemaphoreSlim(1, 1);
        var inFlightWrites = new ConcurrentBag<Task>();

        async Task WriteLineAsync(string msg)
        {
            if (ct.IsCancellationRequested) return;
            var safeLine = (msg ?? string.Empty).Replace("\r", string.Empty, StringComparison.Ordinal).Replace('\n', ' ');
            var acquired = false;
            try
            {
                await writeLock.WaitAsync(ct);
                acquired = true;
                await Response.WriteAsync($"data: {safeLine}\n\n", ct);
                await Response.Body.FlushAsync(ct);
            }
            catch (OperationCanceledException) { /* client disconnected */ }
            catch (ObjectDisposedException) { /* response stream closed */ }
            finally
            {
                if (acquired)
                {
                    try { writeLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        void OnProgress(string jId, string log)
        {
            if (jId != jobId) return;
            inFlightWrites.Add(WriteLineAsync(log));
        }

        void OnCompleted(string jId)
        {
            if (jId == jobId) tcs.TrySetResult();
        }

        _jobManager.OnProgressUpdated += OnProgress;
        _jobManager.OnJobCompleted += OnCompleted;

        try
        {
            // Replay logs that arrived before SSE connection
            foreach (var log in job.ProgressLog.ToList())
            {
                await WriteLineAsync(log);
            }

            // If already done, signal immediately
            if (job.Status == "Done" || job.Status == "Error")
            {
                tcs.TrySetResult();
            }

            // Wait for completion signal or client disconnect
            await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, ct));

            // Devam eden progress yazımlarının writeLock elden çıkmadan bitmesini bekle.
            var pending = inFlightWrites.ToArray();
            if (pending.Length > 0)
            {
                try { await Task.WhenAll(pending); } catch { /* ignore */ }
            }

            // Finalize
            if (job.Status == "Done" && !string.IsNullOrEmpty(job.DownloadUrl))
            {
                await WriteLineAsync($"DOWNLOAD_URL|{job.DownloadUrl}");
            }
            await WriteLineAsync("DONE");
        }
        finally
        {
            _jobManager.OnProgressUpdated -= OnProgress;
            _jobManager.OnJobCompleted -= OnCompleted;
            var trailing = inFlightWrites.ToArray();
            if (trailing.Length > 0)
            {
                try { await Task.WhenAll(trailing); } catch { /* ignore */ }
            }
        }
    }

    [HttpGet("download/{jobId}")]
    public IActionResult DownloadZip(string jobId)
    {
        if (!IsValidJobId(jobId))
            return BadRequest(new { message = "Invalid job id." });

        var job = _jobManager.GetJob(jobId);
        if (job == null)
            return NotFound("Zip file not found.");

        if (string.IsNullOrEmpty(job.UserId) ||
            !string.Equals(job.UserId, CurrentUserId, StringComparison.Ordinal))
            return Forbid();

        var filePath = Path.Combine(Directory.GetCurrentDirectory(), "Outputs", $"coderai_{jobId}.zip");
        if (!System.IO.File.Exists(filePath))
            return NotFound("Zip file not found.");

        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        return File(stream, "application/zip", $"admin_panel_{jobId}.zip");
    }

    /// <summary>
    /// Streamlit prompt'unun surumu — SEMANTIK ONBELLEK ANAHTARININ parcasi.
    ///
    /// <b>Neden gerekli (docs/last-review M-17):</b> onbellek uretilen app.py
    /// METNINI 2 saat tutuyor. Paketleyici artik paket basina RASTGELE parola
    /// uretiyor; prompt'tan once onbellege girmis bir app.py ise eski SABIT
    /// parolayi gomulu tasiyor ve yeni parolayla baglanamaz. Surumu anahtara
    /// katmak, o girdileri gecersiz kiliyor — onbellegi elle temizlemek gerekmiyor.
    ///
    /// <b>Prompt'u her degistirdiginde bunu artir.</b> Aksi halde kullanicilar
    /// saatlerce eski davranisi gorur ve degisikligin neden ise yaramadigi
    /// anlasilmaz olur.
    /// </summary>
    private const int StreamlitPromptVersion = 2;

    private string GenerateStreamlitAppProgrammatically(DatabaseSchema schema, string dbType)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("import streamlit as st");
        sb.AppendLine("import pandas as pd");
        sb.AppendLine("import time");
        sb.AppendLine();
        sb.AppendLine("st.set_page_config(page_title='Namines Admin Panel', page_icon='⚡', layout='wide')");
        sb.AppendLine();
        sb.AppendLine("st.markdown('# ⚡ Celestial Admin Dashboard')");
        sb.AppendLine("st.markdown('---')");
        sb.AppendLine();
        sb.AppendLine("st.sidebar.title('⚡ Namines AI Navigation')");
        sb.AppendLine("tables = [");
        foreach (var t in schema.Tables)
        {
            sb.AppendLine($"    '{PyStr(t.Name)}',");
        }
        sb.AppendLine("]");
        sb.AppendLine("selected_table = st.sidebar.selectbox('Select Table', tables)");
        sb.AppendLine();
        sb.AppendLine("st.subheader('Table: ' + str(selected_table))");
        sb.AppendLine();
        foreach (var t in schema.Tables)
        {
            sb.AppendLine($"if selected_table == '{PyStr(t.Name)}':");
            sb.AppendLine("    cols = [");
            foreach (var col in t.Columns)
            {
                sb.AppendLine($"        '{PyStr(col.Name)}',");
            }
            sb.AppendLine("    ]");
            sb.AppendLine("    data = []");
            sb.AppendLine("    for i in range(1, 11):");
            sb.AppendLine("        row = {}");
            foreach (var col in t.Columns)
            {
                if (col.IsPK)
                {
                    sb.AppendLine($"        row['{PyStr(col.Name)}'] = i");
                }
                else if (col.Type.Contains("INT") || col.Type.Contains("DECIMAL") || col.Type.Contains("FLOAT"))
                {
                    sb.AppendLine($"        row['{PyStr(col.Name)}'] = i * 10");
                }
                else if (col.Type.Contains("DATE") || col.Type.Contains("TIME"))
                {
                    sb.AppendLine($"        row['{PyStr(col.Name)}'] = '2026-05-31'");
                }
                else
                {
                    sb.AppendLine($"        row['{PyStr(col.Name)}'] = '{PyStr(t.Name)}_{PyStr(col.Name)}_' + str(i)");
                }
            }
            sb.AppendLine("        data.append(row)");
            sb.AppendLine("    df = pd.DataFrame(data)");
            sb.AppendLine("    st.dataframe(df, use_container_width=True)");
            sb.AppendLine();
            sb.AppendLine("    st.markdown('### Add New Record')");
            sb.AppendLine("    with st.form(key='add_form_' + str(selected_table)):");
            foreach (var col in t.Columns)
            {
                if (col.IsPK) continue;
                sb.AppendLine($"        val_{PyIdent(col.Name)} = st.text_input('{PyStr(col.Name)}')");
            }
            sb.AppendLine("        submitted = st.form_submit_button('Add Record')");
            sb.AppendLine("        if submitted:");
            sb.AppendLine("            st.success('Record added successfully!')");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    // Kod enjeksiyonu koruması: şema isimleri üretilen Python'a gömülmeden önce kaçışlanır.
    private static string PyStr(string? s) =>
        (s ?? string.Empty).Replace("\\", "\\\\").Replace("'", "\\'").Replace("\r", "").Replace("\n", "\\n");

    private static string PyIdent(string? s)
    {
        var cleaned = System.Text.RegularExpressions.Regex.Replace(s ?? string.Empty, "[^A-Za-z0-9_]", "_");
        if (string.IsNullOrEmpty(cleaned) || (!char.IsLetter(cleaned[0]) && cleaned[0] != '_'))
            cleaned = "_" + cleaned;
        return cleaned;
    }
}
