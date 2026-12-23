import { useSyncExternalStore, type AnchorHTMLAttributes, type MouseEvent } from 'react';

// A small router over the History API. Paths inside the console are written without the base (/ui by default), which Vite's
// BASE_URL supplies, so the same build works under any base the host maps it at.
const NAVIGATE = 'prism:navigate';
const base = import.meta.env.BASE_URL.replace(/\/+$/, '');

export function currentPath(): string {
  let path = window.location.pathname;
  if (base && path.toLowerCase().startsWith(base.toLowerCase())) path = path.slice(base.length);
  if (!path.startsWith('/')) path = `/${path}`;
  return path.length > 1 ? path.replace(/\/+$/, '') : path;
}

export function href(path: string): string {
  return `${base}${path.startsWith('/') ? path : `/${path}`}`;
}

export function navigate(path: string, options: { replace?: boolean } = {}): void {
  const target = href(path);
  if (options.replace) window.history.replaceState(null, '', target);
  else window.history.pushState(null, '', target);
  window.dispatchEvent(new Event(NAVIGATE));
}

function subscribe(onChange: () => void): () => void {
  window.addEventListener('popstate', onChange);
  window.addEventListener(NAVIGATE, onChange);
  return () => {
    window.removeEventListener('popstate', onChange);
    window.removeEventListener(NAVIGATE, onChange);
  };
}

export function usePath(): string {
  return useSyncExternalStore(subscribe, currentPath, () => '/');
}

export const tenantSections = ['settings', 'quotas', 'connections', 'usage', 'data'] as const;
export type TenantSection = (typeof tenantSections)[number];

export type Route =
  | { name: 'home' }
  | { name: 'usage' }
  | { name: 'tenant'; tenant: string; section: TenantSection }
  | { name: 'not-found' };

export function matchRoute(path: string): Route {
  if (path === '/' || path === '') return { name: 'home' };
  if (path === '/usage') return { name: 'usage' };
  const match = /^\/tenants\/([^/]+)(?:\/([^/]+))?$/.exec(path);
  if (match?.[1]) {
    let tenant: string;
    try {
      tenant = decodeURIComponent(match[1]);
    } catch {
      return { name: 'not-found' };
    }
    const section = (match[2] ?? 'settings') as TenantSection;
    if (tenantSections.includes(section)) return { name: 'tenant', tenant, section };
  }
  return { name: 'not-found' };
}

export function tenantHref(tenant: string, section: TenantSection = 'settings'): string {
  return `/tenants/${encodeURIComponent(tenant)}/${section}`;
}

type LinkProps = Omit<AnchorHTMLAttributes<HTMLAnchorElement>, 'href'> & { to: string };

/** A link inside the console: a real anchor (so it can be opened in a new tab) that navigates without a reload. */
export function Link({ to, onClick, ...rest }: LinkProps) {
  const handle = (event: MouseEvent<HTMLAnchorElement>) => {
    onClick?.(event);
    if (event.defaultPrevented || event.button !== 0 || event.metaKey || event.ctrlKey || event.shiftKey || event.altKey) return;
    event.preventDefault();
    navigate(to);
  };
  return <a href={href(to)} onClick={handle} {...rest} />;
}
