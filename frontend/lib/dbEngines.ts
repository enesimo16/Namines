export const CANONICAL_DB_ENGINES = [
  'PostgreSQL',
  'MySQL',
  'MSSQL',
  'SQLite',
  'Oracle',
  'MariaDB',
] as const;

export type CanonicalDbEngine = (typeof CANONICAL_DB_ENGINES)[number];

export const PROGRAMMABILITY_ENGINES = [
  'PostgreSQL',
  'MSSQL',
  'MySQL',
  'MariaDB',
  'Oracle',
  'SQLite',
] as const;

export const HUB_FILTER_ENGINES = [
  'All Engines',
  'PostgreSQL',
  'MySQL',
  'SQLite',
  'SQL Server',
  'MariaDB',
] as const;

export const HUB_SETTINGS_ENGINES = [
  'PostgreSQL',
  'MySQL',
  'SQLite',
  'SQL Server',
  'MariaDB',
  'CockroachDB',
] as const;

export const LANDING_ENGINE_RELEASES = [
  'PostgreSQL 17',
  'MySQL 8.4',
  'SQLite 3',
  'SQL Server 2022',
  'Oracle DB 23ai',
  'MariaDB 10.5',
] as const;

export const SALES_ENGINE_OPTIONS = [
  'PostgreSQL (12-17)',
  'MySQL (8.0+)',
  'SQL Server (2019+)',
  'Oracle Database',
  'MariaDB (10.5+)',
  'Multi-engine / Heterogeneous',
] as const;

export function normalizeDbEngine(raw?: string | null): CanonicalDbEngine {
  const normalized = (raw ?? '').trim().toLowerCase();
  if (normalized === 'mssql' || normalized === 'sql server' || normalized === 'sqlserver') return 'MSSQL';
  if (normalized === 'mysql') return 'MySQL';
  if (normalized === 'sqlite' || normalized === 'sqlite3') return 'SQLite';
  if (normalized === 'oracle') return 'Oracle';
  if (normalized === 'mariadb') return 'MariaDB';
  return 'PostgreSQL';
}

export function formatDbEngineLabel(raw?: string | null): string {
  const canonical = normalizeDbEngine(raw);
  return canonical === 'MSSQL' ? 'SQL Server' : canonical;
}
