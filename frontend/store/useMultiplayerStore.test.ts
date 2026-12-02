// @vitest-environment jsdom
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';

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

const { useMultiplayerStore } = await import('./useMultiplayerStore');
const { useProjectHistoryStore } = await import('./useProjectHistoryStore');
const { useBranchStore } = await import('./useBranchStore');
const { useProjectPermission } = await import('../hooks/useProjectPermission');

describe('useMultiplayerStore & useProjectPermission — işbirliği kilitleri ve rol bazlı UI', () => {
  beforeEach(() => {
    useMultiplayerStore.setState({
      roomId: null,
      userName: null,
      selfConnectionId: null,
      isConnected: false,
      isOffline: false,
      cursors: {},
      tableLocks: {},
    });
    useProjectHistoryStore.setState({
      projects: [],
      activeProjectId: null,
    } as never);
    useBranchStore.setState({ isDiffMode: false } as never);
  });

  it('setTableLocks tablo kimliğine göre haritalar ve clearTableLocks temizler', () => {
    useMultiplayerStore.getState().setSelfConnectionId('conn-self');
    useMultiplayerStore.getState().setTableLocks([
      { tableId: 't_orders', connectionId: 'conn-peer', userName: 'Ada' },
      { tableId: 't_users', connectionId: 'conn-self', userName: 'Me' },
    ]);

    const locks = useMultiplayerStore.getState().tableLocks;
    expect(Object.keys(locks)).toEqual(['t_orders', 't_users']);
    expect(locks.t_orders.userName).toBe('Ada');
    expect(useMultiplayerStore.getState().selfConnectionId).toBe('conn-self');

    useMultiplayerStore.getState().clearTableLocks();
    expect(useMultiplayerStore.getState().tableLocks).toEqual({});
  });

  it('useProjectPermission Viewer rolünde salt-okunur, Editor/Owner ve yerel projede düzenlenebilir döner', () => {
    // Yerel (henüz buluta bağlanmamış) proje düzenlenebilir
    const localHook = renderHook(() => useProjectPermission());
    expect(localHook.result.current.canEdit).toBe(true);
    expect(localHook.result.current.isReadOnly).toBe(false);

    // Viewer rolündeki ekip projesi salt-okunur
    act(() => {
      useProjectHistoryStore.setState({
        activeProjectId: 'p-team',
        projects: [
          {
            id: 'p-team',
            name: 'Shared App',
            createdAt: '2026-01-01T00:00:00Z',
            updatedAt: '2026-01-01T00:00:00Z',
            dbType: 'PostgreSQL',
            schema: { schemaId: 's1', name: 'Shared App', tables: [], relations: [] },
            nodePositions: {},
            role: 'Viewer',
            canEdit: false,
          },
        ],
      } as never);
    });
    expect(localHook.result.current.canEdit).toBe(false);
    expect(localHook.result.current.isReadOnly).toBe(true);
    expect(localHook.result.current.role).toBe('Viewer');

    // Editor rolüne geçince düzenleme açılır, diff modunda tekrar salt-okunur olur
    act(() => {
      useProjectHistoryStore.setState({
        projects: [
          {
            id: 'p-team',
            name: 'Shared App',
            createdAt: '2026-01-01T00:00:00Z',
            updatedAt: '2026-01-01T00:00:00Z',
            dbType: 'PostgreSQL',
            schema: { schemaId: 's1', name: 'Shared App', tables: [], relations: [] },
            nodePositions: {},
            role: 'Editor',
            canEdit: true,
          },
        ],
      } as never);
    });
    expect(localHook.result.current.canEdit).toBe(true);

    act(() => {
      useBranchStore.setState({ isDiffMode: true } as never);
    });
    expect(localHook.result.current.canEdit).toBe(false);
  });
});
