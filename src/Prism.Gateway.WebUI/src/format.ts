import { toNumber, type Numeric } from './api/types';

const integer = new Intl.NumberFormat(undefined, { maximumFractionDigits: 0 });
const compact = new Intl.NumberFormat(undefined, { notation: 'compact', maximumFractionDigits: 1 });

export function formatInteger(value: Numeric | null | undefined): string {
  const n = toNumber(value);
  return n === null ? '—' : integer.format(n);
}

export function formatCompact(value: number): string {
  return Math.abs(value) < 10_000 ? integer.format(value) : compact.format(value);
}

/** A cost in its currency; the gateway never adds currencies together. */
export function formatCost(value: Numeric | null | undefined, currency?: string | null): string {
  const n = toNumber(value);
  if (n === null) return '—';
  if (currency && /^[A-Z]{3}$/.test(currency)) {
    try {
      return new Intl.NumberFormat(undefined, { style: 'currency', currency, maximumFractionDigits: 4, minimumFractionDigits: 2 }).format(n);
    } catch {
      // unknown currency code: fall through
    }
  }
  const text = new Intl.NumberFormat(undefined, { maximumFractionDigits: 4 }).format(n);
  return currency ? `${text} ${currency}` : text;
}

/** A .NET TimeSpan as the gateway writes it: [d.]hh:mm:ss[.fffffff]. */
export function parseDuration(text: string | null | undefined): number | null {
  if (!text) return null;
  const match = /^(-)?(?:(\d+)\.)?(\d{1,2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?$/.exec(text.trim());
  if (!match) return null;
  const [, sign, days, hours, minutes, seconds, fraction] = match;
  const ms =
    (Number(days ?? 0) * 86_400 + Number(hours) * 3_600 + Number(minutes) * 60 + Number(seconds)) * 1000 +
    Number(`0.${fraction ?? '0'}`) * 1000;
  return sign ? -ms : ms;
}

export function formatDuration(text: string | null | undefined): string {
  const ms = parseDuration(text);
  if (ms === null) return text ?? '—';
  if (ms < 1000) return `${Math.round(ms)} ms`;
  if (ms < 60_000) return `${(ms / 1000).toFixed(ms < 10_000 ? 2 : 1)} s`;
  const minutes = Math.floor(ms / 60_000);
  const seconds = Math.round((ms % 60_000) / 1000);
  return minutes < 60 ? `${minutes} min ${seconds} s` : `${Math.floor(minutes / 60)} h ${minutes % 60} min`;
}

export function formatDateTime(iso: string | null | undefined): string {
  if (!iso) return '—';
  const date = new Date(iso);
  return Number.isNaN(date.getTime()) ? iso : date.toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'medium' });
}

/** A date as YYYY-MM-DD in UTC, for date inputs and the usage routes. */
export function isoDate(date: Date): string {
  return date.toISOString().slice(0, 10);
}

/** The usage routes take instants; a date input gives a UTC day. `to` is exclusive, so the day after the last day is sent. */
export function dayRange(fromDay: string, toDay: string): { from?: string; to?: string } {
  const range: { from?: string; to?: string } = {};
  if (fromDay) range.from = `${fromDay}T00:00:00Z`;
  if (toDay) {
    const end = new Date(`${toDay}T00:00:00Z`);
    if (!Number.isNaN(end.getTime())) {
      end.setUTCDate(end.getUTCDate() + 1);
      range.to = end.toISOString();
    }
  }
  return range;
}

export function daysAgo(days: number, now = new Date()): string {
  const date = new Date(Date.UTC(now.getUTCFullYear(), now.getUTCMonth(), now.getUTCDate()));
  date.setUTCDate(date.getUTCDate() - days);
  return isoDate(date);
}
