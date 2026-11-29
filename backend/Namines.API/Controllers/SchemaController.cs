using Namines.AI.Application;
using Namines.AI.Domain;
using Namines.BuildingBlocks.Contracts;
using Namines.API.Filters;
using System;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.RateLimiting;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Namines.Core.Analysis;
using System.Security.Claims;
using Namines.Infrastructure.Data;
using Namines.Infrastructure.Services;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using System.IO;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Namines.Core.Interfaces;
using Namines.Core.Models;
using Namines.Core.Security;

namespace Namines.API.Controllers;

[ApiController]
[Route("api/[controller]")]
public class SchemaController : ControllerBase
{
    private const int DefaultOrchestrationWaves = 4;
    private const int FixedOrchestrationWaves = 2;

    private readonly IAIFactory _aiFactory;
    private readonly ISmartSeedService _smartSeedService;
    private readonly IMasterOrchestrator? _orchestrator;
    private readonly IAiQuota? _quota;
    private readonly Namines.Core.Interfaces.IDdlGeneratorFactory _ddlFactory;
    private readonly JsonSerializerOptions _jsonOptions;
    private readonly IAiUsageTracker _usage;
    private readonly ILogger<SchemaController>? _logger;

    public SchemaController(
        IAIFactory aiFactory,
        ISmartSeedService smartSeedService,
        Namines.Core.Interfaces.IDdlGeneratorFactory ddlFactory,
        IOptions<Microsoft.AspNetCore.Mvc.JsonOptions> jsonOptions,
        IAiUsageTracker usage,
        IMasterOrchestrator? orchestrator = null,
        IAiQuota? quota = null,
        ILogger<SchemaController>? logger = null)
    {
        _aiFactory = aiFactory;
        _smartSeedService = smartSeedService;
        _ddlFactory = ddlFactory;
        _usage = usage;
        // SSE olayları normal Ok(...) yanıtları gibi MVC'nin JSON pipeline'ından
        // GEÇMİYOR — Response.Body'ye elle yazılıyor. Program.cs'teki camelCase
        // ilkesini burada da almazsak (bkz. WriteEventAsync) .NET'in varsayılanı
        // devreye girer: PascalCase. Ön yüz "kind"/"message"/"schema" bekliyor,
        // "Kind"/"Message"/"Schema" ile karşılaşınca `undefined` okur — bu da
        // ProductionScreen'in ikon seçimini ve canvas'ın şema yüklemesini kırar.
        _jsonOptions = jsonOptions.Value.JsonSerializerOptions;
        _orchestrator = orchestrator;
        _quota = quota;
        _logger = logger;
    }

    /// <summary>
    /// Kullanıcının cümlesine göre netleştirici sorular (36 §2).
    ///
    /// <b>HİÇ AI kullanmıyor ve bu bilinçli.</b> İş türü anahtar kelimelerden
    /// çıkarılıyor, sorular sabit bir bankadan geliyor. Soruları modele
    /// ürettirmek daha "akıllı" görünürdü ama üç bedeli vardı: kullanıcı daha
    /// hiçbir şey görmeden token harcanırdı, aynı isteğe her seferinde farklı
    /// sorular sorulurdu (kararsız bir ürün), ve model cevaplanamaz soru
    /// üretebilirdi.
    ///
    /// Sonuç: bu uç <b>bedava</b> ve kotayı hiç etkilemiyor.
    /// </summary>
    [FeatureGate("schema_generator")]
    [HttpPost("clarify")]
    [AllowAnonymous]
    public IActionResult Clarify([FromBody] ClarifyRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Prompt))
            return BadRequest(new { message = "Prompt cannot be empty." });

        var archetype = ArchetypeDetector.Detect(request.Prompt);
        var questions = ClarifyingQuestions.For(archetype);

        return Ok(new
        {
            archetype = archetype.ToString(),
            // Kullanıcı tanınmadığını görebilmeli: "Generic" dönerse sorular
            // geneldir ve bunu gizlemek, alakasız görünen soruları açıklamasız
            // bırakır.
            recognised = archetype != ProjectArchetype.Generic,
            questions = questions.Select(q => new
            {
                q.Id,
                q.Text,
                // Seçenek artık {id,label}: istemci id'yi geri gönderiyor, plan
                // kuralları id'ye bakıyor. Görünen metnin değişmesi kuralları
                // bozmuyor (bkz. PlanBuilder.Is).
                Options = q.Options.Select(o => new { o.Id, o.Label }),
                q.Why,
                q.DefaultOption,
            }),
        });
    }

    /// <summary>
    /// Cevaplardan deterministik bir plan üretir — second-phase/05-PLAN-MODU.md.
    ///
    /// <b>Bu da bedava, /clarify gibi.</b> Tablo listesi <see cref="PlanBuilder"/>'da
    /// kural tabanlı çıkıyor; AI'ya hiç gidilmiyor. Kullanıcı planı görüp
    /// reddedebiliyor ya da bir takip sorusuna cevap verip yeniden isteyebiliyor
    /// — hiçbiri üretim turunu tüketmiyor.
    ///
    /// <b>Dönen `followUp` doluysa plan henüz KESİN değil.</b> İstemci bu soruyu
    /// gösterip cevabı `Answers`'a ekleyerek uçu tekrar çağırmalı. Üç turdan
    /// sonra (bkz. <see cref="PlanBuilder"/>) hiç soru dönmez.
    /// </summary>
    /// <summary>
    /// Plan modu: cevaplardan KURAL TABANLI bir tablo listesi. AI'ya gidilmiyor.
    ///
    /// <b>Bu liste üretimin girdisi DEĞİL, yalnızca kullanıcıya gösterilen bir
    /// önizleme.</b> Onay verildiğinde istemci sunucuya yalnızca CEVAPLARI
    /// gönderiyor; plan metni hiçbir yere taşınmıyor.
    ///
    /// <b>Bilerek böyle — eskiden burada bir <c>planSummary</c> alanı vardı</b> ve
    /// yorumu "istemci bunu prompt'a ekleyip /generate'i çağırıyor" diyordu.
    /// İstemci bunu hiç yapmıyordu ve alan hiçbir yerde okunmuyordu. Bağlanmadı
    /// da, çünkü bağlamak ürünü KÖTÜLEŞTİRİRDİ: plan kural tabanlı ve proje türü
    /// tanınmazsa yalnızca altyapı tablolarını biliyor. Canlı ölçüm: bir blog
    /// prompt'unda plan 4 tablo derken, plan gönderilmeden yapılan üretim 11
    /// tablo çıkardı. O metni prompt'a eklemek, modele kendi bulduğu alanı
    /// unutturup dörde razı olmasını söylemek olurdu.
    /// </summary>
    [FeatureGate("schema_generator")]
    [HttpPost("plan")]
    [AllowAnonymous]
    public IActionResult Plan([FromBody] PlanRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Prompt))
            return BadRequest(new { message = "Prompt cannot be empty." });

        var archetype = ArchetypeDetector.Detect(request.Prompt);
        var answers = request.Answers ?? new Dictionary<string, string>();
        var plan = PlanBuilder.Build(archetype, answers, Math.Max(1, request.Round));

        return Ok(new
        {
            archetype = plan.Archetype.ToString(),
            tables = plan.Tables.Select(t => new { t.Name, t.Reason }),
            assumptions = plan.Assumptions,
            followUp = plan.FollowUp is null ? null : new
            {
                plan.FollowUp.Id,
                plan.FollowUp.Text,
                Options = plan.FollowUp.Options.Select(o => new { o.Id, o.Label }),
                plan.FollowUp.Why,
                plan.FollowUp.DefaultOption,
            },
            round = plan.Round,
        });
    }

    /// <summary>
    /// İki motor arasında kayıp raporu — second-phase/07-MOTOR-DONUSUMU.md.
    ///
    /// <b>Bedava, /clarify ve /plan gibi.</b> <see cref="EngineConversionAnalyzer"/>
    /// tamamen deterministik, AI'ya hiç gidilmiyor.
    /// </summary>
    [HttpPost("convert/analyze")]
    [AllowAnonymous]
    public IActionResult ConvertAnalyze([FromBody] ConvertAnalyzeRequest request)
    {
        if (request?.Schema is null)
            return BadRequest(new { message = "Schema cannot be empty." });

        var report = EngineConversionAnalyzer.Analyze(request.Schema, request.Source, request.Target);

        return Ok(new
        {
            source = report.Source.ToString(),
            target = report.Target.ToString(),
            hasFindings = report.HasFindings,
            findings = report.Findings.Select(f => new
            {
                f.Id,
                category = f.Category.ToString(),
                f.TableName,
                f.ColumnName,
                f.Description,
                options = f.Options.Select(o => new { o.Key, o.Label, o.DataLossRisk }),
            }),
        });
    }

    /// <summary>
    /// Kullanıcının kararlarını uygular, dönüştürülmüş şema + hedef motorun DDL'ini
    /// döner — second-phase/07-MOTOR-DONUSUMU.md.
    ///
    /// <b>Yalnızca şema; veri taşımaz.</b> "manual" seçilen ya da hiç
    /// çözülmeyen bulgular şemayı DEĞİŞTİRMEZ — o kolon için DDL üretimi hâlâ
    /// hata verebilir, bu kasıtlı (bkz. <see cref="SchemaConverter"/>).
    /// </summary>
    [HttpPost("convert/apply")]
    [AllowAnonymous]
    public IActionResult ConvertApply([FromBody] ConvertApplyRequest request)
    {
        if (request?.Schema is null)
            return BadRequest(new { message = "Schema cannot be empty." });

        var report = EngineConversionAnalyzer.Analyze(request.Schema, request.Source, request.Target);
        var resolutions = request.Resolutions ?? new Dictionary<string, string>();

        DatabaseSchema converted;
        try
        {
            converted = SchemaConverter.Apply(request.Schema, request.Target, report.Findings, resolutions);
        }
        catch (NotSupportedException ex)
        {
            // Seçilen çözüm bu şemaya uygulanamıyor (ör. "child_table" ama
            // ebeveyn tablonun birincil anahtarı yok). Bu bir sunucu hatası
            // değil, kullanıcının düzeltebileceği bir durum — mesaj ne
            // yapılacağını söylüyor.
            return BadRequest(new { message = ex.Message });
        }

        string? ddl = null;
        string? ddlError = null;
        try
        {
            ddl = _ddlFactory.GetGenerator(request.Target).Generate(converted);
        }
        catch (Exception ex)
        {
            // Kullanıcı bir bulguyu "elle çözeceğim" dediyse ya da hiç
            // çözmediyse DDL üretimi burada hata verebilir — bu bir sunucu
            // hatası değil, henüz çözülmemiş bir karar var demek.
            ddlError = ex.Message;
        }

        var unresolved = report.Findings.Count(f => !resolutions.ContainsKey(f.Id) || resolutions[f.Id] == "manual");

        return Ok(new
        {
            schema = converted,
            ddl,
            ddlError,
            unresolvedFindings = unresolved,
        });
    }

    [FeatureGate("schema_generator")]
    [HttpPost("generate")]
    [EnableRateLimiting("ai-generation")]
    public async Task<IActionResult> GenerateSchema([FromForm] GenerateRequest request)
    {
        var hasImage = request.Image is { Length: > 0 };
        var githubRepoUrl = string.IsNullOrWhiteSpace(request.GithubRepoUrl) ? null : request.GithubRepoUrl.Trim();
        var githubBranch = string.IsNullOrWhiteSpace(request.GithubBranch) ? null : request.GithubBranch.Trim();
        var codeFiles = GenerateRequestSourceParser.ParseCodeFiles(request.CodeFilesJson);
        var observedResponses = GenerateRequestSourceParser.ParseObservedResponses(request.ObservedJsonResponsesJson);
        var hasApiSpec = !string.IsNullOrWhiteSpace(request.ApiSpecUrl);
        var hasGithub = githubRepoUrl is not null;
        var hasCodeFiles = codeFiles is { Count: > 0 };
        var hasObservedJson = observedResponses is { Count: > 0 };
        var hasAnySource = hasImage || hasGithub || hasCodeFiles || hasObservedJson || hasApiSpec;

        if (string.IsNullOrWhiteSpace(request.Prompt) && !hasAnySource)
        {
            return BadRequest("Prompt cannot be empty.");
        }

        if (string.IsNullOrWhiteSpace(request.Prompt) && hasAnySource)
        {
            request.Prompt = hasImage
                ? "Extract a normalized relational database schema from this diagram."
                : GenerateRequestSourceParser.DefaultMultiSourcePrompt;
        }

        if (hasApiSpec)
        {
            var extraction = await ApiSpecExtractor.ExtractAsync(request.ApiSpecUrl!, HttpContext.RequestAborted);
            if (!extraction.Success)
                return BadRequest(new { message = extraction.FailureReason });

            request.Prompt += "\n\n--- Inferred data model from " + extraction.SourceKind + " at " +
                extraction.SourceUrl + " (a guess, not the real database) ---\n" +
                string.Join('\n', extraction.Tables.Select(t => $"- {t.Name}: {t.Reason}"));
        }

        bool forceLocal = HttpContext.Items.ContainsKey("FallbackToLocal") && HttpContext.Items["FallbackToLocal"] is true;
        var baseProvider = (request.AIProvider ?? "Groq").Split(':', 2)[0];
        bool isOllama = string.Equals(baseProvider, "Ollama", StringComparison.OrdinalIgnoreCase);

        if (forceLocal && !isOllama)
        {
            _usage.RecordServedWithoutModel();
            if (HttpContext.Response.Headers.TryGetValue("X-AI-Fallback", out var fallbackReason))
            {
                var decisionMsg = fallbackReason.ToString() switch
                {
                    "pool-exhausted" => QuotaMessage(AiQuotaDecision.PoolExhausted),
                    "team-exhausted" => QuotaMessage(AiQuotaDecision.TeamExhausted),
                    _ => QuotaMessage(AiQuotaDecision.UserExhausted),
                };
                return StatusCode(429, new { message = decisionMsg });
            }

            return BadRequest(new
            {
                message = "Local engine (Default/Namines) does not support prompt-based schema generation. Switch your Schema Generation policy to a cloud AI model or local Ollama in AI Preferences."
            });
        }

        var aiService = _aiFactory.GetService(request.AIProvider ?? string.Empty);

        // Orkestratör enjekte edilmemiş birim testleri için doğrudan IAIService yoluna düş.
        if (_orchestrator is null)
            return Ok(await aiService.GenerateSchemaAsync(request));

        byte[]? imageBytes = null;
        string? imageMime = null;
        if (hasImage)
        {
            await using var ms = new MemoryStream();
            await request.Image!.CopyToAsync(ms, HttpContext.RequestAborted);
            imageBytes = ms.ToArray();
            imageMime = request.Image.ContentType;
        }

        var archetype = ArchetypeDetector.Detect(request.Prompt);
        var parsedAnswers = ParseAnswers(request.Answers);
        var context = ClarifyingQuestions.ToPromptContext(
            archetype, ClarifyingQuestions.For(archetype), parsedAnswers);

        var role = ArchetypeRoles.For(archetype);

        var enrichedPrompt = request.Prompt;
        if (!string.IsNullOrWhiteSpace(role))
            enrichedPrompt += "\n\n--- Domain guidance ---\n" + role;
        if (!string.IsNullOrWhiteSpace(context))
            enrichedPrompt += "\n\n--- Requirements gathered from the user ---\n" + context;

        if (parsedAnswers is not null &&
            parsedAnswers.TryGetValue("_freeText", out var freeText) &&
            !string.IsNullOrWhiteSpace(freeText))
        {
            const int freeTextLimit = 500;
            var trimmed = freeText.Length > freeTextLimit ? freeText[..freeTextLimit] : freeText;
            enrichedPrompt += "\n\n--- Additional notes from the user (verify these fit the rest of the schema) ---\n" + trimmed;
        }

        if (parsedAnswers is { Count: > 0 })
        {
            var plan = PlanBuilder.Build(archetype, parsedAnswers, round: int.MaxValue);
            if (plan.Tables.Count > 0)
                enrichedPrompt += "\n\n--- Planned tables (build exactly these, plus obvious join/lookup tables) ---\n" +
                    string.Join('\n', plan.Tables.Select(t => $"- {t.Name}: {t.Reason}"));
        }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        var affordableRounds = await AffordableRoundsAsync(userId);
        var budgetRounds = request.Advanced
            ? affordableRounds
            : Math.Min(affordableRounds, 1);

        var wantsStream = Request.Headers.Accept.Any(a =>
            a is not null && a.Contains("text/event-stream", StringComparison.OrdinalIgnoreCase));

        if (request.Advanced)
            HttpContext.Items["AiAdvancedMode"] = true;

        var effectiveModel = _quota is not null && !string.IsNullOrEmpty(userId)
            ? NaiCatalog.ClampToPlan(NaiCatalog.Resolve(request.ModelName), await _quota.TierAsync(userId))
            : NaiCatalog.Resolve(request.ModelName);

        var reserved = NaiCatalog.CostOf(
            effectiveModel,
            Math.Max(1, budgetRounds) * SchemaRoundTokenEstimate);
        if (_quota is not null && !string.IsNullOrEmpty(userId))
        {
            var decision = await _quota.TryReserveAsync(userId, reserved, HttpContext.RequestAborted);
            if (decision != AiQuotaDecision.Allowed)
                return StatusCode(429, new { message = QuotaMessage(decision) });
        }

        var sourceKind = GenerateRequestSourceParser.DetermineSourceKind(
            hasImage: hasImage,
            githubRepoUrl: githubRepoUrl,
            codeFiles: codeFiles,
            observedResponses: observedResponses,
            apiSpecUrl: request.ApiSpecUrl);

        // Not: ApiSpecUrl yukarıda zaten çıkarıldığı için burada null geçirilir (çift ağ çağrısı önlenir).
        var taskInput = new OrchestrationTaskInput(
            Prompt: enrichedPrompt,
            Engine: request.DbType,
            SourceKind: sourceKind,
            ClarifyingAnswers: parsedAnswers,
            CodeFiles: codeFiles,
            ObservedJsonResponses: observedResponses,
            ApiSpecUrl: null,
            GithubRepoUrl: githubRepoUrl,
            GithubBranch: githubBranch,
            ModelHint: effectiveModel.ToString(),
            ProviderHint: request.AIProvider,
            MaxAutonomyWaves: Math.Max(1, budgetRounds),
            DeepDbaAudit: request.Advanced,
            EnableAutonomyRepair: request.Advanced,
            ImageBytes: imageBytes,
            ImageMimeType: imageMime,
            MaxRepairRounds: request.Advanced ? Math.Clamp(budgetRounds, 1, 3) : 1);

        if (!wantsStream)
        {
            var settled = false;
            try
            {
                var verdict = await _orchestrator.OrchestrateAsync(
                    taskInput, progress: null, HttpContext.RequestAborted);
                await SettleAsync(userId, reserved, Math.Max(1, verdict.TotalIterations), effectiveModel);
                settled = true;

                return Ok(BuildResultPayload(archetype, verdict));
            }
            catch (InvalidOperationException ex)
            {
                await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
                settled = true;
                return StatusCode(429, new { message = ex.Message });
            }
            catch (AiRateLimitException ex)
            {
                await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
                settled = true;
                Response.Headers.RetryAfter = ex.RetryAfterSeconds;
                return StatusCode(429, new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
            }
            catch (AiNotConfiguredException ex)
            {
                await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
                settled = true;
                return StatusCode(503, new { code = "AI_NOT_CONFIGURED", message = ex.Message });
            }
            catch (AiOutputTruncatedException ex)
            {
                await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
                settled = true;
                return StatusCode(422, new { code = "OUTPUT_TRUNCATED", message = ex.Message });
            }
            finally
            {
                if (!settled)
                    await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
            }
        }

        Response.Headers.ContentType = "text/event-stream";
        Response.Headers.CacheControl = "no-cache";
        Response.Headers["X-Accel-Buffering"] = "no";

        using var writeLock = new SemaphoreSlim(1, 1);

        async Task WriteEventAsync(string eventName, object data)
        {
            if (HttpContext.RequestAborted.IsCancellationRequested) return;
            var json = JsonSerializer.Serialize(data, _jsonOptions);
            var acquired = false;
            try
            {
                await writeLock.WaitAsync(HttpContext.RequestAborted);
                acquired = true;
                await Response.WriteAsync($"event: {eventName}\ndata: {json}\n\n", HttpContext.RequestAborted);
                await Response.Body.FlushAsync(HttpContext.RequestAborted);
            }
            catch (OperationCanceledException) { /* istemci akışı kapattı */ }
            catch (ObjectDisposedException) { /* yanıt döngüsü tamamlandıktan sonra gelen geç callback */ }
            finally
            {
                if (acquired)
                {
                    try { writeLock.Release(); } catch (ObjectDisposedException) { }
                }
            }
        }

        var progress = new AsyncProgress<AgentStep>(step => WriteEventAsync("step", step));
        var streamSettled = false;

        try
        {
            var verdict = await _orchestrator.OrchestrateAsync(
                taskInput, progress, HttpContext.RequestAborted);

            await SettleAsync(userId, reserved, Math.Max(1, verdict.TotalIterations), effectiveModel);
            streamSettled = true;

            await WriteEventAsync("result", BuildResultPayload(archetype, verdict));
        }
        catch (InvalidOperationException ex)
        {
            await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
            streamSettled = true;
            await WriteEventAsync("error", new { message = ex.Message });
        }
        catch (AiRateLimitException ex)
        {
            await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
            streamSettled = true;
            await WriteEventAsync("error", new { message = ex.Message, retryAfterSeconds = ex.RetryAfterSeconds });
        }
        catch (AiNotConfiguredException ex)
        {
            await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
            streamSettled = true;
            await WriteEventAsync("error", new { code = "AI_NOT_CONFIGURED", message = ex.Message });
        }
        catch (AiOutputTruncatedException ex)
        {
            await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
            streamSettled = true;
            await WriteEventAsync("error", new { code = "OUTPUT_TRUNCATED", message = ex.Message });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
            streamSettled = true;
            await WriteEventAsync("error", new { message = ex.Message });
        }
        finally
        {
            if (!streamSettled)
                await SettleAsync(userId, reserved, rounds: 0, effectiveModel);
        }

        return new EmptyResult();
    }

    /// <summary>
    /// Rezerve edilen bütçeyi GERÇEK harcamayla değiştirir.
    ///
    /// <b>Öncelik sırası bilinçli:</b>
    /// <list type="number">
    /// <item>Sağlayıcı gerçek kullanım bildirdiyse (<see cref="IAiUsageTracker"/>)
    /// o kullanılıyor — kotanın ölçmesi gereken şey bu.</item>
    /// <item>Bildirmediyse tur sayısı × sabit tahmine düşülüyor.</item>
    /// </list>
    ///
    /// <paramref name="rounds"/> sıfırsa iş hiç yapılmadı (hata) — rezervasyonun
    /// tamamı iade ediliyor. Dış bir servisin arızasını kullanıcının günlük
    /// hakkından kesmek yanlış olurdu.
    /// </summary>
    private async Task SettleAsync(string? userId, int reserved, int rounds, NaiModel model)
    {
        if (_quota is null || string.IsNullOrEmpty(userId)) return;

        if (rounds == 0 && !_usage.HasMeasurement)
        {
            // İstemci iptal etse bile rezerve edilmiş kota sızmasın diye CancellationToken.None kullanılır.
            await _quota.RefundAsync(userId, reserved, CancellationToken.None);
            return;
        }

        var measured = _usage.HasMeasurement
            ? _usage.TotalTokens
            : rounds * SchemaRoundTokenEstimate;

        var charged = NaiCatalog.CostOf(model, measured);

        await _quota.ReconcileAsync(userId, reserved, charged, CancellationToken.None);
    }

    /// <summary>Kota kararını kullanıcının anlayacağı bir cümleye çevirir.</summary>
    private static string QuotaMessage(AiQuotaDecision decision) => decision switch
    {
        AiQuotaDecision.UserExhausted => "Your daily AI budget is used up. It resets tomorrow.",
        AiQuotaDecision.TeamExhausted => "Your team's shared daily AI budget is used up. It resets tomorrow.",
        AiQuotaDecision.PoolExhausted => "The free daily capacity is full for today. Upgrade for a dedicated budget, or try again tomorrow.",
        _ => "AI budget unavailable right now.",
    };

    private static object BuildResultPayload(ProjectArchetype archetype, MasterVerdict verdict)
    {
        var portableEverywhere = verdict.RemainingMinus.PortabilityNotes
            .All(note => !note.Contains("=fail:", StringComparison.OrdinalIgnoreCase));

        return new
        {
            schema = verdict.FinalSchema,
            agent = new
            {
                archetype = archetype.ToString(),
                Rounds = verdict.TotalIterations,
                Clean = verdict.Converged,
                PortableEverywhere = portableEverywhere,
                findings = verdict.RemainingMinus.Findings.Select(f => f.ProblemDescription).ToList(),
                portability = verdict.RemainingMinus.PortabilityNotes,
                mergeNotes = verdict.MergeNotes,
                qualityScore = verdict.QualityScore,
                spawnedSubAgents = verdict.TotalSubAgentsSpawned,
                retiredSubAgents = verdict.TotalSubAgentsRetired,
                plusSummary = $"{verdict.CumulativePlus.TotalTablesBuilt} tablo, {verdict.CumulativePlus.TotalRelationsBuilt} ilişki, {verdict.CumulativePlus.LockedContracts.Count} kilitli sözleşme",
            },
        };
    }

    /// <summary>
    /// Cevap sözlüğünü JSON'dan okur.
    ///
    /// Bozuk JSON isteği REDDETTİRMİYOR: cevaplar bir iyileştirme, zorunluluk
    /// değil. Kullanıcının şema üretme isteği, formun bir alanı bozuk diye
    /// tamamen düşmemeli.
    /// </summary>
    private static Dictionary<string, string>? ParseAnswers(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Bir şema üretim turunun tahmini token maliyeti.</summary>
    private const int SchemaRoundTokenEstimate = 2500;

    /// <summary>
    /// Kullanıcının bütçesinin kaç tura yettiği.
    ///
    /// Kimliği olmayan istekte varsayılan tur sayısı kullanılıyor: bu uç
    /// <c>AIQuotaMiddleware</c>'in arkasında ve orası zaten kimlik istiyor, yani
    /// buraya kimliksiz gelinmiyor. Yine de null'a karşı savunmasız bırakmıyoruz.
    /// </summary>
    private async Task<int> AffordableRoundsAsync(string? userId)
    {
        if (_quota is null || string.IsNullOrEmpty(userId))
            return DefaultOrchestrationWaves;

        var quota = await _quota.EnsureAsync(userId, HttpContext.RequestAborted);
        var remaining = Math.Max(0, quota.DailyLimit - quota.Used);

        var affordable = remaining / SchemaRoundTokenEstimate;

        var tier = await _quota.TierAsync(userId);
        var ceiling = PlanQuotas.For(tier).MaxAgentRepairTurns + FixedOrchestrationWaves;

        return Math.Min(affordable, ceiling);
    }

    [FeatureGate("schema_generator")]
    [HttpPost("revise")]
    public async Task<IActionResult> ReviseSchema([FromBody] ReviseRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RevisionPrompt))
        {
            return BadRequest("Prompt cannot be empty.");
        }

        if ((request.SelectedTables == null || request.SelectedTables.Count == 0) &&
            (request.AllTables == null || request.AllTables.Count == 0))
        {
            return BadRequest("Selected tables cannot be empty for revision.");
        }

        bool forceLocal = HttpContext.Items.ContainsKey("FallbackToLocal") && HttpContext.Items["FallbackToLocal"] is true;
        var baseProvider = (request.AIProvider ?? "Groq").Split(':', 2)[0];
        bool isOllama = string.Equals(baseProvider, "Ollama", StringComparison.OrdinalIgnoreCase);

        if (forceLocal && !isOllama)
        {
            bool isRegionalRevision = !request.RevisionPrompt.Contains("DBA Analysis") && !request.RevisionPrompt.Contains("Automatically resolve the following");
            if (isRegionalRevision)
            {
                return BadRequest(new { message = "Local engine (Default/Namines) does not support prompt-based schema revisions. Please switch your Schema Revision policy to a cloud AI model or local Ollama in preferences." });
            }

            _usage.RecordServedWithoutModel();
            _logger?.LogInformation("Local fallback active on /revise: executing deterministic repair sub-agent.");
            var optimizedSchema = await RunLocalDeterministicOptimizeAsync(request);
            return Ok(optimizedSchema);
        }

        try
        {
            var aiService = _aiFactory.GetService(baseProvider);
            var schema = await aiService.ReviseSchemaAsync(request);
            return Ok(schema);
        }
        catch (System.Exception ex)
        {
            _logger?.LogWarning(ex, "AI Revision failed on /revise; evaluating deterministic fallback.");
            
            bool isRegionalRevision = !request.RevisionPrompt.Contains("DBA Analysis") && !request.RevisionPrompt.Contains("Automatically resolve the following");
            if (isRegionalRevision)
            {
                return StatusCode(500, new { message = "AI Revision failed." });
            }

            _usage.RecordServedWithoutModel();
            var optimizedSchema = await RunLocalDeterministicOptimizeAsync(request);
            return Ok(optimizedSchema);
        }
    }

    private static async Task<DatabaseSchema> RunLocalDeterministicOptimizeAsync(ReviseRequest request)
    {
        var schema = new DatabaseSchema
        {
            Name = "canvas_schema",
            Tables = request.AllTables is { Count: > 0 }
                ? request.AllTables
                : (request.SelectedTables ?? new List<SchemaTable>()),
            Relations = request.ExistingRelations ?? new List<SchemaRelation>(),
            Enums = request.Enums ?? new List<SchemaEnum>(),
            Triggers = request.Triggers ?? new List<SchemaTrigger>(),
            StoredProcedures = request.StoredProcedures ?? new List<SchemaStoredProcedure>(),
        };

        var swarm = new AgentSwarmRuntime();
        var workspace = new OrchestrationWorkspace(
            new OrchestrationTaskInput(request.RevisionPrompt, request.DbType ?? Namines.Core.Enums.DatabaseType.PostgreSQL),
            swarm,
            schema);

        var repairer = new DeterministicRepairSubAgent();
        var agent = swarm.SpawnAgent(AgentKind.SchemaMutator, "local-fallback-repair", "Yerel deterministik şema onarımı");
        await repairer.ExecuteAsync(agent, workspace).ConfigureAwait(false);
        return workspace.CurrentSchema;
    }

    [HttpPost("mockdata")]
    public async Task<IActionResult> GenerateMockData([FromBody] DatabaseSchema schema)
    {
        if (schema == null || schema.Tables.Count == 0)
        {
            return BadRequest("Schema is empty.");
        }

        bool forceLocal = HttpContext.Items.ContainsKey("FallbackToLocal") && HttpContext.Items["FallbackToLocal"] is true;
        if (forceLocal)
        {
            _usage.RecordServedWithoutModel();
            _logger?.LogInformation("Local fallback active on /mockdata: generating mock data programmatically.");
            var seedRes = await _smartSeedService.GenerateSmartSeedAsync(schema, Core.Enums.DatabaseType.SQLite, null, 10, forceDeterministic: true);
            return Ok(new { sql = seedRes.SqlScript });
        }

        try
        {
            var aiService = _aiFactory.GetService("Groq");
            var sql = await aiService.GenerateMockDataAsync(schema);
            return Ok(new { sql });
        }
        catch (System.Exception ex)
        {
            _usage.RecordServedWithoutModel();
            _logger?.LogWarning(ex, "AI mock data generation failed; falling back to programmatic engine.");
            var seedRes = await _smartSeedService.GenerateSmartSeedAsync(schema, Core.Enums.DatabaseType.SQLite, null, 10, forceDeterministic: true);
            return Ok(new { sql = seedRes.SqlScript });
        }
    }
}
