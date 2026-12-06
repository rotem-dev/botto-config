import { createContext, useCallback, useContext } from 'react';
import { useLocation, useNavigate, type createMemoryRouter, type Location, type NavigateOptions } from 'react-router';

/** A router of `createBrowserRouter` or, in the tests, of `createMemoryRouter`: both are of this type. */
export type DataRouter = ReturnType<typeof createMemoryRouter>;

export const RouterContext = createContext<DataRouter | undefined>(undefined);

/**
 * The address as the router has it at the moment of asking. `useLocation` gives the one of the last rendering, which
 * can be older: the router's updates are transitions, and React may render an urgent update (a timer, the end of a
 * request) before them.
 */
export function useLiveLocation(): () => Location {
  const router = useContext(RouterContext);
  if (!router) throw new Error('No router.');
  return useCallback(() => router.state.location, [router]);
}

/**
 * Changes some of the query parameters of this screen and keeps all others as they are at that moment, so that a late
 * change (the search, applied a while after the typing) cannot bring back what was left meanwhile. Once the router is
 * on another screen, nothing happens, also if that screen is not shown yet.
 */
export function useChangeSearch() {
  const live = useLiveLocation();
  const navigate = useNavigate();
  const { pathname } = useLocation();
  return useCallback(
    (change: (params: URLSearchParams) => void, options?: NavigateOptions) => {
      const now = live();
      if (now.pathname !== pathname) return;
      const next = new URLSearchParams(now.search);
      change(next);
      void navigate(`?${next}`, options);
    },
    [live, navigate, pathname],
  );
}
