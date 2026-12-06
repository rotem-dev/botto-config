export interface TestUser {
  name: string;
  variable: string;
}
export const USERS: Record<'admin' | 'editorAcme' | 'editorBoth' | 'shared', TestUser>;
export function missingVariables(env: Record<string, string | undefined>): string[];
