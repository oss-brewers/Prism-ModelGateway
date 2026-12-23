import type { components } from './schema.gen';

type Schemas = components['schemas'];

export type QuotaSnapshot = Schemas['QuotaSnapshot'];
export type QuotaCounter = Schemas['QuotaCounter'];
export type TenantQuotas = Schemas['TenantQuotas'];
export type ConnectionCheck = Schemas['ConnectionCheck'];
export type UsagePage = Schemas['UsagePage'];
export type UsageRecord = Schemas['UsageRecord'];
export type UsageSum = Schemas['UsageSum'];
export type TenantDeletion = Schemas['TenantDeletion'];

/** A number the gateway may write as text (the server reads numbers from strings, so the document allows both). */
export type Numeric = number | string;

export function toNumber(value: Numeric | null | undefined): number | null {
  if (value === null || value === undefined || value === '') return null;
  const n = typeof value === 'number' ? value : Number(value);
  return Number.isFinite(n) ? n : null;
}

// The gateway writes these enums as their ordinal on the management routes, and as names in settings.
export const modelKinds = ['Chat', 'Embedding', 'Rerank'] as const;
export const usageOutcomes = ['Succeeded', 'Failed', 'Cancelled', 'FailedOver'] as const;
export const quotaKinds = ['TokensPerDay', 'TokensPerMonth', 'CostPerDay', 'CostPerMonth'] as const;
export const modelLanes = ['Interactive', 'Background'] as const;

export type QuotaKindName = (typeof quotaKinds)[number];

export function enumName(names: readonly string[], value: unknown): string {
  if (typeof value === 'number') return names[value] ?? String(value);
  if (typeof value === 'string' && /^\d+$/.test(value)) return names[Number(value)] ?? value;
  return typeof value === 'string' ? value : '';
}

/** The dimensions a sum can be grouped by. `tenant` is valid across tenants only. */
export const usageDimensions = [
  'day',
  'model',
  'connection',
  'feature',
  'kind',
  'outcome',
  'user',
  'session',
  'run',
  'agent',
  'resource',
] as const;
export type UsageDimensionName = (typeof usageDimensions)[number] | 'tenant';

/** The filter of the usage routes. Empty values are left out of the query string. */
export interface UsageFilter {
  from?: string;
  to?: string;
  kind?: string;
  connection?: string;
  model?: string;
  feature?: string;
  outcome?: string;
  run?: string;
  session?: string;
  user?: string;
}

// Tenant settings travel as a JSON document (snake-case keys) that the OpenAPI document types only as JSON.
// These types describe it for display; the editor sends what the operator wrote, and the gateway validates it.

/** A reference to a secret by name. The value is never in settings. */
export interface SecretReference {
  name: string;
}

export interface TenantConnection {
  provider?: string | null;
  endpoint?: string | null;
  settings?: Record<string, string>;
  credential?: SecretReference | null;
  allow_insecure_transport?: boolean;
}

export interface ConnectionRateLimit {
  requests_per_minute?: number | null;
  tokens_per_minute?: number | null;
}

export interface SettingsQuotas {
  tokens_per_day?: number | null;
  tokens_per_month?: number | null;
  cost_per_day?: number | null;
  cost_per_month?: number | null;
}

export interface TenantModelSettings {
  connections?: Record<string, TenantConnection>;
  permitted_connections?: string[] | null;
  permitted_models?: string[] | null;
  routes?: Record<string, string[]>;
  defaults?: Record<string, string>;
  rate_limits?: Record<string, ConnectionRateLimit>;
  quotas?: SettingsQuotas | null;
  capture_content?: boolean;
  retention_days?: number | null;
}

/** GET /manage/tenants/{tenant}/settings. */
export interface SettingsVersion {
  version: number;
  changed_by?: string | null;
  changed_at?: string | null;
  settings: TenantModelSettings;
}
