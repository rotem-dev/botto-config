import { http, HttpResponse } from 'msw';
import type { ChangeSetRequest, DefinitionInput, GrantInput, RollbackRequest } from '../api/types';
import { meOf, type Failure, type Persona, type World } from './world';

const noStore = { 'Cache-Control': 'no-store', 'X-Content-Type-Options': 'nosniff' };

const titles: Record<number, [string, string]> = {
  403: ['forbidden', 'The operation is not permitted.'],
  404: ['not-found', 'Not found.'],
  409: ['conflict', 'The state changed since it was read.'],
  422: ['validation', 'Validation failed'],
  428: ['precondition-required', 'If-Match is required.'],
};

export function problem({ status, errors }: { status: number; errors: Failure['errors'] }) {
  const [slug, title] = titles[status] ?? ['error', 'Error'];
  return HttpResponse.json(
    { type: `https://configuration.example/problems/${slug}`, title, status, errors },
    { status, headers: { ...noStore, 'Content-Type': 'application/problem+json' } },
  );
}

const json = (body: object, status = 200) => HttpResponse.json(body, { status, headers: noStore });

export function handlers(world: World, persona: Persona) {
  const replies = new Map<string, { body: string; result: object }>();
  const forbidden = () => problem({ status: 403, errors: [] });
  /** An administrator route: refused without the capability. */
  const guarded =
    (capability: 'manageDefinitions' | 'manageSharedGrants' | 'manageRegistry', answer: (info: { request: Request; id: string; query: URLSearchParams }) => unknown) =>
    async ({ request, params }: { request: Request; params: Record<string, unknown> }) => {
      if (!meOf[persona].capabilities[capability]) return forbidden();
      return (await answer({ request, id: String(params.id ?? ''), query: new URL(request.url).searchParams })) as Response;
    };
  const reply = (outcome: Failure | { status: number; body: unknown }) => {
    if (!('body' in outcome)) return problem(outcome);
    if (outcome.status === 204) return new HttpResponse(null, { status: 204, headers: noStore });
    return json(outcome.body as object, outcome.status);
  };
  const flag = (value: string | null) => (value === null ? undefined : value === 'true');
  return [
    http.get('*/v1/admin/me', () => json(meOf[persona])),
    http.get('*/v1/admin/tenants', () => json({ items: world.tenants(persona) })),
    http.get('*/v1/admin/applications', () => json({ items: world.applications(persona) })),
    http.get(
      '*/v1/admin/key-definitions',
      guarded('manageDefinitions', ({ query }) =>
        json(
          world.admin.list({
            includeRetired: query.get('includeRetired') === 'true',
            search: query.get('search') ?? undefined,
            cursor: query.get('cursor') ?? undefined,
            limit: Number(query.get('limit') ?? 50),
          }),
        ),
      ),
    ),
    http.post('*/v1/admin/key-definitions', guarded('manageDefinitions', async ({ request }) => reply(world.admin.create((await request.json()) as DefinitionInput)))),
    // The retire route is a suffix on the id; it has to be matched before the plain id.
    http.post(
      /\/v1\/admin\/key-definitions\/[^/]+:retire$/,
      guarded('manageDefinitions', ({ request }) =>
        reply(world.admin.retire(new URL(request.url).pathname.split('/').pop()!.replace(':retire', ''), request.headers.get('If-Match'))),
      ),
    ),
    http.get('*/v1/admin/key-definitions/:id', guarded('manageDefinitions', ({ id }) => reply(world.admin.get(id)))),
    http.put(
      '*/v1/admin/key-definitions/:id',
      guarded('manageDefinitions', async ({ request, id }) => reply(world.admin.update(id, (await request.json()) as DefinitionInput, request.headers.get('If-Match')))),
    ),
    http.get('*/v1/admin/shared-grants', guarded('manageSharedGrants', () => json(world.admin.grants()))),
    http.post('*/v1/admin/shared-grants', guarded('manageSharedGrants', async ({ request }) => reply(world.admin.grant((await request.json()) as GrantInput)))),
    http.delete('*/v1/admin/shared-grants/:id', guarded('manageSharedGrants', ({ id }) => reply(world.admin.revoke(id)))),
    http.get('*/v1/admin/registry/sync-status', guarded('manageRegistry', () => json(world.admin.syncStatus()))),
    http.get('*/v1/admin/registry/changes', guarded('manageRegistry', ({ query }) => json(world.admin.registryChanges(query.get('entityType') ?? undefined)))),
    http.get('*/v1/admin/registry/tenants', guarded('manageRegistry', ({ query }) => json(world.admin.registry('tenants', flag(query.get('active')))))),
    http.get('*/v1/admin/registry/applications', guarded('manageRegistry', ({ query }) => json(world.admin.registry('applications', flag(query.get('active')))))),
    http.get('*/v1/admin/registry/service-accounts', guarded('manageRegistry', ({ query }) => json(world.admin.registry('service-accounts', flag(query.get('active')))))),
    http.get('*/v1/admin/settings', ({ request }) => {
      const query = new URL(request.url).searchParams;
      const optional = (name: string) => query.get(name) ?? undefined;
      return json(
        world.settings(persona, {
          tenantId: optional('tenantId'),
          applicationId: optional('applicationId'),
          scope: optional('scope'),
          search: optional('search'),
          cursor: optional('cursor'),
          limit: Number(query.get('limit') ?? 50),
          definitionIds: query.getAll('definitionId'),
        }),
      );
    }),
    http.get('*/v1/admin/history', ({ request }) => {
      const query = new URL(request.url).searchParams;
      const optional = (name: string) => query.get(name) ?? undefined;
      return json(
        world.history(persona, {
          definitionId: optional('definitionId'),
          scope: optional('scope'),
          tenantId: optional('tenantId'),
          applicationId: optional('applicationId'),
          cursor: optional('cursor'),
          limit: Number(query.get('limit') ?? 50),
        }),
      );
    }),
    http.post('*/v1/admin/rollbacks', async ({ request }) => {
      const outcome = world.rollback(persona, (await request.json()) as RollbackRequest);
      return outcome.status === 200 ? json(outcome.body) : problem(outcome);
    }),
    http.post('*/v1/admin/change-sets', async ({ request }) => {
      const body = await request.text();
      const key = request.headers.get('Idempotency-Key');
      const earlier = key ? replies.get(key) : undefined;
      if (earlier) {
        if (earlier.body === body) return json(earlier.result, 201);
        return problem({ status: 422, errors: [{ pointer: '', code: 'idempotency_key_reuse', message: 'The key was used for another request.' }] });
      }
      const sent = JSON.parse(body) as ChangeSetRequest;
      const outcome = world.apply(persona, sent.operations, sent.note);
      if (outcome.status !== 201) return problem(outcome);
      if (key) replies.set(key, { body, result: outcome.body });
      return json(outcome.body, 201);
    }),
  ];
}
