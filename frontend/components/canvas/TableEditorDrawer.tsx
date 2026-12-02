'use client';

import { useState, useEffect } from 'react';
import * as Dialog from '@radix-ui/react-dialog';
import { X, Plus, Trash2, Key, Link as LinkIcon, AlertTriangle, Check, ChevronDown, ChevronRight, Zap, Lock } from 'lucide-react';
import { useSchemaStore } from '../../store/useSchemaStore';
import { useToastStore } from '../../store/useToastStore';
import { useMultiplayerStore } from '../../store/useMultiplayerStore';
import { useProjectPermission } from '../../hooks/useProjectPermission';
import { SchemaTable, SchemaColumn, SchemaIndex, SchemaTrigger } from '../../types/schema';
import { token, TABLE_SWATCHES } from '../../lib/designTokens';
import { genId } from '../../lib/id';

const COLUMN_TYPES = [
  'INT', 'BIGINT', 'SMALLINT', 'TINYINT',
  'VARCHAR', 'NVARCHAR', 'CHAR', 'TEXT', 'NTEXT',
  'DATETIME', 'DATE', 'TIME', 'TIMESTAMP',
  'DECIMAL', 'FLOAT', 'REAL', 'NUMERIC',
  'BIT', 'BOOLEAN',
  'UNIQUEIDENTIFIER', 'UUID',
  'BLOB', 'BINARY', 'VARBINARY',
  'JSON',
];

// Tablo rengi seçenekleri — desatüre, paletle uyumlu. Saf/parlak tonlar yok.
const TABLE_COLORS = TABLE_SWATCHES;

const inputClass = 'bg-surface-700/60 border border-line rounded-[var(--radius-control)] text-content-primary placeholder:text-content-muted focus:outline-none focus:ring-1 focus:ring-line-strong transition-colors';

export default function TableEditorDrawer() {
  const {
    schema, dbType, selectedTableForEdit, setSelectedTableForEdit,
    saveTableAndTriggers,
  } = useSchemaStore();
  const showToast = useToastStore(state => state.showToast);
  const { canEdit, role } = useProjectPermission();
  const tableLock = useMultiplayerStore(s =>
    selectedTableForEdit ? s.tableLocks[selectedTableForEdit] : undefined,
  );
  const selfConnectionId = useMultiplayerStore(s => s.selfConnectionId);
  const isLockedByOther = !!tableLock && (!selfConnectionId || tableLock.connectionId !== selfConnectionId);
  const isReadOnlyEditor = !canEdit || isLockedByOther;

  const originalTable = schema?.tables.find((t: SchemaTable) => t.id === selectedTableForEdit) ?? null;

  const [draft, setDraft] = useState<SchemaTable | null>(null);
  const [draftTriggers, setDraftTriggers] = useState<SchemaTrigger[]>([]);

  // Aynı anda tek kolonun gelişmiş bölümü açık. Hepsini birden açık tutmak,
  // uzun bir tabloda listeyi taranamaz hâle getirirdi.
  const [expandedColumnId, setExpandedColumnId] = useState<string | null>(null);

  useEffect(() => {
    setDraft(originalTable ? JSON.parse(JSON.stringify(originalTable)) : null);
    const matching = originalTable
      ? (schema?.triggers ?? []).filter(tr => tr.tableId === originalTable.id || tr.tableId === originalTable.name)
      : [];
    setDraftTriggers(JSON.parse(JSON.stringify(matching)));
  }, [selectedTableForEdit]); // eslint-disable-line react-hooks/exhaustive-deps

  const isOpen = !!selectedTableForEdit && !!draft;

  /**
   * Değişiklikleri ATMADAN kapat.
   * Drawer'ın açık bir "Save Changes" butonu var; kapatma yollarının sessizce
   * kaydetmesi "Cancel" etiketiyle çelişir ve kullanıcı iptal ettiğini sanırken
   * değişiklikleri commit eder. Kaydetmek yalnızca handleSave'in işi.
   */
  const handleClose = () => {
    setSelectedTableForEdit(null);
  };

  const handleTableNameChange = (name: string) => {
    if (!draft) return;
    setDraft({ ...draft, name });
  };

  const handleColumnChange = <K extends keyof SchemaColumn>(
    colId: string, field: K, value: SchemaColumn[K]
  ) => {
    if (!draft) return;
    setDraft({
      ...draft,
      columns: draft.columns.map((c: SchemaColumn) => c.id === colId ? { ...c, [field]: value } : c),
    });
  };

  const handleAddColumn = () => {
    if (!draft) return;

    // İsim mevcut kolonlara göre benzersiz olmalı. Sayaç olarak columns.length
    // kullanmak yetmez: bir kolon silindiğinde uzunluk geri düşer ve üretilen ad
    // hâlâ duran bir kolonla çakışır (ör. column_4 iki kez).
    const existingNames = new Set(draft.columns.map((c: SchemaColumn) => c.name.toLowerCase()));
    let suffix = draft.columns.length + 1;
    while (existingNames.has(`column_${suffix}`.toLowerCase())) suffix++;

    const newCol: SchemaColumn = {
      id: genId(),
      name: `column_${suffix}`,
      type: 'VARCHAR',
      length: 255,
      isPK: false,
      isFK: false,
      isNullable: true,
      defaultValue: null,
      // Diğer tüm kolon üretim yollarında olduğu gibi: schemaDiff kimliği
      // önce stableUuid üzerinden eşler; bu alan yoksa diff isim/id'ye düşer.
      stableUuid: genId(),
    };
    setDraft({ ...draft, columns: [...draft.columns, newCol] });
  };

  const handleDeleteColumn = (colId: string) => {
    if (!draft) return;
    setDraft({ ...draft, columns: draft.columns.filter((c: SchemaColumn) => c.id !== colId) });
  };

  // ── Index yönetimi ────────────────────────────────────────────────────────
  // Index'ler Faz 1'de modelde hiç yoktu. FK kolonunda index olmaması üretimdeki
  // en yaygın performans hatasıdır — bu yüzden eksik olanlar için uyarı gösteriyoruz.

  const handleAddIndex = () => {
    if (!draft) return;
    const firstCol = draft.columns[0];
    if (!firstCol) {
      showToast('Add at least one column before adding an index.', 'error');
      return;
    }
    const newIndex: SchemaIndex = {
      id: `ix_${Date.now()}`,
      columns: [{ columnId: firstCol.id }],
      isUnique: false,
    };
    setDraft({ ...draft, indexes: [...(draft.indexes ?? []), newIndex] });
  };

  const handleIndexChange = <K extends keyof SchemaIndex>(
    indexId: string,
    field: K,
    value: SchemaIndex[K]
  ) => {
    if (!draft) return;
    setDraft({
      ...draft,
      indexes: (draft.indexes ?? []).map(ix =>
        ix.id === indexId ? { ...ix, [field]: value } : ix
      ),
    });
  };

  const handleToggleIndexColumn = (indexId: string, columnId: string) => {
    if (!draft) return;
    setDraft({
      ...draft,
      indexes: (draft.indexes ?? []).map(ix => {
        if (ix.id !== indexId) return ix;
        const exists = ix.columns.some(c => c.columnId === columnId);
        return {
          ...ix,
          columns: exists
            ? ix.columns.filter(c => c.columnId !== columnId)
            : [...ix.columns, { columnId }],
        };
      }),
    });
  };

  const handleDeleteIndex = (indexId: string) => {
    if (!draft) return;
    setDraft({ ...draft, indexes: (draft.indexes ?? []).filter(ix => ix.id !== indexId) });
  };

  /**
   * FK olarak işaretli ama index'i olmayan kolonlar.
   * Bunlar sorgu planında tam tablo taramasına yol açar.
   */
  const unindexedFkColumns = draft
    ? draft.columns.filter(
        c => c.isFK && !(draft.indexes ?? []).some(ix => ix.columns[0]?.columnId === c.id)
      )
    : [];

  const handleAddMissingFkIndexes = () => {
    if (!draft) return;
    const added: SchemaIndex[] = unindexedFkColumns.map((c, i) => ({
      id: `ix_fk_${Date.now()}_${i}`,
      columns: [{ columnId: c.id }],
      isUnique: false,
    }));
    setDraft({ ...draft, indexes: [...(draft.indexes ?? []), ...added] });
    showToast(`Added ${added.length} foreign key index${added.length === 1 ? '' : 'es'}.`, 'success');
  };

  const handleAddTableTrigger = () => {
    if (!draft) return;
    const count = draftTriggers.length + 1;
    const trg: SchemaTrigger = {
      id: `trg_${draft.name.toLowerCase().replace(/[^a-z0-9_]/g, '_')}_${count}`,
      stableUuid: genId(),
      tableId: draft.id,
      timing: 'After',
      event: 'Insert',
      targetEngine: dbType,
      body: `-- ${dbType} trigger on ${draft.name}\nCREATE OR REPLACE FUNCTION fn_${draft.name.toLowerCase()}_audit() RETURNS TRIGGER AS $$\nBEGIN\n  RETURN NEW;\nEND;\n$$ LANGUAGE plpgsql;`,
    };
    setDraftTriggers(prev => [...prev, trg]);
  };

  const handleUpdateDraftTrigger = (updated: SchemaTrigger) => {
    setDraftTriggers(prev =>
      prev.map(tr =>
        (updated.stableUuid && tr.stableUuid === updated.stableUuid) || (!updated.stableUuid && tr.id === updated.id)
          ? updated
          : tr
      )
    );
  };

  const handleDeleteDraftTrigger = (trg: SchemaTrigger) => {
    setDraftTriggers(prev =>
      prev.filter(item =>
        trg.stableUuid ? item.stableUuid !== trg.stableUuid : item.id !== trg.id
      )
    );
  };

  /**
   * Kaydetmeden önce doğrula. Bu kontroller olmadan geçersiz bir tablo sessizce
   * şemaya girer ve hata ancak DDL derlemesinde ortaya çıkar.
   */
  const validate = (t: SchemaTable): string | null => {
    if (!t.name.trim()) return 'Table name cannot be empty.';

    if (t.columns.length === 0) return 'A table must have at least one column.';

    const emptyCol = t.columns.find(c => !c.name.trim());
    if (emptyCol) return 'Column name cannot be empty.';

    const seen = new Set<string>();
    for (const c of t.columns) {
      const key = c.name.trim().toLowerCase();
      if (seen.has(key)) return `Column '${c.name}' is defined more than once. Column names must be unique.`;
      seen.add(key);
    }

    if (!t.columns.some(c => c.isPK)) return 'A table must have at least one primary key (PK).';

    // Index doğrulaması — kolonsuz index geçersiz SQL üretir.
    const emptyIndex = (t.indexes ?? []).find(ix => ix.columns.length === 0);
    if (emptyIndex) return 'Every index must contain at least one column.';

    // Aynı kolon setine sahip yinelenen index'ler disk ve yazma maliyeti üretir.
    const indexKeys = new Set<string>();
    for (const ix of t.indexes ?? []) {
      const key = ix.columns.map(c => c.columnId).join(',') + (ix.isUnique ? ':u' : '');
      if (indexKeys.has(key)) return 'Multiple indexes share the same column set.';
      indexKeys.add(key);
    }

    return null;
  };

  const handleSave = () => {
    if (!draft) return;
    if (isReadOnlyEditor) {
      showToast(
        isLockedByOther
          ? `This table is currently being edited by ${tableLock!.userName}.`
          : `You have ${role} (read-only) access to this project.`,
        'warning',
      );
      return;
    }

    const error = validate(draft);
    if (error) {
      showToast(error, 'error');
      return;
    }

    saveTableAndTriggers(draft, draftTriggers, originalTable?.name);
    setSelectedTableForEdit(null);
  };

  return (
    <Dialog.Root open={isOpen} onOpenChange={(open) => { if (!open) handleClose(); }}>
      <Dialog.Portal>
        <Dialog.Overlay className="fixed inset-0 bg-scrim/60 backdrop-blur-sm z-drawer-backdrop data-[state=open]:animate-in data-[state=closed]:animate-out data-[state=closed]:fade-out-0 data-[state=open]:fade-in-0" />

        <Dialog.Content
          className="fixed top-0 right-0 h-full w-[400px] max-w-[92vw] bg-surface-800 border-l border-line-strong shadow-2xl z-drawer flex flex-col data-[state=open]:animate-in data-[state=closed]:animate-out data-[state=closed]:slide-out-to-right-full data-[state=open]:slide-in-from-right-full duration-250 ease-[cubic-bezier(0.16,1,0.3,1)]"
          onInteractOutside={handleClose}
          onEscapeKeyDown={handleClose}
        >
          <Dialog.Description className="sr-only">
            Edit the table structure
          </Dialog.Description>

          {/* Header */}
          <div className="px-5 py-3.5 border-b border-line shrink-0 flex items-center justify-between">
            <div>
              <Dialog.Title className="text-sm font-bold text-content-primary">
                Edit Table
              </Dialog.Title>
              <p className="text-xs text-content-muted mt-0.5">
                {draft?.columns.length ?? 0} column{draft?.columns.length !== 1 ? 's' : ''}
              </p>
            </div>
            <Dialog.Close asChild>
              <button className="p-1.5 text-content-muted hover:text-content-primary hover:bg-surface-700/60 rounded-[var(--radius-control)] transition-colors cursor-pointer" aria-label="Close">
                <X className="w-4 h-4" />
              </button>
            </Dialog.Close>
          </div>

          {/* Body */}
          {draft && (
            <div className="flex-1 overflow-y-auto px-5 py-5 flex flex-col gap-5">
              {isReadOnlyEditor && (
                <div className="flex items-start gap-2 p-2.5 rounded-[var(--radius-control)] bg-warning-subtle border border-warning/30 text-warning-text text-xs">
                  <Lock className="w-4 h-4 shrink-0 mt-0.5" />
                  <span>
                    {isLockedByOther
                      ? `Locked by ${tableLock!.userName}. Close and retry once they finish editing.`
                      : `Read-only (${role} role) — editing is disabled on this project.`}
                  </span>
                </div>
              )}
              {/* Table Name */}
              <div className="flex flex-col gap-1.5">
                <label className="text-[10px] font-bold tracking-wider text-content-subtle uppercase">Table Name</label>
                <input
                  aria-label="Table Name"
                  value={draft.name}
                  onChange={e => handleTableNameChange(e.target.value)}
                  className={`w-full px-3 py-2.5 text-sm ${inputClass}`}
                  placeholder="e.g. users"
                  spellCheck={false}
                />
              </div>

              {/* Table Color */}
              <div className="flex flex-col gap-1.5">
                <label className="text-[10px] font-bold tracking-wider text-content-subtle uppercase">Table Color</label>
                <div className="flex items-center gap-2 flex-wrap">
                  {TABLE_COLORS.map((color) => (
                    <button
                      key={color ?? 'default'}
                      type="button"
                      onClick={() => setDraft({ ...draft, color })}
                      title={color ?? 'Default'}
                      className={`w-6 h-6 rounded-full border transition-all cursor-pointer flex items-center justify-center ${
                        draft.color === color ? 'border-content-primary' : 'border-transparent hover:border-content-primary/40'
                      }`}
                      style={{ backgroundColor: color ?? token('--color-line-solid-strong') }}
                    >
                      {draft.color === color && <Check className="w-3 h-3 text-content-primary" />}
                    </button>
                  ))}
                </div>
              </div>

              {/* Columns */}
              <div className="flex flex-col gap-2">
                <div className="flex items-center justify-between border-b border-line pb-2">
                  <span className="text-[10px] font-bold tracking-wider text-content-subtle uppercase">Columns</span>
                  <button
                    onClick={handleAddColumn}
                    className="flex items-center gap-1 px-2.5 py-1 text-[11px] font-semibold text-content-primary bg-surface-700 hover:bg-surface-600 border border-line-strong rounded-[var(--radius-control)] transition-all cursor-pointer"
                  >
                    <Plus className="w-3 h-3" />
                    <span>Add</span>
                  </button>
                </div>

                <div className="flex flex-col gap-1.5">
                  {draft.columns.map((col) => (
                    <div key={col.id} className="flex flex-col">
                    <div className="group flex items-center gap-1.5 p-2 bg-surface-700 border border-line rounded-[var(--radius-control)] hover:border-line-strong transition-all">
                      {/* Gelişmiş alanlar KAPALI başlıyor. Beş alanı daha satır içine
                          koymak, kolon listesini taranamaz hâle getirirdi; günlük
                          kullanımda gerekmeyen ayarları isteyen açar. */}
                      <button
                        onClick={() => setExpandedColumnId(expandedColumnId === col.id ? null : col.id)}
                        aria-expanded={expandedColumnId === col.id}
                        aria-label={expandedColumnId === col.id ? 'Hide advanced options' : 'Show advanced options'}
                        title="Advanced"
                        className="flex-shrink-0 p-0.5 text-content-subtle hover:text-content-primary transition-colors"
                      >
                        {expandedColumnId === col.id
                          ? <ChevronDown className="w-3.5 h-3.5" />
                          : <ChevronRight className="w-3.5 h-3.5" />}
                      </button>

                      <div className="flex-shrink-0 w-4 flex justify-center">
                        {col.isPK && <Key className="w-3.5 h-3.5 text-content-primary" />}
                        {col.isFK && !col.isPK && <LinkIcon className="w-3.5 h-3.5 text-content-muted" />}
                        {!col.isPK && !col.isFK && <div className="w-3.5 h-3.5" />}
                      </div>

                      <input
                        aria-label="Column name"
                        value={col.name}
                        onChange={e => handleColumnChange(col.id, 'name', e.target.value)}
                        className={`flex-1 min-w-0 px-2 py-1.5 text-xs font-mono ${inputClass}`}
                        placeholder="column_name"
                        spellCheck={false}
                      />

                      <select
                        aria-label={`${col.name || 'Column'} data type`}
                        value={col.type}
                        onChange={e => handleColumnChange(col.id, 'type', e.target.value)}
                        className={`w-20 sm:w-28 flex-shrink-0 pl-2 pr-6 py-1 text-[11px] appearance-none cursor-pointer ${inputClass}`}
                      >
                        {COLUMN_TYPES.map(t => (
                          <option key={t} value={t}>{t}</option>
                        ))}
                      </select>

                      <div className="flex flex-col gap-1 shrink-0 px-0.5">
                        <label className="flex items-center gap-1 cursor-pointer group/chk">
                          <div className="relative flex items-center justify-center">
                            {/* Son PK'nın işareti kaldırılamaz: tablo anahtarsız kalır ve
                                onu hedefleyen ilişkiler anahtar olmayan bir kolona FK
                                üretir. Delete butonu zaten aynı kuralı uyguluyor. */}
                            <input
                              type="checkbox"
                              checked={col.isPK}
                              disabled={col.isPK && draft.columns.filter((c: SchemaColumn) => c.isPK).length <= 1}
                              onChange={e => handleColumnChange(col.id, 'isPK', e.target.checked)}
                              className="peer sr-only disabled:cursor-not-allowed"
                            />
                            <div className="w-3 h-3 border border-line-strong rounded-[var(--radius-control)] bg-surface-600 peer-checked:bg-accent-hover peer-checked:border-line-subtle transition-colors" />
                            <svg className="absolute w-2 h-2 text-accent-on opacity-0 peer-checked:opacity-100 pointer-events-none" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="4"><path d="M5 13l4 4L19 7"/></svg>
                          </div>
                          <span className="text-micro font-medium text-content-subtle group-hover/chk:text-content-primary">PK</span>
                        </label>
                        <label className="flex items-center gap-1 cursor-pointer group/chk">
                          <div className="relative flex items-center justify-center">
                            <input
                              type="checkbox"
                              checked={col.isNullable}
                              onChange={e => handleColumnChange(col.id, 'isNullable', e.target.checked)}
                              className="peer sr-only"
                            />
                            <div className="w-3 h-3 border border-line-strong rounded-[var(--radius-control)] bg-surface-600 peer-checked:bg-accent-hover peer-checked:border-line-subtle transition-colors" />
                            <svg className="absolute w-2 h-2 text-accent-on opacity-0 peer-checked:opacity-100 pointer-events-none" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="4"><path d="M5 13l4 4L19 7"/></svg>
                          </div>
                          <span className="text-micro font-medium text-content-subtle group-hover/chk:text-content-primary">Null</span>
                        </label>
                      </div>

                      <button
                        onClick={() => handleDeleteColumn(col.id)}
                        disabled={col.isPK && draft.columns.filter((c: SchemaColumn) => c.isPK).length <= 1}
                        className="p-1 text-content-subtle hover:text-danger-text hover:bg-danger-subtle rounded-[var(--radius-control)] opacity-100 sm:opacity-0 sm:group-hover:opacity-100 transition-all disabled:opacity-30 disabled:hover:bg-transparent disabled:hover:text-content-subtle shrink-0"
                        title="Delete column"
                        aria-label="Delete column"
                      >
                        <Trash2 className="w-3.5 h-3.5" />
                      </button>
                    </div>

                    {expandedColumnId === col.id && (
                      <div className="mt-1 ml-4 sm:ml-6 p-2.5 bg-surface-800 border border-line rounded-[var(--radius-control)] flex flex-col gap-2.5">
                        <div className="grid grid-cols-1 sm:grid-cols-2 gap-2.5">
                          <div className="flex flex-col gap-1">
                            <label htmlFor={`identity-${col.id}`} className="text-micro font-bold tracking-wider text-content-subtle uppercase">
                              Value assigned by
                            </label>
                            {/* Üç durumlu: "söylenmedi" ile "hayır" farklı şeyler.
                                Dışarıdan gelen bir sipariş numarası tamsayı anahtar
                                olabilir ve veritabanının onu ezmesi veri kaybıdır. */}
                            <select
                              id={`identity-${col.id}`}
                              value={col.identity === true ? 'db' : col.identity === false ? 'me' : 'auto'}
                              onChange={e => handleColumnChange(
                                col.id, 'identity',
                                e.target.value === 'auto' ? null : e.target.value === 'db')}
                              className={`${inputClass} px-2 py-1 text-[11px]`}
                            >
                              <option value="auto">Decide automatically</option>
                              <option value="db">The database</option>
                              <option value="me">I assign it myself</option>
                            </select>
                          </div>

                          <div className="flex flex-col gap-1">
                            <label htmlFor={`enum-${col.id}`} className="text-micro font-bold tracking-wider text-content-subtle uppercase">
                              Enum type
                            </label>
                            <select
                              id={`enum-${col.id}`}
                              value={col.enumRef ?? ''}
                              onChange={e => handleColumnChange(col.id, 'enumRef', e.target.value || null)}
                              disabled={(schema?.enums?.length ?? 0) === 0}
                              aria-describedby={(schema?.enums?.length ?? 0) === 0 ? `enum-help-${col.id}` : undefined}
                              className={`${inputClass} px-2 py-1 text-[11px] disabled:opacity-50`}
                            >
                              <option value="">None</option>
                              {(schema?.enums ?? []).map(e => (
                                <option key={e.id} value={e.name}>{e.name}</option>
                              ))}
                            </select>
                            {(schema?.enums?.length ?? 0) === 0 && (
                              <div id={`enum-help-${col.id}`} className="text-micro text-content-subtle leading-snug space-y-1">
                                <p>No enums in this schema yet.</p>
                                <button
                                  type="button"
                                  onClick={() => {
                                    setSelectedTableForEdit(null);
                                    window.dispatchEvent(new CustomEvent('namines:open-programmability', { detail: { tab: 'enums' } }));
                                  }}
                                  className="text-accent-text hover:text-content-primary underline underline-offset-2 cursor-pointer"
                                >
                                  Create one in Routines &amp; Enums
                                </button>
                              </div>
                            )}
                          </div>
                        </div>

                        <div className="flex flex-col gap-1">
                          <label htmlFor={`generated-${col.id}`} className="text-micro font-bold tracking-wider text-content-subtle uppercase">
                            Computed from
                          </label>
                          <input
                            id={`generated-${col.id}`}
                            value={col.generated ?? ''}
                            onChange={e => handleColumnChange(col.id, 'generated', e.target.value || null)}
                            placeholder="quantity * unit_price"
                            className={`${inputClass} px-2 py-1 text-[11px] font-mono`}
                          />
                        </div>

                        <div className="grid grid-cols-1 sm:grid-cols-2 gap-2.5 items-end">
                          <div className="flex flex-col gap-1">
                            <label htmlFor={`collation-${col.id}`} className="text-micro font-bold tracking-wider text-content-subtle uppercase">
                              Collation
                            </label>
                            <input
                              id={`collation-${col.id}`}
                              value={col.collation ?? ''}
                              onChange={e => handleColumnChange(col.id, 'collation', e.target.value || null)}
                              placeholder="tr-TR-x-icu"
                              className={`${inputClass} px-2 py-1 text-[11px] font-mono`}
                            />
                          </div>

                          <label className="flex items-center gap-1.5 cursor-pointer group/chk pb-1">
                            <div className="relative flex items-center justify-center">
                              <input
                                type="checkbox"
                                checked={col.isArray ?? false}
                                onChange={e => handleColumnChange(col.id, 'isArray', e.target.checked)}
                                className="peer sr-only"
                              />
                              <div className="w-3 h-3 border border-line-strong rounded-[var(--radius-control)] bg-surface-600 peer-checked:bg-accent-hover peer-checked:border-line-subtle transition-colors" />
                              <svg className="absolute w-2 h-2 text-content-primary opacity-0 peer-checked:opacity-100 pointer-events-none" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="4"><path d="M5 13l4 4L19 7"/></svg>
                            </div>
                            <span className="text-[10px] font-medium text-content-subtle group-hover/chk:text-content-primary">
                              Array (PostgreSQL only)
                            </span>
                          </label>
                        </div>

                        {/* Renk TEK BAŞINA anlam taşımıyor: ikon ve metinle birlikte. */}
                        {col.isArray && (
                          <p className="flex items-start gap-1.5 text-[10px] text-content-secondary leading-snug">
                            <AlertTriangle className="w-3 h-3 mt-px shrink-0" aria-hidden="true" />
                            <span>Compiling to any engine other than PostgreSQL will be refused — dropping the array would change what the column means.</span>
                          </p>
                        )}
                      </div>
                    )}
                    </div>
                  ))}

                  {draft.columns.length === 0 && (
                    <div className="flex flex-col items-center justify-center py-8 border border-dashed border-line-strong rounded-[var(--radius-control)]">
                      <p className="text-xs text-content-subtle">No columns added yet.</p>
                      <button
                        onClick={handleAddColumn}
                        className="mt-2 text-[11px] text-content-primary hover:text-content-primary transition-colors"
                      >
                        Add the first column
                      </button>
                    </div>
                  )}
                </div>
              </div>

              {/* ── Index'ler ────────────────────────────────────────────── */}
              <div>
                <div className="flex items-center justify-between mb-2.5">
                  <div>
                    <h3 className="text-xs font-semibold text-content-primary">Indexes</h3>
                    <p className="text-[10px] text-content-subtle mt-0.5">
                      For query performance. An index on FK columns is recommended.
                    </p>
                  </div>
                  <button
                    onClick={handleAddIndex}
                    className={`text-[11px] px-2 py-1.5 rounded-[var(--radius-control)] flex items-center gap-1 ${inputClass} hover:border-line-strong text-content-primary cursor-pointer`}
                  >
                    <Plus className="w-3 h-3" />
                    Add index
                  </button>
                </div>

                {unindexedFkColumns.length > 0 && (
                  <div className="mb-2.5 flex items-start gap-2 p-2.5 rounded-[var(--radius-control)] bg-surface-600 border border-line-strong">
                    <AlertTriangle className="w-3.5 h-3.5 text-content-secondary shrink-0 mt-0.5" />
                    <div className="flex-1 min-w-0">
                      <p className="text-[11px] text-content-secondary">
                        Foreign key {unindexedFkColumns.length > 1 ? 'columns' : 'column'}{' '}
                        {unindexedFkColumns.map(c => c.name).join(', ')}{' '}
                        {unindexedFkColumns.length > 1 ? 'have' : 'has'} no index.
                        This leads to a full table scan in the query plan.
                      </p>
                      <button
                        onClick={handleAddMissingFkIndexes}
                        className="mt-1.5 text-[11px] text-accent-text hover:text-content-primary underline underline-offset-2"
                      >
                        Add the missing indexes
                      </button>
                    </div>
                  </div>
                )}

                <div className="space-y-2">
                  {(draft.indexes ?? []).map(ix => (
                    <div
                      key={ix.id}
                      className="p-2.5 rounded-[var(--radius-control)] bg-surface-700 border border-line"
                    >
                      <div className="flex items-center gap-1.5 mb-2">
                        <input
                          aria-label="Index name"
                          value={ix.name ?? ''}
                          onChange={e => handleIndexChange(ix.id, 'name', e.target.value)}
                          placeholder="(name is derived automatically)"
                          className={`flex-1 min-w-0 px-2 py-1 text-xs font-mono ${inputClass}`}
                        />
                        <label className="flex items-center gap-1.5 text-[10px] text-content-muted shrink-0 cursor-pointer">
                          <input
                            type="checkbox"
                            checked={!!ix.isUnique}
                            onChange={e => handleIndexChange(ix.id, 'isUnique', e.target.checked)}
                            className="accent-accent-hover"
                          />
                          UNIQUE
                        </label>
                        <button
                          onClick={() => handleDeleteIndex(ix.id)}
                          aria-label="Delete index"
                          className="p-1 rounded-[var(--radius-control)] text-content-subtle hover:text-danger-text hover:bg-danger-subtle transition-colors shrink-0"
                        >
                          <Trash2 className="w-3.5 h-3.5" />
                        </button>
                      </div>

                      <div className="flex flex-wrap gap-1.5">
                        {draft.columns.map(col => {
                          const selected = ix.columns.some(c => c.columnId === col.id);
                          return (
                            <button
                              key={col.id}
                              onClick={() => handleToggleIndexColumn(ix.id, col.id)}
                              className={`px-2 py-0.5 rounded-[var(--radius-control)] text-[10px] font-mono border transition-colors cursor-pointer ${
                                selected
                                  ? 'bg-surface-600 border-line-subtle text-content-primary font-semibold'
                                  : 'bg-surface-800 border-line text-content-subtle hover:text-content-primary hover:border-line-strong'
                              }`}
                            >
                              {col.name || '(unnamed)'}
                            </button>
                          );
                        })}
                      </div>

                      <input
                        aria-label="Partial index condition"
                        value={ix.where ?? ''}
                        onChange={e => handleIndexChange(ix.id, 'where', e.target.value)}
                        placeholder="Partial index condition — e.g. DeletedAt IS NULL"
                        className={`mt-2 w-full px-2 py-1 text-[10px] font-mono ${inputClass}`}
                      />
                    </div>
                  ))}

                  {(draft.indexes ?? []).length === 0 && unindexedFkColumns.length === 0 && (
                    <p className="text-[11px] text-content-subtle py-1">No indexes defined yet.</p>
                  )}
                </div>
              </div>

              {/* ── Triggers ──────────────────────────────────────────────── */}
              <div className="pt-2 border-t border-line">
                <div className="flex items-center justify-between mb-2.5">
                  <div>
                    <h3 className="text-xs font-semibold text-content-primary flex items-center gap-1.5">
                      <Zap className="w-3.5 h-3.5 text-accent-text" />
                      <span>Table Triggers ({draftTriggers.length})</span>
                    </h3>
                    <p className="text-micro text-content-subtle mt-0.5">
                      Event hooks compiled for {dbType}.
                    </p>
                  </div>
                  <button
                    type="button"
                    onClick={handleAddTableTrigger}
                    className={`text-micro px-2 py-1.5 rounded-[var(--radius-control)] flex items-center gap-1 ${inputClass} hover:border-line-strong text-content-primary cursor-pointer`}
                  >
                    <Plus className="w-3 h-3" />
                    Add trigger
                  </button>
                </div>

                {draftTriggers.length === 0 ? (
                  <p className="text-micro text-content-subtle py-1">
                    No triggers attached to {draft.name}.
                  </p>
                ) : (
                  <div className="space-y-2">
                    {draftTriggers.map(trg => (
                      <div key={trg.stableUuid ?? trg.id} className="p-2.5 rounded-[var(--radius-control)] bg-surface-700 border border-line space-y-2">
                        <div className="flex items-center gap-1.5">
                          <span className="text-xs font-mono font-semibold text-content-primary truncate flex-1">{trg.id}</span>
                          <select
                            aria-label={`Timing for ${trg.id}`}
                            value={trg.timing}
                            onChange={e => handleUpdateDraftTrigger({ ...trg, timing: e.target.value as 'Before' | 'After' | 'InsteadOf' })}
                            className={`px-1.5 py-0.5 text-micro font-mono ${inputClass}`}
                          >
                            <option value="Before">BEFORE</option>
                            <option value="After">AFTER</option>
                            <option value="InsteadOf">INSTEAD OF</option>
                          </select>
                          <select
                            aria-label={`Event for ${trg.id}`}
                            value={trg.event}
                            onChange={e => handleUpdateDraftTrigger({ ...trg, event: e.target.value as 'Insert' | 'Update' | 'Delete' })}
                            className={`px-1.5 py-0.5 text-micro font-mono ${inputClass}`}
                          >
                            <option value="Insert">INSERT</option>
                            <option value="Update">UPDATE</option>
                            <option value="Delete">DELETE</option>
                          </select>
                          <button
                            type="button"
                            onClick={() => handleDeleteDraftTrigger(trg)}
                            aria-label={`Delete trigger ${trg.id}`}
                            className="p-1 rounded-[var(--radius-control)] text-content-subtle hover:text-danger-text hover:bg-danger-subtle transition-colors cursor-pointer"
                          >
                            <Trash2 className="w-3.5 h-3.5" />
                          </button>
                        </div>
                        <textarea
                          aria-label={`SQL body for ${trg.id}`}
                          rows={3}
                          value={trg.body}
                          onChange={e => handleUpdateDraftTrigger({ ...trg, body: e.target.value })}
                          className={`w-full px-2 py-1.5 text-micro font-mono ${inputClass} resize-y`}
                        />
                      </div>
                    ))}
                  </div>
                )}
              </div>
            </div>
          )}

          {/* Footer */}
          <div className="p-4 border-t border-line bg-surface-800 shrink-0 flex items-center justify-end gap-2">
            <button
              onClick={handleClose}
              className="px-4 py-2 text-xs font-semibold text-content-secondary hover:text-content-primary hover:bg-surface-700/60 rounded-[var(--radius-control)] border border-line transition-colors cursor-pointer"
            >
              Cancel
            </button>
            <button
              onClick={handleSave}
              disabled={isReadOnlyEditor}
              className="px-4 py-2 text-xs font-semibold text-surface-900 bg-content-primary hover:bg-content-primary-hover disabled:opacity-40 disabled:cursor-not-allowed rounded-[var(--radius-control)] transition-all shadow-sm flex items-center gap-2 cursor-pointer"
            >
              <span>Save Changes</span>
            </button>
          </div>
        </Dialog.Content>
      </Dialog.Portal>
    </Dialog.Root>
  );
}
