// Tenant ids the operator opened recently, kept in local storage. Ids only: nothing else about a tenant is stored.
const RECENT_KEY = 'prism-gateway.recent-tenants';
const MAX_RECENT = 8;

export function recentTenants(): string[] {
  try {
    const parsed: unknown = JSON.parse(localStorage.getItem(RECENT_KEY) ?? '[]');
    return Array.isArray(parsed) ? parsed.filter((t): t is string => typeof t === 'string' && t.length > 0).slice(0, MAX_RECENT) : [];
  } catch {
    return [];
  }
}

export function rememberTenant(tenant: string): void {
  const list = [tenant, ...recentTenants().filter((t) => t !== tenant)].slice(0, MAX_RECENT);
  try {
    localStorage.setItem(RECENT_KEY, JSON.stringify(list));
  } catch {
    // storage refused: the list is not kept
  }
}

export function forgetTenant(tenant: string): void {
  try {
    localStorage.setItem(RECENT_KEY, JSON.stringify(recentTenants().filter((t) => t !== tenant)));
  } catch {
    // storage refused
  }
}
