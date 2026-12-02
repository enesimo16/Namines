import { create } from 'zustand';

export interface CursorPosition {
  userName: string;
  x: number;
  y: number;
  color: string;
}

export interface TableLockInfo {
  tableId: string;
  connectionId: string;
  userName: string;
  acquiredAtUtc?: string;
}

interface MultiplayerState {
  roomId: string | null;
  userName: string | null;
  selfConnectionId: string | null;
  isConnected: boolean;
  isOffline: boolean;
  cursors: Record<string, CursorPosition>;
  tableLocks: Record<string, TableLockInfo>;
  setRoomInfo: (roomId: string | null, userName: string | null) => void;
  setSelfConnectionId: (connectionId: string | null) => void;
  setIsConnected: (isConnected: boolean) => void;
  setIsOffline: (isOffline: boolean) => void;
  updateCursor: (connectionId: string, position: CursorPosition) => void;
  removeCursor: (connectionId: string) => void;
  clearCursors: () => void;
  setTableLocks: (locks: TableLockInfo[]) => void;
  clearTableLocks: () => void;
}

export const useMultiplayerStore = create<MultiplayerState>((set) => ({
  roomId: null,
  userName: null,
  selfConnectionId: null,
  isConnected: false,
  isOffline: false,
  cursors: {},
  tableLocks: {},
  setRoomInfo: (roomId, userName) => set({ roomId, userName }),
  setSelfConnectionId: (selfConnectionId) => set({ selfConnectionId }),
  setIsConnected: (isConnected) => set({ isConnected }),
  setIsOffline: (isOffline) => set({ isOffline }),
  updateCursor: (connectionId, position) => set((state) => ({
    cursors: { ...state.cursors, [connectionId]: position }
  })),
  removeCursor: (connectionId) => set((state) => {
    const next = { ...state.cursors };
    delete next[connectionId];
    return { cursors: next };
  }),
  clearCursors: () => set({ cursors: {} }),
  setTableLocks: (locks) => set(() => {
    const next: Record<string, TableLockInfo> = {};
    for (const lock of locks) {
      if (lock?.tableId) next[lock.tableId] = lock;
    }
    return { tableLocks: next };
  }),
  clearTableLocks: () => set({ tableLocks: {} }),
}));
