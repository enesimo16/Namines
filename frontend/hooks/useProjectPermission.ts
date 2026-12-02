import { useProjectHistoryStore } from '../store/useProjectHistoryStore';
import { useBranchStore } from '../store/useBranchStore';

const READ_ONLY_ROLES = new Set(['Viewer', 'Billing']);

/**
 * Aktif proje için düzenleme yetkisi (`01-SIRADAKI-ISLER.md` §2).
 * Yerel (henüz buluta bağlı olmayan) projelerde varsayılan olarak `canEdit = true`.
 * Gerçek yetki kapısı sunucudadır; burası yalnızca arayüzü dürüst tutar.
 */
export function useProjectPermission() {
  const activeProjectId = useProjectHistoryStore(s => s.activeProjectId);
  const project = useProjectHistoryStore(s =>
    s.activeProjectId ? s.projects.find(p => p.id === s.activeProjectId) : undefined,
  );
  const isDiffMode = useBranchStore(s => s.isDiffMode);

  if (!activeProjectId || !project) {
    return {
      canEdit: !isDiffMode,
      isReadOnly: isDiffMode,
      role: 'Owner',
    };
  }

  const role = project.role ?? 'Owner';
  const roleEditable = project.canEdit !== false && !READ_ONLY_ROLES.has(role);
  const canEdit = roleEditable && !isDiffMode;

  return {
    canEdit,
    isReadOnly: !canEdit,
    role,
  };
}
