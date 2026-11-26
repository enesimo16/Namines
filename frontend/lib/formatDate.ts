export type DateLocale = 'en' | 'tr';

/**
 * Formats a timestamp as a compact relative duration localized to `en` or `tr`.
 */
export function formatRelativeTime(
  dateInput?: string | number | null,
  locale: DateLocale = 'en',
): string {
  if (!dateInput) return '';
  const date = typeof dateInput === 'number' ? new Date(dateInput) : new Date(dateInput);
  if (Number.isNaN(date.getTime())) return '';
  const diffSec = Math.max(0, Math.floor((Date.now() - date.getTime()) / 1000));
  if (diffSec < 60) return locale === 'tr' ? 'şimdi' : 'Just now';
  if (diffSec < 3600) {
    const mins = Math.floor(diffSec / 60);
    return locale === 'tr' ? `${mins}d önce` : `${mins}m ago`;
  }
  if (diffSec < 86400) {
    const hours = Math.floor(diffSec / 3600);
    return locale === 'tr' ? `${hours}s önce` : `${hours}h ago`;
  }
  const days = Math.floor(diffSec / 86400);
  return locale === 'tr' ? `${days}g önce` : `${days}d ago`;
}

/**
 * Formats an ISO date string as a relative label within the past 7 days,
 * or a locale-aware short calendar date beyond 7 days.
 */
export function formatShortDate(
  iso: string,
  locale: DateLocale = 'en',
): string {
  const d = new Date(iso);
  if (Number.isNaN(d.getTime())) return '';
  const diffMs = Date.now() - d.getTime();
  const diffDays = Math.floor(diffMs / 86400000);
  if (diffDays < 7) {
    return formatRelativeTime(d.getTime(), locale);
  }
  return d.toLocaleDateString(locale === 'tr' ? 'tr-TR' : 'en-US', {
    day: 'numeric',
    month: 'short',
    year: 'numeric',
  });
}
