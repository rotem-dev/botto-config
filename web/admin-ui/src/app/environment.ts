export type EnvironmentKind = 'development' | 'test' | 'production';

/**
 * The band style. Anything unknown, or a configured name that differs from the service's own, is shown as
 * production: the careful choice (ADR-0005). `dev` is accepted as a short form of `development`.
 */
export function bandKind(configuredKind: string, configuredName: string, reportedName: string): EnvironmentKind {
  if (configuredName !== reportedName) return 'production';
  if (configuredKind === 'development' || configuredKind === 'dev') return 'development';
  if (configuredKind === 'test') return 'test';
  return 'production';
}
