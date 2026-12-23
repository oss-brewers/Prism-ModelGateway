import { afterEach, describe, expect, it, vi } from 'vitest';

// The router reads Vite's BASE_URL when it loads, so each case loads it afresh under a stubbed base.
async function routerUnder(base: string) {
  vi.resetModules();
  vi.stubEnv('BASE_URL', base);
  return import('../router');
}

afterEach(() => {
  vi.unstubAllEnvs();
  window.history.replaceState(null, '', '/');
});

describe('the router under a base path', () => {
  it('writes and reads paths under /ui/', async () => {
    const router = await routerUnder('/ui/');
    expect(router.href('/tenants/acme/quotas')).toBe('/ui/tenants/acme/quotas');
    router.navigate(router.tenantHref('a b/c', 'usage'));
    expect(window.location.pathname).toBe('/ui/tenants/a%20b%2Fc/usage');
    expect(router.matchRoute(router.currentPath())).toEqual({ name: 'tenant', tenant: 'a b/c', section: 'usage' });
  });

  it('treats the base itself, with or without its slash, as home', async () => {
    const router = await routerUnder('/ui/');
    window.history.replaceState(null, '', '/ui');
    expect(router.currentPath()).toBe('/');
    window.history.replaceState(null, '', '/ui/');
    expect(router.matchRoute(router.currentPath())).toEqual({ name: 'home' });
  });

  it('matches the console routes and refuses the rest', async () => {
    const router = await routerUnder('/');
    expect(router.matchRoute('/usage')).toEqual({ name: 'usage' });
    expect(router.matchRoute('/tenants/acme')).toEqual({ name: 'tenant', tenant: 'acme', section: 'settings' });
    expect(router.matchRoute('/tenants/acme/unknown')).toEqual({ name: 'not-found' });
    expect(router.matchRoute('/tenants/%E0%A4%A/settings')).toEqual({ name: 'not-found' });
    expect(router.matchRoute('/elsewhere')).toEqual({ name: 'not-found' });
  });
});
