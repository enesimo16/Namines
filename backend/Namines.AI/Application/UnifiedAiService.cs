using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Namines.AI.Domain;
using Namines.Core.Analysis;
using Namines.Core.Enums;
using Namines.Core.Interfaces;
using Namines.Core.Models;

namespace Namines.AI.Application;

/// <summary>
/// Eski GroqAIService / OllamaAIService ayrımını ortadan kaldırıp tüm yaşam döngüsü
/// sözleşmelerini (IAIService + IDbaSchemaAnalyzer) otonom diyalektik orkestrasyon
/// motoru üzerinden sunan tek birleşik cephe.
/// </summary>
public sealed class UnifiedAiService : IAIService
{
    private readonly IMasterOrchestrator _master;
    private readonly AdversarialDbaSubAgent _dba;
    private readonly LifecycleTaskSubAgent _lifecycle;
    private readonly string? _forcedProviderHint;

    public UnifiedAiService(
        IMasterOrchestrator master,
        AdversarialDbaSubAgent dba,
        LifecycleTaskSubAgent lifecycle,
        string? forcedProviderHint = null)
    {
        _master = master;
        _dba = dba;
        _lifecycle = lifecycle;
        _forcedProviderHint = forcedProviderHint;
    }

    public async Task<DatabaseSchema> GenerateSchemaAsync(GenerateRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        byte[]? imageBytes = null;
        string? imageMime = null;
        if (request.Image is not null && request.Image.Length > 0)
        {
            await using var ms = new MemoryStream();
            await request.Image.CopyToAsync(ms).ConfigureAwait(false);
            imageBytes = ms.ToArray();
            imageMime = request.Image.ContentType;
        }

        IReadOnlyDictionary<string, string>? answers = null;
        if (!string.IsNullOrWhiteSpace(request.Answers))
        {
            try
            {
                answers = JsonSerializer.Deserialize<Dictionary<string, string>>(request.Answers, SchemaJsonOptions.Default);
            }
            catch
            {
                answers = null;
            }
        }

        var codeFiles = GenerateRequestSourceParser.ParseCodeFiles(request.CodeFilesJson);
        var observedResponses = GenerateRequestSourceParser.ParseObservedResponses(request.ObservedJsonResponsesJson);
        var githubRepoUrl = string.IsNullOrWhiteSpace(request.GithubRepoUrl) ? null : request.GithubRepoUrl.Trim();
        var githubBranch = string.IsNullOrWhiteSpace(request.GithubBranch) ? null : request.GithubBranch.Trim();

        var sourceKind = GenerateRequestSourceParser.DetermineSourceKind(
            hasImage: imageBytes is { Length: > 0 },
            githubRepoUrl: githubRepoUrl,
            codeFiles: codeFiles,
            observedResponses: observedResponses,
            apiSpecUrl: request.ApiSpecUrl);

        var prompt = string.IsNullOrWhiteSpace(request.Prompt) && sourceKind != SchemaInputSourceKind.PromptOnly
            ? GenerateRequestSourceParser.DefaultMultiSourcePrompt
            : request.Prompt;

        var providerHint = !string.IsNullOrWhiteSpace(_forcedProviderHint)
            ? _forcedProviderHint
            : request.AIProvider;

        var task = new OrchestrationTaskInput(
            Prompt: prompt,
            Engine: request.DbType,
            SourceKind: sourceKind,
            ClarifyingAnswers: answers,
            CodeFiles: codeFiles,
            ObservedJsonResponses: observedResponses,
            ApiSpecUrl: request.ApiSpecUrl,
            GithubRepoUrl: githubRepoUrl,
            GithubBranch: githubBranch,
            ModelHint: string.IsNullOrWhiteSpace(request.ModelName) ? null : request.ModelName,
            ProviderHint: string.IsNullOrWhiteSpace(providerHint) ? null : providerHint,
            MaxAutonomyWaves: request.Advanced ? 8 : 5,
            DeepDbaAudit: true,
            EnableAutonomyRepair: true,
            ImageBytes: imageBytes,
            ImageMimeType: imageMime);

        var verdict = await _master.OrchestrateAsync(task).ConfigureAwait(false);
        return verdict.FinalSchema;
    }

    public async Task<DatabaseSchema> ReviseSchemaAsync(ReviseRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var hasAllTables = request.AllTables is { Count: > 0 };
        var canvasTables = hasAllTables
            ? request.AllTables!
            : (request.SelectedTables ?? new List<SchemaTable>());

        var existing = new DatabaseSchema
        {
            Name = "canvas_schema",
            Tables = canvasTables,
            Relations = request.ExistingRelations ?? new List<SchemaRelation>(),
            Enums = request.Enums ?? new List<SchemaEnum>(),
            Triggers = request.Triggers ?? new List<SchemaTrigger>(),
            StoredProcedures = request.StoredProcedures ?? new List<SchemaStoredProcedure>(),
        };

        var (parsedProvider, parsedEngine) = ParseProviderAndEngine(
            request.AIProvider,
            request.Triggers?.FirstOrDefault()?.TargetEngine ?? request.StoredProcedures?.FirstOrDefault()?.TargetEngine);

        var engine = request.DbType ?? parsedEngine;
        var providerHint = !string.IsNullOrWhiteSpace(_forcedProviderHint)
            ? _forcedProviderHint
            : parsedProvider;

        IReadOnlyList<string>? selectedNames = request.SelectedTables is { Count: > 0 }
            ? request.SelectedTables.ConvertAll(t => t.Name)
            : null;

        var task = new OrchestrationTaskInput(
            Prompt: request.RevisionPrompt,
            Engine: engine,
            SourceKind: SchemaInputSourceKind.ExistingCanvasSchema,
            ExistingSchema: existing,
            SelectedCanvasTables: selectedNames,
            ModelHint: string.IsNullOrWhiteSpace(request.ModelName) ? null : request.ModelName,
            ProviderHint: string.IsNullOrWhiteSpace(providerHint) ? null : providerHint,
            MaxAutonomyWaves: 3,
            DeepDbaAudit: false,
            EnableAutonomyRepair: true);

        var verdict = await _master.OrchestrateAsync(task).ConfigureAwait(false);
        return verdict.FinalSchema;
    }

    private static (string? Provider, DatabaseType Engine) ParseProviderAndEngine(
        string? rawProvider,
        DatabaseType? fallbackEngine)
    {
        var defaultEngine = fallbackEngine ?? DatabaseType.PostgreSQL;
        if (string.IsNullOrWhiteSpace(rawProvider))
            return (null, defaultEngine);

        var idx = rawProvider.IndexOf(':');
        if (idx < 0)
            return (rawProvider.Trim(), defaultEngine);

        var provider = rawProvider[..idx].Trim();
        var enginePart = rawProvider[(idx + 1)..].Trim();
        var parsedEngine = Enum.TryParse<DatabaseType>(enginePart, ignoreCase: true, out var db)
            ? db
            : defaultEngine;
        return (string.IsNullOrWhiteSpace(provider) ? null : provider, parsedEngine);
    }

    public async Task<List<DbaIssue>> AnalyzeSchemaDbaAsync(DatabaseSchema schema, DatabaseType dbType)
    {
        var self = new AgentInstance(
            "dba-direct",
            "dba-analyzer",
            AgentKind.DbaFinOpsSecurityCritic,
            NaiModel.Pro,
            AgentLifecycleState.Working,
            DateTimeOffset.UtcNow,
            "Doğrudan DBA analizi");

        var result = await _dba
            .ExecuteAsync(self, new DbaAuditInput(schema, dbType, UseAiDeepAudit: true, ProviderHint: _forcedProviderHint))
            .ConfigureAwait(false);

        return result.Issues.ToList();
    }

    public Task<DatabaseSchema> ParseDbContextToSchemaAsync(string dbContextCode, DatabaseType dbType)
        => _lifecycle.ParseDbContextToSchemaAsync(dbContextCode, dbType, providerHint: _forcedProviderHint);

    public Task<MigrationResult> GenerateMigrationCodeAsync(DatabaseSchema oldSchema, DatabaseSchema newSchema, DatabaseType dbType)
        => _lifecycle.GenerateMigrationCodeAsync(oldSchema, newSchema, dbType, providerHint: _forcedProviderHint);

    public Task<string> GenerateSmartSeedSqlAsync(DatabaseSchema schema, DatabaseType dbType, string domain, int rowCount)
        => _lifecycle.GenerateSmartSeedSqlAsync(schema, dbType, domain, rowCount, providerHint: _forcedProviderHint);

    public Task<string> GenerateMockDataAsync(DatabaseSchema schema)
        => _lifecycle.GenerateMockDataAsync(schema, providerHint: _forcedProviderHint);

    public Task<string> GenerateProjectSummaryAsync(DatabaseSchema schema, string projectName)
        => _lifecycle.GenerateProjectSummaryAsync(schema, projectName, providerHint: _forcedProviderHint);

    public Task<string> GenerateStreamlitAppAsync(DatabaseSchema schema, DatabaseType dbType)
        => _lifecycle.GenerateStreamlitAppAsync(schema, dbType, providerHint: _forcedProviderHint);

    public Task<DatabaseSchema> AnalyzeImageAsync(byte[] imageBytes, string mimeType)
        => _lifecycle.AnalyzeImageAsync(imageBytes, mimeType, providerHint: _forcedProviderHint);

    public Task<string> ExplainImpactAsync(ImpactReport impact)
        => _lifecycle.ExplainImpactAsync(impact, providerHint: _forcedProviderHint);

    public Task<string> GenerateSqlFromQuestionAsync(DatabaseSchema schema, DatabaseType dbType, string question)
        => _lifecycle.GenerateSqlFromQuestionAsync(schema, dbType, question, providerHint: _forcedProviderHint);
}

/// <summary>
/// İstenen sağlayıcı ipucuna (Groq, DeepSeek, Gemini, OpenAI, Ollama) göre UnifiedAiService döndüren fabrika.
/// </summary>
public sealed class UnifiedAiFactory : IAIFactory
{
    private readonly IMasterOrchestrator _master;
    private readonly AdversarialDbaSubAgent _dba;
    private readonly LifecycleTaskSubAgent _lifecycle;

    public UnifiedAiFactory(
        IMasterOrchestrator master,
        AdversarialDbaSubAgent dba,
        LifecycleTaskSubAgent lifecycle)
    {
        _master = master;
        _dba = dba;
        _lifecycle = lifecycle;
    }

    public IAIService GetService(string? providerName) =>
        new UnifiedAiService(_master, _dba, _lifecycle, string.IsNullOrWhiteSpace(providerName) ? null : providerName);
}
