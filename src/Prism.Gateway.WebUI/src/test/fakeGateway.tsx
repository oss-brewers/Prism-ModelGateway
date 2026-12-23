import { render } from '@testing-library/react';
import { vi } from 'vitest';
import { App } from '../App';
import { AuthProvider, TOKEN_KEY } from '../auth';
import { href } from '../router';

export interface RecordedCall {
  method: string;
  path: string;
  query: URLSearchParams;
  headers: Headers;
  body: unknown;
}

type Handler = (call: RecordedCall) => Response | Promise<Response>;

export function json(body: unknown, status = 200, headers: Record<string, string> = {}): Response {
  return new Response(JSON.stringify(body), { status, headers: { 'Content-Type': 'application/json', ...headers } });
}

export function gatewayError(status: number, code: string, message: string): Response {
  return json({ error: { message, type: `${code.split('.')[0]}_error`, code } }, status);
}

/** A fetch that answers from handlers keyed by "METHOD /path", and records every call. */
export function fakeGateway(handlers: Record<string, Handler>) {
  const calls: RecordedCall[] = [];
  const fetchImpl = vi.fn(async (input: RequestInfo | URL, init?: RequestInit) => {
    const url = new URL(typeof input === 'string' ? input : input instanceof URL ? input.href : input.url, 'http://console.test');
    const method = (init?.method ?? 'GET').toUpperCase();
    let body: unknown = undefined;
    if (typeof init?.body === 'string') {
      try {
        body = JSON.parse(init.body);
      } catch {
        body = init.body;
      }
    }
    const call: RecordedCall = { method, path: decodeURIComponent(url.pathname), query: url.searchParams, headers: new Headers(init?.headers), body };
    calls.push(call);
    const handler = handlers[`${method} ${call.path}`];
    return handler ? handler(call) : gatewayError(404, 'gateway.route_unknown', `No fake for ${method} ${call.path}`);
  });
  return { fetchImpl: fetchImpl as unknown as typeof fetch, calls };
}

/** A JWT-shaped token (not signed: the console never verifies one). */
export function token(claims: Record<string, unknown> = {}): string {
  const encode = (value: unknown) => btoa(JSON.stringify(value)).replace(/=+$/, '').replace(/\+/g, '-').replace(/\//g, '_');
  return `${encode({ alg: 'none', typ: 'JWT' })}.${encode({ sub: 'ops@example.test', prism_operator: 'true', exp: Math.floor(Date.now() / 1000) + 3600, ...claims })}.sig`;
}

/** Renders the console at a path inside it, signed in unless told otherwise. */
export function renderConsole(path: string, fetchImpl: typeof fetch, options: { signedIn?: boolean } = {}) {
  if (options.signedIn !== false) sessionStorage.setItem(TOKEN_KEY, token());
  window.history.replaceState(null, '', href(path));
  return render(
    <AuthProvider fetchImpl={fetchImpl}>
      <App />
    </AuthProvider>,
  );
}

export const settingsVersion = {
  version: 3,
  changed_by: 'ops@example.test',
  changed_at: '2026-12-20T10:00:00Z',
  settings: {
    connections: {
      mine: { provider: 'openai-compatible', endpoint: 'https://llm.acme.example/v1/', settings: {}, credential: { name: 'acme-llm-key' }, allow_insecure_transport: false },
      anthropic: { provider: null, endpoint: null, settings: {}, credential: { name: 'acme-anthropic' } },
    },
    permitted_connections: ['mine', 'anthropic'],
    permitted_models: null,
    routes: { fast: ['mine/small', 'anthropic/haiku'] },
    defaults: { Chat: 'mine/small' },
    rate_limits: { mine: { requests_per_minute: 60, tokens_per_minute: null } },
    quotas: null,
    capture_content: false,
    retention_days: 90,
  },
};
