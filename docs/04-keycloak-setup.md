# Keycloak setup and mapping guide

Use Keycloak 26.8.2 as the reported baseline. Apply the configuration separately to dev, test, and production. The API specification describes which identities may access each scope. This guide proposes the identity mapping and lists checks to complete before deployment.

## Set up the organizations and applications

1. In the relevant realm, enable Organizations and create one organization per tenant. Record each stable organization ID and alias.
2. Identify the Keycloak clients that represent logical applications. Enroll those clients explicitly in the application's registry mapping. Keep the browser UI, API audience, and pair service-account clients separate from the logical application list.
3. For each environment, maintain the mapping between organization ID, logical application client ID, and consuming service-account client identity. Agree how the API discovers the enrolled clients and bindings before implementation.

## Set up human access

1. Create a public OpenID Connect client for the admin UI. Enable authorization code with PKCE S256 and set exact redirect URIs and web origins for the environment.
2. Configure tokens issued to the UI for the configuration API audience. Configure the API with its expected issuer and audience. Check role scope mappings so the chosen API roles are available to the appropriate client.
3. Create a dedicated platform administrator role. Keep it separate from any organization-group role. Create the roles used for editing and shared grants. Set membership and role assignment in Keycloak. Set the shared key-and-scope grant in the configuration platform.
4. For tenant-scoped editing, the proposed mapping is an application-specific client role on a group inside the organization. The organization identifies the tenant, and the role identifies the application and edit privilege.
5. Open Client scopes, select the organization scope, and open Mappers. Keep the Organization Membership mapper and add Organization Group Membership to the same scope. Set the membership mapper to include the organization ID. Set the group mapper to Add to access token and Add group role mappings.
6. Attach the scope to the UI client. If optional, request it during sign-in. If the UI needs all memberships in one token, verify organization:* through the actual login flow before relying on it.

Use organization.<alias>.resource_access.<application-client-id>.roles for the proposed tenant-scoped client-role mapping, resolving the organization by its stable ID. Never treat a flattened top-level role as evidence of a tenant assignment.

The Keycloak 26.8.2 guide documents nested organization-group roles. Issue #52764 reports that these roles are absent from top-level realm_access and resource_access on 26.7.3 (reported version; not yet checked on 26.8.2) but can appear through the nested mapper. The deployed 26.8.2 behavior still needs to be demonstrated on your realm and login flows.

- [Keycloak 26.8.2 Server Administration Guide](https://www.keycloak.org/docs/26.8.2/server_admin/)
- [Keycloak issue #52764 on top-level organization-group roles](https://github.com/keycloak/keycloak/issues/52764)
- [Keycloak issue #43635 on a separate realm-level identity-provider claim issue](https://github.com/keycloak/keycloak/issues/43635)

## Set up one service account per pair

1. Create one confidential OpenID Connect client for each authorized application–tenant pair. Enable Client authentication and Service accounts roles. Use client credentials and make the credential available through Azure Key Vault or the approved secret integration.
2. Grant only consumer permissions and include the configuration API audience. Register the trusted token client identity against the single authorized pair.
3. Verify a fresh token has the expected issuer, audience, and client identity. Check that the account can read and subscribe for its pair and receives a denial for other pairs and administrative operations.

## Admin REST API access on Keycloak 26.8.2

If a client calls the Keycloak Admin REST API (for example the registry sync, the default registry source), Keycloak 26.8.2 requires the built-in `kc-admin-api` client scope as a Default scope on that client, in addition to the `realm-management` roles. Without it the call returns 401 even when the roles are correct. Verify with a fresh token and a real Admin REST call. Details: docs/keycloak/README.md, section 4a.

## Verify the authorization model

| Scenario | Expected result |
|---|---|
| Administrator signs in | Dedicated platform role allows cross-tenant administration. |
| Editor in Tenant A only | Token contains the nested grant for A. Requests using Tenant B receive no editor permission. |
| User has different roles in A and B | API evaluates each organization's role independently. |
| User signs in through each supported provider | Real access tokens contain the correct organization ID and nested role. Test initial sign-in and refresh, including Entra flows if used. |
| User has an explicit shared role | API permits exactly the designated shared access under the agreed policy, independently of pair assignment. |
| Missing, malformed, or wrong-environment claims | API denies the affected action. |

Inspect access tokens issued by the real login flow in test. If required claims are missing, keep the affected permissions disabled until a working mapper or an alternative identity mapping is verified.

## Implementation notes (backend)
The API reads the claims described above from configuration with these defaults: API scope `configuration-api`, platform administrator = client role `platform-admin` on the API audience client, pair editor role `configuration-editor`, organization-derived authorization **disabled** (`Authorization:OrganizationClaimsEnabled=false`). For the registry sync (owner decision Q1 B) mark logical application clients with the attribute `configuration.application=true` and give each pair consumer client the attributes `configuration.application-client-id` and `configuration.organization-id`. A prepared realm fixture, verification script and the AC6 checklist are in `docs/keycloak/` (the registry sync is verified against the Keycloak 26.8.2 dev realm; organization-derived authorization is still unverified and stays OFF).
