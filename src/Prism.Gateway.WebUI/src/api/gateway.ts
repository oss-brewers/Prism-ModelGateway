import { GatewayError, type Client } from './client';
import type {
  ConnectionCheck,
  QuotaSnapshot,
  SettingsVersion,
  TenantDeletion,
  TenantModelSettings,
  UsageDimensionName,
  UsageFilter,
  UsagePage,
  UsageSum,
} from './types';

/** The quotas an operator assigns: null means no limit. */
export interface QuotaLimits {
  tokensPerDay: number | null;
  tokensPerMonth: number | null;
  costPerDay: number | null;
  costPerMonth: number | null;
}

const tenantPath = (tenant: string) => `/manage/tenants/${encodeURIComponent(tenant)}`;

function query(filter: UsageFilter, extra: Record<string, string | undefined> = {}): string {
  const params = new URLSearchParams();
  for (const [key, value] of Object.entries({ ...filter, ...extra })) {
    if (typeof value === 'string' && value.trim() !== '') params.set(key, value.trim());
  }
  const text = params.toString();
  return text ? `?${text}` : '';
}

/** The management routes of the gateway (design 07, section 7), over one client. */
export function createGatewayApi(client: Client) {
  return {
    /** The tenant's settings, or null when it has none (the deployment's apply). */
    async getSettings(tenant: string, signal?: AbortSignal): Promise<SettingsVersion | null> {
      try {
        const response = await client(`${tenantPath(tenant)}/settings`, signal ? { signal } : {});
        return (await response.json()) as SettingsVersion;
      } catch (error) {
        if (error instanceof GatewayError && error.status === 404) return null;
        throw error;
      }
    },

    /** Replaces the settings; `expectedVersion` is the version read, 0 for a tenant with none. Returns the new version. */
    async putSettings(tenant: string, settings: TenantModelSettings | unknown, expectedVersion: number): Promise<number> {
      const response = await client(`${tenantPath(tenant)}/settings`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json', 'If-Match': `"${expectedVersion}"` },
        body: JSON.stringify(settings),
      });
      const body = (await response.json()) as { version: number };
      return body.version;
    },

    async getQuotas(tenant: string, signal?: AbortSignal): Promise<QuotaSnapshot> {
      const response = await client(`${tenantPath(tenant)}/quotas`, signal ? { signal } : {});
      return (await response.json()) as QuotaSnapshot;
    },

    async putQuotas(tenant: string, limits: QuotaLimits): Promise<void> {
      await client(`${tenantPath(tenant)}/quotas`, {
        method: 'PUT',
        headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify(limits),
      });
    },

    async checkConnection(tenant: string, connection: string): Promise<ConnectionCheck> {
      const response = await client(`${tenantPath(tenant)}/connections/${encodeURIComponent(connection)}/check`, { method: 'POST' });
      return (await response.json()) as ConnectionCheck;
    },

    async queryUsage(tenant: string, filter: UsageFilter, pageSize: number, cursor?: string | null, signal?: AbortSignal): Promise<UsagePage> {
      const response = await client(
        `${tenantPath(tenant)}/usage${query(filter, { pageSize: String(pageSize), cursor: cursor ?? undefined })}`,
        signal ? { signal } : {},
      );
      return (await response.json()) as UsagePage;
    },

    /** Sums of one tenant's usage, or of every tenant's when `tenant` is null (a cross-tenant read, audited). */
    async sumUsage(tenant: string | null, filter: UsageFilter, groupBy: UsageDimensionName[], signal?: AbortSignal): Promise<UsageSum[]> {
      const base = tenant === null ? '/manage/usage/sums' : `${tenantPath(tenant)}/usage/sums`;
      const response = await client(`${base}${query(filter, { groupBy: groupBy.join(',') || undefined })}`, signal ? { signal } : {});
      return (await response.json()) as UsageSum[];
    },

    /** The tenant's export, as a ZIP archive. */
    async exportTenant(tenant: string): Promise<{ blob: Blob; fileName: string }> {
      const response = await client(`${tenantPath(tenant)}/export`, { method: 'POST', headers: { Accept: 'application/zip' } });
      const disposition = response.headers.get('Content-Disposition') ?? '';
      const match = /filename\*?=(?:UTF-8'')?"?([^";]+)"?/i.exec(disposition);
      const fileName = match?.[1] ? decodeURIComponent(match[1]) : `${tenant}.zip`;
      return { blob: await response.blob(), fileName };
    },

    async deleteTenant(tenant: string): Promise<TenantDeletion> {
      const response = await client(tenantPath(tenant), { method: 'DELETE' });
      return (await response.json()) as TenantDeletion;
    },
  };
}

export type GatewayApi = ReturnType<typeof createGatewayApi>;
