import { beforeEach, describe, expect, it, vi } from 'vitest';

/**
 * `localforage` (IndexedDB) Node ortamında yok ve store onu persist katmanı
 * için modül düzeyinde import ediyor. Taklit edilmezse dosyanın import'u
 * patlar — yani testin konusu olmayan bir bağımlılık, testi imkânsız kılar.
 */
vi.mock('localforage', () => ({
  default: {
    getItem: vi.fn().mockResolvedValue(null),
    setItem: vi.fn().mockResolvedValue(undefined),
    removeItem: vi.fn().mockResolvedValue(undefined),
    config: vi.fn(),
    createInstance: vi.fn(() => ({
      getItem: vi.fn().mockResolvedValue(null),
      setItem: vi.fn().mockResolvedValue(undefined),
      removeItem: vi.fn().mockResolvedValue(undefined),
    })),
  },
}));

const { useSchemaStore } = await import('./useSchemaStore');

/**
 * `useSchemaStore` — ürünün ÇEKİRDEK durumu (FE-001 / TD-001 / B-15).
 *
 * Denetim "frontend store'ları test edilmemiş" diyordu ve bu store en ağır
 * mantığı taşıyor: ilişki kurma kuralları, proje adı koruma kararı, geri al.
 * Buradaki sessiz bir gerileme, kullanıcının şemasını bozar — ve şema bu
 * ürünün ürettiği şeyin tamamı.
 */
const column = (id: string, name: string, isPK = false) => ({
  id, name, type: 'int', isPK, isFK: false, isNullable: false,
});

const table = (id: string, name: string, cols: ReturnType<typeof column>[]) => ({
  id, name, columns: cols,
});

const schemaWith = (name = 'Shop') => ({
  name,
  tables: [
    table('t-users', 'users', [column('c-users-id', 'id', true)]),
    table('t-orders', 'orders', [column('c-orders-id', 'id', true), column('c-orders-user', 'user_id')]),
  ],
  relations: [] as unknown[],
});

describe('useSchemaStore — connectColumns kuralları', () => {
  beforeEach(() => {
    useSchemaStore.setState({ schema: null, nodes: [], edges: [], projectName: 'Untitled Schema' } as never);
  });

  it('şema yoksa ilişki kurulmaz', () => {
    const result = useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never);

    expect(result.ok).toBe(false);
    expect(result.reason).toBe('No schema is loaded.');
  });

  it('kolon seçilmemişse açıklayıcı hata döner', () => {
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const result = useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: null, targetHandle: null,
    } as never);

    expect(result.ok).toBe(false);
    expect(result.reason).toContain('source and a target column');
  });

  it('tablo kendisine bağlanamaz', () => {
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const result = useSchemaStore.getState().connectColumns({
      source: 't-users', target: 't-users', sourceHandle: 'c-users-id', targetHandle: 'c-users-id',
    } as never);

    expect(result.ok).toBe(false);
    expect(result.reason).toContain('itself');
  });

  /**
   * FK yalnızca BİRİNCİL ANAHTARI işaret edebilir. Bu kural düşerse üretilen
   * DDL, veritabanının reddedeceği bir yabancı anahtar içerir — ve hata
   * kullanıcıya ancak çalıştırma anında, anlaşılmaz bir motor mesajı olarak
   * döner.
   */
  it('hedef birincil anahtar değilse reddedilir', () => {
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const result = useSchemaStore.getState().connectColumns({
      source: 't-users', target: 't-orders', sourceHandle: 'c-users-id', targetHandle: 'c-orders-user',
    } as never);

    expect(result.ok).toBe(false);
    expect(result.reason).toContain('primary key');
  });

  it('geçerli ilişki kurulur ve kaynak kolon FK olarak işaretlenir', () => {
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const result = useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never);

    expect(result.ok).toBe(true);

    const schema = useSchemaStore.getState().schema!;
    expect(schema.relations).toHaveLength(1);

    const orders = schema.tables.find(t => t.id === 't-orders')!;
    const fkColumn = orders.columns.find(c => c.id === 'c-orders-user')!;
    // Bayrak DDL üretiminin girdisi; kurulmazsa ilişki şemada var ama SQL'de yok.
    expect(fkColumn.isFK).toBe(true);
  });

  it('aynı ilişki ikinci kez eklenmez', () => {
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);
    const connection = {
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never;

    useSchemaStore.getState().connectColumns(connection);
    const second = useSchemaStore.getState().connectColumns(connection);

    expect(second.ok).toBe(false);
    expect(second.reason).toBe('This relation already exists.');
    expect(useSchemaStore.getState().schema!.relations).toHaveLength(1);
  });
});

describe('useSchemaStore — proje adı koruma kararı', () => {
  beforeEach(() => {
    useSchemaStore.setState({ schema: null, nodes: [], edges: [], projectName: 'Untitled Schema' } as never);
  });

  /**
   * Kullanıcı projesine kendi adını verdiyse, bir şema yüklemek onu
   * EZMEMELİ — 40 tablolu bir şablon yükledikten sonra üstte hâlâ eski adın
   * yazması da, kullanıcının koyduğu adın sessizce kaybolması da yanlış.
   * Varsayılan davranış: özel ad korunur.
   */
  it('kullanıcının verdiği özel ad varsayılan olarak korunur', () => {
    useSchemaStore.setState({ projectName: 'Benim Projem' } as never);

    useSchemaStore.getState().loadFromSchema(schemaWith('E-Commerce') as never);

    expect(useSchemaStore.getState().projectName).toBe('Benim Projem');
  });

  /**
   * REGRESYON (bu testi yazarken bulundu): `app/canvas/page.tsx` sıfırdan
   * başlatılan şemaya 'Untitled Schema' adını veriyor, ama bu ad yer tutucu
   * listesinde YOKTU — yani "kullanıcının verdiği özel ad" sayılıyordu ve
   * sonradan yüklenen bir ŞABLONUN adı alınmıyordu. Kullanıcı 40 tablolu
   * şablonu yüklüyor, başlıkta hâlâ 'Untitled Schema' yazıyordu.
   * Düzeltme: ad `PLACEHOLDER_PROJECT_NAMES`'e eklendi.
   */
  it('ad yer tutucuysa şemanın adı alınır', () => {
    useSchemaStore.setState({ projectName: 'Untitled Schema' } as never);

    useSchemaStore.getState().loadFromSchema(schemaWith('E-Commerce') as never);

    expect(useSchemaStore.getState().projectName).toBe('E-Commerce');
  });

  /**
   * `preserveProjectName: false` AÇIKÇA "adı da değiştir" demek — şablon
   * galerisindeki "Replace" bunu kullanıyor.
   */
  it('preserveProjectName false ise özel ad bile değişir', () => {
    useSchemaStore.setState({ projectName: 'Benim Projem' } as never);

    useSchemaStore.getState().loadFromSchema(schemaWith('E-Commerce') as never, undefined, false);

    expect(useSchemaStore.getState().projectName).toBe('E-Commerce');
  });

  /**
   * Argüman MUTATE EDİLMEMELİ: çağıranlar buraya kendilerine ait olmayan
   * nesneler veriyor (kayıtlı proje, ağdan gelen multiplayer nesnesi).
   * Mutasyon o store'ların verisini `set()` dışından bozardı.
   */
  it('verilen şema nesnesi değiştirilmez', () => {
    const incoming = schemaWith('E-Commerce');
    useSchemaStore.setState({ projectName: 'Benim Projem' } as never);

    useSchemaStore.getState().loadFromSchema(incoming as never);

    expect(incoming.name).toBe('E-Commerce');
  });

  it('verilen düğüm konumları korunur', () => {
    useSchemaStore.getState().loadFromSchema(
      schemaWith() as never,
      { 't-users': { x: 123, y: 456 } } as never,
    );

    const node = useSchemaStore.getState().nodes.find(n => n.id === 't-users')!;
    expect(node.position).toEqual({ x: 123, y: 456 });
  });
});

describe('useSchemaStore — geri al / yinele', () => {
  beforeEach(() => {
    useSchemaStore.setState({ schema: null, nodes: [], edges: [], _past: [], _future: [] } as never);
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);
  });

  it('ilişki kurulduktan sonra geri alınabilir', () => {
    expect(useSchemaStore.getState().canUndo()).toBe(false);

    useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never);
    expect(useSchemaStore.getState().schema!.relations).toHaveLength(1);
    expect(useSchemaStore.getState().canUndo()).toBe(true);

    useSchemaStore.getState().undo();

    expect(useSchemaStore.getState().schema!.relations).toHaveLength(0);
  });

  it('geri alınan işlem yinelenebilir', () => {
    useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never);
    useSchemaStore.getState().undo();

    expect(useSchemaStore.getState().canRedo()).toBe(true);
    useSchemaStore.getState().redo();

    expect(useSchemaStore.getState().schema!.relations).toHaveLength(1);
  });
});

describe('useSchemaStore — Namines Flow olayları', () => {
  beforeEach(() => {
    useSchemaStore.setState({ schema: null, nodes: [], edges: [], projectName: 'Untitled Schema' } as never);
  });

  it('addTable "TableAdded" olayını yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('TableAdded', listener);
    useSchemaStore.getState().addTable(100, 100);
    unsubscribe();

    expect(listener).toHaveBeenCalledTimes(1);
    const [event] = listener.mock.calls[0];
    expect(event.type).toBe('TableAdded');
    expect(event.tableName).toBe('Yeni_Tablo_3'); // schemaWith() 2 tablo veriyor
  });

  it('deleteTable "TableDeleted" olayını yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('TableDeleted', listener);
    useSchemaStore.getState().deleteTable('t-orders');
    unsubscribe();

    expect(listener).toHaveBeenCalledWith({ type: 'TableDeleted', tableId: 't-orders', tableName: 'orders' });
  });

  it('şema yokken addTable/deleteTable hiçbir olay yayınlamaz', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('*', listener);

    useSchemaStore.getState().addTable(0, 0);
    useSchemaStore.getState().deleteTable('nope');
    unsubscribe();

    expect(listener).not.toHaveBeenCalled();
  });

  it('updateTable yeni bir kolon eklendiğinde "ColumnAdded" yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('ColumnAdded', listener);

    const ordersTable = useSchemaStore.getState().schema!.tables.find(t => t.id === 't-orders')!;
    useSchemaStore.getState().updateTable({
      ...ordersTable,
      columns: [...ordersTable.columns, column('c-orders-total', 'total')],
    } as never);
    unsubscribe();

    expect(listener).toHaveBeenCalledWith({
      type: 'ColumnAdded', tableId: 't-orders', columnId: 'c-orders-total', columnName: 'total',
    });
  });

  it('updateTable bir kolon kaldırıldığında "ColumnDeleted" yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('ColumnDeleted', listener);

    const ordersTable = useSchemaStore.getState().schema!.tables.find(t => t.id === 't-orders')!;
    useSchemaStore.getState().updateTable({
      ...ordersTable,
      columns: ordersTable.columns.filter(c => c.id !== 'c-orders-user'),
    } as never);
    unsubscribe();

    expect(listener).toHaveBeenCalledWith({
      type: 'ColumnDeleted', tableId: 't-orders', columnId: 'c-orders-user', columnName: 'user_id',
    });
  });

  it('updateTable var olan bir kolonun alanı değiştiğinde "ColumnChanged" yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('ColumnChanged', listener);

    const ordersTable = useSchemaStore.getState().schema!.tables.find(t => t.id === 't-orders')!;
    useSchemaStore.getState().updateTable({
      ...ordersTable,
      columns: ordersTable.columns.map(c => c.id === 'c-orders-user' ? { ...c, isNullable: true } : c),
    } as never);
    unsubscribe();

    expect(listener).toHaveBeenCalledWith({
      type: 'ColumnChanged', tableId: 't-orders', columnId: 'c-orders-user', columnName: 'user_id',
    });
  });

  it('updateTable hiçbir kolon değişmediyse hiçbir kolon olayı yayınlamaz', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('*', listener);

    const ordersTable = useSchemaStore.getState().schema!.tables.find(t => t.id === 't-orders')!;
    useSchemaStore.getState().updateTable({ ...ordersTable, name: 'Orders' } as never); // yalnızca ad değişti
    unsubscribe();

    expect(listener).not.toHaveBeenCalled();
  });

  it('connectColumns başarılı bir ilişkide "RelationAdded" yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('RelationAdded', listener);
    const result = useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never);
    unsubscribe();

    expect(result.ok).toBe(true);
    expect(listener).toHaveBeenCalledTimes(1);
    const [event] = listener.mock.calls[0];
    expect(event.type).toBe('RelationAdded');
    expect(event.sourceTableId).toBe('t-orders');
    expect(event.targetTableId).toBe('t-users');
  });

  it('connectColumns başarısız olduğunda hiçbir olay yayınlamaz', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('*', listener);
    const result = useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-orders-id',
    } as never); // target bir PK değil → reddedilir
    unsubscribe();

    expect(result.ok).toBe(false);
    expect(listener).not.toHaveBeenCalled();
  });

  it('deleteRelation "RelationDeleted" yayınlar', async () => {
    const { naminesFlow } = await import('../lib/naminesFlowEventBus');
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);
    useSchemaStore.getState().connectColumns({
      source: 't-orders', target: 't-users', sourceHandle: 'c-orders-user', targetHandle: 'c-users-id',
    } as never);
    const relationId = useSchemaStore.getState().schema!.relations[0].id;

    const listener = vi.fn();
    const unsubscribe = naminesFlow.on('RelationDeleted', listener);
    useSchemaStore.getState().deleteRelation(relationId);
    unsubscribe();

    expect(listener).toHaveBeenCalledWith({
      type: 'RelationDeleted', relationId, sourceTableId: 't-orders', targetTableId: 't-users',
    });
  });
});

describe('useSchemaStore — Triggers, Stored Procedures & Enums', () => {
  beforeEach(() => {
    useSchemaStore.setState({ schema: null, nodes: [], edges: [], _past: [], _future: [] } as never);
    useSchemaStore.getState().loadFromSchema(schemaWith() as never);
  });

  it('addTrigger / updateTrigger / deleteTrigger ve undo çalışır', () => {
    useSchemaStore.getState().addTrigger({
      id: 'trg_orders_audit',
      tableId: 't-orders',
      timing: 'After',
      event: 'Insert',
      targetEngine: 'PostgreSQL',
      body: 'CREATE TRIGGER trg_orders_audit ...',
    });

    expect(useSchemaStore.getState().schema!.triggers).toHaveLength(1);
    const created = useSchemaStore.getState().schema!.triggers![0];
    useSchemaStore.getState().updateTrigger({ ...created, event: 'Update' });
    expect(useSchemaStore.getState().schema!.triggers![0].event).toBe('Update');

    useSchemaStore.getState().undo();
    expect(useSchemaStore.getState().schema!.triggers![0].event).toBe('Insert');

    useSchemaStore.getState().deleteTrigger('trg_orders_audit');
    expect(useSchemaStore.getState().schema!.triggers).toHaveLength(0);
  });

  it('addStoredProcedure / deleteStoredProcedure ve applyRevision birleştirir', () => {
    useSchemaStore.getState().addStoredProcedure({
      id: 'sp_daily',
      name: 'sp_daily',
      targetEngine: 'PostgreSQL',
      parameters: [{ name: 'p_day', type: 'DATE' }],
      body: 'CREATE PROCEDURE sp_daily() ...',
    });

    expect(useSchemaStore.getState().schema!.storedProcedures).toHaveLength(1);

    useSchemaStore.getState().applyRevision({
      schemaId: 's1',
      name: 'test',
      tables: [],
      relations: [],
      triggers: [
        {
          id: 'trg_ai_1',
          tableId: 't-orders',
          timing: 'After',
          event: 'Insert',
          targetEngine: 'PostgreSQL',
          body: 'CREATE TRIGGER trg_ai_1 ...',
        },
      ],
      storedProcedures: [
        {
          id: 'sp_monthly_revenue',
          name: 'sp_monthly_revenue',
          targetEngine: 'PostgreSQL',
          parameters: [],
          body: 'CREATE PROCEDURE sp_monthly_revenue() ...',
        },
      ],
    } as never);

    expect(useSchemaStore.getState().schema!.triggers).toHaveLength(1);
    expect(useSchemaStore.getState().schema!.storedProcedures).toHaveLength(2);
  });

  it('deleteTable bağlı triggerları temizler', () => {
    useSchemaStore.getState().addTrigger({
      id: 'trg_orders_ins',
      tableId: 't-orders',
      timing: 'After',
      event: 'Insert',
      targetEngine: 'PostgreSQL',
      body: 'CREATE TRIGGER ...',
    });

    useSchemaStore.getState().deleteTable('t-orders');
    expect(useSchemaStore.getState().schema!.triggers).toHaveLength(0);
  });

  it('updateTrigger, deleteTrigger, updateStoredProcedure ve deleteStoredProcedure id değişse bile stableUuid ile eşleşir', () => {
    useSchemaStore.getState().addTrigger({
      id: 'trg_initial',
      stableUuid: 'uuid-trg-stable',
      tableId: 't-orders',
      timing: 'After',
      event: 'Insert',
      targetEngine: 'PostgreSQL',
      body: 'CREATE TRIGGER trg_initial ...',
    });
    useSchemaStore.getState().addStoredProcedure({
      id: 'sp_initial',
      stableUuid: 'uuid-sp-stable',
      name: 'sp_initial',
      targetEngine: 'PostgreSQL',
      parameters: [],
      body: 'CREATE PROCEDURE sp_initial() ...',
    });

    useSchemaStore.getState().updateTrigger({
      id: 'trg_renamed',
      stableUuid: 'uuid-trg-stable',
      tableId: 't-orders',
      timing: 'Before',
      event: 'Update',
      targetEngine: 'PostgreSQL',
      body: 'CREATE TRIGGER trg_renamed ...',
    });
    expect(useSchemaStore.getState().schema!.triggers).toHaveLength(1);
    expect(useSchemaStore.getState().schema!.triggers![0]!.id).toBe('trg_renamed');
    expect(useSchemaStore.getState().schema!.triggers![0]!.timing).toBe('Before');

    useSchemaStore.getState().updateStoredProcedure({
      id: 'sp_renamed',
      stableUuid: 'uuid-sp-stable',
      name: 'sp_renamed',
      targetEngine: 'PostgreSQL',
      parameters: [],
      body: 'CREATE PROCEDURE sp_renamed() ...',
    });
    expect(useSchemaStore.getState().schema!.storedProcedures).toHaveLength(1);
    expect(useSchemaStore.getState().schema!.storedProcedures![0]!.id).toBe('sp_renamed');

    useSchemaStore.getState().deleteTrigger('uuid-trg-stable');
    useSchemaStore.getState().deleteStoredProcedure('uuid-sp-stable');
    expect(useSchemaStore.getState().schema!.triggers).toHaveLength(0);
    expect(useSchemaStore.getState().schema!.storedProcedures).toHaveLength(0);
  });
});

describe('useSchemaStore & api — AI v2.5 Track A/B regresyonları', () => {
  beforeEach(() => {
    useSchemaStore.setState({ schema: null, nodes: [], edges: [], _past: [], _future: [] } as never);
  });

  it('applyRevision replaceFullSchema=true silinen tablo/ilişkiyi kaldırır, kalan nodeların konumunu korur ve geri alınabilir', () => {
    const initial = {
      schemaId: 's1',
      name: 'Commerce',
      tables: [
        table('t-users', 'users', [column('c-users-id', 'id', true)]),
        table('t-orders', 'orders', [column('c-orders-id', 'id', true), { ...column('c-orders-user', 'user_id'), isFK: true }]),
        table('t-legacy', 'legacy_logs', [column('c-legacy-id', 'id', true)]),
      ],
      relations: [
        {
          id: 'rel-orders-users',
          type: 'OneToMany',
          sourceTableId: 't-orders',
          sourceColumnId: 'c-orders-user',
          targetTableId: 't-users',
          targetColumnId: 'c-users-id',
        },
      ],
    };

    useSchemaStore.getState().loadFromSchema(initial as never, {
      't-users': { x: 111, y: 222 },
      't-orders': { x: 333, y: 444 },
      't-legacy': { x: 555, y: 666 },
    });

    // Sunucu L0+L1 revizyonunda legacy_logs tablosunu ve rel-orders-users ilişkisini düşürdü
    useSchemaStore.getState().applyRevision(
      {
        schemaId: 's1',
        name: 'Commerce',
        tables: [
          table('t-users', 'users', [column('c-users-id', 'id', true)]),
          table('t-orders', 'orders', [column('c-orders-id', 'id', true), column('c-orders-user', 'user_id')]),
        ],
        relations: [],
      } as never,
      { replaceFullSchema: true },
    );

    const revised = useSchemaStore.getState();
    expect(revised.schema!.tables.map(t => t.name)).toEqual(['users', 'orders']);
    expect(revised.schema!.relations).toHaveLength(0);
    expect(revised.nodes.find(n => n.id === 't-legacy')).toBeUndefined();
    expect(revised.nodes.find(n => n.id === 't-users')!.position).toEqual({ x: 111, y: 222 });
    expect(revised.nodes.find(n => n.id === 't-orders')!.position).toEqual({ x: 333, y: 444 });

    // Kullanıcı Ctrl+Z ile AI silmesini geri alabilmeli
    expect(revised.canUndo()).toBe(true);
    revised.undo();
    const restored = useSchemaStore.getState();
    expect(restored.schema!.tables.map(t => t.name)).toEqual(['users', 'orders', 'legacy_logs']);
    expect(restored.schema!.relations).toHaveLength(1);
  });

  it('buildGenerateFormData çoklu kaynak alanlarını yalnızca verildiğinde ekler', async () => {
    const { schemaService } = await import('../services/api');

    const minimal = schemaService.buildGenerateFormData('Create shop', 'PostgreSQL', 'nai');
    expect(minimal.get('GithubRepoUrl')).toBeNull();
    expect(minimal.get('CodeFilesJson')).toBeNull();
    expect(minimal.get('ObservedJsonResponsesJson')).toBeNull();

    const rich = schemaService.buildGenerateFormData(
      '',
      'PostgreSQL',
      'nai-pro',
      null,
      undefined,
      undefined,
      true,
      {
        githubRepoUrl: 'https://github.com/acme/shop',
        githubBranch: 'main',
        codeFiles: { 'models/order.ts': 'export interface Order { id: string; }' },
        observedJsonResponses: [{ endpoint: '/api/orders', bodyJson: '{"id":"1","total":42}' }],
      },
    );

    expect(rich.get('Advanced')).toBe('true');
    expect(rich.get('GithubRepoUrl')).toBe('https://github.com/acme/shop');
    expect(rich.get('GithubBranch')).toBe('main');
    expect(rich.get('CodeFilesJson')).toContain('models/order.ts');
    const observed = JSON.parse(String(rich.get('ObservedJsonResponsesJson')));
    expect(observed).toEqual([{ endpoint: '/api/orders', body: '{"id":"1","total":42}' }]);
  });
});
