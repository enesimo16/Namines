import { create } from 'zustand';
import { persist, createJSONStorage } from 'zustand/middleware';
import localforage from 'localforage';
import { ProjectSnapshot, ActiveSandbox, Branch } from '../types/project';
import { DatabaseSchema } from '../types/schema';
import { DbType, useSchemaStore } from './useSchemaStore';
import { Node } from '@xyflow/react';
import { useAuthStore } from './useAuthStore';
import { useToastStore } from './useToastStore';
import { authService } from '../services/api';

/**
 * Bulut/backend'den gelen bir şema JSON'unu geçerli bir `DatabaseSchema`'ya
 * normalize eder — `tables`/`relations` her zaman dizi olmalı (bkz.
 * `DatabaseSchema` tipi, `types/schema.ts`), ama backend tarafında BOŞ bir
 * proje `SchemaJson = "{}"` ile tohumlanabiliyor (ör. DevSandboxSeeder).
 * Normalize edilmeden geçen `{}`, canvas'ta `schema.tables.length` gibi
 * erişimlerde `TypeError` ile çöküyordu — bu, dış kaynaktan gelen verinin
 * TANIMLI SINIRDA doğrulanması gereken tam da o nokta.
 */
function normalizeSchema(raw: unknown, fallbackName: string): DatabaseSchema {
  const obj = (raw && typeof raw === 'object') ? raw as Partial<DatabaseSchema> : {};
  return {
    schemaId: obj.schemaId ?? '',
    name: obj.name ?? fallbackName,
    tables: Array.isArray(obj.tables) ? obj.tables : [],
    relations: Array.isArray(obj.relations) ? obj.relations : [],
    enums: obj.enums,
    triggers: obj.triggers,
    storedProcedures: obj.storedProcedures,
    cloudProvider: obj.cloudProvider,
    includeBiModule: obj.includeBiModule,
  };
}

// ── localforage instance (IndexedDB) ──────────────────────────────────────────
const naminesStore = localforage.createInstance({
  name: 'namines-v2',
  storeName: 'projects',
  description: 'Namines project history (IndexedDB)',
});

/**
 * Zustand persist için localforage tabanlı custom storage adapter.
 * Schema ve node pozisyonları gibi büyük JSON objelerini
 * localStorage sınırını (5MB) aşmadan IndexedDB'de saklar.
 */
const localforageStorage = createJSONStorage<ProjectHistoryState>(() => ({
  getItem: async (name) => {
    const value = await naminesStore.getItem<string>(name);
    return value ?? null;           // undefined → null (zustand uyumluluğu)
  },
  setItem: async (name, value) => {
    await naminesStore.setItem(name, value);
  },
  removeItem: async (name) => {
    await naminesStore.removeItem(name);
  },
}));

// ── UUID üretici (crypto API) ─────────────────────────────────────────────────
const generateId = (): string =>
  typeof crypto !== 'undefined' && crypto.randomUUID
    ? crypto.randomUUID()
    : Math.random().toString(36).slice(2) + Date.now().toString(36);

// ── State tipi ─────────────────────────────────────────────────────────────────
interface ProjectHistoryState {
  projects: ProjectSnapshot[];
  activeProjectId: string | null;

  /** Mevcut şemayı ve node pozisyonlarını IndexedDB'ye kaydeder/günceller. */
  saveCurrentProject: (
    schema: DatabaseSchema,
    nodes: Node[],
    projectName: string,
    dbType: DbType
  ) => void;

  /** ID'ye göre proje snapshot'ını döndürür. */
  loadProject: (id: string) => ProjectSnapshot | undefined;

  /** Proje siler. */
  deleteProject: (id: string) => void;

  /** Proje adını günceller. */
  renameProject: (id: string, name: string) => void;

  /** Aktif proje ID'sini ayarlar. */
  setActiveProjectId: (id: string | null) => void;

  /**
   * Aktif proje için sandbox/admin panel oturumunu kaydeder.
   * Sayfa yenilemesinde bu bilgiyle arayüz restore edilir.
   */
  setActiveSandbox: (sandbox: ActiveSandbox | null) => void;

  /** Aktif projenin sandbox bilgisini döndürür. */
  getActiveSandbox: () => ActiveSandbox | null | undefined;

  /** Yeni dal oluşturur. */
  createBranch: (projectId: string, branchName: string) => Branch | undefined;

  /** Dallar arası geçiş yapar ve yeni dalın bilgilerini döndürür. */
  switchBranch: (projectId: string, branchName: string) => Branch | undefined;

  /** Belirtilen dalı siler (main silinemez). */
  deleteBranch: (projectId: string, branchName: string) => void;

  /** İki dalı birleştirir. */
  mergeBranch: (
    projectId: string,
    sourceBranch: string,
    targetBranch: string,
    mergedSchema: DatabaseSchema,
    mergedPositions: Record<string, { x: number; y: number }>
  ) => Branch | undefined;

  /** Hydration durumunu sorgulamak için */
  hasHydrated: boolean;
  setHasHydrated: (val: boolean) => void;
  setMigrationBaseline: (baseline: DatabaseSchema | null) => void;
  /**
   * Cloud'dan İNDİRİR (tek yön). Yüklemek için `syncAllToCloud` — ikisi
   * ayrı yönler, adları buna göre okunmalı.
   */
  syncWithCloud: () => Promise<void>;
  /**
   * Yerelde olup cloud'da olmayan (ya da yerelde daha yeni olan) TÜM projeleri
   * cloud'a yükler.
   *
   * <b>Neden gerekli:</b> `triggerCloudSyncIfDue` yalnızca AKTİF projeyi ve
   * yalnızca `pendingCloudSync` bayrağı set edildiyse gönderiyor; o bayrak da
   * yalnızca kullanıcı KAYIT ANINDA giriş yapmışsa set ediliyor. Misafirken
   * oluşturulan projeler bu yüzden cloud'a hiç çıkmıyordu — AuthModal'daki
   * "senkronla?" diyaloğu kapatıldıysa kalıcı olarak yerelde kalıyorlardı.
   * Sonuç: kullanıcı ana uygulamada projesini görüyor ama Namines Desk
   * (ve ileride Vault/Ground) "proje yok" diyordu, çünkü onlar YALNIZCA
   * cloud'u görüyor.
   */
  syncAllToCloud: () => Promise<void>;

  // ── Cloud Sync Throttle state ─────────────────────────────────────────
  /** true ise cloud'a atılmamış değişiklik var — bir sonraki triggerCloudSyncIfDue zamanında gönderilecek */
  pendingCloudSync: boolean;
  /** Son başarılı cloud sync zamanı (ms) */
  lastCloudSyncAt: number;
  /** Throttle süresi: 30 saniye */
  CLOUD_SYNC_THROTTLE_MS: number;
  /**
   * Eğer pendingCloudSync true ise ve son sync'ten 30s geçmişse cloud'a gönder.
   * useProjectAutoSave veya beforeunload event'inden çağrılır.
   */
  triggerCloudSyncIfDue: () => Promise<void>;
}

// ── Store ──────────────────────────────────────────────────────────────────────
export const useProjectHistoryStore = create<ProjectHistoryState>()(
  persist(
    (set, get) => ({
      projects: [],
      activeProjectId: null,
      hasHydrated: false,

      saveCurrentProject: (schema, nodes, projectName, dbType) => {
        const { projects, activeProjectId, hasHydrated } = get();
        // HYDRATION GUARD: IndexedDB'den veriler henüz yüklenmemişse asla üzerine yazma!
        if (!hasHydrated) return;

        const now = new Date().toISOString();

        // Node pozisyonlarını kaydet
        const nodePositions: Record<string, { x: number; y: number }> = {};
        nodes.forEach(n => {
          nodePositions[n.id] = { x: n.position.x, y: n.position.y };
        });

        // Şemayı üreten prompt — "Alternatif üret" bunu tekrar çalıştırıyor
        // (second-phase/09). Oturum belleğinden okunuyor ve projeyle birlikte
        // saklanıyor; yoksa projede zaten kayıtlı olan korunuyor (bir düzenleme
        // sonrası otomatik kaydetme, üretim kaynağını SİLMEMELİ).
        // BOŞ string "kaynak yok" demek (proje prompt'suz açıldığında oturum
        // belleği böyle sıfırlanıyor) — `??` yalnızca null/undefined'ı elediği
        // için burada `||` kullanılıyor. Aksi hâlde prompt'suz bir projeye
        // geçmek, projede KAYITLI olan prompt'u boş stringle ezebilirdi.
        const genPrompt = useSchemaStore.getState().lastGenerationPrompt || null;
        const genAnswers = useSchemaStore.getState().lastGenerationAnswers;

        const existingIdx = activeProjectId
          ? projects.findIndex(p => p.id === activeProjectId)
          : -1;


        if (existingIdx !== -1) {
          const oldProj = projects[existingIdx];
          
          // Geriye dönük uyumluluk: branches yoksa main olarak oluştur
          let currentBranches = oldProj.branches ? [...oldProj.branches] : [];
          const currentBranchName = oldProj.currentBranch || 'main';

          if (currentBranches.length === 0) {
            currentBranches = [
              {
                name: 'main',
                schema: oldProj.schema || schema,
                nodePositions: oldProj.nodePositions || nodePositions,
                createdAt: oldProj.createdAt || now,
                updatedAt: oldProj.updatedAt || now,
              }
            ];
          }

          // Aktif dalı güncelle
          const activeBranchIdx = currentBranches.findIndex(b => b.name === currentBranchName);
          if (activeBranchIdx !== -1) {
            currentBranches[activeBranchIdx] = {
              ...currentBranches[activeBranchIdx],
              schema,
              nodePositions,
              updatedAt: now,
            };
          } else {
            currentBranches.push({
              name: currentBranchName,
              schema,
              nodePositions,
              createdAt: now,
              updatedAt: now,
            });
          }

          const updated = projects.map((p, i) =>
            i === existingIdx
              ? { 
                  ...p, 
                  name: projectName, 
                  dbType, 
                  schema, 
                  nodePositions, 
                  updatedAt: now,
                  branches: currentBranches,
                  currentBranch: currentBranchName,
                  generationPrompt: genPrompt ?? p.generationPrompt ?? null,
                  generationAnswers: genAnswers ?? p.generationAnswers ?? null,
                }
              : p
          );
          set({ projects: updated });
        } else {
          // ── Boş şemadan YENİ proje oluşturma ────────────────────────────
          // Canvas her açılışta boş bir şema ({tables: []}) kuruyor ve otomatik
          // kaydetme 3sn sonra buraya düşüyordu; aktif proje yoksa her ziyaret
          // "Yeni Proje / 0 tables" adında bir çöp kayıt üretiyordu (kullanıcının
          // workspace'inde birikmişti). useProjectAutoSave'in `if (!schema)`
          // guard'ı yalnızca null'ı yakalıyor, BOŞ şemayı değil.
          //
          // Ayrım önemli: MEVCUT bir projeyi boş şemayla güncellemek meşrudur
          // (kullanıcı tüm tabloları silmiş olabilir) — engellenen yalnızca
          // yoktan yeni bir boş proje YARATMAK.
          if (!schema?.tables?.length) return;

          const newProjectId = generateId();
          const defaultBranch: Branch = {
            name: 'main',
            schema,
            nodePositions,
            createdAt: now,
            updatedAt: now,
          };

          const newProject: ProjectSnapshot = {
            id: newProjectId,
            name: projectName,
            createdAt: now,
            updatedAt: now,
            dbType,
            schema,
            nodePositions,
            activeSandbox: null,
            generationPrompt: genPrompt,
            generationAnswers: genAnswers,
            branches: [defaultBranch],
            currentBranch: 'main',
          };
          set({
            projects: [newProject, ...projects],
            activeProjectId: newProjectId,
          });
        }

        // ── Cloud Sync: fire-and-forget kaldırıldı ──────────────────────────────
        // Artık her kaydetme anında cloud'a gitmiyoruz.
        // Yerine pending flag seti: triggerCloudSyncIfDue() 30s throttle ile gönderir.
        const isAuth = useAuthStore.getState().isAuthenticated;
        if (isAuth) {
          set({ pendingCloudSync: true });
        }
        // ────────────────────────────────────────────────────────────────────
      },

      loadProject: (id) => {
        return get().projects.find(p => p.id === id);
      },

      deleteProject: (id) => {
        const { projects, activeProjectId } = get();
        set({
          projects: projects.filter(p => p.id !== id),
          activeProjectId: activeProjectId === id ? null : activeProjectId,
        });
      },

      renameProject: (id, name) => {
        const updated = get().projects.map(p =>
          p.id === id
            ? {
                ...p,
                name,
                schema: p.schema ? { ...p.schema, name } : p.schema,
                updatedAt: new Date().toISOString(),
              }
            : p
        );
        set({ projects: updated });
      },

      setActiveProjectId: (id) => set({ activeProjectId: id }),

      setMigrationBaseline: (baseline) => {
        const { projects, activeProjectId, hasHydrated } = get();
        if (!hasHydrated || !activeProjectId) return;

        const updated = projects.map(p => {
          if (p.id !== activeProjectId) return p;

          const currentBranchName = p.currentBranch || 'main';
          const branches = p.branches ? [...p.branches] : [];

          const activeBranchIdx = branches.findIndex(b => b.name === currentBranchName);
          if (activeBranchIdx !== -1) {
            branches[activeBranchIdx] = {
              ...branches[activeBranchIdx],
              migrationBaseline: baseline,
              updatedAt: new Date().toISOString(),
            };
          }

          return {
            ...p,
            branches,
            migrationBaseline: baseline,
            updatedAt: new Date().toISOString(),
          };
        });

        set({ projects: updated });
      },

      setActiveSandbox: (sandbox) => {
        const { projects, activeProjectId } = get();
        if (!activeProjectId) return;

        const updated = projects.map(p =>
          p.id === activeProjectId
            ? { ...p, activeSandbox: sandbox }
            : p
        );
        set({ projects: updated });
      },

      getActiveSandbox: () => {
        const { projects, activeProjectId } = get();
        if (!activeProjectId) return null;
        return projects.find(p => p.id === activeProjectId)?.activeSandbox;
      },

      createBranch: (projectId, branchName) => {
        const { projects } = get();
        const now = new Date().toISOString();
        const projIdx = projects.findIndex(p => p.id === projectId);
        if (projIdx === -1) return undefined;

        const proj = projects[projIdx];
        let currentBranches = proj.branches ? [...proj.branches] : [];
        const currentBranchName = proj.currentBranch || 'main';

        // Geriye dönük uyumluluk: branches dizisi yoksa main oluştur
        if (currentBranches.length === 0) {
          currentBranches = [
            {
              name: 'main',
              schema: proj.schema,
              nodePositions: proj.nodePositions,
              createdAt: proj.createdAt,
              updatedAt: proj.updatedAt,
            }
          ];
        }

        // Zaten aynı isimde dal varsa hata verme, o dalı döndür
        const existingBranch = currentBranches.find(b => b.name === branchName);
        if (existingBranch) return existingBranch;

        // Aktif dalın yapısını kopyala
        const activeBranch = currentBranches.find(b => b.name === currentBranchName) || currentBranches[0];

        const newBranch: Branch = {
          name: branchName,
          schema: JSON.parse(JSON.stringify(activeBranch.schema)),
          nodePositions: { ...activeBranch.nodePositions },
          createdAt: now,
          updatedAt: now,
          // Fork anındaki ata şema saklanıyor: birleştirmenin ortak atası bu.
          // Fork sırasında kaydedilmezse sonradan ÜRETİLEMEZ — iki dal da
          // ilerledikten sonra "ayrıldıkları nokta" hiçbir yerde kalmaz.
          forkBase: JSON.parse(JSON.stringify(activeBranch.schema)),
          // Atanın HANGİ dala ait olduğu da saklanıyor: kardeş dallar
          // birleştirilirken bu ata geçerli değil (bkz. Branch.forkParent).
          forkParent: activeBranch.name,
        };

        currentBranches.push(newBranch);

        const updatedProjects = projects.map((p, i) =>
          i === projIdx
            ? {
                ...p,
                branches: currentBranches,
                currentBranch: branchName, // Yeni dala otomatik geç
                schema: newBranch.schema,  // root'a da yaz (backward compatibility)
                nodePositions: newBranch.nodePositions,
                updatedAt: now,
              }
            : p
        );

        set({ projects: updatedProjects });
        return newBranch;
      },

      switchBranch: (projectId, branchName) => {
        const { projects } = get();
        const projIdx = projects.findIndex(p => p.id === projectId);
        if (projIdx === -1) return undefined;

        const proj = projects[projIdx];
        let currentBranches = proj.branches ? [...proj.branches] : [];

        if (currentBranches.length === 0) {
          currentBranches = [
            {
              name: 'main',
              schema: proj.schema,
              nodePositions: proj.nodePositions,
              createdAt: proj.createdAt,
              updatedAt: proj.updatedAt,
            }
          ];
        }

        const targetBranch = currentBranches.find(b => b.name === branchName);
        if (!targetBranch) return undefined;

        const updatedProjects = projects.map((p, i) =>
          i === projIdx
            ? {
                ...p,
                currentBranch: branchName,
                schema: targetBranch.schema,
                nodePositions: targetBranch.nodePositions,
                updatedAt: new Date().toISOString(),
              }
            : p
        );

        set({ projects: updatedProjects });
        return targetBranch;
      },

      deleteBranch: (projectId, branchName) => {
        if (branchName === 'main') return; // main silinemez

        const { projects } = get();
        const projIdx = projects.findIndex(p => p.id === projectId);
        if (projIdx === -1) return;

        const proj = projects[projIdx];
        if (!proj.branches) return;

        const newBranches = proj.branches.filter(b => b.name !== branchName);
        let nextBranchName = proj.currentBranch || 'main';

        // Silinen dal aktif dalsa, main'e geç
        if (nextBranchName === branchName) {
          nextBranchName = 'main';
        }

        const targetBranch = newBranches.find(b => b.name === nextBranchName) || newBranches[0];

        const updatedProjects = projects.map((p, i) =>
          i === projIdx
            ? {
                ...p,
                branches: newBranches,
                currentBranch: nextBranchName,
                schema: targetBranch ? targetBranch.schema : p.schema,
                nodePositions: targetBranch ? targetBranch.nodePositions : p.nodePositions,
                updatedAt: new Date().toISOString(),
              }
            : p
        );

        set({ projects: updatedProjects });
      },

      mergeBranch: (projectId, sourceBranch, targetBranch, mergedSchema, mergedPositions) => {
        const { projects } = get();
        const now = new Date().toISOString();
        const projIdx = projects.findIndex(p => p.id === projectId);
        if (projIdx === -1) return undefined;

        const proj = projects[projIdx];
        if (!proj.branches) return undefined;

        const newBranches = proj.branches.map(b => {
          if (b.name === targetBranch) {
            return {
              ...b,
              schema: mergedSchema,
              nodePositions: mergedPositions,
              updatedAt: now,
            };
          }
          return b;
        });

        // Eğer aktif dal targetBranch ise kök dizini de güncelle
        const isTargetActive = proj.currentBranch === targetBranch;

        const updatedProjects = projects.map((p, i) =>
          i === projIdx
            ? {
                ...p,
                branches: newBranches,
                schema: isTargetActive ? mergedSchema : p.schema,
                nodePositions: isTargetActive ? mergedPositions : p.nodePositions,
                updatedAt: now,
              }
            : p
        );

        set({ projects: updatedProjects });
        return newBranches.find(b => b.name === targetBranch);
      },

      setHasHydrated: (val) => set({ hasHydrated: val }),

      // ── Cloud Sync Throttle implementation ──────────────────────────────────
      pendingCloudSync: false,
      lastCloudSyncAt: 0,
      CLOUD_SYNC_THROTTLE_MS: 30_000, // 30 saniye

      triggerCloudSyncIfDue: async () => {
        const state = get();
        const isAuth = useAuthStore.getState().isAuthenticated;
        if (!state.pendingCloudSync || !isAuth || !state.hasHydrated) return;

        const now = Date.now();
        if (now - state.lastCloudSyncAt < state.CLOUD_SYNC_THROTTLE_MS) return; // Throttle

        const { projects, activeProjectId } = state;
        const activeProject = activeProjectId ? projects.find(p => p.id === activeProjectId) : null;
        if (!activeProject || !activeProject.schema) return;

        const syncData = [{
          id: activeProject.id,
          name: activeProject.name,
          dbType: activeProject.dbType,
          schemaJson: JSON.stringify(activeProject.schema),
          nodePositionsJson: JSON.stringify(activeProject.nodePositions ?? {}),
        }];

        try {
          await authService.syncProjects(syncData);
          set({ pendingCloudSync: false, lastCloudSyncAt: Date.now() });
        } catch (err) {
          // Sessizce başarısız ol — bir sonraki triggerCloudSyncIfDue'de tekrar denenir
          console.error('[CloudSync] Failed, will retry on next trigger:', err);
        }
      },
      // ───────────────────────────────────────────────────────────────────────

      syncAllToCloud: async () => {
        const { projects, hasHydrated } = get();
        const isAuth = useAuthStore.getState().isAuthenticated;
        if (!isAuth || !hasHydrated || projects.length === 0) return;

        try {
          // Önce cloud'un mevcut hâli okunur: yerelde ESKİ kalmış bir kopyayı
          // cloud'daki DAHA YENİ sürümün üstüne yazmak, başka bir cihazda
          // yapılan düzenlemeyi sessizce yok etmek olurdu. Bu yüzden yalnızca
          // "cloud'da hiç yok" ya da "yerel daha yeni" olanlar gönderiliyor.
          const cloudRaw = await authService.getCloudProjects();
          const cloudUpdatedById = new Map<string, number>();
          const cloudVersionById = new Map<string, number>();
          if (Array.isArray(cloudRaw)) {
            cloudRaw.forEach(cp => {
              if (!cp?.id) return;
              cloudUpdatedById.set(cp.id, new Date(cp.updatedAt).getTime());
              // Optimistic concurrency belirteci (B-32). Sunucuya GERİ
              // gönderilmek zorunda: göndermezsek sunucu kontrolü atlıyor.
              if (typeof cp.rowVersion === 'number') cloudVersionById.set(cp.id, cp.rowVersion);
            });
          }

          // ÇAKIŞMA ARTIK SESSİZ DEĞİL (B-32 / REL-003a).
          //
          // Aşağıdaki filtre, cloud'daki sürüm daha yeniyse yüklemeyi atlıyor —
          // bu, başkasının işini ezmemek için DOĞRU. Ama tek başına ikinci bir
          // sessiz kayıp üretiyordu: kullanıcının KENDİ yerel değişikliği hiç
          // gönderilmiyor ve kimse ona bunu söylemiyordu. "Kaydedildi" sanıp
          // sekmeyi kapatan kullanıcı çalışmasını kaybediyor.
          //
          // Denetim bulgusu "son yazan kazanır" diyordu; ölçüldüğünde tablo
          // aslında "ilk yazan kazanır, ikincisinin işi sessizce düşer"di.
          // İkisi de aynı sebepten kötü: kullanıcı bilgilendirilmiyor.
          const conflicted = projects.filter(p => {
            if (!p.schema) return false;
            const cloudUpdated = cloudUpdatedById.get(p.id);
            return cloudUpdated !== undefined &&
                   new Date(p.updatedAt).getTime() <= cloudUpdated &&
                   get().pendingCloudSync;
          });

          const toUpload = projects.filter(p => {
            if (!p.schema) return false; // şemasız proje anlamlı bir yük değil
            const cloudUpdated = cloudUpdatedById.get(p.id);
            if (cloudUpdated === undefined) return true;      // cloud'da hiç yok
            return new Date(p.updatedAt).getTime() > cloudUpdated; // yerel daha yeni
          });

          if (conflicted.length > 0) {
            useToastStore.getState().showToast(
              conflicted.length === 1
                ? `"${conflicted[0].name}" was updated in the cloud by someone else. Your local changes were not uploaded — reload the project and reapply them.`
                : `${conflicted.length} projects were updated in the cloud by someone else. Your local changes were not uploaded.`,
              'warning',
            );
          }

          if (toUpload.length === 0) return;

          await authService.syncProjects(toUpload.map(p => ({
            id: p.id,
            name: p.name,
            dbType: p.dbType,
            schemaJson: JSON.stringify(p.schema),
            nodePositionsJson: JSON.stringify(p.nodePositions ?? {}),
            // Sunucu bunu güncel sürümle karşılaştırıyor; eşleşmezse 409.
            // Okuma ile yazma arasındaki dar yarışı bu kapatıyor — zaman
            // damgası karşılaştırması o aralığı göremiyor.
            rowVersion: cloudVersionById.get(p.id),
          })));
          set({ pendingCloudSync: false, lastCloudSyncAt: Date.now() });
        } catch (e) {
          // 409 = çakışma. Bu bir ağ arızası DEĞİL, kullanıcının bilmesi
          // gereken bir durum; "sonra tekrar denenir" demek burada yanlış
          // olurdu çünkü tekrar denemek de aynı sonucu verir.
          const status = (e as { response?: { status?: number } })?.response?.status;
          if (status === 409) {
            const body = (e as { response?: { data?: { message?: string; projectName?: string } } })
              ?.response?.data;
            useToastStore.getState().showToast(
              body?.message ??
                `"${body?.projectName ?? 'This project'}" was changed by someone else. Reload it and reapply your changes.`,
              'warning',
            );
            return;
          }

          // Diğer hatalarda sessizce başarısız ol — bir sonraki girişte/
          // tetiklemede tekrar denenir.
          console.error('[CloudSync] syncAllToCloud failed:', e);
        }
      },

      syncWithCloud: async () => {
        const { projects, hasHydrated } = get();
        if (!hasHydrated) return;

        try {
          const cloudRaw = await authService.getCloudProjects();
          if (!cloudRaw || !Array.isArray(cloudRaw)) return;

          const now = new Date().toISOString();
          const localProjectsMap = new Map(projects.map(p => [p.id, p]));

          cloudRaw.forEach(cp => {
            let schemaObj = null;
            let nodePosObj = {};

            try {
              const parsed = typeof cp.schemaJson === 'string' ? JSON.parse(cp.schemaJson) : cp.schemaJson;
              schemaObj = normalizeSchema(parsed, cp.name);
            } catch (e) {
              console.error('Failed to parse schemaJson from cloud project', cp.id, e);
            }

            try {
              nodePosObj = typeof cp.nodePositionsJson === 'string' ? JSON.parse(cp.nodePositionsJson) : cp.nodePositionsJson;
            } catch (e) {
              console.error('Failed to parse nodePositionsJson from cloud project', cp.id, e);
            }

            if (!schemaObj) return;

            const existing = localProjectsMap.get(cp.id);
            if (existing) {
              const cloudUpdated = new Date(cp.updatedAt).getTime();
              const localUpdated = new Date(existing.updatedAt).getTime();

              if (cloudUpdated > localUpdated) {
                localProjectsMap.set(cp.id, {
                  ...existing,
                  name: cp.name,
                  dbType: cp.dbType as DbType,
                  schema: schemaObj,
                  nodePositions: nodePosObj,
                  updatedAt: cp.updatedAt || now,
                  role: cp.role ?? existing.role,
                  canEdit: cp.canEdit ?? existing.canEdit,
                  branches: existing.branches && existing.branches.length > 0 
                    ? existing.branches.map(b => b.name === 'main' ? { ...b, schema: schemaObj, nodePositions: nodePosObj, updatedAt: cp.updatedAt || now } : b) 
                    : [
                        {
                          name: 'main',
                          schema: schemaObj,
                          nodePositions: nodePosObj,
                          createdAt: cp.createdAt || now,
                          updatedAt: cp.updatedAt || now
                        }
                      ]
                });
              } else if (cp.role !== existing.role || cp.canEdit !== existing.canEdit) {
                // Şema değişmese bile üye rolü Admin tarafından düşürülmüş/yükseltilmiş olabilir.
                localProjectsMap.set(cp.id, {
                  ...existing,
                  role: cp.role ?? existing.role,
                  canEdit: cp.canEdit ?? existing.canEdit,
                });
              }
            } else {
              const newProj: ProjectSnapshot = {
                id: cp.id,
                name: cp.name,
                createdAt: cp.createdAt || now,
                updatedAt: cp.updatedAt || now,
                dbType: cp.dbType as DbType,
                schema: schemaObj,
                nodePositions: nodePosObj,
                activeSandbox: null,
                role: cp.role,
                canEdit: cp.canEdit,
                currentBranch: 'main',
                branches: [
                  {
                    name: 'main',
                    schema: schemaObj,
                    nodePositions: nodePosObj,
                    createdAt: cp.createdAt || now,
                    updatedAt: cp.updatedAt || now
                  }
                ]
              };
              localProjectsMap.set(cp.id, newProj);
            }
          });

          set({ projects: Array.from(localProjectsMap.values()) });
        } catch (e) {
          console.error('Failed to sync projects with cloud', e);
        }
      },
    }),
    {
      name: 'namines-projects', // IndexedDB key
      storage: localforageStorage,
      onRehydrateStorage: () => (state) => {
        if (state) {
          // Auto-recovery: If any project was named 'Shared Room Project' or 'Shared Room' due to a bug, rename it to its DB Type + dynamic description
          let changed = false;
          const updatedProjects = state.projects.map(p => {
            if (p.name === 'Shared Room Project' || p.name === 'Shared Room') {
              changed = true;
              const firstTable = p.schema?.tables?.[0]?.name;
              const newName = firstTable 
                ? `${firstTable} (${p.dbType} Schema)` 
                : `${p.dbType} Schema Workspace`;
              return { ...p, name: newName };
            }
            return p;
          });
          if (changed) {
            state.projects = updatedProjects;
          }
          state.setHasHydrated(true);
        }
      },
    }
  )
);

