import { describe, expect, it } from 'vitest';
import { GatewayError, errorFrom } from '../api/client';
import { dayRange, formatDuration, parseDuration } from '../format';
import { readClaims } from '../auth';

describe('formatting', () => {
  it('reads .NET durations', () => {
    expect(parseDuration('00:00:00.2500000')).toBe(250);
    expect(parseDuration('1.02:03:04')).toBe(((24 + 2) * 3600 + 3 * 60 + 4) * 1000);
    expect(formatDuration('00:00:01.5000000')).toBe('1.50 s');
    expect(formatDuration('nonsense')).toBe('nonsense');
  });

  it('sends whole UTC days, the last one exclusive', () => {
    expect(dayRange('2026-12-01', '2026-12-31')).toEqual({ from: '2026-12-01T00:00:00Z', to: '2027-01-01T00:00:00.000Z' });
    expect(dayRange('', '')).toEqual({});
  });
});

describe('errors', () => {
  it("takes the gateway's body, and falls back to the status", async () => {
    const withBody = await errorFrom(new Response(JSON.stringify({ error: { message: 'Stale.', code: 'settings.version_conflict', retryable: false } }), { status: 412 }));
    expect(withBody).toBeInstanceOf(GatewayError);
    expect(withBody.code).toBe('settings.version_conflict');
    expect(withBody.isConflict).toBe(true);
    const withoutBody = await errorFrom(new Response('<html>proxy error</html>', { status: 502 }));
    expect(withoutBody.message).toBe('The gateway answered 502.');
    expect(withoutBody.code).toBeNull();
    const required = await errorFrom(new Response(JSON.stringify({ error: { message: 'Name the version.', code: 'settings.version_conflict' } }), { status: 428 }));
    expect(required.isConflict).toBe(false);
  });
});

describe('token claims', () => {
  it('reads claims for display and ignores what is not a JWT', () => {
    const payload = btoa(JSON.stringify({ sub: 'bob', prism_tenant: 'acme', prism_permission: ['gateway.usage.read'], exp: 2_000_000_000 })).replace(/=+$/, '');
    expect(readClaims(`x.${payload}.y`)).toEqual({
      subject: 'bob',
      expires: new Date(2_000_000_000_000),
      tenant: 'acme',
      operator: false,
      permissions: ['gateway.usage.read'],
    });
    expect(readClaims('opaque-token')).toBeNull();
  });
});
