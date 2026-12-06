import { z } from './zod';

const schema = z.object({
  environmentName: z.string().min(1),
  environmentKind: z.string(),
  keycloakUrl: z.url({ protocol: /^https?$/ }),
  realm: z.string().min(1),
  clientId: z.string().min(1),
});

export type RuntimeConfig = z.infer<typeof schema>;

export function parseRuntimeConfig(data: unknown): RuntimeConfig {
  return schema.parse(data);
}

/** /config.json is supplied by each environment; one build serves all of them (ADR-0005 section 6). */
export async function loadRuntimeConfig(): Promise<RuntimeConfig> {
  const response = await fetch('/config.json', { cache: 'no-store' });
  if (!response.ok) throw new Error(`config.json answered ${response.status}.`);
  return parseRuntimeConfig(await response.json());
}
