import { create } from 'zustand';
import type { PascalCaseSchema } from '../types/flow';
import { persist, createJSONStorage, StateStorage } from 'zustand/middleware';
import { Node, Edge, Connection, OnNodesChange, OnEdgesChange, applyNodeChanges, applyEdgeChanges } from '@xyflow/react';
import localforage from 'localforage';
import {
  DatabaseSchema, SchemaTable, SchemaColumn, SchemaRelation,
  SchemaTrigger, SchemaStoredProcedure, SchemaEnum,
} from '../types/schema';
import { schemaToFlow } from '../lib/schemaToFlow';
import { getLayoutedNodes } from '../lib/autoLayout';
import { genId } from '../lib/id';
import { naminesFlow, type NaminesFlowEvent } from '../lib/naminesFlowEventBus';

// Db2/Firebird/Spanner/Redshift kaldırıldı: arka uçta kendi DDL üreticileri yoktu,
// istekler sessizce Oracle/SQLite/PostgreSQL üreticisine düşüyordu.
export type DbType = 'MSSQL' | 'PostgreSQL' | 'MySQL' | 'SQLite' | 'Oracle' | 'MariaDB';

export const DEFAULT_PROJECT_NAME = 'Untitled Project';

/**
 * İki tablo sürümü arasındaki kolon farkını Namines Flow olaylarına çevirir.
 *
 * `updateTable` tek çağrıda birden fazla kolonu aynı anda
 * ekleyebilir/silebilir/değiştirebilir (drawer'da toplu kaydetme) — bu
 * yüzden TEK bir olay değil, bir olay LİSTESİ üretiyor.
 */
function diffColumnsForFlowEvents(
  previousTable: SchemaTable,
  updatedTable: SchemaTable
): NaminesFlowEvent[] {
  const events: NaminesFlowEvent[] = [];
  const previousById = new Map(previousTable.columns.map(c => [c.id, c]));
  const updatedById = new Map(updatedTable.columns.map(c => [c.id, c]));

  for (const col of updatedTable.columns) {
    const before = previousById.get(col.id);
    if (!before) {
      events.push({ type: 'ColumnAdded', tableId: updatedTable.id, columnId: col.id, columnName: col.name });
    } else if (JSON.stringify(before) !== JSON.stringify(col)) {
      events.push({ type: 'ColumnChanged', tableId: updatedTable.id, columnId: col.id, columnName: col.name });
    }
  }

  for (const col of previousTable.columns) {
    if (!updatedById.has(col.id)) {
      events.push({ type: 'ColumnDeleted', tableId: updatedTable.id, columnId: col.id, columnName: col.name });
    }
  }

  return events;
}

/**
 * Adı hâlâ "kullanıcı bir isim vermedi" anlamına mı geliyor?
 *
 * 'Yeni Proje' listede duruyor çünkü varsayılan ad İngilizceye çevrildi ve
 * DAHA ÖNCE kaydedilmiş projeler o adı taşıyor. Listeden çıkarırsak onlar
 * "kullanıcının seçtiği isim" sayılır ve şema yüklenirken adı ezilmez —
 * yani eski projeler yeni şemayı aldıklarında yanlış başlıkla kalırdı.
 */
// 'Untitled Schema' BURAYA test yazarken eklendi (B-15). `app/canvas/page.tsx`
// sifirdan baslatilan semaya bu adi veriyor; listede olmadigi icin 'ozel ad'
// sayiliyordu ve sonradan yuklenen bir SABLONUN adi ALINMIYORDU -- kullanici
// 40 tablolu sablonu yukluyor, baslikta hala 'Untitled Schema' yaziyordu.
const PLACEHOLDER_PROJECT_NAMES = [
  DEFAULT_PROJECT_NAME, 'Yeni Proje', 'Shared Room Project', 'Untitled Schema',
];

const isPlaceholderProjectName = (name: string): boolean =>
  name.trim() === '' || PLACEHOLDER_PROJECT_NAMES.includes(name);

// ── UUID üretici ──────────────────────────────────────────────────────────────
// genId artık lib/id.ts ortak yardımcısından geliyor.

// ── localforage (IndexedDB) State Storage Adapter ─────────────────────────────
const localforageStorage: StateStorage = {
  getItem: async (name: string): Promise<string | null> => {
    try {
      return await localforage.getItem<string>(name);
    } catch {
      return null;
    }
  },
  setItem: async (name: string, value: string): Promise<void> => {
    try {
      await localforage.setItem(name, value);
    } catch (e) {
      console.error("Zustand IndexedDB save failed: ", e);
    }
  },
  removeItem: async (name: string): Promise<void> => {
    try {
      await localforage.removeItem(name);
    } catch (e) {
      console.error("Zustand IndexedDB delete failed: ", e);
    }
  },
};

// ── Yardımcı: Schema'dan tek bir node üret ───────────────────────────────────
function tableToNode(table: SchemaTable, position: { x: number; y: number }): Node {
  return {
    id: table.id,
    type: 'tableNode',
    position,
    data: { table },
  };
}

const HISTORY_LIMIT = 50;

type HistorySnapshot = { schema: DatabaseSchema; nodes: Node[] };

interface SchemaState {
  // ── Ağır veri (persist edilmez) ──
  schema: DatabaseSchema | null;
  nodes: Node[];
  edges: Edge[];

  // ── Undo/Redo geçmişi ──
  _past: HistorySnapshot[];
  _future: HistorySnapshot[];

  /**
   * Mevcut şemayı üreten prompt + netleştirme cevapları — second-phase/09-SEMA-ALTERNATIFLERI.md.
   * "Alternatif üret" bunu tekrar çalıştırır. Persist EDİLMEZ: schema/nodes gibi
   * ağır ve oturuma özel, sayfa yenilenince zaten projeden geri yüklenmiyor.
   */
  lastGenerationPrompt: string | null;
  lastGenerationAnswers: Record<string, string> | null;

  // ── Hafif UI state (persist edilir) ──
  isGenerating: boolean;
  /**
   * Kullanicinin sectigi Namines AI modeli: 'nai-flash' | 'nai' | 'nai-pro'.
   *
   * Saglayici adi (Groq/Gemini/Ollama) ARTIK TUTULMUYOR. Kullanicinin hangi
   * saglayicinin hangi modelini kullandigini bilmesi gerekmiyor ve bilmesi
   * zararliydi: yapilandirmadaki bir Groq modeli bir gun kaldirildi, secili
   * kalan kullanicilarin sema uretimi tamamen durdu. Esleme artik sunucuda.
   */
  naiModel: string;
  projectName: string;
  dbType: DbType;
  /**
   * Canvas'ta daha önce gönderilen prompt'lar — en yeni önce, en fazla 15.
   * second-phase/08-PROMPT-DENEYIMI.md §8.3.
   *
   * Kullanıcıya AİT ve yalnızca istemcide (bkz. §8.2 not) — sunucuda kalıcı
   * bir "sohbet oturumu" değil, sadece kolaylık.
   */
  promptHistory: string[];

  // ── Faz 3: Düzenleme modu ──
  isEditMode: boolean;
  selectedTableForEdit: string | null;

  // ── Actions ──
  setIsGenerating: (isGenerating: boolean) => void;
  setNaiModel: (model: string) => void;
  setProjectName: (name: string) => void;
  setDbType: (dbType: DbType) => void;
  addPromptToHistory: (prompt: string) => void;
  recordGenerationSource: (prompt: string, answers: Record<string, string> | null) => void;
  loadFromSchema: (schema: DatabaseSchema, nodePositions?: Record<string, { x: number; y: number }>, preserveProjectName?: boolean) => void;
  applyRevision: (partialSchema: DatabaseSchema, options?: { replaceFullSchema?: boolean }) => void;
  /** Mevcut node/edge kümesini dagre ile yeniden dizer (bkz. lib/autoLayout.ts).
   *  Manuel "Tidy Up" tetikleyicisi — geri alınabilir (undo geçmişine yazar). */
  autoLayout: () => void;
  resetProject: () => void;
  onNodesChange: OnNodesChange;
  onEdgesChange: OnEdgesChange;

  // ── Undo / Redo ──
  undo: () => void;
  redo: () => void;
  canUndo: () => boolean;
  canRedo: () => boolean;

  // ── Faz 3: Manuel düzenleme aksiyonları ──
  toggleEditMode: () => void;
  setSelectedTableForEdit: (tableId: string | null) => void;
  addTable: (x: number, y: number) => void;
  deleteTable: (tableId: string) => void;
  duplicateTable: (tableId: string) => void;
  updateTable: (updatedTable: SchemaTable) => void;
  saveTableAndTriggers: (updatedTable: SchemaTable, tableTriggers: SchemaTrigger[], previousTableName?: string) => void;
  /** Canvas'ta çizilen bağlantıdan FK ilişkisi kurar. Sonuç, çağırana geri bildirim için döner. */
  connectColumns: (connection: Connection) => { ok: boolean; reason: string };
  deleteRelation: (relationId: string) => void;
  importFromVision: (schema: DatabaseSchema) => void;
  /** Merges tables + relations from another schema into the current one (re-IDs everything). */
  mergeFromSchema: (incoming: DatabaseSchema) => void;

  // ── Programmability: Triggers, Stored Procedures & Enums ──
  addTrigger: (trigger: Omit<SchemaTrigger, 'stableUuid'> & { stableUuid?: string }) => void;
  updateTrigger: (trigger: SchemaTrigger) => void;
  deleteTrigger: (triggerId: string) => void;
  addStoredProcedure: (proc: Omit<SchemaStoredProcedure, 'stableUuid'> & { stableUuid?: string }) => void;
  updateStoredProcedure: (proc: SchemaStoredProcedure) => void;
  deleteStoredProcedure: (procId: string) => void;
  addEnum: (schemaEnum: Omit<SchemaEnum, 'stableUuid'> & { stableUuid?: string }) => void;
  updateEnum: (prevName: string, schemaEnum: SchemaEnum) => void;
  deleteEnum: (name: string) => void;
}

export const useSchemaStore = create<SchemaState>()(
  persist(
    (set, get) => ({
      // Ağır veri — persist edilmez
      schema: null,
      nodes: [],
      edges: [],
      _past: [],
      _future: [],
      lastGenerationPrompt: null,
      lastGenerationAnswers: null,

      // Hafif state — persist edilir
      isGenerating: false,
      naiModel: 'nai-v1-standard',
      projectName: DEFAULT_PROJECT_NAME,
      dbType: 'MSSQL',
      promptHistory: [],

      // Faz 3
      isEditMode: false,
      selectedTableForEdit: null,

      // ── Geçmişe anlık görüntü ekle (her mutasyondan önce çağrılır) ─────────
      // set() çağrılmadan önce mevcut schema+nodes'u _past'a koy, _future'ı sıfırla.
      // Bu fonksiyon store'un dışından çağrılmaz; action'lar içinde kullanılır.

      // ── Temel actions ─────────────────────────────────────────────────────
      setIsGenerating: (isGenerating) => set({ isGenerating }),
      setNaiModel: (model) => set({ naiModel: model }),
      setProjectName: (name) => set({ projectName: name }),
      setDbType: (dbType) => set({ dbType }),

      addPromptToHistory: (prompt) => set((state) => {
        const trimmed = prompt.trim();
        if (!trimmed) return {};
        // Aynı prompt tekrar gönderilirse listenin başına taşınır, ikiletilmez.
        const deduped = state.promptHistory.filter(p => p !== trimmed);
        return { promptHistory: [trimmed, ...deduped].slice(0, 15) };
      }),

      recordGenerationSource: (prompt, answers) => set({ lastGenerationPrompt: prompt, lastGenerationAnswers: answers }),

      resetProject: () => set({
        schema: null,
        nodes: [],
        edges: [],
        projectName: DEFAULT_PROJECT_NAME,
        dbType: 'MSSQL',
        isGenerating: false,
        isEditMode: false,
        selectedTableForEdit: null,
        lastGenerationPrompt: null,
        lastGenerationAnswers: null,
      }),

      // ── Undo / Redo ──────────────────────────────────────────────────────────
      canUndo: () => get()._past.length > 0,
      canRedo: () => get()._future.length > 0,

      undo: () => {
        const { schema, nodes, _past, _future } = get();
        if (_past.length === 0 || !schema) return;
        const prev = _past[_past.length - 1];
        const newPast = _past.slice(0, -1);
        const { edges } = schemaToFlow(prev.schema);
        set({
          schema: prev.schema,
          nodes: prev.nodes,
          edges,
          _past: newPast,
          _future: [{ schema, nodes }, ..._future].slice(0, HISTORY_LIMIT),
        });
      },

      redo: () => {
        const { schema, nodes, _past, _future } = get();
        if (_future.length === 0 || !schema) return;
        const next = _future[0];
        const newFuture = _future.slice(1);
        const { edges } = schemaToFlow(next.schema);
        set({
          schema: next.schema,
          nodes: next.nodes,
          edges,
          _past: [..._past, { schema, nodes }].slice(-HISTORY_LIMIT),
          _future: newFuture,
        });
      },

      loadFromSchema: (schema, nodePositions, preserveProjectName) => {
        const { nodes, edges } = schemaToFlow(schema);
        // `nodePositions` VERİLMİŞSE çağıran zaten bir yerleşim biliyor demektir
        // (kaydedilmiş proje, branch/diff karşılaştırması, multiplayer senkronu) —
        // o zaman dokunma, kullanıcının/geçmişin pozisyonlarını ez. VERİLMEMİŞSE
        // bu TAZE bir şema (AI üretimi, şablon yükleme, import) — schemaToFlow'un
        // kare-kök ızgarası ilişkileri hesaba katmıyor (bkz. lib/autoLayout.ts
        // dosya başı yorumu), o yüzden burada otomatik dagre yerleşimi uygula.
        const restoredNodes = nodePositions
          ? nodes.map(n => nodePositions[n.id] ? { ...n, position: nodePositions[n.id] } : n)
          : getLayoutedNodes(nodes, edges);

        const currentName = get().projectName || DEFAULT_PROJECT_NAME;
        const isCustomName = !isPlaceholderProjectName(currentName);

        // We preserve the current name if preserveProjectName is true, OR if it's not explicitly false AND we already have a custom name set.
        const shouldPreserve = preserveProjectName === true || (preserveProjectName !== false && isCustomName);

        const newProjectName = shouldPreserve
          ? currentName
          : ((schema.name && !isPlaceholderProjectName(schema.name))
            ? schema.name
            : currentName);

        // Argümanı MUTATE ETME. Çağıranlar buraya kendilerine ait olmayan nesneler
        // geçiyor: BranchControlPanel `branch.schema`'yı (useProjectHistoryStore'un
        // kaydı) veriyor — mutasyon o store'un verisini set() dışından bozardı;
        // useMultiplayer ise ağdan gelen nesneyi veriyor.
        const stampUuid = <T extends { stableUuid?: string }>(items?: T[]): T[] | undefined =>
          items?.map(item => (item.stableUuid ? item : { ...item, stableUuid: genId() }));

        const normalizedSchema: DatabaseSchema = {
          ...schema,
          name: newProjectName,
          triggers: stampUuid(schema.triggers),
          storedProcedures: stampUuid(schema.storedProcedures),
          enums: stampUuid(schema.enums),
        };

        set({ schema: normalizedSchema, nodes: restoredNodes, edges, projectName: newProjectName });
      },

      applyRevision: (partialSchema, options) => {
        const state = get();
        if (!state.schema) return;

        const replaceFull = options?.replaceFullSchema === true;
        const stampOrPreserve = <T extends { id?: string; stableUuid?: string }>(
          incoming: T[],
          existing: T[],
          match: (a: T, b: T) => boolean,
        ): T[] =>
          incoming.map(item => {
            const matched = existing.find(e => match(e, item));
            const stableUuid = item.stableUuid || matched?.stableUuid || genId();
            return { ...item, stableUuid };
          });

        let updatedTables: SchemaTable[];
        let updatedRelations: SchemaRelation[];
        let updatedTriggers: SchemaTrigger[];
        let updatedProcedures: SchemaStoredProcedure[];
        let updatedEnums: SchemaEnum[];

        if (replaceFull) {
          // Tam L0+L1 revizyonunda sunucu şeması otoritedir: `drop table` / `drop fk`
          // ile silinen öğeler canvas'tan kalkar, kalanların stableUuid/konumları korunur.
          updatedTables = (partialSchema.tables ?? []).map(t => {
            const prev = state.schema!.tables.find(
              et => et.id === t.id ||
                (et.stableUuid && t.stableUuid && et.stableUuid === t.stableUuid) ||
                et.name.toLowerCase() === t.name.toLowerCase(),
            );
            return {
              ...t,
              stableUuid: t.stableUuid || prev?.stableUuid || genId(),
            };
          });
          updatedRelations = [...(partialSchema.relations ?? [])];
          updatedTriggers = stampOrPreserve(
            partialSchema.triggers ?? [],
            state.schema.triggers ?? [],
            (a, b) => a.id === b.id ||
              (a.tableId === b.tableId && a.timing === b.timing && a.event === b.event && a.targetEngine === b.targetEngine),
          );
          updatedProcedures = stampOrPreserve(
            partialSchema.storedProcedures ?? [],
            state.schema.storedProcedures ?? [],
            (a, b) => a.id === b.id ||
              (a.name.toLowerCase() === b.name.toLowerCase() && a.targetEngine === b.targetEngine),
          );
          updatedEnums = stampOrPreserve(
            partialSchema.enums ?? [],
            state.schema.enums ?? [],
            (a, b) => a.name.toLowerCase() === b.name.toLowerCase(),
          );
        } else {
          updatedTables = [...state.schema.tables];
          (partialSchema.tables ?? []).forEach(t => {
            const idx = updatedTables.findIndex(et => et.id === t.id || et.name.toLowerCase() === t.name.toLowerCase());
            if (idx !== -1) updatedTables[idx] = t;
            else updatedTables.push(t);
          });

          updatedRelations = [...state.schema.relations];
          (partialSchema.relations ?? []).forEach(r => {
            const idx = updatedRelations.findIndex(er => er.id === r.id);
            if (idx !== -1) updatedRelations[idx] = r;
            else updatedRelations.push(r);
          });

          updatedTriggers = (state.schema.triggers ?? []).map(t =>
            t.stableUuid ? t : { ...t, stableUuid: genId() }
          );
          (partialSchema.triggers ?? []).forEach(trg => {
            const normalized = trg.stableUuid ? trg : { ...trg, stableUuid: genId() };
            const idx = updatedTriggers.findIndex(et =>
              et.id === normalized.id ||
              (et.tableId === normalized.tableId && et.timing === normalized.timing && et.event === normalized.event && et.targetEngine === normalized.targetEngine)
            );
            if (idx !== -1) updatedTriggers[idx] = { ...normalized, stableUuid: updatedTriggers[idx].stableUuid || normalized.stableUuid };
            else updatedTriggers.push(normalized);
          });

          updatedProcedures = (state.schema.storedProcedures ?? []).map(p =>
            p.stableUuid ? p : { ...p, stableUuid: genId() }
          );
          (partialSchema.storedProcedures ?? []).forEach(sp => {
            const normalized = sp.stableUuid ? sp : { ...sp, stableUuid: genId() };
            const idx = updatedProcedures.findIndex(ep =>
              ep.id === normalized.id ||
              (ep.name.toLowerCase() === normalized.name.toLowerCase() && ep.targetEngine === normalized.targetEngine)
            );
            if (idx !== -1) updatedProcedures[idx] = { ...normalized, stableUuid: updatedProcedures[idx].stableUuid || normalized.stableUuid };
            else updatedProcedures.push(normalized);
          });

          updatedEnums = (state.schema.enums ?? []).map(e =>
            e.stableUuid ? e : { ...e, stableUuid: genId() }
          );
          (partialSchema.enums ?? []).forEach(en => {
            const normalized = en.stableUuid ? en : { ...en, stableUuid: genId() };
            const idx = updatedEnums.findIndex(ee => ee.name.toLowerCase() === normalized.name.toLowerCase());
            if (idx !== -1) updatedEnums[idx] = { ...normalized, stableUuid: updatedEnums[idx].stableUuid || normalized.stableUuid };
            else updatedEnums.push(normalized);
          });
        }

        const newSchema: DatabaseSchema = {
          ...state.schema,
          tables: updatedTables,
          relations: updatedRelations,
          triggers: updatedTriggers,
          storedProcedures: updatedProcedures,
          enums: updatedEnums,
        };
        const { nodes: newNodes, edges: newEdges } = schemaToFlow(newSchema);
        const finalNodes = newNodes.map(n => {
          const tbl = (n.data as { table?: SchemaTable } | undefined)?.table;
          const ex = state.nodes.find(en => {
            if (en.id === n.id) return true;
            const prevTbl = (en.data as { table?: SchemaTable } | undefined)?.table;
            if (!tbl || !prevTbl) return false;
            if (tbl.stableUuid && prevTbl.stableUuid && tbl.stableUuid === prevTbl.stableUuid) return true;
            return prevTbl.name.toLowerCase() === tbl.name.toLowerCase();
          });
          return ex ? { ...n, position: ex.position } : n;
        });

        set({
          _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT),
          _future: [],
          schema: newSchema,
          nodes: finalNodes,
          edges: newEdges,
        });
      },

      onNodesChange: (changes) => set({ nodes: applyNodeChanges(changes, get().nodes) }),
      onEdgesChange: (changes) => set({ edges: applyEdgeChanges(changes, get().edges) }),

      autoLayout: () => {
        const state = get();
        if (!state.schema || state.nodes.length === 0) return;
        // Geri alınabilir olsun — beğenmezse Ctrl+Z ile eski elle-dizilmiş
        // konumlara dönebilsin.
        const lrNodes = getLayoutedNodes(state.nodes, state.edges, 'LR');
        const isAlreadyLr = state.nodes.length > 1 && state.nodes.every((n, idx) => {
          const target = lrNodes[idx];
          return target && Math.abs(n.position.x - target.position.x) < 2 && Math.abs(n.position.y - target.position.y) < 2;
        });
        const nextNodes = isAlreadyLr
          ? getLayoutedNodes(state.nodes, state.edges, 'TB')
          : lrNodes;
        set({
          _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT),
          _future: [],
          nodes: nextNodes,
        });
      },

      // ── Faz 3: Düzenleme modu actions ─────────────────────────────────────

      toggleEditMode: () => set(s => ({ isEditMode: !s.isEditMode, selectedTableForEdit: null })),

      setSelectedTableForEdit: (tableId) => set({ selectedTableForEdit: tableId }),

      /**
       * Belirtilen canvas koordinatına boş yeni bir tablo ekler.
       * Schema + nodes atomik olarak güncellenir.
       */
      addTable: (x, y) => {
        const state = get();
        if (!state.schema) return;
        // history
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const newTableId = genId();
        const pkColId = genId();

        const defaultPkCol: SchemaColumn = {
          id: pkColId,
          name: 'Id',
          type: 'INT',
          length: null,
          isPK: true,
          isFK: false,
          isNullable: false,
          defaultValue: null,
          stableUuid: typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : genId(),
        };

        const newTable: SchemaTable = {
          id: newTableId,
          name: `Yeni_Tablo_${state.schema.tables.length + 1}`,
          columns: [defaultPkCol],
          stableUuid: typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : genId(),
        };

        const newSchema: DatabaseSchema = {
          ...state.schema,
          tables: [...state.schema.tables, newTable],
        };

        const newNode = tableToNode(newTable, { x, y });

        set({
          schema: newSchema,
          nodes: [...state.nodes, newNode],
          // edges değişmez
        });

        naminesFlow.emit({ type: 'TableAdded', tableId: newTableId, tableName: newTable.name });
      },

      /**
       * Tabloyu, ilişkili tüm edge/relation'ları ve schema'dan siler.
       * Atomik tek set() çağrısı.
       */
      deleteTable: (tableId) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const deletedTable = state.schema.tables.find(t => t.id === tableId);

        const newTables = state.schema.tables.filter(t => t.id !== tableId);
        const newRelations = state.schema.relations.filter(
          r => r.sourceTableId !== tableId && r.targetTableId !== tableId
        );
        const newTriggers = (state.schema.triggers ?? []).filter(tr => tr.tableId !== tableId);
        const newSchema: DatabaseSchema = {
          ...state.schema,
          tables: newTables,
          relations: newRelations,
          triggers: newTriggers,
        };

        // Silinen tableId'ye bağlı edge'leri de temizle
        const relatedRelIds = state.schema.relations
          .filter(r => r.sourceTableId === tableId || r.targetTableId === tableId)
          .map(r => r.id);

        set({
          schema: newSchema,
          nodes: state.nodes.filter(n => n.id !== tableId),
          edges: state.edges.filter(e => !relatedRelIds.includes(e.id)),
          selectedTableForEdit: state.selectedTableForEdit === tableId ? null : state.selectedTableForEdit,
        });

        if (deletedTable) {
          naminesFlow.emit({ type: 'TableDeleted', tableId, tableName: deletedTable.name });
        }
      },

      duplicateTable: (tableId) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const original = state.schema.tables.find(t => t.id === tableId);
        if (!original) return;

        const newTableId = genId();
        const colIdMap = new Map<string, string>();
        const newTable: SchemaTable = {
          ...original,
          id: newTableId,
          stableUuid: genId(),
          name: `${original.name}_copy`,
          columns: original.columns.map(c => {
            const newColId = genId();
            colIdMap.set(c.id, newColId);
            return { ...c, id: newColId, stableUuid: genId() };
          }),
        };

        const originalNode = state.nodes.find(n => n.id === tableId);
        const newNode = tableToNode(newTable, {
          x: (originalNode?.position.x ?? 0) + 320,
          y: (originalNode?.position.y ?? 0) + 40,
        });

        set({
          schema: { ...state.schema, tables: [...state.schema.tables, newTable] },
          nodes: [...state.nodes, newNode],
        });
      },

      /**
       * Drawer'dan gelen güncellenmiş tablo ile schema ve ilgili node'u günceller.
       * Diğer node'ların pozisyonları korunur.
       *
       * Tablodan kolon silindiyse o kolona bağlı ilişkiler de temizlenir: aksi hâlde
       * relation artık var olmayan bir kolonu işaret eder, edge çizilemez ama şemada
       * kalmaya devam eder ve derlemede olmayan bir kolona FOREIGN KEY üretilir.
       */
      updateTable: (updatedTable) => {
        const state = get();
        if (!state.schema) return;
        const previousTable = state.schema.tables.find(t => t.id === updatedTable.id);
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const newTables = state.schema.tables.map(t =>
          t.id === updatedTable.id ? updatedTable : t
        );

        const survivingColumnIds = new Set(updatedTable.columns.map(c => c.id));
        const touchesUpdatedTable = (tableId: string) => tableId === updatedTable.id;

        const newRelations = state.schema.relations.filter(r => {
          if (touchesUpdatedTable(r.sourceTableId) && !survivingColumnIds.has(r.sourceColumnId)) return false;
          if (touchesUpdatedTable(r.targetTableId) && !survivingColumnIds.has(r.targetColumnId)) return false;
          return true;
        });

        const newSchema: DatabaseSchema = { ...state.schema, tables: newTables, relations: newRelations };

        // Sadece ilgili node'u güncelle, pozisyonu koru
        const existingNode = state.nodes.find(n => n.id === updatedTable.id);
        const updatedNode: Node = {
          ...(existingNode ?? tableToNode(updatedTable, { x: 0, y: 0 })),
          data: { table: updatedTable },
        };

        const survivingRelationIds = new Set(newRelations.map(r => r.id));

        set({
          schema: newSchema,
          nodes: state.nodes.map(n => n.id === updatedTable.id ? updatedNode : n),
          edges: state.edges.filter(e => survivingRelationIds.has(e.id)),
        });

        if (previousTable) {
          for (const event of diffColumnsForFlowEvents(previousTable, updatedTable)) {
            naminesFlow.emit(event);
          }
        }
      },

      saveTableAndTriggers: (updatedTable, tableTriggers, previousTableName) => {
        const state = get();
        if (!state.schema) return;
        const previousTable = state.schema.tables.find(t => t.id === updatedTable.id);
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const newTables = state.schema.tables.map(t =>
          t.id === updatedTable.id ? updatedTable : t
        );

        const survivingColumnIds = new Set(updatedTable.columns.map(c => c.id));
        const newRelations = state.schema.relations.filter(r => {
          if (r.sourceTableId === updatedTable.id && !survivingColumnIds.has(r.sourceColumnId)) return false;
          if (r.targetTableId === updatedTable.id && !survivingColumnIds.has(r.targetColumnId)) return false;
          return true;
        });

        const isOwnedTrigger = (tr: SchemaTrigger) =>
          tr.tableId === updatedTable.id ||
          tr.tableId === updatedTable.name ||
          (!!previousTableName && tr.tableId === previousTableName);

        const remainingTriggers = (state.schema.triggers ?? []).filter(tr => !isOwnedTrigger(tr));
        const normalizedTableTriggers: SchemaTrigger[] = tableTriggers.map(tr => ({
          ...tr,
          tableId: updatedTable.id,
          stableUuid: tr.stableUuid || genId(),
        }));

        const newSchema: DatabaseSchema = {
          ...state.schema,
          tables: newTables,
          relations: newRelations,
          triggers: [...remainingTriggers, ...normalizedTableTriggers],
        };

        const existingNode = state.nodes.find(n => n.id === updatedTable.id);
        const updatedNode: Node = {
          ...(existingNode ?? tableToNode(updatedTable, { x: 0, y: 0 })),
          data: { table: updatedTable },
        };
        const survivingRelationIds = new Set(newRelations.map(r => r.id));

        set({
          schema: newSchema,
          nodes: state.nodes.map(n => n.id === updatedTable.id ? updatedNode : n),
          edges: state.edges.filter(e => survivingRelationIds.has(e.id)),
        });

        if (previousTable) {
          for (const event of diffColumnsForFlowEvents(previousTable, updatedTable)) {
            naminesFlow.emit(event);
          }
        }
      },

      /**
       * Canvas'ta iki kolon handle'ı birleştirildiğinde yeni bir FK ilişkisi kurar.
       * React Flow bağlantı bırakıldığında onConnect'i çağırır; bu action bağlanmazsa
       * kullanıcı bağlantı çizgisini görür ama hiçbir şey olmaz.
       *
       * Geçersiz bağlantılar sessizce yutulmaz — çağıran tarafa sebep döner.
       */
      connectColumns: (connection) => {
        const state = get();
        if (!state.schema) return { ok: false, reason: 'No schema is loaded.' };
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const { source, target, sourceHandle, targetHandle } = connection;
        if (!source || !target || !sourceHandle || !targetHandle)
          return { ok: false, reason: 'Pick a source and a target column for the relation.' };

        if (source === target)
          return { ok: false, reason: 'To link a table to itself, edit the relation manually.' };

        const sourceTable = state.schema.tables.find(t => t.id === source);
        const targetTable = state.schema.tables.find(t => t.id === target);
        if (!sourceTable || !targetTable)
          return { ok: false, reason: 'Table not found.' };

        // React Flow handle id'leri kolon id'sidir (schemaToFlow bu şekilde üretir).
        const sourceColumn = sourceTable.columns.find(c => c.id === sourceHandle);
        const targetColumn = targetTable.columns.find(c => c.id === targetHandle);
        if (!sourceColumn || !targetColumn)
          return { ok: false, reason: 'Column not found.' };

        // Hedef bir anahtar olmalı: FK yalnızca PK/UNIQUE bir kolonu işaret edebilir.
        if (!targetColumn.isPK)
          return { ok: false, reason: `A relation must point at a primary key. '${targetTable.name}.${targetColumn.name}' is not one.` };

        const alreadyExists = state.schema.relations.some(r =>
          r.sourceTableId === source && r.sourceColumnId === sourceHandle &&
          r.targetTableId === target && r.targetColumnId === targetHandle
        );
        if (alreadyExists)
          return { ok: false, reason: 'This relation already exists.' };

        const newRelation: SchemaRelation = {
          id: genId(),
          type: 'OneToMany',
          sourceTableId: source,
          sourceColumnId: sourceHandle,
          targetTableId: target,
          targetColumnId: targetHandle,
        };

        // Kaynak kolon artık bir yabancı anahtar — DDL üretimi bu bayrağa bakar.
        const newTables = state.schema.tables.map(t =>
          t.id !== source ? t : {
            ...t,
            columns: t.columns.map(c => c.id === sourceHandle ? { ...c, isFK: true } : c),
          }
        );

        const newSchema: DatabaseSchema = {
          ...state.schema,
          tables: newTables,
          relations: [...state.schema.relations, newRelation],
        };

        // Node/edge'leri şemadan yeniden türet, pozisyonları koru.
        const { nodes: regeneratedNodes, edges: newEdges } = schemaToFlow(newSchema);
        const finalNodes = regeneratedNodes.map(n => {
          const existing = state.nodes.find(en => en.id === n.id);
          return existing ? { ...n, position: existing.position } : n;
        });

        set({ schema: newSchema, nodes: finalNodes, edges: newEdges });

        naminesFlow.emit({
          type: 'RelationAdded',
          relationId: newRelation.id,
          sourceTableId: source,
          targetTableId: target,
        });

        return { ok: true, reason: `Created relation ${sourceTable.name}.${sourceColumn.name} → ${targetTable.name}.${targetColumn.name}.` };
      },

      /**
       * Bir ilişkiyi (ve edge'ini) siler; kaynak kolonun başka ilişkisi kalmadıysa
       * isFK bayrağını da kaldırır.
       */
      deleteRelation: (relationId) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        const removed = state.schema.relations.find(r => r.id === relationId);
        if (!removed) return;

        const newRelations = state.schema.relations.filter(r => r.id !== relationId);

        const stillReferenced = newRelations.some(
          r => r.sourceTableId === removed.sourceTableId && r.sourceColumnId === removed.sourceColumnId
        );

        const newTables = stillReferenced
          ? state.schema.tables
          : state.schema.tables.map(t =>
              t.id !== removed.sourceTableId ? t : {
                ...t,
                columns: t.columns.map(c => c.id === removed.sourceColumnId ? { ...c, isFK: false } : c),
              }
            );

        set({
          schema: { ...state.schema, tables: newTables, relations: newRelations },
          nodes: state.nodes.map(n => {
            const table = newTables.find(t => t.id === n.id);
            return table ? { ...n, data: { table } } : n;
          }),
          edges: state.edges.filter(e => e.id !== relationId),
        });

        naminesFlow.emit({
          type: 'RelationDeleted',
          relationId,
          sourceTableId: removed.sourceTableId,
          targetTableId: removed.targetTableId,
        });
      },

      importFromVision: (visionSchema) => {
        const state = get();
        const currentSchema = state.schema || { schemaId: genId(), name: DEFAULT_PROJECT_NAME, tables: [], relations: [] };

        // Güvenli: AI/vision çıktısı dizi olmayabilir (obje/null) → forEach patlamasın.
        const rawTables = visionSchema.tables || (visionSchema as PascalCaseSchema).Tables;
        const rawRelations = visionSchema.relations || (visionSchema as PascalCaseSchema).Relations;
        const visionTables = Array.isArray(rawTables) ? rawTables : [];
        const visionRelations = Array.isArray(rawRelations) ? rawRelations : [];
        if (visionTables.length === 0) {
          throw new Error('No valid table found to import. If the image or schema is unclear, try again.');
        }

        // Calculate Y-offset so new nodes are placed below existing nodes
        let maxY = 0;
        state.nodes.forEach(n => {
          if (n.position.y > maxY) {
            maxY = n.position.y;
          }
        });
        const startY = state.nodes.length > 0 ? maxY + 350 : 0;

        const updatedTables = [...currentSchema.tables];
        const updatedRelations = [...currentSchema.relations];

        const idMap: Record<string, string> = {};
        const GRID_SPACING_X = 400;
        const GRID_SPACING_Y = 300;
        const MAX_COLUMNS = 3;

        const newNodes: Node[] = [];

        // 1. Create clean tables and grid-positioned nodes
        visionTables.forEach((t: SchemaTable, index: number) => {
          const newId = genId();
          const oldId = t.id || t.name;
          idMap[oldId] = newId;

          const newTable: SchemaTable = {
            id: newId,
            name: t.name || `Tablo_${genId().substring(0, 4)}`,
            stableUuid: t.stableUuid || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : genId()),
            // Alanlar TEK TEK sayılmıyor: sayılan bir liste, modele eklenen her
            // yeni alanı (enum, identity, generated, collation, dizi) sessizce
            // düşürür ve bunu ancak kullanıcı verisinin kaybolduğunu görünce
            // fark edersin. Yayma (spread) bilmediğimiz alanları da taşır.
            columns: (t.columns || []).map(c => ({
              ...c,
              id: genId(),
              name: c.name || 'Column',
              type: c.type || 'INT',
              stableUuid: c.stableUuid || (typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : genId()),
            }))
          };

          updatedTables.push(newTable);

          const row = Math.floor(index / MAX_COLUMNS);
          const col = index % MAX_COLUMNS;
          
          newNodes.push({
            id: newId,
            type: 'tableNode',
            position: {
              x: col * GRID_SPACING_X,
              y: startY + (row * GRID_SPACING_Y)
            },
            data: { table: newTable }
          });
        });

        // 2. Create relationships with mapped table IDs
        //
        // Kolon bağlama kuralları (görsel/AI çıktısı güvenilmez olduğu için):
        //  - Kolon çözülemezse ilişki ATLANIR. Eskiden `|| genId()` ile uydurma bir id
        //    üretiliyordu; bu id hiçbir kolona karşılık gelmediğinden edge çizilmiyor
        //    ama ilişki şemada kalıyor ve olmayan bir kolona FOREIGN KEY üretiliyordu.
        //  - Aynı kaynak kolon iki ilişkiye bağlanmaz: bir tabloda iki FK varsa
        //    (Orders.CustomerId, Orders.ProductId) ilk FK'yı seçmek her iki ilişkiyi de
        //    aynı kolona çökertiyordu. Bağlananlar takip edilir.
        const boundSourceColumns = new Set<string>();
        const skippedRelations: string[] = [];

        visionRelations.forEach((r: SchemaRelation) => {
          const mappedSourceTableId = idMap[r.sourceTableId] || r.sourceTableId;
          const mappedTargetTableId = idMap[r.targetTableId] || r.targetTableId;

          const sourceTable = updatedTables.find(t => t.id === mappedSourceTableId);
          const targetTable = updatedTables.find(t => t.id === mappedTargetTableId);
          if (!sourceTable || !targetTable) {
            skippedRelations.push(`${r.sourceTableId} → ${r.targetTableId} (table not found)`);
            return;
          }

          // Hedef: birincil anahtar. Yoksa ilişki kurulamaz.
          const targetColumn = targetTable.columns.find(c => c.isPK);
          if (!targetColumn) {
            skippedRelations.push(`${sourceTable.name} → ${targetTable.name} (target has no primary key)`);
            return;
          }

          // Kaynak: önce isim yakınlığı (Orders.CustomerId → Customers), sonra
          // henüz bağlanmamış herhangi bir FK kolonu.
          const normalized = (s: string) => s.toLowerCase().replace(/[^a-z0-9]/g, '');
          const targetHint = normalized(targetTable.name).replace(/s$/, '');

          const available = sourceTable.columns.filter(
            c => c.isFK && !boundSourceColumns.has(c.id)
          );

          const sourceColumn =
            available.find(c => normalized(c.name).includes(targetHint)) ??
            available[0];

          if (!sourceColumn) {
            skippedRelations.push(`${sourceTable.name} → ${targetTable.name} (no suitable foreign key column on the source)`);
            return;
          }

          boundSourceColumns.add(sourceColumn.id);

          updatedRelations.push({
            id: genId(),
            type: r.type || 'OneToMany',
            sourceTableId: mappedSourceTableId,
            sourceColumnId: sourceColumn.id,
            targetTableId: mappedTargetTableId,
            targetColumnId: targetColumn.id,
          });
        });

        if (skippedRelations.length > 0) {
          console.warn(
            `[importFromVision] ${skippedRelations.length} relations skipped — could not be bound to columns:\n` +
            skippedRelations.join('\n')
          );
        }

        const newSchema: DatabaseSchema = {
          ...currentSchema,
          tables: updatedTables,
          relations: updatedRelations
        };

        const { edges: mappedEdges } = schemaToFlow(newSchema);

        set({
          schema: newSchema,
          nodes: [...state.nodes, ...newNodes],
          edges: mappedEdges
        });
      },

      mergeFromSchema: (incoming) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });

        // Re-ID all incoming tables and columns so they don't collide with existing ones
        const tableIdMap = new Map<string, string>();
        const colIdMap   = new Map<string, string>();

        const newTables: SchemaTable[] = incoming.tables.map(t => {
          const newTableId = genId();
          tableIdMap.set(t.id, newTableId);
          const newCols = t.columns.map(c => {
            const newColId = genId();
            colIdMap.set(c.id, newColId);
            return { ...c, id: newColId, stableUuid: genId() };
          });
          return { ...t, id: newTableId, stableUuid: genId(), columns: newCols };
        });

        const newRelations = incoming.relations
          .map(r => {
            const srcTableId = tableIdMap.get(r.sourceTableId);
            const tgtTableId = tableIdMap.get(r.targetTableId);
            const srcColId   = colIdMap.get(r.sourceColumnId);
            const tgtColId   = colIdMap.get(r.targetColumnId);
            if (!srcTableId || !tgtTableId || !srcColId || !tgtColId) return null;
            return { ...r, id: genId(), sourceTableId: srcTableId, targetTableId: tgtTableId, sourceColumnId: srcColId, targetColumnId: tgtColId };
          })
          .filter((r): r is SchemaRelation => r !== null);

        // Offset new nodes so they don't overlap existing ones
        const xOffset = state.nodes.length > 0
          ? Math.max(...state.nodes.map(n => (n.position.x) + 360)) + 60
          : 100;

        const newNodes = newTables.map((t, i) => tableToNode(t, {
          x: xOffset + (i % 3) * 360,
          y: 100 + Math.floor(i / 3) * 280,
        }));

        const mergedSchema: DatabaseSchema = {
          ...state.schema,
          tables: [...state.schema.tables, ...newTables],
          relations: [...state.schema.relations, ...newRelations],
        };
        const { edges } = schemaToFlow(mergedSchema);
        set({ schema: mergedSchema, nodes: [...state.nodes, ...newNodes], edges });
      },

      addTrigger: (trigger) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        const item: SchemaTrigger = {
          ...trigger,
          id: trigger.id.trim() || `trg_${genId().slice(0, 8)}`,
          stableUuid: trigger.stableUuid || genId(),
        };
        set({
          schema: {
            ...state.schema,
            triggers: [...(state.schema.triggers ?? []), item],
          },
        });
      },

      updateTrigger: (trigger) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        set({
          schema: {
            ...state.schema,
            triggers: (state.schema.triggers ?? []).map(t =>
              (trigger.stableUuid && t.stableUuid === trigger.stableUuid) || (!trigger.stableUuid && t.id === trigger.id)
                ? trigger
                : t
            ),
          },
        });
      },

      deleteTrigger: (triggerId) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        set({
          schema: {
            ...state.schema,
            triggers: (state.schema.triggers ?? []).filter(t => t.id !== triggerId && t.stableUuid !== triggerId),
          },
        });
      },

      addStoredProcedure: (proc) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        const item: SchemaStoredProcedure = {
          ...proc,
          id: proc.id.trim() || `sp_${genId().slice(0, 8)}`,
          stableUuid: proc.stableUuid || genId(),
        };
        set({
          schema: {
            ...state.schema,
            storedProcedures: [...(state.schema.storedProcedures ?? []), item],
          },
        });
      },

      updateStoredProcedure: (proc) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        set({
          schema: {
            ...state.schema,
            storedProcedures: (state.schema.storedProcedures ?? []).map(p =>
              (proc.stableUuid && p.stableUuid === proc.stableUuid) || (!proc.stableUuid && p.id === proc.id)
                ? proc
                : p
            ),
          },
        });
      },

      deleteStoredProcedure: (procId) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        set({
          schema: {
            ...state.schema,
            storedProcedures: (state.schema.storedProcedures ?? []).filter(p => p.id !== procId && p.stableUuid !== procId),
          },
        });
      },

      addEnum: (schemaEnum) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        const item: SchemaEnum = {
          ...schemaEnum,
          id: schemaEnum.id.trim() || `enum_${genId().slice(0, 8)}`,
          stableUuid: schemaEnum.stableUuid || genId(),
        };
        set({
          schema: {
            ...state.schema,
            enums: [...(state.schema.enums ?? []), item],
          },
        });
      },

      updateEnum: (prevName, schemaEnum) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        set({
          schema: {
            ...state.schema,
            enums: (state.schema.enums ?? []).map(e => e.name === prevName ? schemaEnum : e),
          },
        });
      },

      deleteEnum: (name) => {
        const state = get();
        if (!state.schema) return;
        set({ _past: [...state._past, { schema: state.schema, nodes: state.nodes }].slice(-HISTORY_LIMIT), _future: [] });
        set({
          schema: {
            ...state.schema,
            enums: (state.schema.enums ?? []).filter(e => e.name !== name),
          },
        });
      },

    }),
    {
      name: 'namines-ui-state',
      storage: createJSONStorage(() => localforageStorage),
      partialize: (state) => ({
        // YALNIZCA UI tercihleri persist edilir.
        // schema / nodes / edges çifte yazımı önlemek için ÇIKARILDI.
        // Bu verinin tek otoriser kaynağı: useProjectHistoryStore (namines-projects key'i).
        // Sayfa yenilendiğinde schema, activeProjectId üzerinden loadProject() ile restore edilir.
        projectName: state.projectName,
        dbType: state.dbType,
        naiModel: state.naiModel,
        promptHistory: state.promptHistory,
      }),
    }
  )
);
