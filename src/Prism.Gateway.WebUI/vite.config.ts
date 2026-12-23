/// <reference types="vitest/config" />
import { readFileSync } from 'node:fs';
import { defineConfig, loadEnv, type Plugin } from 'vite';
import react from '@vitejs/plugin-react';

// The console is served under a base path, /ui/ by default, so the host can map it beside /v1 and /manage.
// PRISM_WEBUI_BASE changes it at build time; PRISM_GATEWAY_URL is the gateway host the dev server proxies to.
export default defineConfig(({ mode }) => {
  const env = loadEnv(mode, process.cwd(), 'PRISM_');
  const base = normaliseBase(env.PRISM_WEBUI_BASE ?? '/ui/');
  const target = env.PRISM_GATEWAY_URL ?? 'http://localhost:5000';
  const proxy = { target, changeOrigin: false, secure: true };
  return {
    base,
    plugins: [react(), notices()],
    server: {
      port: 5173,
      strictPort: false,
      proxy: { '/manage': proxy, '/v1': proxy, '/health': proxy },
    },
    build: {
      outDir: 'dist',
      sourcemap: false,
      emptyOutDir: true,
    },
    test: {
      environment: 'jsdom',
      // Threads start faster than forked processes, which matters on a cold machine right after npm ci.
      pool: 'threads',
      setupFiles: ['./src/test/setup.ts'],
      restoreMocks: true,
      css: false,
    },
  };
});

function normaliseBase(value: string): string {
  const trimmed = value.trim();
  if (trimmed === '' || trimmed === '/') return '/';
  return `/${trimmed.replace(/^\/+|\/+$/g, '')}/`;
}

/** Puts the bundled packages' notices (THIRD-PARTY-NOTICES.txt, written by `npm run licences`) beside the built console. */
function notices(): Plugin {
  return {
    name: 'prism-third-party-notices',
    apply: 'build',
    generateBundle() {
      this.emitFile({ type: 'asset', fileName: 'THIRD-PARTY-NOTICES.txt', source: readFileSync(new URL('./THIRD-PARTY-NOTICES.txt', import.meta.url), 'utf8') });
    },
  };
}
