'use client';

import dynamic from 'next/dynamic';
import type { TableNodeData } from '../../types/flow';
import { useCallback, useEffect, useMemo, useState } from 'react';
import { useRouter, useSearchParams } from 'next/navigation';
import {
  ReactFlow,
  Background,
  MiniMap,
  Panel,
  ReactFlowProvider,
  BackgroundVariant,
  Position,
  useReactFlow,
  type Connection,
  type Node,
} from '@xyflow/react';
import '@xyflow/react/dist/style.css';

import { useSchemaStore } from '../../store/useSchemaStore';
import { useAutomationStore } from '../../store/useAutomationStore';
import { useFlowNodePositionStore } from '../../store/useFlowNodePositionStore';
import { useFlowBarStore } from '../../store/useFlowBarStore';
import { useCommandPaletteStore, type CommandPaletteAction } from '../../store/useCommandPaletteStore';
import { useAIDba } from '../../hooks/useAIDba';
import { useNaminesFlowRuntime } from '../../hooks/useNaminesFlowRuntime';
import { useDbaStore } from '../../store/useDbaStore';
import { useProjectAutoSave } from '../../hooks/useProjectAutoSave';
import { useProjectHistoryStore } from '../../store/useProjectHistoryStore';
import { useActiveProjectStore } from '../../store/useActiveProjectStore';
import { useBranchStore } from '../../store/useBranchStore';
import { calculateSchemaDiff } from '../../utils/schemaDiff';
import { useToastStore } from '../../store/useToastStore';
import { useMultiplayerStore } from '../../store/useMultiplayerStore';
import { useMultiplayer } from '../../hooks/useMultiplayer';
import { useProjectPermission } from '../../hooks/useProjectPermission';
import { authService } from '../../services/api';
import { trackActivity } from '../../lib/telemetry';
import {
  Activity, AlertTriangle, Eye, FileImage, LayoutTemplate, Loader2,
  Pencil, Plus, Redo2, Search, Sparkles, Undo2, Upload,
} from 'lucide-react';

import type { PaletteAction } from '../../components/canvas/CommandPalette';
/**
 * Sablon galerisi DINAMIK yukleniyor (B-51 / PERF-005).
 *
 * OLCUM: `lib/templates.ts` 88 KB kaynak ve derlemede sql.js ile ayni chunk'a
 * dusuyordu -- `/canvas` rotasinin 1653 KB'lik ilk yuklemesindeki EN BUYUK
 * parca (385 KB). Oysa galeri bir modal: acilmadan hicbir sablona ihtiyac yok
 * ve tuvale giren cogu kullanici hic acmiyor.
 *
 * `ssr: false` cunku bilesen zaten `'use client'` ve `isOpen` false iken
 * `null` donuyor -- sunucuda uretilecek bir cikti yok.
 */
const SchemaTemplateGallery = dynamic(
  () => import('../../components/canvas/SchemaTemplateGallery'),
  { ssr: false },
);
import CanvasSearch from '../../components/canvas/CanvasSearch';
import TableNode, { FLOW_HANDLE_ID } from '../../components/canvas/nodes/TableNode';
import AutomationNode from '../../components/canvas/nodes/AutomationNode';
import RelationEdge from '../../components/canvas/edges/RelationEdge';
import AutomationEdge from '../../components/canvas/edges/AutomationEdge';
import RegionalPromptPanel from '../../components/canvas/panels/RegionalPromptPanel';
import ToolbarPanel from '../../components/canvas/panels/ToolbarPanel';
import CanvasExportToolbar from '../../components/canvas/panels/CanvasExportToolbar';
import CanvasContextMenu from '../../components/canvas/CanvasContextMenu';
import NaminesFlowBar from '../../components/canvas/panels/NaminesFlowBar';
import TableEditorDrawer from '../../components/canvas/TableEditorDrawer';
import ProgrammabilityDrawer from '../../components/canvas/ProgrammabilityDrawer';
import AutomationRuleDrawer from '../../components/canvas/AutomationRuleDrawer';
import SqlExplorerPanel from '../../components/canvas/panels/SqlExplorerPanel';
import BranchControlPanel from '../../components/canvas/panels/BranchControlPanel';
import ConflictResolverModal from '../../components/canvas/panels/ConflictResolverModal';
import DbaIssuePanel from '../../components/canvas/DbaIssuePanel';
import AIGatewayModal from '../../components/canvas/panels/AIGatewayModal';
import SchemaTextualSummary from '../../components/canvas/SchemaTextualSummary';
import MultiplayerCursors from '../../components/canvas/MultiplayerCursors';
import EmptyCanvasState from '../../components/canvas/EmptyCanvasState';
import VisionImportHost from '../../components/canvas/VisionImportHost';
import { token } from '../../lib/designTokens';
import { useHomeThemeStore } from '../../store/useHomeThemeStore';
import { useActiveEdgeMenuStore } from '../../store/useActiveEdgeMenuStore';
import { decideCanvasBoot } from '../../lib/canvasBoot';

/**
 * Namines Flow düğümünün boyutu ve bağlantı noktası — DOM ölçümüne
 * bırakılmadan, açıkça bildiriliyor.
 *
 * <b>Neden elle bildirmek zorundayız:</b> bu düğümler React Flow state'inde
 * yaşamıyor, her render'da kural listesinden yeniden türetiliyor. React
 * Flow'un `adoptUserNodes`'u bir düğüm nesnesini yeni kimlikle gördüğünde
 * `measured` değerini KULLANICI nesnesinden okuyor ve `parseHandles`
 * (@xyflow/system) `measured` yoksa `handleBounds`'u kasıtlı olarak
 * sıfırlıyor — "düğüm yeniden ölçülsün" diye. Türetilmiş düğümlerde bu her
 * render tekrarlandığı için `handleBounds` hiçbir zaman dolmuyordu; kenar da
 * konumlandırılamadığı için SESSİZCE ÇİZİLMİYORDU.
 *
 * `handles` + `measured` vermek ölçüm ihtiyacını tamamen ortadan kaldırıyor:
 * her iki değer de ilk kareden itibaren biliniyor ve yeniden türetmeden
 * etkilenmiyor. AutomationNode'daki Handle id'siz olduğu için burada da
 * `id: null` — kenar `targetHandle` vermiyor ve React Flow bu durumda
 * listenin ilk handle'ını kullanıyor.
 */
const AUTOMATION_NODE_SIZE = { width: 190, height: 58 };
const AUTOMATION_NODE_HANDLES = [
  {
    id: null,
    type: 'target' as const,
    position: Position.Left,
    x: 0,
    y: AUTOMATION_NODE_SIZE.height / 2,
    width: 1,
    height: 1,
  },
];

export default function CanvasPage() {
  const router = useRouter();
  const { theme } = useHomeThemeStore();

  // Keep real-time multiplayer connection active globally
  useMultiplayer();

  // Get roomId from URL dynamically
  const [urlRoomId, setUrlRoomId] = useState<string | null>(null);
  useEffect(() => {
    if (typeof window === 'undefined') return;

    const checkRoomId = () => {
      const params = new URLSearchParams(window.location.search);
      const rId = params.get('roomId');
      if (rId !== urlRoomId) {
        setUrlRoomId(rId);
      }
    };

    checkRoomId();
    const interval = setInterval(checkRoomId, 500);
    return () => clearInterval(interval);
  }, [urlRoomId]);

  /**
   * Kullanıcı PAYLAŞILAN bir odaya mı katıldı, yoksa uygulama kendi mi oda üretti?
   *
   * <b>Düzeltilen hata (Kritik):</b> `useMultiplayer` oda kimliği yoksa rastgele
   * bir tane üretip URL'e `pushState` ile yazıyor. Aşağıdaki `urlRoomId` bunu
   * 500ms içinde okuyor ve şema henüz boş olduğu için sayfa
   * `MultiplayerLoadingScreen`'i açıyordu. Sonuç: `/canvas`'a ilk kez gelen
   * kullanıcının gördüğü İLK EKRAN şuydu:
   *
   *   "Room is Empty · Room ID: room-27c6f79b-… · no active peers online"
   *
   * Kullanıcı çok oyunculu bir şey istememişti, "oda" kavramını bilmiyordu ve
   * ekranda ham bir UUID görüyordu. Asıl karşılama ekranı (`EmptyCanvasState`
   * — "AI ile üret / Görselden içe aktar / Şablonlara göz at / Sıfırdan başla")
   * bu yüzden yeni kullanıcıya HİÇ gösterilmiyordu.
   *
   * Ayrım, VARIŞ URL'inden yapılıyor: `useState` başlatıcısı ilk render'da,
   * yani herhangi bir effect (ve dolayısıyla pushState) çalışmadan ÖNCE
   * okunuyor. `?roomId=` ile gelindiyse gerçekten bir davet bağlantısı var.
   *
   * **Bu tek başına YETMİYORDU.** `useMultiplayer`, kimliği doğrulanmış bir
   * kullanıcının KENDİ projesi için de aynı `?roomId=` parametresini üretip
   * `pushState` ile URL'e yazıyor (G17 — roomId = projenin varsayılan
   * branch'i). `pushState` sonraki her sayfa yenilemesinde de URL'de kalıcı
   * kalıyor. Sonuç: kullanıcı kendi canvas'ını yenilediğinde URL zaten
   * `?roomId=...` taşıyor, bu da "davet linkiyle geldi" sanılıp yerel
   * IndexedDB'deki şema hiç yüklenmeden "Connecting to Room" ekranında
   * kilitli kalınmasına yol açıyordu — davet asla gelmiyordu çünkü davet
   * hiç yoktu, kullanıcı kendi projesindeydi.
   *
   * `useMultiplayer`, kendi ürettiği oda kimliğini `sessionStorage`'a
   * yazıyor; burada URL'deki roomId o kayıtla eşleşiyorsa gerçek bir davet
   * SAYILMIYOR. (Sınırı: farklı bir sekmede/oturumda kendi canvas URL'in
   * yer imliyse bu kontrol onu ayırt edemez — o daha nadir bir durum, asıl
   * bildirilen hata her yenilemede yaşanıyordu.)
   */
  const [joinedSharedRoom] = useState(() => {
    if (typeof window === 'undefined') return false;
    const urlRoomId = new URLSearchParams(window.location.search).get('roomId');
    if (!urlRoomId) return false;
    try {
      return sessionStorage.getItem('namines_own_room') !== urlRoomId;
    } catch {
      return true; // sessionStorage okunamıyorsa eski (güvenli) davranışa düş
    }
  });

  useEffect(() => {
    if (joinedSharedRoom) {
      useProjectHistoryStore.getState().setActiveProjectId(null);
    }
  }, [joinedSharedRoom]);

  const { schema, nodes, edges, onNodesChange, onEdgesChange, setIsGenerating, isEditMode, toggleEditMode, addTable, connectColumns, deleteTable, deleteRelation, undo, redo } = useSchemaStore();
  // Boş şema kurulumu için (bkz. aşağıdaki karşılama efekti).
  const loadEmptySchema = useSchemaStore(s => s.loadFromSchema);
  const { score, issues, assessment, isPanelOpen, setIsPanelOpen } = useDbaStore();

  const { projects, activeProjectId, hasHydrated } = useProjectHistoryStore();
  const { isDiffMode, compareBranchName } = useBranchStore();
  const { isOffline, setIsOffline } = useMultiplayerStore();
  const { canEdit, role } = useProjectPermission();

  useEffect(() => {
    // Salt-okunur (Viewer/diff) projeye geçildiğinde Edit Mode açıksa otomatik kapat.
    if (!canEdit && isEditMode) {
      toggleEditMode();
    }
  }, [canEdit, isEditMode, toggleEditMode]);

  const showToast = useToastStore(state => state.showToast);

  const activeProject = projects.find(p => p.id === activeProjectId);
  const branches = activeProject?.branches || [];

  // Faz 5: URL ?project=<id> ile gelindiyse ilgili projeye kilitle ve yükle
  useEffect(() => {
    if (typeof window === 'undefined' || !hasHydrated) return;
    const params = new URLSearchParams(window.location.search);
    const pid = params.get('project');
    if (pid) {
      const targetProj = projects.find(p => p.id === pid);
      useActiveProjectStore.getState().setScopedProject(pid, targetProj?.name ?? null);
      if (activeProjectId !== pid) {
        useProjectHistoryStore.getState().setActiveProjectId(pid);
        if (targetProj) {
          useProjectHistoryStore.getState().loadProject(pid);
        }
      }
    }
  }, [hasHydrated, projects, activeProjectId]);

  const [isTemplateGalleryOpen, setIsTemplateGalleryOpen] = useState(false);
  const [isSearchOpen, setIsSearchOpen] = useState(false);

  // Ctrl+F — canvas search
  useEffect(() => {
    const handler = (e: KeyboardEvent) => {
      if ((e.metaKey || e.ctrlKey) && e.key === 'f') {
        e.preventDefault();
        setIsSearchOpen(v => !v);
      }
    };
    window.addEventListener('keydown', handler);
    return () => window.removeEventListener('keydown', handler);
  }, []);

  // Ctrl+Z / Ctrl+Shift+Z — undo / redo
  useEffect(() => {
    const handler = (e: KeyboardEvent) => {
      if (!(e.metaKey || e.ctrlKey)) return;
      if (e.key === 'z' && !e.shiftKey) { e.preventDefault(); undo(); }
      if ((e.key === 'z' && e.shiftKey) || e.key === 'y') { e.preventDefault(); redo(); }
    };
    window.addEventListener('keydown', handler);
    return () => window.removeEventListener('keydown', handler);
  }, [undo, redo]);

  // Custom event from EmptyCanvasState "Browse Templates" button
  useEffect(() => {
    const handler = () => setIsTemplateGalleryOpen(true);
    window.addEventListener('namines:open-template-gallery', handler);
    return () => window.removeEventListener('namines:open-template-gallery', handler);
  }, []);

  // Telemetry tracking for canvas
  useEffect(() => {
    trackActivity({ action: 'page_view', module: 'canvas', path: '/canvas' });
  }, []);

  const paletteActions = useMemo<PaletteAction[]>(() => [
    {
      id: 'undo',
      label: 'Undo',
      description: 'Undo the last change (Ctrl+Z)',
      icon: <Undo2 className="w-4 h-4" />,
      keywords: ['undo', 'revert', 'ctrl z'],
      onSelect: undo,
    },
    {
      id: 'redo',
      label: 'Redo',
      description: 'Redo the undone change (Ctrl+Shift+Z)',
      icon: <Redo2 className="w-4 h-4" />,
      keywords: ['redo', 'reapply', 'ctrl y'],
      onSelect: redo,
    },
    {
      id: 'search',
      label: 'Search Tables & Columns',
      description: 'Find a table or column on the canvas (Ctrl+F)',
      icon: <Search className="w-4 h-4" />,
      keywords: ['search', 'find', 'locate'],
      onSelect: () => setIsSearchOpen(true),
    },
    {
      id: 'new-table',
      label: 'Add New Table',
      description: 'Insert an empty table onto the canvas',
      icon: <Plus className="w-4 h-4" />,
      keywords: ['create', 'table', 'add'],
      onSelect: () => addTable(400, 200),
    },
    {
      id: 'browse-templates',
      label: 'Browse Schema Templates',
      description: 'Load a pre-built schema for e-commerce, CMS, SaaS, and more',
      icon: <LayoutTemplate className="w-4 h-4" />,
      keywords: ['template', 'gallery', 'preset'],
      onSelect: () => setIsTemplateGalleryOpen(true),
    },
    {
      id: 'generate-ai',
      label: 'Generate with AI',
      description: 'Describe your database in plain language',
      icon: <Sparkles className="w-4 h-4" />,
      onSelect: () => {
        if (!schema || schema.tables.length === 0) {
          router.push('/new');
        } else {
          window.dispatchEvent(new CustomEvent('namines:open-regional-prompt'));
        }
      },
    },
    {
      id: 'export-prisma',
      label: 'Export Prisma Schema',
      description: 'Download as .prisma file for Prisma ORM',
      icon: <FileImage className="w-4 h-4" />,
      keywords: ['prisma', 'export', 'orm'],
      onSelect: () => window.dispatchEvent(new CustomEvent('namines:export-prisma')),
    },
    {
      id: 'import-sql',
      label: 'Import SQL DDL (.sql)',
      description: 'Upload a .sql file and parse tables onto the canvas',
      icon: <Upload className="w-4 h-4" />,
      keywords: ['import', 'sql', 'ddl', 'upload', 'file'],
      onSelect: () => window.dispatchEvent(new CustomEvent('namines:import-sql')),
    },
    {
      id: 'import-image',
      label: 'Import from Image',
      description: 'Extract schema from a whiteboard or diagram photo',
      icon: <FileImage className="w-4 h-4" />,
      keywords: ['import', 'image', 'vision', 'photo'],
      onSelect: () => window.dispatchEvent(new CustomEvent('namines:open-vision-modal')),
    },
    {
      id: 'toggle-edit',
      label: isEditMode ? 'Switch to View Mode' : 'Switch to Edit Mode',
      description: 'Toggle between view and manual editing',
      icon: isEditMode ? <Eye className="w-4 h-4" /> : <Pencil className="w-4 h-4" />,
      keywords: ['edit', 'view', 'mode'],
      onSelect: toggleEditMode,
    },
    {
      id: 'dba-panel',
      label: isPanelOpen ? 'Close DBA Panel' : 'Open DBA Analysis',
      description: 'Show or hide schema health and linter suggestions',
      icon: <Activity className="w-4 h-4" />,
      keywords: ['dba', 'lint', 'health', 'issues'],
      onSelect: () => setIsPanelOpen(!isPanelOpen),
    },
  ], [addTable, isEditMode, toggleEditMode, isPanelOpen, setIsPanelOpen, undo, redo]);

  // Register Canvas actions into Global Command Palette
  useEffect(() => {
    const actions: CommandPaletteAction[] = paletteActions.map(a => ({
      id: a.id,
      label: a.label,
      description: a.description,
      category: 'canvas',
      keywords: a.keywords,
      icon: a.icon,
      onSelect: a.onSelect,
    }));
    return useCommandPaletteStore.getState().registerContextualActions(actions);
  }, [paletteActions]);

  useAIDba();
  useProjectAutoSave();

  // Kullanıcı iki kolon handle'ını birleştirince FK ilişkisi kur.
  // Bu handler bağlanmazsa React Flow bağlantı çizgisini gösterir ama bırakıldığında
  // hiçbir şey olmaz — kullanıcı canvas üzerinden hiç ilişki kuramaz.
  const handleConnect = useCallback((connection: Connection) => {
    if (!canEdit) {
      showToast(`Read-only access (${role} role) — editing is disabled.`, 'warning');
      return;
    }
    const result = connectColumns(connection);
    showToast(result.reason, result.ok ? 'success' : 'error');
  }, [canEdit, role, connectColumns, showToast]);

  // React Flow'un Backspace ile silme davranışı yalnızca `nodes` dizisinden çıkarır;
  // `schema.tables` dokunulmadan kalır. Sonuç: tablo görünmez olur ama şemada durur ve
  // ilk loadFromSchema/applyRevision çağrısında geri gelir. Silmeyi şemaya da uygula.
  const handleNodesDelete = useCallback((deleted: { id: string }[]) => {
    if (!canEdit) return;
    deleted.forEach(node => {
      // Namines Flow node'ları React Flow state'inde YAŞAMAZ (bkz.
      // nodesWithAutomation) — Backspace ile silinirse gerçek işlem kural
      // listesinden silmek, `deleteTable`'ı çağırmak değil.
      if (node.id.startsWith('automation-')) {
        const ruleId = node.id.replace('automation-', '');
        useAutomationStore.getState().deleteRule(ruleId);
        useFlowNodePositionStore.getState().clearPosition(ruleId);
        return;
      }
      // Tablo silinirken ona bağlı Namines Flow kuralları da temizlenir —
      // aksi hâlde artık var olmayan bir tabloya bağlı, asla ateşlenemeyecek
      // "hayalet" kurallar kalırdı. Elle sürüklenmiş konumları da aynı anda
      // temizliyoruz, yoksa localStorage'da hiç kullanılmayacak girdiler birikir.
      useAutomationStore.getState().rulesForTable(node.id)
        .forEach(rule => useFlowNodePositionStore.getState().clearPosition(rule.id));
      useAutomationStore.getState().deleteRulesForTable(node.id);
      deleteTable(node.id);
    });

    // second-phase/10-COKLU-DB.md — silinen tablonun BAŞKA bir veritabanına
    // kaydedilmiş mantıksal bir ilişkisi varsa kullanıcıyı uyar. React Flow
    // silmeyi zaten uyguladığı için bu ENGELLEYİCİ değil, bilgilendirici —
    // gerçek bir kısıt olmadığı için zaten durduramayız (bkz. panelin
    // "not enforced" notu).
    if (activeProjectId) {
      // Namines Flow node'ları gerçek bir tablo değil — onlar için çapraz
      // veritabanı etki sorgusu çalıştırmanın anlamı yok.
      deleted.filter(node => !node.id.startsWith('automation-')).forEach(node => {
        authService.crossDatabase.impact(activeProjectId, node.id)
          .then((impacts) => {
            if (impacts.length === 0) return;
            const names = [...new Set(impacts.map(i => i.otherProjectName))].join(', ');
            showToast(
              `Deleted table had ${impacts.length} cross-database relation(s) pointing to ${names} — review them in the Cross-Database panel.`,
              'warning'
            );
          })
          .catch(() => { /* uyarı bir iyileştirme, sessizce düşer */ });
      });
    }
  }, [deleteTable, activeProjectId, showToast]);

  // Aynı sorun edge'ler için: edge silmek ilişkiyi şemadan düşürmeli.
  const handleEdgesDelete = useCallback((deleted: { id: string }[]) => {
    deleted.forEach(edge => deleteRelation(edge.id));
  }, [deleteRelation]);

  // Proje değişince eski projenin DBA sonuçları (skor/issue) kalmasın — sıfırla.
  useEffect(() => {
    useDbaStore.getState().setDbaResults({ issues: [], score: 100, assessment: 'Pending schema health check...' });
  }, [activeProjectId]);

  // Namines Flow kurallarını sunucudan yükle — önceki bir oturumda
  // oluşturulan kurallar canvas her açıldığında (ve proje değiştiğinde)
  // geri gelsin. `loadRules` çağrılmazsa store boş kalır ve bu kurallar
  // hiç görünmez (bkz. Task 7, useAutomationStore).
  useEffect(() => {
    if (!activeProjectId) return;
    useAutomationStore.getState().loadRules(activeProjectId);
  }, [activeProjectId]);

  // Namines Flow'un istemci tarafı çalışma zamanı — olay veriyolunu dinler,
  // eşleşen kurallar için toast basar ve node/edge'e "tetiklendi" damgası
  // koyar. Bu çağrı olmadan `Toast` aksiyonu hiçbir şey yapmaz.
  useNaminesFlowRuntime();

  const nodeTypes = useMemo(() => ({ tableNode: TableNode, automationNode: AutomationNode }), []);
  const edgeTypes = useMemo(() => ({ relationEdge: RelationEdge, automationEdge: AutomationEdge }), []);

  // Namines Flow node/edge'leri React Flow state'inde YAŞAMAZ — kural
  // listesinden (useAutomationStore) her render'da TÜRETİLİR. Böylece
  // undo/redo, node pozisyon kaydı gibi şema mekanizmalarının hiçbiri
  // otomasyon kurallarını bilmek zorunda kalmaz (bkz. spec'in "şemadan
  // ayrı depolama" kararı).
  const automationRules = useAutomationStore(s => s.rules);
  const flowNodePositions = useFlowNodePositionStore(s => s.positions);
  const setFlowNodePosition = useFlowNodePositionStore(s => s.setPosition);

  /**
   * ReactFlow'un `onNodesChange`'i tek bir dizi içinde HEM gerçek tablo
   * node'larının hem de türetilmiş Flow node'larının değişikliklerini
   * bildiriyor. Şema deposunun `onNodesChange`'i yalnızca kendi bildiği
   * (tablo) node id'lerini tanıyor — bir Flow node'unun `position`
   * değişikliğini sessizce yok sayıyordu, sürüklemenin hiçbir yerde kalıcı
   * olmamasının ikinci parçası buydu. Flow'a ait değişiklikleri burada
   * ayırıp `useFlowNodePositionStore`'a yönlendiriyoruz; geri kalanı (gerçek
   * tablo node'ları) olduğu gibi şema deposuna gidiyor.
   */
  const handleNodesChange = useCallback((changes: Parameters<typeof onNodesChange>[0]) => {
    const schemaChanges: typeof changes = [];
    for (const change of changes) {
      if (change.type === 'position' && change.id.startsWith('automation-') && change.position) {
        setFlowNodePosition(change.id.slice('automation-'.length), change.position);
        continue;
      }
      schemaChanges.push(change);
    }
    if (schemaChanges.length > 0) onNodesChange(schemaChanges);
  }, [onNodesChange, setFlowNodePosition]);

  // Compute final nodes list with diff states
  const processedNodes = useMemo(() => {
    if (!schema) return [];
    if (!isDiffMode || !compareBranchName) {
      return nodes;
    }

    const compareBranch = branches.find(b => b.name === compareBranchName);
    if (!compareBranch) return nodes;

    const diffResult = calculateSchemaDiff(schema, compareBranch.schema);

    // Map existing nodes
    const updatedNodes = nodes.map(node => {
      if (node.type === 'tableNode') {
        const tableDiff = diffResult.tables[node.id];
        return {
          ...node,
          data: {
            ...node.data,
            diff: tableDiff || { status: 'unchanged', columns: {} }
          }
        };
      }
      return node;
    });

    // Inject virtual deleted nodes
    const deletedNodes: Node[] = [];
    Object.entries(diffResult.tables).forEach(([tableId, tableDiff]) => {
      if (tableDiff.status === 'deleted') {
        const deletedTable = compareBranch.schema.tables.find(t => t.id === tableId);
        if (deletedTable) {
          const position = compareBranch.nodePositions[tableId] || { x: 100, y: 100 };
          deletedNodes.push({
            id: tableId,
            type: 'tableNode',
            position,
            draggable: false,
            selectable: false,
            data: {
              table: deletedTable,
              diff: tableDiff
            }
          });
        }
      }
    });

    return [...updatedNodes, ...deletedNodes];
  }, [schema, nodes, isDiffMode, compareBranchName, branches]);

  // Namines Flow node/edge'leri `processedNodes`'un (diff modunda tablo
  // node'larına diff bilgisi eklenmiş hâli) ÜZERİNE ekleniyor — böylece
  // branch karşılaştırma modunda da doğru şekilde görünmeye devam ederler.
  /**
   * Flow çubuğundaki "New" düğmesi bir tablo seçme moduna giriyor — kural her
   * zaman bir tabloya bağlı olduğu için (scopeTableId) çubuktan doğrudan
   * oluşturulamıyor, önce çapa tablonun seçilmesi gerekiyor.
   */
  const handleNodeClick = useCallback((_e: React.MouseEvent, node: { id: string; type?: string }) => {
    const { pickingTable, setPickingTable } = useFlowBarStore.getState();
    if (!pickingTable || node.type !== 'tableNode') return;
    const ruleId = useAutomationStore.getState().addRule(node.id, 'TableDeleted', 'Toast');
    useAutomationStore.getState().setSelectedRuleId(ruleId);
    setPickingTable(false);
  }, []);

  const handlePaneClick = useCallback(() => {
    useActiveEdgeMenuStore.getState().close();
    // Boşluğa tıklamak seçim modundan çıkmanın en beklenen yolu; aksi hâlde
    // kullanıcı modu yalnızca çubuktaki düğmeyle kapatabilirdi.
    if (useFlowBarStore.getState().pickingTable) useFlowBarStore.getState().setPickingTable(false);
  }, []);

  const nodesWithAutomation = useMemo(() => {
    const automationNodes = automationRules.map((rule, i) => {
      // Kullanıcı bu düğümü daha önce elle sürüklediyse o konum kazanır —
      // aksi hâlde her render ankor tabloya göre YENİDEN hesaplanan sabit
      // ofsete geri dönerdi ve sürükleme hiç kalıcı olmazdı (bkz.
      // useFlowNodePositionStore'daki açıklama).
      const manualPosition = flowNodePositions[rule.id];
      if (manualPosition) {
        return {
          id: `automation-${rule.id}`,
          type: 'automationNode',
          position: manualPosition,
          data: { ruleId: rule.id },
          measured: AUTOMATION_NODE_SIZE,
          handles: AUTOMATION_NODE_HANDLES,
        };
      }
      const anchor = nodes.find(n => n.id === rule.scopeTableId);
      const anchorX = anchor?.position.x ?? 0;
      const anchorY = anchor?.position.y ?? 0;
      return {
        id: `automation-${rule.id}`,
        type: 'automationNode',
        position: { x: anchorX + 320, y: anchorY + i * 70 },
        data: { ruleId: rule.id },
        measured: AUTOMATION_NODE_SIZE,
        handles: AUTOMATION_NODE_HANDLES,
      };
    });
    return [...processedNodes, ...automationNodes];
  }, [processedNodes, nodes, automationRules, flowNodePositions]);

  const edgesWithAutomation = useMemo(() => {
    const automationEdges = automationRules.map(rule => ({
      id: `automation-edge-${rule.id}`,
      source: rule.scopeTableId,
      // TableNode'un tüm handle'ları bir kolona ait ve id taşıyor; id'siz bir
      // handle olmadığı için sourceHandle verilmezse React Flow kenarı
      // konumlandıramıyor ve HİÇ çizmiyor. Çapa handle'ı bunun için var.
      sourceHandle: FLOW_HANDLE_ID,
      target: `automation-${rule.id}`,
      // Kendi kenar tipi: bir FK ilişkisiyle karıştırılmasın diye üzerinde
      // "Flow" etiketi taşıyor ve kural tetiklendiğinde vurgulanıyor.
      type: 'automationEdge',
      data: { ruleId: rule.id },
      animated: false,
    }));
    return [...edges, ...automationEdges];
  }, [edges, automationRules]);

  useEffect(() => {
    if (!schema && typeof window !== 'undefined') {
      const params = new URLSearchParams(window.location.search);
      if (!params.get('roomId')) {
        router.push('/new');
      }
    }
    setIsGenerating(false);
  }, [schema, router, setIsGenerating]);

  // Unified Edit Mode Toast Alert
  useEffect(() => {
    if (isEditMode) {
      showToast('Manual Editing Mode Active (Right-click: Actions)', 'info');
    }
  }, [isEditMode, showToast]);

  /**
   * Şemasız gelen kullanıcıya BOŞ BİR ŞEMA kuruluyor.
   *
   * Store `schema: null` ile başlıyor ve sayfa bu durumda erken dönüyordu;
   * yani `/canvas`'a ilk kez gelen biri ya boş bir sayfa ya da (oda kimliği
   * otomatik üretildiği için) "Room is Empty" ekranı görüyordu. İkisi de
   * ürünün karşılama ekranı DEĞİL.
   *
   * Boş şema kurulunca normal tuval akışı çalışıyor ve `EmptyCanvasState`
   * devreye giriyor: "AI ile üret / Görselden içe aktar / Şablonlara göz at /
   * Sıfırdan başla". Paylaşılan odaya katılanlar hariç — orada şemanın
   * karşı taraftan gelmesi bekleniyor.
   */
  useEffect(() => {
    const decision = decideCanvasBoot({
      hasSchema: !!schema,
      joinedSharedRoom,
      hasHydrated,
      activeProjectId,
      projects,
    });

    if (decision.action === 'wait') return;

    if (decision.action === 'restore') {
      // preserveProjectName: proje adı persist ediliyor ve şemanınkinden
      // daha güvenilir; geri yükleme onu ezmemeli.
      loadEmptySchema(decision.schema, decision.nodePositions, true);
      return;
    }

    loadEmptySchema({
      schemaId: typeof crypto !== 'undefined' && crypto.randomUUID
        ? crypto.randomUUID()
        : Math.random().toString(36).substring(2, 11),
      name: 'Untitled Schema',
      tables: [],
      relations: [],
    });
  }, [schema, joinedSharedRoom, hasHydrated, activeProjectId, projects, loadEmptySchema]);

  if (!schema) {
    // `joinedSharedRoom`: yalnızca kullanıcı GERÇEKTEN bir davet bağlantısıyla
    // geldiyse eş bekleme ekranı gösteriliyor. Eskiden yalnızca `urlRoomId`
    // kontrol ediliyordu ve o kimliği uygulamanın kendisi üretiyordu — bkz.
    // yukarıdaki not.
    if (joinedSharedRoom && urlRoomId) {
      return <MultiplayerLoadingScreen roomId={urlRoomId} onCancel={() => router.push('/new')} />;
    }
    // Şema yokken `null` DÖNÜLMÜYOR. Store'un başlangıç değeri `schema: null`
    // olduğu için burası yeni kullanıcıda her zaman çalışıyordu ve ekrana
    // BOMBOŞ bir sayfa basıyordu — `EmptyCanvasState` (asıl karşılama ekranı)
    // `!schema` kapısının ötesinde kaldığı için hiç render edilmiyordu.
    // Yukarıdaki efekt boş bir şema kurana kadar geçici bir yükleme durumu.
    return (
      <div
        className="w-full flex items-center justify-center"
        style={{ height: 'calc(100dvh - 52px)' }}
        role="status"
        aria-live="polite"
      >
        <span className="text-body text-content-muted">Preparing your canvas…</span>
      </div>
    );
  }

  return (
    // Header yüksekliği 52px (globals.css). Burada 56px çıkarılıyordu; 4px'lik fark
    // canvas'ı kısa bırakıyordu.
    <div className="w-full bg-surface-900 overflow-hidden relative" style={{ height: 'calc(100dvh - 52px)' }}>
      {/* Ekran okuyucu için sayfa başlığı. ÖLÇÜLDÜ: `/canvas` sayfasında hiç
          `<h1>` yoktu — ekran okuyucu kullanıcısı başlık listesini açtığında
          sayfanın ne olduğunu söyleyen bir giriş göremiyordu ve
          `SchemaTextualSummary`'deki `<h2>`'ler köksüz duruyordu (WCAG 1.3.1).
          Görsel başlık tuvalin kendisi olduğu için `sr-only`. */}
      <h1 className="sr-only">Schema canvas</h1>
      <SchemaTextualSummary />

      {/* Connection Lost Overlay for Read-Only Mode */}
      {isOffline && (
        <div className="absolute inset-0 z-modal bg-scrim/40 backdrop-blur-[2px] flex flex-col items-center justify-center pointer-events-auto">
          <div className="bg-surface-800 border border-danger/25 px-6 py-5 rounded-[var(--radius-modal)] flex flex-col items-center text-center gap-3">
            <span className="flex items-center gap-1.5 bg-danger-subtle text-danger-text border border-danger/20 px-3 py-1 rounded-full text-[10px] font-bold uppercase tracking-widest">
              <AlertTriangle className="w-3 h-3" />
              Connection Lost
            </span>
            <div className="flex flex-col gap-1">
              <h4 className="text-content-primary font-bold text-sm">Read-Only Mode Active</h4>
              <p className="text-content-muted text-[11px] leading-relaxed max-w-[280px]">
                Collaborative session is disconnected. You cannot modify the schema until the connection is restored.
              </p>
            </div>
            <button
              onClick={() => setIsOffline(false)}
              className="mt-2 px-4 py-2 bg-surface-700 hover:bg-surface-600 text-content-secondary text-xs font-semibold rounded-[var(--radius-card)] transition-all cursor-pointer"
            >
              Work Offline (Local Mode)
            </button>
          </div>
        </div>
      )}

      {/* Right Drawer showing Linter Issues & Optimization Suggestions */}
      <DbaIssuePanel
        isOpen={isPanelOpen}
        onClose={() => setIsPanelOpen(false)}
        issues={issues}
        score={score}
        assessment={assessment}
      />

      <ReactFlowProvider>
        <CanvasContextMenu>
          <ReactFlow
            id="react-flow-canvas"
            nodes={nodesWithAutomation}
            edges={edgesWithAutomation}
            onNodesChange={handleNodesChange}
            onEdgesChange={onEdgesChange}
            onConnect={handleConnect}
            onNodesDelete={handleNodesDelete}
            onEdgesDelete={handleEdgesDelete}
            onNodeClick={handleNodeClick}
            onPaneClick={handlePaneClick}
            onMoveStart={() => useActiveEdgeMenuStore.getState().close()}
            // Diff görünümü veya Viewer rolü salt-okunurdur; çevrimdışıyken değişiklik yayınlanamaz → silme tuşunu kapat.
            deleteKeyCode={!canEdit || isOffline ? null : ['Backspace', 'Delete']}
            nodeTypes={nodeTypes}
            edgeTypes={edgeTypes}
            fitView
            onlyRenderVisibleElements={schema.tables.length > 50}
            colorMode={theme === 'light' ? 'light' : 'dark'}
            nodesDraggable={canEdit && !isOffline}
            // Diff görünümü/Viewer rolü salt-okunur ve çevrimdışıyken değişiklik yayınlanamaz.
            // (Düzenleme modu bağlantı kurmayı ENGELLEMEZ — tam tersi beklenir.)
            nodesConnectable={canEdit && !isOffline}
            proOptions={{ hideAttribution: true }}
          >
            <Background
              color={isEditMode ? token('--color-accent-hover') : token('--color-line-solid-strong')}
              variant={BackgroundVariant.Dots}
              gap={20}
              size={1.5}
            />
            
            {schema.tables.length > 0 && (
              <MiniMap
                nodeColor={(node) => {
                  const tableColor = (node.data as TableNodeData | undefined)?.table?.color;
                  if (tableColor) return tableColor;
                  return isEditMode ? token('--color-accent-hover') : token('--color-line-solid-strong');
                }}
                maskColor="color-mix(in srgb, var(--color-scrim) 70%, transparent)"
                className="!hidden md:!block bg-surface-800 border border-line-strong rounded-[var(--radius-modal)] overflow-hidden shadow-2xl"
              />
            )}

            {/* Odadaki diğer kullanıcıların imleçleri (ReactFlow içinde: viewport'a erişir) */}
            <MultiplayerCursors />

            {/* Static Schema Info Panel (DbContext yazan yer sabit ve büyük halinde) */}
            {schema.tables.length > 0 && (
              <Panel id="schema-info-panel" position="top-left" className="!z-sticky bg-surface-800/95 backdrop-blur-md border border-line-strong px-3 py-2.5 lg:p-4 rounded-[var(--radius-card)] !mt-[120px] lg:!mt-4 !ml-2 lg:!ml-4 w-auto max-w-[calc(100vw-1rem)] lg:w-64 select-none pointer-events-auto shadow-2xl">
                <div className="flex items-baseline gap-3 lg:block">
                  <div className="flex items-center gap-2 lg:mb-1 min-w-0">
                    <h2 className="text-sm lg:text-base font-bold text-content-primary truncate tracking-tight" title={schema.name}>{schema.name || 'Untitled Schema'}</h2>
                    {!canEdit && !isDiffMode && (
                      <span className="shrink-0 inline-flex items-center gap-1 text-[10px] font-semibold px-1.5 py-0.5 rounded-full bg-warning-subtle text-warning-text border border-warning/30">
                        <Eye className="w-2.5 h-2.5 shrink-0" />
                        <span>{role} · Read-only</span>
                      </span>
                    )}
                  </div>
                  <div className="text-[11px] lg:text-xs text-content-muted flex flex-wrap items-center gap-2 lg:gap-2.5 font-medium shrink-0">
                    <span>{schema.tables.length} Tables</span>
                    <span className="text-surface-500">·</span>
                    <span>{schema.relations.length} Relations</span>
                    {((schema.triggers?.length ?? 0) > 0 || (schema.storedProcedures?.length ?? 0) > 0) && (
                      <>
                        <span className="text-surface-500">·</span>
                        <button
                          type="button"
                          onClick={() => window.dispatchEvent(new CustomEvent('namines:open-programmability'))}
                          className="text-accent-text hover:text-content-primary underline-offset-2 hover:underline cursor-pointer"
                          title="Open Routines, Triggers & Enums"
                        >
                          {(schema.storedProcedures?.length ?? 0)} Procs / {(schema.triggers?.length ?? 0)} Triggers
                        </button>
                      </>
                    )}
                  </div>
                </div>
                {/* Branch denetimi ve tablo listesi masaüstü araçları */}
                <div className="hidden lg:block">
                  <BranchControlPanel />
                  <TableZoomList tables={schema.tables} />
                </div>
              </Panel>
            )}
          </ReactFlow>
        </CanvasContextMenu>

        {/* Draggable Panels */}
        <ToolbarPanel />
        {schema.tables.length > 0 && <RegionalPromptPanel />}
        {schema.tables.length > 0 && <CanvasExportToolbar />}
        <ConflictResolverModal />

        {/* Namines Flow çubuğu */}
        {schema.tables.length > 0 && <NaminesFlowBar />}

        {/* Canvas arama (ReactFlowProvider içinde olmalı — fitBounds kullanır) */}
        <CanvasSearch
          isOpen={isSearchOpen}
          onClose={() => setIsSearchOpen(false)}
        />
        <TableFocusListener />
      </ReactFlowProvider>

      <EmptyCanvasState />
      <VisionImportHost />

      <TableEditorDrawer />
      <ProgrammabilityDrawer />
      <AutomationRuleDrawer />
      <SqlExplorerPanel />
      <AIGatewayModal />

      <SchemaTemplateGallery
        isOpen={isTemplateGalleryOpen}
        onClose={() => setIsTemplateGalleryOpen(false)}
      />
    </div>
  );
}

function TableFocusListener() {
  const { fitBounds, fitView, getNode } = useReactFlow();
  const tables = useSchemaStore(s => s.schema?.tables || []);
  const searchParams = useSearchParams();

  useEffect(() => {
    const handleFitView = () => {
      setTimeout(() => {
        fitView({ padding: 0.15, duration: 350 });
      }, 50);
    };
    window.addEventListener('namines:fit-view', handleFitView);
    return () => window.removeEventListener('namines:fit-view', handleFitView);
  }, [fitView]);

  useEffect(() => {
    const handler = (e: Event) => {
      const customEvent = e as CustomEvent<{ tableName?: string; tableId?: string }>;
      const { tableName, tableId } = customEvent.detail || {};
      const target = tables.find(t => t.id === tableId || t.name === tableName);
      if (!target) return;
      const node = getNode(target.id);
      if (!node) return;
      const { x, y } = node.position;
      const w = (node.measured?.width ?? node.width ?? 320) as number;
      const h = (node.measured?.height ?? node.height ?? 200) as number;
      fitBounds({ x, y, width: w, height: h }, { padding: 0.3, duration: 400 });
    };

    window.addEventListener('namines:focus-table', handler);
    return () => window.removeEventListener('namines:focus-table', handler);
  }, [tables, getNode, fitBounds]);

  useEffect(() => {
    const tableName = searchParams.get('table');
    if (!tableName) return;
    const target = tables.find(t => t.name.toLowerCase() === tableName.toLowerCase());
    if (!target) return;
    const timer = setTimeout(() => {
      const node = getNode(target.id);
      if (!node) return;
      const { x, y } = node.position;
      const w = (node.measured?.width ?? node.width ?? 320) as number;
      const h = (node.measured?.height ?? node.height ?? 200) as number;
      fitBounds({ x, y, width: w, height: h }, { padding: 0.3, duration: 400 });
    }, 250);
    return () => clearTimeout(timer);
  }, [searchParams, tables, getNode, fitBounds]);

  return null;
}

function TableZoomList({ tables }: { tables: { id: string; name: string; color?: string }[] }) {
  const { fitBounds, getNode } = useReactFlow();
  const [open, setOpen] = useState(false);

  if (tables.length === 0) return null;

  const zoomTo = (tableId: string) => {
    const node = getNode(tableId);
    if (!node) return;
    const { x, y } = node.position;
    const w = (node.measured?.width ?? node.width ?? 320) as number;
    const h = (node.measured?.height ?? node.height ?? 200) as number;
    fitBounds({ x, y, width: w, height: h }, { padding: 0.3, duration: 400 });
  };

  return (
    <div className="mt-3 border-t border-line pt-3 relative z-10">
      <button
        type="button"
        onClick={() => setOpen(v => !v)}
        className="flex items-center justify-between w-full text-xs font-semibold text-content-secondary hover:text-content-primary transition-colors cursor-pointer"
      >
        <span>Tables ({tables.length})</span>
        <span className="text-[10px] text-content-muted">{open ? '▲' : '▼'}</span>
      </button>
      {open && (
        <div className="mt-2 flex flex-col gap-1 max-h-52 overflow-y-auto pr-1">
          {tables.map(t => (
            <button
              key={t.id}
              type="button"
              onClick={() => zoomTo(t.id)}
              className="flex items-center gap-2 px-2.5 py-1.5 rounded-[var(--radius-control)] text-xs text-content-secondary hover:text-content-primary hover:bg-surface-700/80 transition-colors text-left cursor-pointer w-full truncate border border-transparent hover:border-line"
            >
              <span
                className="w-2 h-2 rounded-full shrink-0 border border-line"
                style={{ backgroundColor: t.color || 'var(--color-surface-500)' }}
              />
              <span className="truncate font-mono font-medium text-[11px]">{t.name}</span>
            </button>
          ))}
        </div>
      )}
    </div>
  );
}

function MultiplayerLoadingScreen({ roomId, onCancel }: { roomId: string; onCancel: () => void }) {
  const { loadFromSchema } = useSchemaStore();
  const [status, setStatus] = useState<'connecting' | 'timeout'>('connecting');

  useEffect(() => {
    const timer = setTimeout(() => {
      setStatus('timeout');
    }, 6000); // 6 seconds wait time for peer discovery

    return () => clearTimeout(timer);
  }, []);

  const handleStartBlank = () => {
    const emptySchema = {
      schemaId: typeof crypto !== 'undefined' && crypto.randomUUID ? crypto.randomUUID() : Math.random().toString(36).substring(2, 11),
      name: 'Shared Room Project',
      tables: [],
      relations: []
    };
    loadFromSchema(emptySchema);
  };

  return (
    <div className="fixed inset-0 z-max bg-surface-900 flex flex-col items-center justify-center font-sans">
      <div className="relative bg-surface-800 border border-line-strong p-6 rounded-[var(--radius-modal)] shadow-[0_20px_60px_color-mix(in srgb, var(--color-scrim) 60%, transparent)] flex flex-col items-center text-center max-w-sm w-full mx-4 gap-5">

        <div className="flex items-center justify-center w-12 h-12 rounded-[var(--radius-card)] bg-surface-600 border border-line">
          <Loader2 className="w-5 h-5 text-accent-text animate-spin" />
        </div>

        <div className="flex flex-col gap-1.5">
          <h3 className="text-sm font-bold text-content-primary">
            {status === 'connecting' ? 'Connecting to Room' : 'Room is Empty'}
          </h3>
          <p className="text-content-muted font-mono text-[11px] bg-surface-700 border border-line px-2.5 py-1 rounded-[var(--radius-control)]">
            Room ID: {roomId}
          </p>
          <p className="text-content-muted text-xs leading-relaxed max-w-sm mt-1">
            {status === 'connecting'
              ? 'Establishing real-time connection and retrieving the shared schema from active peers...'
              : 'Connected to room session. No schema broadcast has been published yet.'}
          </p>
        </div>

        {status === 'connecting' ? (
          <button
            onClick={onCancel}
            className="w-full py-2.5 bg-surface-700 hover:bg-surface-600 text-content-muted hover:text-content-primary font-semibold text-xs rounded-[var(--radius-control)] border border-line-strong transition-all cursor-pointer"
          >
            Cancel and Return
          </button>
        ) : (
          <div className="flex flex-col gap-2 w-full">
            <button
              onClick={handleStartBlank}
              className="w-full py-2.5 bg-content-primary hover:bg-content-secondary text-surface-900 font-semibold text-xs rounded-[var(--radius-control)] transition-all cursor-pointer"
            >
              Start Clean Schema (Host Room)
            </button>
            <button
              onClick={onCancel}
              className="w-full py-2.5 bg-surface-700 hover:bg-surface-600 text-content-muted hover:text-content-secondary font-semibold text-xs rounded-[var(--radius-control)] border border-line-strong transition-all cursor-pointer"
            >
              Return to Main Menu
            </button>
          </div>
        )}
      </div>
    </div>
  );
}
