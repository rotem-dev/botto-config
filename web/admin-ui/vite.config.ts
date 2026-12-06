/// <reference types="vitest/config" />
import { readFile, rm } from 'node:fs/promises';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import react from '@vitejs/plugin-react';
import { defineConfig, type Plugin } from 'vite';

const here = fileURLToPath(new URL('.', import.meta.url));

/** Serves the MSW worker from node_modules in mock mode only, so it never sits in public/ or in a build. */
function mockWorker(): Plugin {
  return {
    name: 'mock-service-worker',
    apply: 'serve',
    configureServer(server) {
      server.middlewares.use('/mockServiceWorker.js', (_req, res) => {
        void readFile(resolve(here, 'node_modules/msw/lib/mockServiceWorker.js')).then((body) => {
          res.setHeader('Content-Type', 'text/javascript');
          res.end(body);
        });
      });
    },
  };
}

/** public/config.json is a local file of the developer; every environment supplies its own at serve time. */
function omitLocalRuntimeConfig(): Plugin {
  let outDir = '';
  return {
    name: 'omit-local-runtime-config',
    apply: 'build',
    configResolved(config) {
      outDir = resolve(config.root, config.build.outDir);
    },
    async closeBundle() {
      await rm(resolve(outDir, 'config.json'), { force: true });
    },
  };
}

export default defineConfig(({ command, mode }) => {
  if (command === 'build' && mode === 'mock') {
    throw new Error('Mock mode is for local development only; it cannot be built.');
  }
  const mock = command === 'serve' && mode === 'mock';
  return {
    plugins: [react(), omitLocalRuntimeConfig(), ...(mock ? [mockWorker()] : [])],
    // Libraries change rarely: their own chunks stay cached across releases and keep every chunk small.
    build: {
      rolldownOptions: {
        output: {
          codeSplitting: {
            groups: [
              { name: 'react', test: /node_modules[\\/](react|react-dom|scheduler|react-router)[\\/]/ },
              { name: 'ui', test: /node_modules[\\/](@radix-ui|@floating-ui|sonner|lucide-react|react-remove-scroll[^\\/]*|aria-hidden|tailwind-merge)[\\/]/ },
              { name: 'data', test: /node_modules[\\/](@tanstack[\\/](react-query|query-core)|axios|keycloak-js)[\\/]/ },
            ],
          },
        },
      },
    },
    // Page-scroll locking without <style> elements, for the strict Content-Security-Policy (see the file).
    resolve: { alias: { 'react-style-singleton': resolve(here, 'src/lib/styleSingleton.ts') } },
    // A constant, so the mock branch (and MSW with it) is removed from every build.
    define: { __MOCK__: JSON.stringify(mock) },
    server: {
      port: 4200,
      strictPort: true,
      proxy: mock ? undefined : { '/v1': 'http://localhost:8080' },
      fs: { allow: [here, resolve(here, '../../openapi/examples')] },
    },
    preview: { port: 4200, strictPort: true },
    test: {
      environment: 'jsdom',
      setupFiles: ['src/test/setup.ts'],
      include: ['src/**/*.test.{ts,tsx}'],
      testTimeout: 20000,
      restoreMocks: true,
      // Node 25 defines its own global localStorage, which would hide the one of jsdom.
      execArgv: ['--no-experimental-webstorage'],
    },
  };
});
