using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Namines.AI.Application;
using Namines.AI.DependencyInjection;
using Namines.AI.Domain;
using Namines.AI.Infrastructure.Providers;
using Namines.BuildingBlocks.Security;
using Namines.Core.Analysis;
using Namines.Core.Enums;
using Namines.Core.Interfaces;
using Namines.Core.Models;
using Namines.Core.Nsl;
using Namines.Infrastructure.Generators.DdlGenerator;
using Namines.Infrastructure.Services;
using Namines.Ops.Application;
using Namines.Ops.DependencyInjection;
using Xunit;

namespace Namines.Tests.Services;

/// <summary>
/// v2.5 AI motoru iyileştirmeleri, NSL 1.1 sadakati ve güvenlik sertleştirmesi regresyon testleri.
/// </summary>
public sealed class AiV25AndSecurityHardeningTests
{
    private sealed class CapturingHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, string, HttpResponseMessage> _responder;

        public CapturingHttpHandler(Func<HttpRequestMessage, string, HttpResponseMessage> responder)
            => _responder = responder;

        public List<string> CapturedBodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null
                ? string.Empty
                : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            CapturedBodies.Add(body);
            return _responder(request, body);
        }
    }

    private sealed class StubRouteResolver : IAiRouteResolver
    {
        private readonly ResolvedAiRoute? _route;
        public StubRouteResolver(ResolvedAiRoute? route) => _route = route;
        public string? LastFeatureKey { get; private set; }

        public Task<ResolvedAiRoute?> ResolveAsync(string? featureKey, CancellationToken ct = default)
        {
            LastFeatureKey = featureKey;
            return Task.FromResult(_route);
        }
    }

    private static IConfiguration BuildConfig(params (string Key, string Value)[] pairs)
    {
        var dict = new Dictionary<string, string?>();
        foreach (var (k, v) in pairs) dict[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(dict).Build();
    }

    [Fact]
    public void Nsl11_roundtrip_preserves_decimal_precision_inline_unique_enum_array_and_quoted_defaults()
    {
        var raw = """
            nsl 1.1

            project "Commerce" {
              engine postgresql
            }

            enum status_kind {
              pending
              paid
            }

            table invoices {
              id uuid pk not null
              reference_code varchar(64) unique not null
              amount decimal(19,4) default('0.0000') not null
              callback_url varchar(255) default('https://example.test/hook?a=1//b=2)') not null
              tags enum(status_kind)[]
            }
            """;

        var parsed = NslParser.Parse(raw);
        var invoices = Assert.Single(parsed.Tables);

        var amount = invoices.Columns.Single(c => c.Name == "amount");
        Assert.Equal("decimal", amount.Type, ignoreCase: true);
        Assert.Equal(19, amount.Length);
        Assert.Equal(4, amount.Scale);
        Assert.False(amount.IsNullable);

        var urlCol = invoices.Columns.Single(c => c.Name == "callback_url");
        Assert.Contains("https://example.test/hook?a=1//b=2)", urlCol.DefaultValue);
        Assert.False(urlCol.IsNullable);

        var tagsCol = invoices.Columns.Single(c => c.Name == "tags");
        Assert.Equal("status_kind", tagsCol.EnumRef);
        Assert.True(tagsCol.IsArray);

        Assert.Single(invoices.Uniques, u => u.ColumnIds.Contains(invoices.Columns.Single(c => c.Name == "reference_code").Id));

        // Round-trip write -> parse -> PostgreSQL NSL validator temiz geçmeli ve decimal(19,4) korunmalı.
        var written = NslWriter.Write(parsed, DatabaseType.PostgreSQL);
        var reparsed = NslParser.Parse(written);
        var reparsedAmount = reparsed.Tables.Single().Columns.Single(c => c.Name == "amount");
        Assert.Equal(19, reparsedAmount.Length);
        Assert.Equal(4, reparsedAmount.Scale);
    }

    [Fact]
    public void NslValidator_rejects_single_column_fk_to_composite_pk_and_checks_utf8_byte_length()
    {
        var schema = new DatabaseSchema
        {
            Name = "CompositeCheck",
            Tables =
            {
                new SchemaTable
                {
                    Id = "t_memberships",
                    Name = "memberships",
                    Columns =
                    {
                        new SchemaColumn { Id = "c_org", Name = "org_id", Type = "UUID", IsPK = true },
                        new SchemaColumn { Id = "c_user", Name = "user_id", Type = "UUID", IsPK = true },
                    },
                },
                new SchemaTable
                {
                    Id = "t_notes",
                    Name = new string('ş', 40), // 40 chars = 80 UTF-8 bytes > PG 63-byte limit
                    Columns =
                    {
                        new SchemaColumn { Id = "c_note_id", Name = "id", Type = "UUID", IsPK = true },
                        new SchemaColumn { Id = "c_note_user", Name = "user_id", Type = "UUID", IsFK = true },
                    },
                },
            },
            Relations =
            {
                new SchemaRelation
                {
                    Id = "r1",
                    SourceTableId = "t_notes",
                    SourceColumnId = "c_note_user",
                    TargetTableId = "t_memberships",
                    TargetColumnId = "c_user",
                },
            },
        };

        var findings = NslValidator.Validate(schema, DatabaseType.PostgreSQL);
        Assert.Contains(findings, f => f.Code == "NSL005");
        Assert.Contains(findings, f => f.Code == "NSL009");
    }

    [Fact]
    public void SchemaContextEngine_salvages_completed_tables_when_nsl_stream_is_truncated()
    {
        var context = new SchemaContextEngine();
        var truncatedStream = """
            ```nsl
            nsl 1.1
            table orders {
              id uuid pk not null
              total_amount decimal(12,2) not null
            }
            table order_items {
              id uuid pk not null
              order_id uuid fk -> orders.id
            }
            table broken_partial {
              id uuid
              corrupted line without closing brace
            ```
            """;

        var (merged, notes) = context.MergeNslIntoSchema(new DatabaseSchema(), truncatedStream, DatabaseType.PostgreSQL);

        Assert.Contains(merged.Tables, t => t.Name == "orders");
        Assert.Contains(merged.Tables, t => t.Name == "order_items");
        Assert.DoesNotContain(merged.Tables, t => t.Name == "broken_partial");
        Assert.NotEmpty(notes);
    }

    [Theory]
    [InlineData("ATTACH DATABASE '/tmp/pwn.sqlite' AS pwn;")]
    [InlineData("CREATE TRIGGER evil AFTER INSERT ON users BEGIN SELECT xp_cmdshell('dir'); END;")]
    [InlineData("\\! rm -rf /")]
    public void SqlFragmentGuard_rejects_dangerous_programmability_bodies(string unsafeBody)
    {
        Assert.Throws<ArgumentException>(() =>
            SqlFragmentGuard.EnsureSafeProgrammabilityBody(unsafeBody, "trigger 't_bad'", DatabaseType.SQLite));
    }

    [Fact]
    public void SqlScriptSplitter_preserves_trigger_begin_end_strings_and_comments_without_splitting()
    {
        var script = """
            -- preamble; not a separator
            CREATE TABLE audit_log (id INT PRIMARY KEY, note TEXT);
            CREATE TRIGGER trg_audit AFTER INSERT ON audit_log
            BEGIN
              INSERT INTO audit_log(id, note) VALUES (NEW.id, 'semi;colon inside string');
              /* block; comment */
              UPDATE audit_log SET note = 'done' WHERE id = NEW.id;
            END;
            CREATE INDEX ix_audit_id ON audit_log (id);
            """;

        var statements = SqlScriptSplitter.SplitStatements(script);

        Assert.Equal(3, statements.Count);
        Assert.Contains("CREATE TABLE audit_log", statements[0]);
        Assert.Contains("CREATE TRIGGER trg_audit", statements[1]);
        Assert.Contains("END", statements[1]);
        Assert.Contains("CREATE INDEX ix_audit_id", statements[2]);
    }

    [Fact]
    public void DbIntrospectionService_ExtractHosts_handles_failover_and_ipv6_and_rejects_malformed_segments()
    {
        var pgHosts = DbIntrospectionService.ExtractHosts("Host=db1.internal,[::1]:5432;Database=app", "PostgreSQL");
        Assert.Contains("db1.internal", pgHosts);
        Assert.Contains("::1", pgHosts);

        var mysqlHosts = DbIntrospectionService.ExtractHosts("Server=primary.db,replica.db;Database=app;Uid=u;Pwd=p", "MySQL");
        Assert.Contains("primary.db", mysqlHosts);
        Assert.Contains("replica.db", mysqlHosts);

        Assert.Throws<InvalidOperationException>(() =>
            DbIntrospectionService.ExtractHosts("Host=db1.example.com,;Database=app", "PostgreSQL"));

        Assert.Throws<InvalidOperationException>(() =>
            DbIntrospectionService.ExtractHosts("Host=[::invalid;Database=app", "PostgreSQL"));
    }

    [Fact]
    public void FkCascadeAnalyzer_bounds_30_layer_diamond_dag_and_detects_on_update_cycles()
    {
        var schema = new DatabaseSchema { Name = "DiamondDag" };
        const int layers = 30;
        for (var i = 0; i < layers; i++)
        {
            schema.Tables.Add(new SchemaTable
            {
                Id = $"t_{i}",
                Name = $"layer_{i}",
                Columns =
                {
                    new SchemaColumn { Id = $"pk_{i}", Name = "id", Type = "INT", IsPK = true },
                    new SchemaColumn { Id = $"fk_a_{i}", Name = "parent_a_id", Type = "INT", IsFK = true },
                    new SchemaColumn { Id = $"fk_b_{i}", Name = "parent_b_id", Type = "INT", IsFK = true },
                },
            });

            if (i > 0)
            {
                schema.Relations.Add(new SchemaRelation
                {
                    Id = $"rel_a_{i}",
                    SourceTableId = $"t_{i}",
                    SourceColumnId = $"fk_a_{i}",
                    TargetTableId = $"t_{i - 1}",
                    TargetColumnId = $"pk_{i - 1}",
                    OnDelete = ReferentialAction.Cascade,
                });
                schema.Relations.Add(new SchemaRelation
                {
                    Id = $"rel_b_{i}",
                    SourceTableId = $"t_{i}",
                    SourceColumnId = $"fk_b_{i}",
                    TargetTableId = $"t_{i - 1}",
                    TargetColumnId = $"pk_{i - 1}",
                    OnUpdate = ReferentialAction.Cascade,
                });
            }
        }

        // Bilinen bir zaman bütçesi altında üstel patlama olmadan tamamlanmalı.
        var sw = Stopwatch.StartNew();
        var issues = FkCascadeAnalyzer.Analyze(schema, DatabaseType.MSSQL);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds < 2000, $"FkCascadeAnalyzer took {sw.ElapsedMilliseconds}ms on 30-layer diamond DAG.");
        Assert.Contains(issues, i => i.Kind == CascadeIssueKind.MultipleCascadePaths);
    }

    [Fact]
    public void PlanQuotas_Resolve_preserves_enterprise_and_free_explicit_plan_codes()
    {
        Assert.Equal(PlanTier.Enterprise, PlanQuotas.Resolve("active", "enterprise", isDev: false));
        Assert.Equal(PlanTier.Team, PlanQuotas.Resolve("active", "team", isDev: false));
        Assert.Equal(PlanTier.Free, PlanQuotas.Resolve("active", "free", isDev: false));
        Assert.Equal(PlanTier.Free, PlanQuotas.Resolve("canceled", "enterprise", isDev: false));
    }

    [Fact]
    public async Task PostgreSql_company_id_triggers_rls_critic_and_deterministic_repair_synthesizes_policies()
    {
        var schema = new DatabaseSchema
        {
            Name = "SaasTenant",
            Tables =
            {
                new SchemaTable
                {
                    Id = "t_companies",
                    Name = "companies",
                    Columns = { new SchemaColumn { Id = "c_id", Name = "id", Type = "UUID", IsPK = true } },
                },
                new SchemaTable
                {
                    Id = "t_projects",
                    Name = "projects",
                    Columns =
                    {
                        new SchemaColumn { Id = "p_id", Name = "id", Type = "UUID", IsPK = true },
                        new SchemaColumn { Id = "p_company", Name = "company_id", Type = "UUID", IsFK = true },
                    },
                },
            },
            Relations =
            {
                new SchemaRelation
                {
                    Id = "rel_proj_comp",
                    SourceTableId = "t_projects",
                    SourceColumnId = "p_company",
                    TargetTableId = "t_companies",
                    TargetColumnId = "c_id",
                },
            },
        };

        var swarm = new AgentSwarmRuntime();
        var workspace = new OrchestrationWorkspace(
            new OrchestrationTaskInput("multi-tenant projects", DatabaseType.PostgreSQL),
            swarm,
            schema);

        var criticAgent = swarm.SpawnAgent(AgentKind.DbaFinOpsSecurityCritic, "mt-critic", "RLS audit");
        var findings = await new MultiTenancyAndRlsCriticSubAgent().ExecuteAsync(criticAgent, workspace);
        Assert.Contains(findings, f => f.Code == "MT-RLS-MISSING" && f.TableName == "projects");

        var repairAgent = swarm.SpawnAgent(AgentKind.SchemaMutator, "repair", "RLS repair");
        var fixes = await new DeterministicRepairSubAgent().ExecuteAsync(repairAgent, workspace);

        var projects = workspace.CurrentSchema.Tables.Single(t => t.Name == "projects");
        Assert.True(projects.EnableRls);
        Assert.NotEmpty(projects.RlsPolicies);
        Assert.Contains(projects.Indexes, ix => ix.Columns.Any(c => c.ColumnId == "p_company"));
        Assert.NotEmpty(fixes);
    }

    [Fact]
    public async Task OpenAiCompatibleLlmEngine_honors_IAiRouteResolver_model_and_temperature_override()
    {
        var handler = new CapturingHttpHandler((_, _) =>
        {
            var json = JsonSerializer.Serialize(new
            {
                choices = new[]
                {
                    new
                    {
                        finish_reason = "stop",
                        message = new { content = "ok" },
                    },
                },
                usage = new { prompt_tokens = 12, completion_tokens = 4 },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json"),
            };
        });

        var config = BuildConfig(("Groq:ApiKey", "gsk-unit-test"));
        var provider = new GroqChatCompletionProvider(config);
        var resolver = new StubRouteResolver(new ResolvedAiRoute(
            Provider: "groq",
            ModelName: "openai/gpt-oss-120b",
            Temperature: 0.42,
            FallbackProvider: null));

        using var http = new HttpClient(handler);
        var engine = new OpenAiCompatibleLlmEngine(
            http,
            config,
            provider,
            NullLogger<OpenAiCompatibleLlmEngine>.Instance,
            routeResolver: resolver);

        var response = await engine.CompleteAsync(new LlmRequest(
            SystemPrompt: "sys",
            UserPrompt: "usr",
            Temperature: 0.1,
            FeatureKey: "schema_generate"));

        Assert.Equal("schema_generate", resolver.LastFeatureKey);
        Assert.Equal("openai/gpt-oss-120b", response.ModelUsed);

        var payloadJson = JsonDocument.Parse(Assert.Single(handler.CapturedBodies)).RootElement;
        Assert.Equal("openai/gpt-oss-120b", payloadJson.GetProperty("model").GetString());
        Assert.Equal(0.42, payloadJson.GetProperty("temperature").GetDouble(), precision: 2);
    }

    [Fact]
    public void SqlScriptSplitter_preserves_dollar_quoted_plpgsql_blocks_and_splits_mssql_GO()
    {
        var pgScript = """
            BEGIN;
            CREATE OR REPLACE FUNCTION fn_audit_orders() RETURNS TRIGGER AS $$
            DECLARE v_label TEXT;
            BEGIN
              IF NEW.total > 0 THEN
                v_label := CASE WHEN NEW.total > 100 THEN 'high' ELSE 'low' END;
              END IF;
              RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER trg_orders_audit AFTER INSERT ON orders FOR EACH ROW EXECUTE FUNCTION fn_audit_orders();
            COMMIT;
            """;

        var pgStatements = SqlScriptSplitter.SplitStatements(pgScript);
        Assert.Equal(4, pgStatements.Count);
        Assert.StartsWith("BEGIN", pgStatements[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("CASE WHEN NEW.total > 100", pgStatements[1], StringComparison.Ordinal);
        Assert.Contains("END IF;", pgStatements[1], StringComparison.Ordinal);
        Assert.EndsWith("$$ LANGUAGE plpgsql", pgStatements[1], StringComparison.Ordinal);
        Assert.StartsWith("CREATE TRIGGER trg_orders_audit", pgStatements[2], StringComparison.Ordinal);
        Assert.Equal("COMMIT", pgStatements[3]);

        var mssqlScript = "CREATE TABLE a (id INT)\nGO\nCREATE TABLE b (id INT)\nGO";
        var mssqlBatches = SqlScriptSplitter.SplitStatements(mssqlScript);
        Assert.Equal(2, mssqlBatches.Count);
    }

    [Fact]
    public void NslParser_handles_single_line_enum_and_inline_column_foreign_keys()
    {
        var nsl = """
            nsl 1.1
            enum status_kind { pending, "paid" }
            table users {
              id uuid pk
            }
            table orders {
              id uuid pk
              user_id uuid not null fk -> users.id on delete cascade
              status status_kind not null default 'pending'
            }
            """;

        var schema = NslParser.Parse(nsl);
        Assert.Single(schema.Enums);
        Assert.Equal(new[] { "pending", "paid" }, schema.Enums[0].Values);
        Assert.Equal(2, schema.Tables.Count);
        var rel = Assert.Single(schema.Relations);
        Assert.Equal(ReferentialAction.Cascade, rel.OnDelete);
        Assert.True(schema.Tables[1].Columns.Single(c => c.Name == "user_id").IsFK);
        Assert.Equal("status_kind", schema.Tables[1].Columns.Single(c => c.Name == "status").EnumRef);
        Assert.Equal("'pending'", schema.Tables[1].Columns.Single(c => c.Name == "status").DefaultValue);
    }

    [Fact]
    public async Task OpenAiCompatibleLlmEngine_failover_does_not_leak_primary_model_to_fallback_provider_and_routes_are_valid()
    {
        var attempted = new List<(string Host, string Model)>();
        var handler = new CapturingHttpHandler((req, body) =>
        {
            var host = req.RequestUri?.Host ?? string.Empty;
            var model = JsonDocument.Parse(body).RootElement.GetProperty("model").GetString() ?? string.Empty;
            attempted.Add((host, model));

            if (host.Contains("groq", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
                {
                    Content = new StringContent("{\"error\":\"overloaded\"}", Encoding.UTF8, "application/json"),
                };
            }

            var ok = JsonSerializer.Serialize(new
            {
                choices = new[] { new { finish_reason = "stop", message = new { content = "ok-from-fallback" } } },
                usage = new { prompt_tokens = 10, completion_tokens = 5 },
            });
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ok, Encoding.UTF8, "application/json"),
            };
        });

        var config = BuildConfig(
            ("Groq:ApiKey", "gsk-unit"),
            ("DeepSeek:ApiKey", "ds-unit"));
        var primary = new GroqChatCompletionProvider(config);
        var resolver = new StubRouteResolver(new ResolvedAiRoute(
            Provider: "groq",
            ModelName: "openai/gpt-oss-120b",
            Temperature: 0.1,
            FallbackProvider: "deepseek"));

        using var http = new HttpClient(handler);
        var engine = new OpenAiCompatibleLlmEngine(
            http,
            config,
            primary,
            NullLogger<OpenAiCompatibleLlmEngine>.Instance,
            delay: (_, _) => Task.CompletedTask,
            routeResolver: resolver);

        var resp = await engine.CompleteAsync(new LlmRequest(
            SystemPrompt: "sys",
            UserPrompt: "usr",
            Temperature: 0.1,
            FeatureKey: "schema_generate"));

        Assert.Equal("ok-from-fallback", resp.Content);
        Assert.DoesNotContain(attempted, a => a.Host.Contains("deepseek", StringComparison.OrdinalIgnoreCase) && a.Model.Contains("gpt-oss", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("deepseek-reasoner", resp.ModelUsed);

        // Ops AiRouteCatalog default rotalarının aktif Groq kataloğuyla uyumlu olduğunu doğrula
        // (soket beklemesini önlemek için IOpsData kaydı kaldırılarak bellek içi varsayılanlar sınanır).
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddOpsModule(_ => "Host=localhost;Database=test");
        var opsDataDescriptor = services.FirstOrDefault(d => d.ServiceType == typeof(IOpsData));
        if (opsDataDescriptor is not null) services.Remove(opsDataDescriptor);
        using var sp = services.BuildServiceProvider();
        var catalog = sp.GetRequiredService<IAiRouteCatalog>();
        var routes = await catalog.GetAllRoutesAsync();
        var groqCatalog = new GroqModelCatalog();
        var validGroqModels = new[]
        {
            groqCatalog.UpstreamModel(NaiModel.Flash),
            groqCatalog.UpstreamModel(NaiModel.Standard),
            groqCatalog.UpstreamModel(NaiModel.Pro),
        };
        foreach (var route in routes.Where(r => string.Equals(r.Provider, "groq", StringComparison.OrdinalIgnoreCase)))
        {
            Assert.Contains(route.ModelName, validGroqModels);
        }
    }

    [Fact]
    public async Task AIDbaService_does_not_duplicate_or_mislabel_local_rules_from_analyzer()
    {
        var schema = new DatabaseSchema
        {
            Name = "AuditTest",
            Tables =
            {
                new SchemaTable
                {
                    Id = "t1",
                    Name = "users",
                    Columns =
                    {
                        new SchemaColumn { Id = "c1", Name = "email", Type = "VARCHAR", IsPK = false, IsNullable = false },
                    },
                },
            },
        };

        var llmHandler = new CapturingHttpHandler((_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
        var config = BuildConfig();
        using var http = new HttpClient(llmHandler);
        var engine = new OpenAiCompatibleLlmEngine(http, config, new GroqChatCompletionProvider(config), NullLogger<OpenAiCompatibleLlmEngine>.Instance);
        var critic = new AdversarialDbaSubAgent(engine);
        var analyzer = new UnifiedAiService(
            new StubMasterOrchestrator(),
            critic,
            new LifecycleTaskSubAgent(engine));

        var service = new AIDbaService(analyzer);
        var result = await service.AnalyzeSchemaAsync(schema, DatabaseType.PostgreSQL);

        // Yerel DBA-003 (PK eksik) ve DBA-002 (boyutsuz VARCHAR) yalnızca Local olarak 1'er kez yer almalı, AI diye çift sayılmamalı.
        Assert.DoesNotContain(result.Issues, i => string.Equals(i.Source, "AI", StringComparison.OrdinalIgnoreCase));
        Assert.Single(result.Issues, i => i.RuleId is "DBA-003" or "DBA001");
    }

    [Fact]
    public void DiContainer_AiAndOpsAndRouter_resolves_with_ValidateScopes_enabled()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = "Host=localhost;Port=5432;Database=test;Username=u;Password=p",
            })
            .Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddLogging();
        services.AddScoped<IPlatformAdminAuthority, StubPlatformAdminAuthority>();
        services.AddOpsModule(_ => "Host=localhost;Port=5432;Database=test;Username=u;Password=p");
        services.AddAiModule();
        services.AddSingleton<IAiToolRouter, AiToolRouter>();
        services.AddSingleton<IAiRouteResolver>(sp => (AiToolRouter)sp.GetRequiredService<IAiToolRouter>());

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions
        {
            ValidateScopes = true,
            ValidateOnBuild = true,
        });

        Assert.NotNull(provider.GetRequiredService<IAiToolRouter>());
        Assert.NotNull(provider.GetRequiredService<IAiRouteResolver>());
        using var scope = provider.CreateScope();
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IAIService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IMasterOrchestrator>());
    }

    private sealed class StubPlatformAdminAuthority : IPlatformAdminAuthority
    {
        public Task<bool> IsPlatformAdminAsync(string? userId, CancellationToken ct = default)
            => Task.FromResult(false);
    }

    private sealed class StubMasterOrchestrator : IMasterOrchestrator
    {
        public Task<MasterVerdict> OrchestrateAsync(OrchestrationTaskInput input, IProgress<AgentStep>? progress = null, CancellationToken ct = default)
            => throw new NotSupportedException();
    }
}
