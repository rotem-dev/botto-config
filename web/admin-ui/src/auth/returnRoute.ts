/** Keeps the wanted route (never a token) across the sign-in redirect, whose redirect URI is the site root (ADR-0005). */
const KEY = 'configuration-admin-ui.returnRoute';

function isLocalRoute(route: string): boolean {
  return route.startsWith('/') && !route.startsWith('//') && !route.startsWith('/\\');
}

export function rememberRoute(location: Location = window.location): void {
  // A sign-in callback carries state in the fragment or query; it is not a route to come back to.
  if (/[#&?](state|code|error)=/.test(location.hash + location.search)) return;
  const route = location.pathname + location.search;
  try {
    if (route === '/') window.sessionStorage.removeItem(KEY);
    else window.sessionStorage.setItem(KEY, route);
  } catch {
    /* storage blocked: the user lands on the start page */
  }
}

export function takeRoute(): string | undefined {
  try {
    const route = window.sessionStorage.getItem(KEY);
    window.sessionStorage.removeItem(KEY);
    return route && isLocalRoute(route) ? route : undefined;
  } catch {
    return undefined;
  }
}
