using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Namines.AI.Application;
using Namines.AI.Domain;
using Namines.BuildingBlocks.Contracts;
using Namines.Core.Analysis;
using Namines.Core.Enums;
using Namines.Core.Interfaces;
using Namines.Core.Models;
using Namines.Core.Models.Auth;
using Namines.Infrastructure.Generators.DdlGenerator;
using Namines.Tests.TestSupport;
using Xunit;

namespace Namines.Tests.Services;

/// <summary>
/// Track A (çoklu kaynak /api/schema/generate), Track B (NSL drop table / drop fk + tam L0 revizyon)
/// ve Track C (kalıcı UsageEvent.Context model/advanced telemetri) uçtan uca regresyon testleri.
/// </summary>
public sealed class AiV25TracksEndToEndTests
{
    private sealed class CapturingMasterOrchestrator : IMasterOrchestrator
    {
        public OrchestrationTaskInput? CapturedInput { get; private set; }
        public DatabaseSchema ResultSchema { get; set; } = new() { Name = "captured" };

        public Task<MasterVerdict> OrchestrateAsync(
            OrchestrationTaskInput input,
            IProgress<AgentStep>? progress = null,
            CancellationToken ct = default)
        {
            CapturedInput = input;
            var plus = new PlusReport(1, Array.Empty<PlusGainItem>(), Array.Empty<TableSignatureContract>(), Array.Empty<string>(), ResultSchema.Tables.Count, ResultSchema.Relations.Count, 1.0);
            var minus = new MinusReport(1, Array.Empty<MinusFindingItem>(), Array.Empty<string>(), true, 0, 0, 0);
            return Task.FromResult(new MasterVerdict(
                Converged: true,
                QualityScore: 100,
                Summary: "ok",
                FinalSchema: ResultSchema,
                CumulativePlus: plus,
                RemainingMinus: minus,
                TotalIterations: 1,
                TotalSubAgentsSpawned: 1,
                TotalSubAgentsRetired: 1,
                ExecutionTimeline: Array.Empty<string>(),
                MergeNotes: Array.Empty<string>()));
        }
    }

    private sealed class ScriptedLlmEngine : ILlmCompletionEngine
    {
        private readonly Func<LlmRequest, string> _responder;

        public ScriptedLlmEngine(Func<LlmRequest, string> responder) => _responder = responder;
        public List<LlmRequest> Requests { get; } = new();

        public bool IsConfiguredFor(string? providerHint = null) => true;

        public Task<LlmResponse> CompleteAsync(LlmRequest request, CancellationToken ct = default)
        {
            Requests.Add(request);
            var content = _responder(request);
            return Task.FromResult(new LlmResponse(
                Content: content,
                ModelUsed: "scripted-model",
                PromptTokens: 100,
                CompletionTokens: 50,
                IsTruncated: false));
        }
    }

    private static (MasterOrchestrator Master, ScriptedLlmEngine Llm) BuildFullHarness(Func<LlmRequest, string> responder)
    {
        var llm = new ScriptedLlmEngine(responder);
        var context = new SchemaContextEngine();
        var tools = new WorkspaceToolRegistry(context, new DdlGeneratorFactory());

        var positive = new PositiveOrchestrator(
            context,
            new NslDomainArchitectSubAgent(llm),
            new CanvasEvolutionSubAgent(llm, context),
            new DeterministicRepairSubAgent(),
            new RelationWeaverSubAgent(),
            new AuditAndTemporalWeaverSubAgent(),
            new ProgrammabilityArchitectSubAgent(llm, context));

        var negative = new NegativeOrchestrator(
            tools,
            new AdversarialDbaSubAgent(llm),
            new SemanticAndPortabilityCriticSubAgent(),
            new NormalizationCriticSubAgent(),
            new MultiTenancyAndRlsCriticSubAgent(),
            new IndexAndConstraintCriticSubAgent(),
            new TriggerAndProcedureCriticSubAgent());

        var master = new MasterOrchestrator(
            context,
            new CartographerSubAgent(context, tools),
            new TopologicalPlannerSubAgent(llm),
            positive,
            negative,
            new DeterministicRepairSubAgent(),
            new SurgicalMutationSubAgent(llm, context),
            new LifecycleTaskSubAgent(llm));

        return (master, llm);
    }

    // ── TRACK A: Multi-Source /generate Wiring ───────────────────────────────────────────────

    [Fact]
    public async Task GenerateSchemaAsync_with_CodeFilesJson_and_empty_prompt_wires_Cartographer_inputs()
    {
        var master = new CapturingMasterOrchestrator();
        var llm = new ScriptedLlmEngine(_ => string.Empty);
        var service = new UnifiedAiService(master, new AdversarialDbaSubAgent(llm), new LifecycleTaskSubAgent(llm));

        var request = new GenerateRequest
        {
            Prompt = string.Empty,
            DbType = DatabaseType.PostgreSQL,
            CodeFilesJson = JsonSerializer.Serialize(new Dictionary<string, string>
            {
                ["prisma/schema.prisma"] = "model Customer {\n  id Int @id @default(autoincrement())\n  email String @unique\n}",
            }),
        };

        await service.GenerateSchemaAsync(request);

        Assert.NotNull(master.CapturedInput);
        Assert.Equal(SchemaInputSourceKind.CodeFiles, master.CapturedInput!.SourceKind);
        Assert.False(string.IsNullOrWhiteSpace(master.CapturedInput.Prompt));
        Assert.NotNull(master.CapturedInput.CodeFiles);
        Assert.True(master.CapturedInput.CodeFiles!.ContainsKey("prisma/schema.prisma"));
    }

    [Fact]
    public async Task GenerateSchemaAsync_with_ObservedJsonResponsesJson_feeds_CartographerSubAgent_and_creates_schema()
    {
        var master = new CapturingMasterOrchestrator();
        var llm = new ScriptedLlmEngine(_ => string.Empty);
        var service = new UnifiedAiService(master, new AdversarialDbaSubAgent(llm), new LifecycleTaskSubAgent(llm));

        var request = new GenerateRequest
        {
            Prompt = string.Empty,
            DbType = DatabaseType.PostgreSQL,
            ObservedJsonResponsesJson = JsonSerializer.Serialize(new[]
            {
                new { endpoint = "/api/customers", bodyJson = "{\"id\":1,\"email\":\"a@example.com\"}" },
            }),
        };

        await service.GenerateSchemaAsync(request);

        Assert.NotNull(master.CapturedInput);
        Assert.Equal(SchemaInputSourceKind.SampleJsonShapes, master.CapturedInput!.SourceKind);
        var obs = Assert.Single(master.CapturedInput.ObservedJsonResponses!);
        Assert.Equal("/api/customers", obs.Endpoint);
        Assert.Contains("email", obs.Body);

        // CartographerSubAgent aynı girdiyi aldığı zaman 0 token ile şema çıkarabilmeli.
        var context = new SchemaContextEngine();
        var tools = new WorkspaceToolRegistry(context, new DdlGeneratorFactory());
        var cartographer = new CartographerSubAgent(context, tools);
        var workspace = new OrchestrationWorkspace(master.CapturedInput, new AgentSwarmRuntime(), new DatabaseSchema());
        var agent = workspace.Swarm.SpawnAgent(AgentKind.Cartographer, "carto-test", "JSON şekil çıkarımı");

        var skeleton = await cartographer.ExecuteAsync(agent, workspace);
        Assert.True(skeleton.TableCount >= 1);
        Assert.Contains(workspace.CurrentSchema.Tables, t => t.Name.Contains("customer", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GenerateSchemaAsync_with_GithubRepoUrl_sets_GithubRepository_source_kind()
    {
        var master = new CapturingMasterOrchestrator();
        var llm = new ScriptedLlmEngine(_ => string.Empty);
        var service = new UnifiedAiService(master, new AdversarialDbaSubAgent(llm), new LifecycleTaskSubAgent(llm));

        await service.GenerateSchemaAsync(new GenerateRequest
        {
            Prompt = "Inspect this repository",
            DbType = DatabaseType.PostgreSQL,
            GithubRepoUrl = "https://github.com/acme/commerce",
            GithubBranch = "develop",
        });

        Assert.NotNull(master.CapturedInput);
        Assert.Equal(SchemaInputSourceKind.GithubRepository, master.CapturedInput!.SourceKind);
        Assert.Equal("https://github.com/acme/commerce", master.CapturedInput.GithubRepoUrl);
        Assert.Equal("develop", master.CapturedInput.GithubBranch);
    }

    // ── TRACK B: NSL Table/Relation Deletion + Full L0 Canvas Revision ──────────────────────

    [Fact]
    public void MergeNslIntoSchema_supports_pure_drop_table_directive_and_removes_relations_and_triggers()
    {
        var engine = new SchemaContextEngine();
        var current = BuildOrdersAndLegacySchema();

        var (merged, notes) = engine.MergeNslIntoSchema(current, "drop table legacy_logs", DatabaseType.PostgreSQL);

        Assert.DoesNotContain(merged.Tables, t => string.Equals(t.Name, "legacy_logs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(merged.Tables, t => string.Equals(t.Name, "orders", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(merged.Relations, r => r.SourceTableId == "t_legacy" || r.TargetTableId == "t_legacy");
        Assert.DoesNotContain(merged.Triggers, trg => trg.TableId == "t_legacy");
        Assert.Contains(merged.Triggers, trg => trg.TableId == "t_orders");
        Assert.Contains(notes, n => n.Contains("legacy_logs", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void MergeNslIntoSchema_supports_drop_fk_directive_and_clears_IsFK_flag()
    {
        var engine = new SchemaContextEngine();
        var current = BuildOrdersAndLegacySchema();

        var (merged, notes) = engine.MergeNslIntoSchema(
            current,
            "drop fk orders.customer_id -> customers.id",
            DatabaseType.PostgreSQL);

        Assert.DoesNotContain(merged.Relations, r => r.Id == "rel_orders_customer");
        var orders = merged.Tables.Single(t => t.Name == "orders");
        var customerCol = orders.Columns.Single(c => c.Name == "customer_id");
        Assert.False(customerCol.IsFK);
        Assert.Contains(merged.Tables, t => t.Name == "customers");
        Assert.Contains(notes, n => n.Contains("orders.customer_id", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReviseSchemaAsync_preserves_full_canvas_L0_tables_honors_DbType_and_prevents_RelationWeaver_readding_dropped_fk()
    {
        var (master, llm) = BuildFullHarness(req =>
        {
            if (req.FeatureKey == "schema_revise")
            {
                return """
                    drop table legacy_logs
                    drop fk orders.customer_id -> customers.id
                    table orders {
                      @uuid("11111111-1111-1111-1111-111111111111")
                      id uuid pk
                      customer_id uuid not null
                      note varchar(255)
                    }
                    """;
            }
            return string.Empty;
        });

        var service = new UnifiedAiService(master, new AdversarialDbaSubAgent(llm), new LifecycleTaskSubAgent(llm));
        var fullSchema = BuildOrdersAndLegacySchema();
        var selectedOnly = new List<SchemaTable> { fullSchema.Tables.Single(t => t.Name == "orders") };

        var revised = await service.ReviseSchemaAsync(new ReviseRequest
        {
            RevisionPrompt = "Drop legacy_logs, drop orders->customers FK, and add note to orders",
            SelectedTables = selectedOnly,
            AllTables = fullSchema.Tables,
            ExistingRelations = fullSchema.Relations,
            Triggers = fullSchema.Triggers,
            DbType = DatabaseType.MySQL,
        });

        // Seçili olmayan `customers` L0 olarak korunmalı, `legacy_logs` silinmeli.
        Assert.Contains(revised.Tables, t => t.Name == "customers");
        Assert.DoesNotContain(revised.Tables, t => t.Name == "legacy_logs");

        // Açıkça silinen FK, RelationWeaver tarafından yeniden örülmemeli.
        Assert.DoesNotContain(revised.Relations, r => r.SourceTableId.Contains("orders", StringComparison.OrdinalIgnoreCase));
        var orders = revised.Tables.Single(t => t.Name == "orders");
        Assert.Contains(orders.Columns, c => c.Name == "note");
        Assert.Contains("Engine: mysql", llm.Requests.First(r => r.FeatureKey == "schema_revise").UserPrompt, StringComparison.OrdinalIgnoreCase);
    }

    // ── TRACK C: UsageEvent.Context Telemetry ──────────────────────────────────────────────

    [Fact]
    public void AiUsageContextCodec_encodes_and_parses_structured_and_legacy_values()
    {
        var encoded = AiUsageContextCodec.Encode("schema_generator", "openai/gpt-oss-120b", advanced: true);
        var (feature, model, advanced) = AiUsageContextCodec.Parse(encoded);

        Assert.Equal("schema_generator", feature);
        Assert.Equal("openai/gpt-oss-120b", model);
        Assert.True(advanced);

        // Eski düz etiketler ("query/nl") geriye dönük uyumlu kalmalı ve modelDistribution'ı kirletmemeli.
        var legacy = AiUsageContextCodec.Parse("query/nl");
        Assert.Equal("query/nl", legacy.Feature);
        Assert.Null(legacy.Model);
        Assert.False(legacy.Advanced);
    }

    [Fact]
    public void AiUsageTracker_RecordModel_stores_last_model_thread_safely()
    {
        IAiUsageTracker tracker = new AiUsageTracker();
        tracker.RecordModel("llama-3.3-70b-versatile");
        tracker.RecordModel("deepseek-chat");

        Assert.Equal("deepseek-chat", tracker.LastModelUsed);
    }

    [Fact]
    public async Task BillingAccountService_GetAiUsageBreakdownAsync_aggregates_models_and_advanced_calls_persistently()
    {
        using var db = new ModuleTestDb();
        var now = DateTime.UtcNow;

        await db.Kit.Usage.RecordAsync(ModuleTestDb.Owner, UsageResource.AiCall, 1, AiUsageContextCodec.Encode("schema_generator", "openai/gpt-oss-120b", advanced: true));
        await db.Kit.Usage.RecordAsync(ModuleTestDb.Owner, UsageResource.AiCall, 1, AiUsageContextCodec.Encode("schema_generator", "openai/gpt-oss-120b", advanced: false));
        await db.Kit.Usage.RecordAsync(ModuleTestDb.Admin, UsageResource.AiCall, 1, AiUsageContextCodec.Encode("dba_assistant", "deepseek-chat", advanced: true));
        // Eski düz bağlamlı çağrı + farklı kaynak türü dışlanmalı / model sayımına girmemeli.
        await db.Kit.Usage.RecordAsync(ModuleTestDb.Admin, UsageResource.AiCall, 1, "query/nl");
        await db.Kit.Usage.RecordAsync(ModuleTestDb.Owner, UsageResource.BranchDatabase, 1, "branch-1");

        var breakdown = await db.Kit.BillingAccounts.GetAiUsageBreakdownAsync(now.AddMinutes(-5), now.AddMinutes(5));

        Assert.Equal(4, breakdown.TotalCalls);
        Assert.Equal(2, breakdown.AdvancedCalls);
        Assert.Equal(2, breakdown.ModelDistribution["openai/gpt-oss-120b"]);
        Assert.Equal(1, breakdown.ModelDistribution["deepseek-chat"]);
    }

    private static DatabaseSchema BuildOrdersAndLegacySchema()
    {
        var customersId = SchemaIdConvention.TableId("customers");
        var ordersId = SchemaIdConvention.TableId("orders");
        var legacyId = "t_legacy";

        var customersPk = new SchemaColumn { Id = $"{customersId}_id", Name = "id", Type = "uuid", IsPK = true };
        var ordersPk = new SchemaColumn { Id = $"{ordersId}_id", Name = "id", Type = "uuid", IsPK = true };
        var ordersCustomerFk = new SchemaColumn { Id = $"{ordersId}_customer_id", Name = "customer_id", Type = "uuid", IsFK = true };
        var legacyPk = new SchemaColumn { Id = $"{legacyId}_id", Name = "id", Type = "uuid", IsPK = true };
        var legacyOrderFk = new SchemaColumn { Id = $"{legacyId}_order_id", Name = "order_id", Type = "uuid", IsFK = true };

        return new DatabaseSchema
        {
            Name = "Commerce",
            Tables =
            {
                new SchemaTable
                {
                    Id = customersId,
                    Name = "customers",
                    StableUuid = "00000000-0000-0000-0000-000000000001",
                    Columns = { customersPk },
                },
                new SchemaTable
                {
                    Id = ordersId,
                    Name = "orders",
                    StableUuid = "11111111-1111-1111-1111-111111111111",
                    Columns = { ordersPk, ordersCustomerFk },
                },
                new SchemaTable
                {
                    Id = legacyId,
                    Name = "legacy_logs",
                    Columns = { legacyPk, legacyOrderFk },
                },
            },
            Relations =
            {
                new SchemaRelation
                {
                    Id = "rel_orders_customer",
                    Type = "OneToMany",
                    SourceTableId = ordersId,
                    SourceColumnId = ordersCustomerFk.Id,
                    TargetTableId = customersId,
                    TargetColumnId = customersPk.Id,
                },
                new SchemaRelation
                {
                    Id = "rel_legacy_order",
                    Type = "OneToMany",
                    SourceTableId = legacyId,
                    SourceColumnId = legacyOrderFk.Id,
                    TargetTableId = ordersId,
                    TargetColumnId = ordersPk.Id,
                },
            },
            Triggers =
            {
                new SchemaTrigger
                {
                    Id = "trg_orders",
                    TableId = ordersId,
                    Timing = "After",
                    Event = "Update",
                    TargetEngine = DatabaseType.PostgreSQL,
                    Body = "CREATE TRIGGER trg_orders AFTER UPDATE ON orders ...",
                },
                new SchemaTrigger
                {
                    Id = "trg_legacy",
                    TableId = legacyId,
                    Timing = "After",
                    Event = "Insert",
                    TargetEngine = DatabaseType.PostgreSQL,
                    Body = "CREATE TRIGGER trg_legacy AFTER INSERT ON legacy_logs ...",
                },
            },
        };
    }
}
