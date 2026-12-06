/** The fixture users of docs/keycloak and the environment variables that hold their passwords. Names only. */
export const USERS = {
  admin: { name: 'admin-user', variable: 'VERIFY_ADMIN_PASSWORD' },
  editorAcme: { name: 'editor-acme', variable: 'VERIFY_EDITOR_ACME_PASSWORD' },
  editorBoth: { name: 'editor-both', variable: 'VERIFY_EDITOR_BOTH_PASSWORD' },
  shared: { name: 'shared-user', variable: 'VERIFY_SHARED_PASSWORD' },
};

/** The variables that are missing or empty. */
export const missingVariables = (env) =>
  Object.values(USERS)
    .map((user) => user.variable)
    .filter((variable) => !env[variable]);
