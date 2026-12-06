import { lazy, type ComponentType } from 'react';
import { createBrowserRouter, Navigate, Outlet, useLocation, useOutletContext, type RouteObject } from 'react-router';
import { AppShell } from './AppShell';
import { Guard, NotFoundPage, RouteErrorPage } from './pages';

/** Each screen is its own chunk, loaded when it is first opened. AppShell shows the fallback. */
const page = <M extends Record<K, ComponentType>, K extends keyof M>(load: () => Promise<M>, name: K) =>
  lazy(async () => ({ default: (await load())[name] }));

const SettingsPage = page(() => import('../features/settings/SettingsPage'), 'SettingsPage');
const PendingPage = page(() => import('../features/saves/PendingPage'), 'PendingPage');
const HistoryPage = page(() => import('../features/history/HistoryPage'), 'HistoryPage');
const DefinitionsPage = page(() => import('../features/keys/DefinitionsPage'), 'DefinitionsPage');
const DefinitionEditorPage = page(() => import('../features/keys/DefinitionEditorPage'), 'DefinitionEditorPage');
const GrantsPage = page(() => import('../features/grants/GrantsPage'), 'GrantsPage');
const RegistryPage = page(() => import('../features/registry/RegistryPage'), 'RegistryPage');

/** The child screen of a guarded section, with the shell context passed on. */
function AdminOutlet() {
  const context = useOutletContext();
  return <Outlet context={context} />;
}

function ToSettings() {
  const { search } = useLocation();
  return <Navigate replace to={{ pathname: '/settings', search }} />;
}

export const routes: RouteObject[] = [
  {
    path: '/',
    element: <AppShell />,
    errorElement: <RouteErrorPage />,
    children: [
      { index: true, element: <ToSettings /> },
      { path: 'settings', element: <SettingsPage /> },
      { path: 'pending', element: <PendingPage /> },
      { path: 'history', element: <HistoryPage /> },
      {
        path: 'admin/definitions',
        element: (
          <Guard capability="manageDefinitions">
            <AdminOutlet />
          </Guard>
        ),
        children: [
          { index: true, element: <DefinitionsPage /> },
          { path: 'new', element: <DefinitionEditorPage /> },
          { path: ':id', element: <DefinitionEditorPage /> },
        ],
      },
      {
        path: 'admin/grants',
        element: (
          <Guard capability="manageSharedGrants">
            <GrantsPage />
          </Guard>
        ),
      },
      {
        path: 'admin/registry/:tab?',
        element: (
          <Guard capability="manageRegistry">
            <RegistryPage />
          </Guard>
        ),
      },
      { path: '*', element: <NotFoundPage /> },
    ],
  },
];

export const createAppRouter = () => createBrowserRouter(routes);
