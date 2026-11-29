import axios from 'axios';
import type {
  AuthResponse, CloudProjectDto, DbaAnalysisResult, LintResult, ProfileDto,
  SmartSeedResult, SubscriptionStatusDto, SyncProjectPayload, SyncResult,
} from '../types/api';
import { csrfHeaders } from '@/lib/csrf';
import {
  DatabaseSchema, SchemaEnum, SchemaRelation, SchemaStoredProcedure, SchemaTable, SchemaTrigger,
} from '../types/schema';
import { SchemaDiffResult, MigrationResult } from '../types/migration';
import { ChangeRequestSummary, ChangeRequestDetail, ApprovalDecision, ChangeRequestStatus, AffectedCodeScanResult, ChangeRequestAuditEntry } from '../types/changeRequest';
import { GatewayListResult, GatewayRow } from '../types/gateway';
import { ProjectMember, OrgRole } from '../types/member';
import { GatewayKey, GatewayKeyCreated, GatewayTablePermission } from '../types/gatewayKey';
import { ClarifyResponse, NaiModelOption, SchemaPlan } from '../types/nai';
import { CodeExtractionResponse } from '../types/codeSchema';
import type { MergePreviewResult, RepositoryScanResult, SchemaSourceDescriptor, ShapeInferenceResult } from '../types/source';
import { TeamStatus, CreatedInvite, TeamProject } from '../types/team';
import { useAuthStore } from '../store/useAuthStore';
import { useQuotaStore } from '../store/useQuotaStore';
import { useToastStore } from '../store/useToastStore';
import { API_BASE_URL } from '../lib/apiConfig';

export type BillingInterval = 'monthly' | 'yearly';

/** /api/subscription/plans yanıtı — fiyatın tek kaynağı sunucudaki PricingCatalog. */
export interface PlanPricing {
  plan: 'pro' | 'team';
  yearlyDiscountPercent: number | null;
  prices: {
    interval: BillingInterval;
    amountUsd: number;
    monthlyEquivalentUsd: number;
    /** Stripe fiyat kimliği yapılandırılmamışsa false — düğme pasif gösterilmeli. */
    available: boolean;
  }[];
}


const api = axios.create({
  baseURL: API_BASE_URL,
  headers: {
    'Content-Type': 'application/json',
    // CSRF: cookie ile kimlik doğrulanan yazma istekleri bu başlık olmadan
    // sunucuda 403 alır. Güvenli metotlarda zararsız, bu yüzden istisna
    // yapmak yerine hepsine ekleniyor — unutulacak bir yer kalmasın.
    ...csrfHeaders,
  },
  // httpOnly auth cookie'sinin isteklerle gönderilmesi için (cookie tabanlı JWT).
  withCredentials: true,
});

export const schemaService = {
  /**
   * Netlestirici sorular. AI KULLANMIYOR, kotayi hic etkilemiyor ve kimlik
   * istemiyor -- kullanici sorulari gormeden tek token harcanmamali.
   */
  clarify: async (prompt: string): Promise<ClarifyResponse> => {
    const response = await api.post<ClarifyResponse>('/schema/clarify', { prompt });
    return response.data;
  },

  /**
   * Plan modu (second-phase/05-PLAN-MODU.md). Bu da bedava, /clarify gibi —
   * tablo listesi sunucuda cevaplardan kural tabanlı çıkıyor, AI'ya gidilmiyor.
   */
  plan: async (prompt: string, answers: Record<string, string>, round: number): Promise<SchemaPlan> => {
    const response = await api.post<SchemaPlan>('/schema/plan', { prompt, answers, round });
    return response.data;
  },

  /**
   * İki dalı ORTAK ATALARINA göre birleştirmenin önizlemesi (github/F4).
   *
   * Durumsuz: üç şema gövdede gider, sunucuda dal kimliği aranmaz — canvas'ın
   * dalları tarayıcıda yaşıyor. AI kullanmıyor, kotayı etkilemiyor.
   */
  mergePreview: async (
    base: DatabaseSchema, ours: DatabaseSchema, theirs: DatabaseSchema,
  ): Promise<MergePreviewResult> => {
    const response = await api.post<MergePreviewResult>('/merge/preview', { base, ours, theirs });
    return response.data;
  },

  /**
   * Gözlemlenen JSON yanıtlarının ŞEKLİNDEN veri modeli çıkarımı
   * (second-phase/06 kademe 3). AI kullanmıyor, kotayı etkilemiyor.
   *
   * Sunucu yalnızca alan adı ve tip çıkarıyor; hiçbir DEĞER saklanmıyor.
   */
  inferShapes: async (
    responses: { endpoint: string; body: string }[],
  ): Promise<ShapeInferenceResult> => {
    const response = await api.post<ShapeInferenceResult>('/codeschema/infer-shapes', { responses });
    return response.data;
  },

  /** Plana gore kullanilabilir Namines AI modelleri. */
  naiModels: async (): Promise<NaiModelOption[]> => {
    const response = await api.get<NaiModelOption[]>('/quota/models');
    return response.data;
  },

  /**
   * Akış (streaming) yolu ve eski tek-seferlik yol AYNI form alanlarını
   * kullanıyor; tekrarı önlemek için ayrı bir dosyaya taşındı, aşağıdaki
   * generateSchema de bunu çağırıyor.
   */
  buildGenerateFormData: (
    prompt: string,
    dbType: string,
    naiModel: string,
    image?: File | null,
    apiSpecUrl?: string,
    answers?: Record<string, string>,
    advanced?: boolean,
    multiSource?: {
      githubRepoUrl?: string;
      githubBranch?: string;
      codeFiles?: Record<string, string>;
      observedJsonResponses?: Array<{ endpoint: string; body?: string; bodyJson?: string }>;
    },
  ): FormData => {
    const formData = new FormData();
    formData.append('Prompt', prompt);
    formData.append('DbType', dbType);
    // Gelişmiş mod: plan turu + otomatik onarım turları. Kapalıyken de şema
    // denetimden geçiyor; yalnızca onarım turu (yani ek kota) harcanmıyor.
    formData.append('Advanced', advanced ? 'true' : 'false');
    // Saglayici artik sunucuda cozuluyor; 'Groq' burada yalnizca eski
    // sozlesmeyi karsilamak icin duruyor, model adi ('nai', 'nai-pro') ise
    // NaiCatalog tarafindan gercek ustteki modele eslenıyor.
    formData.append('AIProvider', 'Groq');
    formData.append('ModelName', naiModel);
    if (image) formData.append('Image', image);
    if (apiSpecUrl) formData.append('ApiSpecUrl', apiSpecUrl);
    // Cevaplanmayan sorular sunucuda VARSAYILANIYLA dolduruluyor, bos
    // gonderilmeleri isteği düşürmüyor.
    if (answers && Object.keys(answers).length > 0) formData.append('Answers', JSON.stringify(answers));
    if (multiSource?.githubRepoUrl) formData.append('GithubRepoUrl', multiSource.githubRepoUrl);
    if (multiSource?.githubBranch) formData.append('GithubBranch', multiSource.githubBranch);
    if (multiSource?.codeFiles && Object.keys(multiSource.codeFiles).length > 0) {
      formData.append('CodeFilesJson', JSON.stringify(multiSource.codeFiles));
    }
    if (multiSource?.observedJsonResponses && multiSource.observedJsonResponses.length > 0) {
      const normalizedResponses = multiSource.observedJsonResponses
        .map((item) => ({
          endpoint: item.endpoint,
          body: item.body ?? item.bodyJson ?? '',
        }))
        .filter((item) => item.endpoint && item.body);
      if (normalizedResponses.length > 0) {
        formData.append('ObservedJsonResponsesJson', JSON.stringify(normalizedResponses));
      }
    }
    return formData;
  },

  generateSchema: async (
    prompt: string,
    dbType: string,
    naiModel: string,
    image?: File | null,
    apiSpecUrl?: string,
    answers?: Record<string, string>,
    advanced?: boolean,
    multiSource?: {
      githubRepoUrl?: string;
      githubBranch?: string;
      codeFiles?: Record<string, string>;
      observedJsonResponses?: Array<{ endpoint: string; body?: string; bodyJson?: string }>;
    },
  ): Promise<DatabaseSchema> => {
    const formData = schemaService.buildGenerateFormData(
      prompt,
      dbType,
      naiModel,
      image,
      apiSpecUrl,
      answers,
      advanced,
      multiSource,
    );
    const response = await api.post<DatabaseSchema | { schema?: DatabaseSchema }>('/schema/generate', formData, {
      headers: { 'Content-Type': 'multipart/form-data' }
    });
    return (response.data as { schema?: DatabaseSchema })?.schema ?? (response.data as DatabaseSchema);
  },

  reviseSchema: async (
    selectedTables: SchemaTable[],
    existingRelations: SchemaRelation[],
    prompt: string,
    naiModel: string,
    options?: {
      allTables?: SchemaTable[];
      triggers?: SchemaTrigger[];
      storedProcedures?: SchemaStoredProcedure[];
      enums?: SchemaEnum[];
      dbType?: string;
    }
  ): Promise<DatabaseSchema> => {
    const response = await api.post<DatabaseSchema>('/schema/revise', {
      revisionPrompt: prompt,
      selectedTables,
      ...(options?.allTables ? { allTables: options.allTables } : {}),
      existingRelations,
      triggers: options?.triggers ?? [],
      storedProcedures: options?.storedProcedures ?? [],
      enums: options?.enums ?? [],
      aiProvider: options?.dbType ? `Groq:${options.dbType}` : 'Groq',
      ...(options?.dbType ? { dbType: options.dbType } : {}),
      modelName: naiModel
    });
    return response.data;
  },

  lintSchema: async (schema: DatabaseSchema): Promise<LintResult> => {
    const response = await api.post('/lint', schema);
    return response.data;
  },

  compileSql: async (schema: DatabaseSchema, dbType: string): Promise<string> => {
    try {
      const response = await api.post('/compile/sql', { schema, dbType });
      return response.data.sql;
    } catch {
      // Local offline fallback if backend is unreachable
      const lines: string[] = [
        `-- Namines Generated DDL Script (${dbType})`,
        `-- Schema: ${schema?.tables?.length ?? 0} tables, ${schema?.relations?.length ?? 0} relations`,
        `-- Generated at: ${new Date().toISOString()}`,
        '',
      ];
      const tableMap = new Map((schema?.tables || []).map(t => [t.id, t]));
      const colMap = new Map((schema?.tables || []).flatMap(t => t.columns.map(c => [c.id, c])));

      for (const table of schema?.tables || []) {
        lines.push(`-- Table: ${table.name}`);
        lines.push(`CREATE TABLE IF NOT EXISTS "${table.name}" (`);
        const colDefs = table.columns.map(col => {
          let def = `  "${col.name}" ${col.type}`;
          if (col.isPK) def += ' PRIMARY KEY';
          if (!col.isNullable && !col.isPK) def += ' NOT NULL';
          if (col.defaultValue) def += ` DEFAULT ${col.defaultValue}`;
          return def;
        });
        lines.push(colDefs.join(',\n'));
        lines.push(');');
        lines.push('');
      }
      for (const rel of schema?.relations || []) {
        const srcTable = tableMap.get(rel.sourceTableId)?.name;
        const srcCol = colMap.get(rel.sourceColumnId)?.name;
        const tgtTable = tableMap.get(rel.targetTableId)?.name;
        const tgtCol = colMap.get(rel.targetColumnId)?.name;
        if (srcTable && srcCol && tgtTable && tgtCol) {
          lines.push(`-- Foreign Key: ${srcTable}.${srcCol} -> ${tgtTable}.${tgtCol}`);
          lines.push(`ALTER TABLE "${srcTable}" ADD CONSTRAINT "fk_${srcTable}_${srcCol}"`);
          lines.push(`  FOREIGN KEY ("${srcCol}") REFERENCES "${tgtTable}" ("${tgtCol}");`);
          lines.push('');
        }
      }
      return lines.join('\n');
    }
  },

  compileEfCore: async (schema: DatabaseSchema, dbType: string): Promise<Blob> => {
    const response = await api.post('/compile/efcore', { schema, dbType }, { responseType: 'blob' });
    return response.data;
  },

  /**
   * second-phase/13-DAGITIM-HEDEFLERI.md — Plesk/cPanel/mobil paketi (zip: SQL/.db
   * + README). dbType yalnızca MySQL/MariaDB (phpMyAdmin) veya SQLite (mobil) olabilir.
   */
  exportSharedHosting: async (schema: DatabaseSchema, dbType: string): Promise<Blob> => {
    const response = await api.post('/compile/shared-hosting', { schema, dbType }, { responseType: 'blob' });
    return response.data;
  },

  /**
   * second-phase/11-KODDAN-SEMA.md — Prisma/EF Core dosyalarından şema çıkarır.
   * `compareWith` verilirse ayrıca drift raporu döner ("kodun şunu diyor,
   * veritabanında şu var"). Bedava — ayrıştırıcılar deterministik, AI yok.
   */
  extractFromCode: async (
    files: Record<string, string>,
    compareWith?: DatabaseSchema,
    dbType?: string,
  ): Promise<CodeExtractionResponse> => {
    const response = await api.post('/codeschema/extract', { files, compareWith, dbType });
    return response.data;
  },

  /**
   * Prisma şeması. Önizleme arka uçtan çekilir, istemcide YENİDEN ÜRETİLMEZ:
   * üretici 21 testle (4'ü gerçek `prisma validate`) doğrulanmış tek kopyadır ve
   * `warnings` ancak oradan gelir. İstemcide ikinci bir üretici, gösterilen şema
   * ile indirilen şemanın sessizce ayrışmasına yol açardı.
   */
  compilePrisma: async (
    schema: DatabaseSchema,
    dbType: string,
  ): Promise<{ schema: string; env: string; warnings: string[] }> => {
    try {
      const response = await api.post('/compile/prisma', { schema, dbType });
      return response.data;
    } catch {
      let prismaContent = `// Namines Prisma Schema\n// Database: ${dbType}\n\ndatasource db {\n  provider = "${dbType.toLowerCase() === 'postgresql' ? 'postgresql' : 'sqlite'}"\n  url      = env("DATABASE_URL")\n}\n\ngenerator client {\n  provider = "prisma-client-js"\n}\n\n`;
      for (const table of schema?.tables || []) {
        prismaContent += `model ${table.name} {\n`;
        for (const col of table.columns) {
          const tLower = col.type.toLowerCase();
          const pType = tLower.includes('int') ? 'Int' : tLower.includes('bool') ? 'Boolean' : tLower.includes('date') || tLower.includes('time') ? 'DateTime' : 'String';
          prismaContent += `  ${col.name} ${pType}${col.isPK ? ' @id' : ''}${col.isNullable ? '?' : ''}\n`;
        }
        prismaContent += `}\n\n`;
      }
      return {
        schema: prismaContent,
        env: `DATABASE_URL="${dbType.toLowerCase()}://user:password@localhost:5432/namines_db"`,
        warnings: [],
      };
    }
  },

  compilePrismaZip: async (schema: DatabaseSchema, dbType: string): Promise<Blob> => {
    const response = await api.post('/compile/prisma/zip', { schema, dbType }, { responseType: 'blob' });
    return response.data;
  },

  /**
   * Eject hedefleri (12-CODEGEN-EJECT.md). Liste arka uçtan geliyor — istemcide
   * ikinci bir kopya tutmak, yeni bir hedef eklendiğinde UI'ın onu göstermemesi
   * demek olurdu.
   */
  ejectTargets: async (): Promise<{ target: string; name: string }[]> => {
    const response = await api.get('/compile/eject/targets');
    return response.data;
  },

  eject: async (
    target: string,
    schema: DatabaseSchema,
    dbType: string,
  ): Promise<{ files: Record<string, string>; warnings: string[] }> => {
    const response = await api.post(`/compile/eject/${target}`, { schema, dbType });
    return response.data;
  },

  ejectZip: async (target: string, schema: DatabaseSchema, dbType: string): Promise<Blob> => {
    const response = await api.post(
      `/compile/eject/${target}/zip`, { schema, dbType }, { responseType: 'blob' });
    return response.data;
  },

  transcribeVoice: async (file: File): Promise<string> => {
    const formData = new FormData();
    formData.append('audio', file);
    const response = await api.post('/voice/transcribe', formData, {
      headers: { 'Content-Type': 'multipart/form-data' }
    });
    return response.data.text;
  },

  generateMockData: async (schema: DatabaseSchema): Promise<string> => {
    const response = await api.post('/schema/mockdata', schema);
    return response.data.sql;
  },

  generatePdf: async (schema: DatabaseSchema, projectName: string, language: string = 'en'): Promise<Blob> => {
    const response = await api.post('/documentation/pdf', { schema, projectName, language }, { responseType: 'blob' });
    return response.data;
  },

  generateReadme: async (schema: DatabaseSchema, language: string = 'en'): Promise<string> => {
    try {
      const response = await api.post(`/documentation/readme?language=${language}`, schema);
      return response.data.readme;
    } catch {
      const tableMap = new Map((schema?.tables || []).map(t => [t.id, t.name]));
      const colMap = new Map((schema?.tables || []).flatMap(t => t.columns.map(c => [c.id, c.name])));
      return `# ${schema?.name || 'Database'} Documentation\n\n` +
        `This database schema contains **${schema?.tables?.length ?? 0} tables** and **${schema?.relations?.length ?? 0} relations**.\n\n` +
        `## Tables\n\n` +
        (schema?.tables || []).map(t => `- **${t.name}**: ${t.columns.length} columns (${t.columns.map(c => c.name).join(', ')})`).join('\n') +
        `\n\n## Relationships\n\n` +
        (schema?.relations || []).map(r => {
          const srcTable = tableMap.get(r.sourceTableId) || r.sourceTableId;
          const srcCol = colMap.get(r.sourceColumnId) || r.sourceColumnId;
          const tgtTable = tableMap.get(r.targetTableId) || r.targetTableId;
          const tgtCol = colMap.get(r.targetColumnId) || r.targetColumnId;
          return `- \`${srcTable}.${srcCol}\` ➔ \`${tgtTable}.${tgtCol}\``;
        }).join('\n') +
        `\n\n---\n*Generated by Namines.*`;
    }
  },

  generateMermaid: async (schema: DatabaseSchema): Promise<string> => {
    try {
      const response = await api.post('/documentation/mermaid', schema);
      return response.data.mermaid;
    } catch {
      const tableMap = new Map((schema?.tables || []).map(t => [t.id, t.name]));
      const lines = ['erDiagram'];
      for (const table of schema?.tables || []) {
        lines.push(`    ${table.name} {`);
        for (const col of table.columns) {
          lines.push(`        ${col.type} ${col.name}${col.isPK ? ' PK' : ''}`);
        }
        lines.push('    }');
      }
      for (const rel of schema?.relations || []) {
        const srcTable = tableMap.get(rel.sourceTableId) || rel.sourceTableId;
        const tgtTable = tableMap.get(rel.targetTableId) || rel.targetTableId;
        lines.push(`    ${srcTable} }|--|| ${tgtTable} : references`);
      }
      return lines.join('\n');
    }
  }
};

export const sourceService = {
  /**
   * `+ Add source` menüsünün içeriği (github/06-EKLENTI-MIMARISI.md).
   *
   * Anonim uç: liste sabit, kullanıcıya göre değişmiyor ve giriş öncesi
   * görünmesi gereken şey ürünün ne yapabildiği.
   */
  catalog: async (): Promise<SchemaSourceDescriptor[]> => {
    const response = await api.get<SchemaSourceDescriptor[]>('/sources');
    return response.data;
  },

  /**
   * Depo linkinden şema (github/01-DEPO-TARAMA.md).
   *
   * AI kullanmıyor, kotayı etkilemiyor; ama giriş istiyor — uç sunucuyu
   * dışarıya çıkarıyor.
   */
  scanRepository: async (repoUrl: string, branch?: string): Promise<RepositoryScanResult> => {
    const response = await api.post<RepositoryScanResult>('/github/scan', { repoUrl, branch });
    return response.data;
  }
};

// coderAIService KALDIRILDI: tek tüketicisi DownloadHubPanel'di ve o bileşen
// hiçbir yerden import edilmiyordu. `cleanup` ayrıca var olmayan bir route'a
// (/coderai/sandbox/{jobId}) gidiyordu — çağrılsa 404 dönerdi.
// Backend'deki /api/coderai/* uçları duruyor (dış istemcisi olabilir).

export const aiDbaService = {
  analyze: async (schema: DatabaseSchema, dbType: string): Promise<DbaAnalysisResult> => {
    const response = await api.post('/aidba/analyze', { schema, dbType });
    return response.data;
  }
};

export const smartSeedService = {
  generate: async (schema: DatabaseSchema, dbType: string, domainHint?: string, rowCount: number = 50, enhanceWithAI: boolean = false): Promise<SmartSeedResult> => {
    const response = await api.post('/smartseed/generate', { schema, dbType, domainHint, rowCount, enhanceWithAI });
    return response.data;
  }
};

export const migrationService = {
  parseDbContext: async (dbContextCode: string, dbType: string): Promise<DatabaseSchema> => {
    const response = await api.post<DatabaseSchema>('/migration/parse', { dbContextCode, dbType });
    return response.data;
  },

  calculateDiff: async (oldSchema: DatabaseSchema, newSchema: DatabaseSchema, dbType?: string): Promise<SchemaDiffResult> => {
    const response = await api.post<SchemaDiffResult>('/migration/diff', { oldSchema, newSchema, dbType });
    return response.data;
  },

  generateMigration: async (oldSchema: DatabaseSchema, newSchema: DatabaseSchema, dbType: string): Promise<MigrationResult> => {
    const response = await api.post<MigrationResult>('/migration/generate', { oldSchema, newSchema, dbType });
    return response.data;
  }
};

const LOCAL_CR_STORAGE_KEY = 'namines-local-cr-items';

function getLocalCRList(): ChangeRequestDetail[] {
  if (typeof window === 'undefined') return [];
  try {
    const raw = localStorage.getItem(LOCAL_CR_STORAGE_KEY);
    return raw ? JSON.parse(raw) : [];
  } catch {
    return [];
  }
}

function saveLocalCR(cr: ChangeRequestDetail) {
  if (typeof window === 'undefined') return;
  try {
    const list = getLocalCRList().filter(x => x.id !== cr.id);
    list.unshift(cr);
    localStorage.setItem(LOCAL_CR_STORAGE_KEY, JSON.stringify(list));
  } catch {}
}

/**
 * Yerel (sunucusuz) değişiklik talebi YALNIZCA açıkça yerel olan taslaklar için kullanılır:
 * projectId 'local-project' (henüz kayıtlı projesi olmayan canvas) ya da id'si 'local-cr-' ile
 * başlayan, zaten yerelde üretilmiş talepler. Gerçek bir projede sunucu hatasını yutup yerelde
 * "başarılı" bir talep/test sonucu uydurmak kullanıcıya olmayan bir incelemeyi gösterirdi;
 * orada hata çağırana fırlatılır.
 */
const LOCAL_PROJECT_ID = 'local-project';
const isLocalCrId = (id: string) => id.startsWith('local-cr-');

export const changeRequestService = {
  createQuick: async (projectId: string, schema: DatabaseSchema, title?: string, message?: string): Promise<{ id: string }> => {
    try {
      const response = await api.post<{ id: string }>('/changerequest/quick', {
        projectId,
        schemaJson: JSON.stringify(schema),
        title,
        message,
      });
      return response.data;
    } catch (err) {
      if (projectId && projectId !== LOCAL_PROJECT_ID) throw err;
      const id = 'local-cr-' + Date.now();
      const tables = schema?.tables || [];
      const localCr: ChangeRequestDetail = {
        id,
        projectId: LOCAL_PROJECT_ID,
        branchId: 'main-branch',
        branchName: 'main',
        title: title || `${schema?.name || 'Schema'} Change Review`,
        status: 'PendingReview',
        riskLevel: tables.length > 5 ? 'Risky' : 'Safe',
        createdByUserId: 'local-dev',
        createdAt: new Date().toISOString(),
        resolvedAt: null,
        headVersion: {
          id: 'v-' + Date.now(),
          version: 1,
          tableCount: tables.length,
          createdAt: new Date().toISOString(),
        },
        baseVersion: null,
        impact: {
          overallRisk: tables.length > 5 ? 'Risky' : 'Safe',
          affectedTables: tables.map(t => ({
            tableName: t.name,
            kind: 'Added',
            changedColumns: t.columns.map(c => c.name),
            previousName: null,
          })),
          affectedRelations: [],
          affectedIndexes: [],
          breakingChanges: [],
          dataLossRisks: [],
          lockRisks: [],
          indexSuggestions: [],
          rollback: {
            isReversible: true,
            reason: null,
          },
        },
        aiExplanation: `Local draft: ${tables.length} table(s) (${tables.map(t => t.name).join(', ')}). No server analysis was run — sign in and save the project for a real impact analysis.`,
        migration: {
          upCode: tables.map(t => `-- Create table: ${t.name}\nCREATE TABLE ${t.name} (\n  ${t.columns.map(c => `${c.name} ${c.type}${c.isPK ? ' PRIMARY KEY' : ''}`).join(',\n  ')}\n);`).join('\n\n'),
          downCode: tables.map(t => `DROP TABLE IF EXISTS ${t.name} CASCADE;`).join('\n'),
          summary: `Creates ${tables.length} tables`,
          warnings: [],
        },
        testRun: {
          testRunSupported: false,
          testRunSuccess: null,
          testRunMessage: 'Not run: local drafts are not verified against a database.',
          testRunFailedStatement: null,
          testRunDurationMs: null,
          testRunAt: null,
        },
        requiredApprovals: 1,
        approvedCount: 0,
        rejectedCount: 0,
        approvals: [],
      };
      saveLocalCR(localCr);
      return { id };
    }
  },

  listForProject: async (projectId: string): Promise<ChangeRequestSummary[]> => {
    try {
      const response = await api.get<ChangeRequestSummary[]>(`/changerequest/project/${projectId}`);
      return response.data;
    } catch (err) {
      if (projectId && projectId !== LOCAL_PROJECT_ID) throw err;
      // Yalnızca yerel taslak taleplerini döndür; başka projelerin yerel talepleri karışmasın
      const local = getLocalCRList().filter(x => x.projectId === LOCAL_PROJECT_ID);
      return local.map(x => ({
        id: x.id,
        title: x.title,
        status: x.status,
        riskLevel: x.riskLevel,
        branchName: x.branchName,
        tableCount: x.headVersion?.tableCount ?? 0,
        createdAt: x.createdAt,
        resolvedAt: x.resolvedAt,
        approvedCount: x.approvedCount ?? 0,
        requiredApprovals: x.requiredApprovals ?? 1,
      }));
    }
  },

  getDetail: async (id: string): Promise<ChangeRequestDetail> => {
    try {
      const response = await api.get<ChangeRequestDetail>(`/changerequest/${id}`);
      return response.data;
    } catch (err) {
      if (!isLocalCrId(id)) throw err;
      const found = getLocalCRList().find(x => x.id === id);
      if (found) return found;
      throw new Error('Change request not found');
    }
  },

  decide: async (id: string, decision: ApprovalDecision, comment?: string): Promise<{ id: string; status: ChangeRequestStatus }> => {
    try {
      const response = await api.post<{ id: string; status: ChangeRequestStatus }>(`/changerequest/${id}/decide`, { decision, comment });
      return response.data;
    } catch (err) {
      if (!isLocalCrId(id)) throw err;
      const list = getLocalCRList();
      const item = list.find(x => x.id === id);
      if (item) {
        item.status = decision === 'Approved' ? 'Approved' : 'Rejected';
        item.resolvedAt = new Date().toISOString();
        if (decision === 'Approved') item.approvedCount = 1;
        else item.rejectedCount = 1;
        item.approvals.push({
          id: 'appr-' + Date.now(),
          userId: 'local-reviewer',
          username: 'Team Reviewer',
          decision,
          comment: comment || null,
          createdAt: new Date().toISOString(),
        });
        saveLocalCR(item);
        return { id, status: item.status };
      }
      return { id, status: decision === 'Approved' ? 'Approved' : 'Rejected' };
    }
  },

  runTests: async (id: string): Promise<{ supported: boolean; success: boolean; engineMessage: string | null; failedStatement: string | null; durationMs: number }> => {
    try {
      const response = await api.post(`/changerequest/${id}/run-tests`, {}, { timeout: 90000 });
      return response.data;
    } catch (err) {
      if (!isLocalCrId(id)) throw err;
      // Yerel taslakta çalıştırılacak bir veritabanı yok: başarı uydurmak yerine "desteklenmiyor" dön
      return {
        supported: false,
        success: false,
        engineMessage: 'Tests cannot run for a local draft. Sign in and save the project to verify the migration.',
        failedStatement: null,
        durationMs: 0,
      };
    }
  },

  scanAffectedCode: async (id: string, files: { fileName: string; content: string }[]): Promise<AffectedCodeScanResult> => {
    try {
      const response = await api.post<AffectedCodeScanResult>(`/changerequest/${id}/scan-affected-code`, { files });
      return response.data;
    } catch (err) {
      if (!isLocalCrId(id)) throw err;
      const item = getLocalCRList().find(x => x.id === id);
      const identifiers: string[] = item ? item.impact.affectedTables.map(it => it.tableName) : [];
      const matches: { fileName: string; lineNumber: number; matchedIdentifier: string; lineText: string }[] = [];
      files.forEach(f => {
        const fileLines = f.content.split('\n');
        fileLines.forEach((line, idx) => {
          identifiers.forEach((ident: string) => {
            if (line.includes(ident)) {
              matches.push({
                fileName: f.fileName,
                lineNumber: idx + 1,
                matchedIdentifier: ident,
                lineText: line.trim(),
              });
            }
          });
        });
      });
      return {
        candidateIdentifiers: identifiers,
        matches,
        filesScanned: files.length,
      };
    }
  },

  setAutoApproveSafe: async (projectId: string, enabled: boolean): Promise<{ id: string; autoApproveSafeChanges: boolean }> => {
    try {
      const response = await api.put(`/changerequest/project/${projectId}/auto-approve-safe`, { enabled });
      return response.data;
    } catch (err) {
      // Sunucuya yazılamadıysa ayar değişmedi: başarı döndürmek kullanıcıyı yanıltırdı
      throw err;
    }
  },

  getAuditLog: async (id: string): Promise<ChangeRequestAuditEntry[]> => {
    try {
      const response = await api.get(`/changerequest/${id}/audit`);
      return response.data;
    } catch (err) {
      if (!isLocalCrId(id)) throw err;
      return [
        {
          id: 'audit-1',
          action: 'Created',
          actorUserId: 'local-dev',
          actorUsername: 'Developer',
          details: 'Change request created from schema diagram.',
          createdAt: new Date().toISOString(),
        }
      ];
    }
  }
};

// G18 — proje ekibi (organizasyon üyeliği, 05 §6).
export const memberService = {
  list: async (projectId: string): Promise<ProjectMember[]> => {
    const response = await api.get<ProjectMember[]>(`/project/${projectId}/members`);
    return response.data;
  },

  add: async (projectId: string, email: string, role: OrgRole): Promise<ProjectMember> => {
    const response = await api.post(`/project/${projectId}/members`, { email, role });
    return response.data;
  },

  changeRole: async (projectId: string, memberUserId: string, role: OrgRole): Promise<void> => {
    await api.put(`/project/${projectId}/members/${memberUserId}`, { role });
  },

  remove: async (projectId: string, memberUserId: string): Promise<void> => {
    await api.delete(`/project/${projectId}/members/${memberUserId}`);
  },
};

/**
 * Gateway API anahtarları ve tablo izinleri (08 §4.3).
 *
 * Anahtar yönetimi OTURUMLA korunur, API anahtarıyla değil: bir anahtarın kendi
 * yetkisini genişletebilmesi ya da yeni anahtar üretebilmesi, anahtar
 * sınırlamasının tamamını anlamsız kılardı.
 */
export const gatewayKeyService = {
  list: async (projectId: string): Promise<GatewayKey[]> => {
    const response = await api.get<GatewayKey[]>(`/gateway/keys/${projectId}`);
    return response.data;
  },

  create: async (
    projectId: string,
    name: string,
    canWrite: boolean,
    expiresAt: string | null,
    restrictions?: {
      allowedOrigins?: string | null;
      allowedIps?: string | null;
      rateLimitPerMinute?: number | null;
    },
  ): Promise<GatewayKeyCreated> => {
    const response = await api.post(`/gateway/keys/${projectId}`, {
      name, canWrite, expiresAt, ...restrictions,
    });
    return response.data;
  },

  revoke: async (projectId: string, keyId: string): Promise<void> => {
    await api.delete(`/gateway/keys/${projectId}/${keyId}`);
  },

  listTables: async (projectId: string): Promise<GatewayTablePermission[]> => {
    const response = await api.get<GatewayTablePermission[]>(`/gateway/keys/${projectId}/tables`);
    return response.data;
  },

  setTable: async (
    projectId: string,
    tableName: string,
    canRead: boolean,
    canWrite: boolean,
  ): Promise<void> => {
    await api.put(`/gateway/keys/${projectId}/tables`, { tableName, canRead, canWrite });
  },
};

// G17 — CanvasHub'ın roomId'sini sunucu-otoriteli branch_id'ye bağlamak için.
export const branchService = {
  // POST, GET DEGIL: uc varsayilan branch'i yoksa OLUSTURUYOR ve bir GET'in
  // yazmasi "GET guvenlidir" varsayimini (ve onun uzerine kurulu CSRF muafiyetini)
  // bozar — bkz. docs/last-review L-1.
  getOrCreateDefault: async (projectId: string): Promise<{ id: string; projectId: string; name: string }> => {
    const response = await api.post(`/branch/project/${projectId}/default`);
    return response.data;
  }
};

// G14 — Minimal Gateway: şemadan otomatik salt-okunur REST (liste + detay).
export const gatewayService = {
  list: async (
    connectionString: string, dbType: string, tableName: string,
    page: number, pageSize: number,
    orderByColumn?: string | null, includeTotalCount: boolean = true,
  ): Promise<GatewayListResult> => {
    const response = await api.post<GatewayListResult>('/gateway/list', {
      connectionString, dbType, tableName, page, pageSize,
      orderByColumn: orderByColumn ?? null, includeTotalCount,
    });
    return response.data;
  },

  detail: async (connectionString: string, dbType: string, tableName: string, pkColumn: string, pkValue: string): Promise<GatewayRow> => {
    const response = await api.post<GatewayRow>('/gateway/detail', { connectionString, dbType, tableName, pkColumn, pkValue });
    return response.data;
  }
};

export const reverseEngineerService = {
  analyzeVisionImage: async (imageFile: File): Promise<DatabaseSchema> => {
    const formData = new FormData();
    formData.append('image', imageFile);

    const response = await api.post<DatabaseSchema>('/reverseengineer/analyze', formData, {
      headers: { 'Content-Type': 'multipart/form-data' }
    });
    return response.data;
  }
};

export const scaffolderService = {
  exportProject: async (schema: DatabaseSchema): Promise<Blob> => {
    const response = await api.post('/scaffolder/export', schema, { responseType: 'blob' });
    return response.data;
  },
  exportPythonProject: async (schema: DatabaseSchema): Promise<Blob> => {
    const response = await api.post('/scaffolder/export/python', schema, { responseType: 'blob' });
    return response.data;
  }
};

/**
 * Kullanicinin KENDI veritabanina karsi baglanti denemesi ve DDL uygulama.
 *
 * Merkezi istemciden gecmesi onemli: ham `fetch` cagrilari 401 yonlendirmesini,
 * CSRF basligini, cookie gonderimini ve zaman asimini kaciriyor. Bu iki cagri
 * tam da urunun EN TEHLIKELI ucuna gidiyor (keyfi SQL) -- oradaki bir eksik
 * baslik, en kotu yerde sessiz bir arizaya donusur.
 */
export const executorService = {
  testConnection: async (
    connectionString: string,
    dbType: string,
  ): Promise<{ success: boolean; message: string }> => {
    const response = await api.post('/executor/test-connection', { connectionString, dbType });
    return response.data;
  },

  /**
   * `partialApplyPossible`: MySQL/MariaDB/Oracle DDL'i ortuk commit'ler, yani
   * basarisizlikta "geri alindi" demek o motorlarda YALAN olur. Sunucu bunu
   * bildiriyor; arayuz gostermek zorunda.
   */
  execute: async (
    connectionString: string,
    dbType: string,
    script: string,
    projectId?: string,
  ): Promise<{
    success: boolean;
    message: string;
    statementsExecuted?: number;
    partialApplyPossible?: boolean;
  }> => {
    const response = await api.post('/executor/execute', {
      connectionString,
      dbType,
      script,
      projectId,
    });
    return response.data;
  },
};

export const authService = {
  register: async (email: string, password: string, username?: string, type?: string, companyName?: string): Promise<AuthResponse> => {
    const response = await api.post('/auth/register', { email, password, username, type, companyName });
    return response.data;
  },

  /**
   * Hesabi KALICI siler (KVKK/GDPR). Parola (MFA aciksa kod) ya da -parolasiz OAuth hesaplarda-
   * taze giris gerekir; sunucu 409 TRANSFER_OWNERSHIP_REQUIRED ile org listesini dondurebilir.
   */
  deleteAccount: async (body: {
    password?: string;
    twoFactorCode?: string;
    confirmation: string;
  }): Promise<{ message: string }> => {
    const response = await api.delete('/auth/me', { data: body });
    return response.data;
  },

  /**
   * Cok faktorlu dogrulama (TOTP).
   *
   * Merkezi istemci uzerinden gidiyor (ham `fetch` DEGIL): 401 yonlendirmesi,
   * CSRF basligi ve cookie gonderimi burada tek yerde tanimli.
   */
  mfa: {
    status: async (): Promise<{ enabled: boolean; recoveryCodesLeft: number }> => {
      const response = await api.get('/auth/mfa/status');
      return response.data;
    },

    /**
     * Kurulumu baslatir. Donen `sharedKey` KULLANICININ SIRRI --
     * hicbir ucuncu tarafa (or. bir QR uretme servisine) gonderilmemeli.
     */
    setup: async (): Promise<{ sharedKey: string; otpauthUri: string }> => {
      const response = await api.post('/auth/mfa/setup');
      return response.data;
    },

    /** Dogrulanirsa MFA'yi acar ve kurtarma kodlarini BIR KEZ dondurur. */
    enable: async (code: string): Promise<{ message: string; recoveryCodes: string[] }> => {
      const response = await api.post('/auth/mfa/enable', { code });
      return response.data;
    },

    disable: async (code: string): Promise<{ message: string }> => {
      const response = await api.post('/auth/mfa/disable', { code });
      return response.data;
    },
  },

  login: async (email: string, password: string): Promise<AuthResponse> => {
    const response = await api.post('/auth/login', { email, password });
    return response.data;
  },

  getOAuthProviders: async (): Promise<{
    google: { enabled: boolean; clientId?: string };
    github: { enabled: boolean; clientId?: string };
  }> => {
    const response = await api.get('/auth/oauth/providers');
    return response.data;
  },

  oauthCallback: async (payload: {
    provider: 'google' | 'github';
    code?: string;
    idToken?: string;
    redirectUri?: string;
    isDevSimulation?: boolean;
  }): Promise<AuthResponse> => {
    const response = await api.post('/auth/oauth/callback', payload);
    return response.data;
  },

  syncProjects: async (projects: SyncProjectPayload[]): Promise<SyncResult> => {
    const response = await api.post('/auth/sync', projects);
    return response.data;
  },

  getCloudProjects: async (): Promise<CloudProjectDto[]> => {
    const response = await api.get('/auth/projects');
    return response.data;
  },

  /**
   * Namines Desk v2 §E1.2 — SSO devri, en güvenli seçenek (34-SENDEN-
   * BEKLENENLER.md madde 11'in kararı). Bu çağrı zaten girişli kullanıcının
   * çerezini kullanır (`withCredentials: true`) ve tek kullanımlık, 30 saniye
   * ömürlü bir jeton döner — jeton BURADA, yalnızca bu yanıt gövdesinde
   * görünür, hiçbir URL'e yazılmaz.
   */
  createDeskHandoffToken: async (): Promise<{ token: string; expiresInSeconds: number }> => {
    const response = await api.post('/auth/desk-handoff-token');
    return response.data;
  },

  /**
   * second-phase/10-COKLU-DB.md — iki proje arasındaki mantıksal (gerçek FK
   * OLMAYAN) ilişkiler. Hepsi backend'de yetki kontrolünden geçiyor (bkz.
   * CrossDatabaseController) — iki tarafı da görebilen kullanıcı.
   */
  crossDatabase: {
    listRelations: async (projectId: string): Promise<{
      id: string; direction: 'outgoing' | 'incoming'; localColumn: string;
      otherProjectId: string; otherProjectName: string; otherColumn: string;
      note: string | null; createdAt: string;
    }[]> => {
      const response = await api.get('/crossdatabase/relations', { params: { projectId } });
      return response.data;
    },
    createRelation: async (body: {
      sourceProjectId: string; sourceTableId: string; sourceColumnId: string;
      targetProjectId: string; targetTableId: string; targetColumnId: string; note?: string;
    }): Promise<{ id: string }> => {
      const response = await api.post('/crossdatabase/relations', body);
      return response.data;
    },
    deleteRelation: async (id: string): Promise<void> => {
      await api.delete(`/crossdatabase/relations/${id}`);
    },
    impact: async (projectId: string, tableId: string, columnId?: string): Promise<{
      relationId: string; direction: 'outgoing' | 'incoming';
      otherProjectId: string; otherProjectName: string; note: string | null;
    }[]> => {
      const response = await api.get('/crossdatabase/impact', { params: { projectId, tableId, columnId } });
      return response.data;
    },
  },

  // closedOldestLinks: tavan (50) aşılınca sunucunun kapattığı en eski bağlantı sayısı; yalnızca >0 iken gelir.
  createShareLink: async (projectId: string): Promise<{ token: string; closedOldestLinks?: number }> => {
    const response = await api.post(`/share/${projectId}`);
    return response.data;
  },

  revokeShareLink: async (projectId: string): Promise<void> => {
    await api.delete(`/share/${projectId}`);
  },

  getProfile: async (): Promise<ProfileDto> => {
    const response = await api.get('/auth/profile');
    return response.data;
  },

  updateProfile: async (profile: {
    fullName?: string;
    companyName?: string;
    githubUrl?: string;
    linkedinUrl?: string;
    websiteUrl?: string;
    twitterUrl?: string;
    bio?: string;
    location?: string;
  }): Promise<ProfileDto> => {
    const response = await api.put('/auth/profile', profile);
    return response.data;
  },

  getSubscriptionStatus: async (): Promise<SubscriptionStatusDto> => {
    const response = await api.get('/subscription/status');
    return response.data;
  },

  /**
   * Satılan planlar ve fiyatları — SUNUCUDAN.
   *
   * Fiyat daha önce fiyat kartının içinde düz metindi ("$7.5/mo"). Stripe'taki
   * fiyat değiştiğinde ekran eski tutarı göstermeye devam ederdi ve kullanıcı
   * farkı ancak kartından çekilen tutarda görürdü.
   */
  getPlans: async (): Promise<PlanPricing[]> => {
    const response = await api.get<PlanPricing[]>('/subscription/plans');
    return response.data;
  },

  createCheckoutSession: async (
    plan: 'pro' | 'team' = 'pro',
    interval: BillingInterval = 'monthly',
  ): Promise<{ url?: string; redirect?: string }> => {
    const response = await api.post(`/subscription/checkout?plan=${plan}&interval=${interval}`);
    return response.data;
  },

  createBillingPortal: async (): Promise<{ url: string }> => {
    const response = await api.post('/subscription/portal');
    return response.data;
  }
};

// Request interceptor to dynamically inject the JWT bearer token from Zustand auth store
api.interceptors.request.use(
  (config) => {
    if (typeof window !== 'undefined') {
      const naminesAuth = localStorage.getItem('namines-auth');
      if (naminesAuth) {
        try {
          const parsed = JSON.parse(naminesAuth);
          const token = parsed.state?.token;
          if (token) {
            config.headers.Authorization = `Bearer ${token}`;
          }
        } catch (e) {
          console.error('Auth token parsing error', e);
        }
      }
    }
    return config;
  },
  (error) => {
    return Promise.reject(error);
  }
);

// Response interceptor to globally catch 401 and 429 errors and update stores accordingly
api.interceptors.response.use(
  (response) => {
    if (typeof window !== 'undefined') {
      const url = response.config.url || "";
      const isAIEndpoint = [
        '/aidba', '/smartseed', '/schema/generate',
        '/schema/revise', '/schema/mockdata', '/coderai',
        '/migration/parse', '/migration/generate',
        '/documentation/pdf', '/reverseengineer', '/voice'
      ].some(prefix => url.includes(prefix));

      if (isAIEndpoint) {
        useQuotaStore.getState().fetchQuota().catch(() => {});
      }

      // Token bitti → backend minimum AI'ya düştü. Kullanıcıya sağ altta bildir (dedupe'lu).
      if (response.headers?.['x-ai-fallback'] === 'quota-exhausted') {
        useToastStore.getState().showToast(
          'Tokens exhausted — continuing with minimum AI. All free features remain active.',
          'warning'
        );
      }
    }
    return response;
  },
  (error) => {
    if (error.response) {
      if (error.response.status === 401) {
        if (typeof window !== 'undefined') {
          useAuthStore.getState().logout();
        }
      } else if (error.response.status === 429 && error.response.data?.code === 'QUOTA_EXCEEDED') {
        if (typeof window !== 'undefined') {
          useQuotaStore.getState().setExhaustedModalOpen(true);
        }
      } else if (error.response.status === 503 && error.response.data?.code === 'FEATURE_DISABLED') {
        // Yönetici bu özelliği kapattı: genel "başarısız" yerine sunucunun mesajını göster
        const data = error.response.data as { error?: string; message?: string; featureKey?: string };
        const text = data.error || data.message || `This feature (${data.featureKey ?? 'unknown'}) is currently disabled by an administrator.`;
        error.message = text;
        if (typeof window !== 'undefined') {
          useToastStore.getState().showToast(text, 'warning');
        }
      }
    }
    return Promise.reject(error);
  }
);

/**
 * Team planı: ekip, davet bağlantıları ve ortak etkinlik (backend: TeamController).
 */
export const teamService = {
  status: async (): Promise<TeamStatus> => {
    const response = await api.get<TeamStatus>('/team');
    return response.data;
  },

  /**
   * Tek kullanımlık davet bağlantısı üretir.
   *
   * Dönen `token` YALNIZCA burada bir kez görünüyor — sunucuda özeti saklanıyor,
   * tekrar gösterilemez. Kullanıcıya hemen kopyalatmak gerekiyor.
   */
  createInvite: async (role = 'Editor', expiresInDays = 7): Promise<CreatedInvite> => {
    const response = await api.post<CreatedInvite>('/team/invites', { role, expiresInDays });
    return response.data;
  },

  revokeInvite: async (inviteId: string): Promise<void> => {
    await api.delete(`/team/invites/${inviteId}`);
  },

  previewInvite: async (token: string): Promise<{ organization: string; role: string; expiresAt: string }> => {
    const response = await api.get(`/team/invites/${encodeURIComponent(token)}/preview`);
    return response.data;
  },

  acceptInvite: async (token: string): Promise<{ joined: string; role: string }> => {
    const response = await api.post(`/team/invites/${encodeURIComponent(token)}/accept`);
    return response.data;
  },

  activity: async (): Promise<{ projects: TeamProject[] }> => {
    const response = await api.get<{ projects: TeamProject[] }>('/team/activity');
    return response.data;
  },

  shareProject: async (projectId: string): Promise<{ projectId: string; organizationId: string }> => {
    const response = await api.post<{ projectId: string; organizationId: string }>(`/team/projects/${encodeURIComponent(projectId)}/share`);
    return response.data;
  },
};

export default api;

