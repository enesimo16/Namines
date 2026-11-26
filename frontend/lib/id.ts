/**
 * Generates a unique client-side identifier using Web Crypto when available,
 * falling back to a timestamp-prefixed random string in constrained environments.
 */
export function genId(): string {
  return typeof crypto !== 'undefined' && crypto.randomUUID
    ? crypto.randomUUID()
    : Math.random().toString(36).slice(2) + Date.now().toString(36);
}
