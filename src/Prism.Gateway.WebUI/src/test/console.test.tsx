import { screen, waitFor, within } from '@testing-library/react';
import userEvent from '@testing-library/user-event';
import { describe, expect, it } from 'vitest';
import { TOKEN_KEY } from '../auth';
import { href } from '../router';
import { fakeGateway, gatewayError, json, renderConsole, settingsVersion, token } from './fakeGateway';

describe('signing in and out', () => {
  it('keeps the token in session storage, sends it as a bearer token and forgets it on sign-out', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({ 'GET /manage/tenants/acme/settings': () => json(settingsVersion) });
    renderConsole('/tenants/acme/settings', gateway.fetchImpl, { signedIn: false });

    const value = token({ sub: 'alice' });
    await user.type(screen.getByLabelText('Bearer token'), `Bearer ${value}`);
    await user.click(screen.getByRole('button', { name: 'Sign in' }));

    expect(sessionStorage.getItem(TOKEN_KEY)).toBe(value);
    expect(localStorage.getItem(TOKEN_KEY)).toBeNull();
    await screen.findByText('acme-llm-key');
    const call = gateway.calls[0]!;
    expect(call.headers.get('Authorization')).toBe(`Bearer ${value}`);
    expect(call.path).toBe('/manage/tenants/acme/settings');
    expect(call.query.toString()).not.toContain(value);

    await user.click(screen.getByRole('button', { name: 'Sign out' }));
    expect(sessionStorage.getItem(TOKEN_KEY)).toBeNull();
    expect(screen.getByLabelText('Bearer token')).toBeInTheDocument();
  });

  it('refuses an expired token before using it', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({});
    renderConsole('/', gateway.fetchImpl, { signedIn: false });
    await user.type(screen.getByLabelText('Bearer token'), token({ exp: 1_000 }));
    await user.click(screen.getByRole('button', { name: 'Sign in' }));
    expect(await screen.findByRole('alert')).toHaveTextContent('expired');
    expect(sessionStorage.getItem(TOKEN_KEY)).toBeNull();
  });

  it('signs out and says why when the gateway refuses the token', async () => {
    const gateway = fakeGateway({ 'GET /manage/tenants/acme/settings': () => gatewayError(401, 'gateway.unauthenticated', 'No token.') });
    renderConsole('/tenants/acme/settings', gateway.fetchImpl);
    expect(await screen.findByText(/refused the token/)).toBeInTheDocument();
    expect(sessionStorage.getItem(TOKEN_KEY)).toBeNull();
  });
});

describe('settings', () => {
  it('shows connections with their secret references, routes, defaults and limits', async () => {
    const gateway = fakeGateway({ 'GET /manage/tenants/acme/settings': () => json(settingsVersion) });
    renderConsole('/tenants/acme/settings', gateway.fetchImpl);

    const connections = await screen.findByRole('region', { name: 'Connections' });
    const mine = within(connections).getByRole('row', { name: /mine/ });
    expect(mine).toHaveTextContent('openai-compatible');
    expect(mine).toHaveTextContent('https://llm.acme.example/v1/');
    expect(mine).toHaveTextContent('acme-llm-key');
    expect(within(connections).getByRole('row', { name: /anthropic/ })).toHaveTextContent('Overlay');
    expect(screen.getByText('mine/small → anthropic/haiku')).toBeInTheDocument();
    expect(screen.getByText('60 requests/min')).toBeInTheDocument();
    expect(screen.getByText(/Version 3/)).toBeInTheDocument();
  });

  it('says when the tenant has no settings, and creates them against version 0', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({
      'GET /manage/tenants/newco/settings': () => new Response(null, { status: 404 }),
      'PUT /manage/tenants/newco/settings': () => json({ version: 1 }),
    });
    renderConsole('/tenants/newco/settings', gateway.fetchImpl);
    expect(await screen.findByText(/no settings of its own/)).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Create settings' }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('Saved as version 1.');
    const put = gateway.calls.find((c) => c.method === 'PUT')!;
    expect(put.headers.get('If-Match')).toBe('"0"');
    expect(put.body).toMatchObject({ connections: {}, capture_content: false });
  });

  it('keeps the edit and offers a way forward when someone saved first', async () => {
    const user = userEvent.setup();
    let reads = 0;
    const gateway = fakeGateway({
      'GET /manage/tenants/acme/settings': () => json(reads++ === 0 ? settingsVersion : { ...settingsVersion, version: 4 }),
      'PUT /manage/tenants/acme/settings': (call) =>
        call.headers.get('If-Match') === '"4"'
          ? json({ version: 5 })
          : gatewayError(412, 'settings.version_conflict', 'The settings were changed by another writer.'),
    });
    renderConsole('/tenants/acme/settings', gateway.fetchImpl);
    await user.click(await screen.findByRole('button', { name: 'Edit settings' }));

    const editor = screen.getByLabelText('Settings as JSON');
    await user.clear(editor);
    await user.click(editor);
    await user.paste('{"retention_days": 30}');
    await user.click(screen.getByRole('button', { name: 'Save' }));

    const conflict = await screen.findByText('Someone changed these settings');
    expect(conflict.closest('[role="alert"]')).toHaveTextContent('You edited version 3; the latest is version 4');
    expect(editor).toHaveValue('{"retention_days": 30}');

    await user.click(screen.getByRole('button', { name: /Keep my edit/ }));
    await user.click(screen.getByRole('button', { name: 'Save' }));
    await screen.findByText('Saved as version 5.');
    const puts = gateway.calls.filter((c) => c.method === 'PUT');
    expect(puts.map((p) => p.headers.get('If-Match'))).toEqual(['"3"', '"4"']);
    expect(puts[1]!.body).toEqual({ retention_days: 30 });
  });

  it('refuses text that is not a JSON object without calling the gateway', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({ 'GET /manage/tenants/acme/settings': () => json(settingsVersion) });
    renderConsole('/tenants/acme/settings', gateway.fetchImpl);
    await user.click(await screen.findByRole('button', { name: 'Edit settings' }));
    const editor = screen.getByLabelText('Settings as JSON');
    await user.clear(editor);
    await user.click(editor);
    await user.paste('{ not json');
    await user.click(screen.getByRole('button', { name: 'Save' }));
    expect(await screen.findByText(/not valid JSON/)).toBeInTheDocument();
    expect(gateway.calls.some((c) => c.method === 'PUT')).toBe(false);
  });
});

describe('errors', () => {
  it("shows the gateway's code and message", async () => {
    const gateway = fakeGateway({
      'GET /manage/tenants/acme/settings': () => gatewayError(403, 'gateway.forbidden', 'The caller lacks gateway.settings.read for tenant acme.'),
    });
    renderConsole('/tenants/acme/settings', gateway.fetchImpl);
    const alert = await screen.findByRole('alert');
    expect(alert).toHaveTextContent('Not permitted');
    expect(alert).toHaveTextContent('The caller lacks gateway.settings.read for tenant acme.');
    expect(alert).toHaveTextContent('gateway.forbidden');
    expect(alert).toHaveTextContent('HTTP 403');
  });

  it('describes a failure that carries no body', async () => {
    const gateway = fakeGateway({ 'GET /manage/tenants/acme/quotas': () => new Response('', { status: 503 }) });
    renderConsole('/tenants/acme/quotas', gateway.fetchImpl);
    expect(await screen.findByRole('alert')).toHaveTextContent('The gateway or its store is unavailable.');
  });
});

describe('quotas', () => {
  const snapshot = {
    limits: { tokensPerDay: 1000, tokensPerMonth: null, costPerDay: '2.5', costPerMonth: null, any: true },
    counters: [
      { kind: 0, periodStart: '2026-12-23', used: 850, warnedAt: '2026-12-23T09:00:00Z' },
      { kind: 1, periodStart: '2026-12-01', used: 12000, warnedAt: null },
      { kind: 2, periodStart: '2026-12-23', used: 0.75, warnedAt: null },
      { kind: 3, periodStart: '2026-12-01', used: 9.5, warnedAt: null },
    ],
    readAt: '2026-12-23T10:00:00Z',
  };

  it('shows use against each limit, and no limit where there is none', async () => {
    const gateway = fakeGateway({ 'GET /manage/tenants/acme/quotas': () => json(snapshot) });
    renderConsole('/tenants/acme/quotas', gateway.fetchImpl);
    const day = await screen.findByRole('meter', { name: 'Tokens per UTC day' });
    expect(day).toHaveAttribute('aria-valuenow', '850');
    expect(day).toHaveAttribute('aria-valuemax', '1000');
    expect(screen.queryByRole('meter', { name: 'Tokens per UTC month' })).toBeNull();
    expect(screen.getAllByText('no limit')).toHaveLength(2);
    expect(screen.getByRole('meter', { name: 'Cost per UTC day' })).toHaveAttribute('aria-valuemax', '2.5');
  });

  it('saves limits, empty fields as no limit, and refuses a negative one', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({
      'GET /manage/tenants/acme/quotas': () => json(snapshot),
      'PUT /manage/tenants/acme/quotas': () => new Response(null, { status: 204 }),
    });
    renderConsole('/tenants/acme/quotas', gateway.fetchImpl);
    await user.click(await screen.findByRole('button', { name: 'Edit limits' }));

    const monthly = screen.getByRole('textbox', { name: 'Tokens per UTC month' });
    await user.type(monthly, '-5');
    await user.click(screen.getByRole('button', { name: 'Save limits' }));
    expect(await screen.findByText('A whole number of 0 or more.')).toBeInTheDocument();
    expect(gateway.calls.some((c) => c.method === 'PUT')).toBe(false);

    await user.clear(monthly);
    await user.type(monthly, '50000');
    await user.clear(screen.getByRole('textbox', { name: 'Cost per UTC day' }));
    await user.click(screen.getByRole('button', { name: 'Save limits' }));
    await screen.findByText('The quotas were saved.');
    expect(gateway.calls.find((c) => c.method === 'PUT')!.body).toEqual({ tokensPerDay: 1000, tokensPerMonth: 50000, costPerDay: null, costPerMonth: null });
  });
});

describe('usage', () => {
  it('renders sums with bars, totals and the group values', async () => {
    const sums = [
      { group: { Model: 'small' }, calls: 40, attempts: 41, inputTokens: 3000, outputTokens: 1000, cost: 0.4, currency: 'USD', unpricedCalls: 0, duration: '00:00:20' },
      { group: { Model: 'haiku' }, calls: 10, attempts: 10, inputTokens: 1500, outputTokens: 500, cost: 0.1, currency: 'USD', unpricedCalls: 0, duration: '00:00:05' },
    ];
    const gateway = fakeGateway({
      'GET /manage/tenants/acme/usage/sums': () => json(sums),
      'GET /manage/tenants/acme/usage': () => json({ records: [], nextCursor: null }),
    });
    renderConsole('/tenants/acme/usage', gateway.fetchImpl);

    const table = await screen.findByRole('table', { name: 'Usage sums' });
    const rows = within(table).getAllByRole('row');
    expect(rows[1]).toHaveTextContent('small');
    expect(rows[1]).toHaveTextContent('4,000');
    expect(rows[2]).toHaveTextContent('haiku');
    expect(screen.getByText('calls').previousSibling).toHaveTextContent('50');
    const sumsCall = gateway.calls.find((c) => c.path.endsWith('/usage/sums'))!;
    expect(sumsCall.query.get('groupBy')).toBe('model');
    expect(sumsCall.query.get('from')).toMatch(/T00:00:00Z$/);
    expect(await screen.findByText('No records match.')).toBeInTheDocument();
  });

  it('pages records with the cursor the gateway returns', async () => {
    const user = userEvent.setup();
    const record = (id: string, model: string) => ({
      id,
      tenant: 'acme',
      kind: 0,
      connection: 'mine',
      provider: 'openai-compatible',
      model,
      inputTokens: 10,
      outputTokens: 5,
      cost: null,
      currency: null,
      outcome: 1,
      errorCode: 'model.timeout',
      attempts: 2,
      duration: '00:00:01.5000000',
      occurredAt: '2026-12-23T09:00:00Z',
      feature: 'chat',
      lane: 0,
      tags: {},
      quotaTokens: 15,
    });
    const gateway = fakeGateway({
      'GET /manage/tenants/acme/usage/sums': () => json([]),
      'GET /manage/tenants/acme/usage': (call) =>
        call.query.get('cursor') === 'next-1'
          ? json({ records: [record('b', 'second-page')], nextCursor: null })
          : json({ records: [record('a', 'first-page')], nextCursor: 'next-1' }),
    });
    renderConsole('/tenants/acme/usage', gateway.fetchImpl);
    expect(await screen.findByText('mine/first-page')).toBeInTheDocument();
    const records = screen.getByRole('table', { name: 'Usage records' });
    expect(within(records).getByText('Failed')).toBeInTheDocument();
    expect(within(records).getByText('model.timeout')).toBeInTheDocument();
    await user.click(screen.getByRole('button', { name: 'Load more' }));
    expect(await screen.findByText('mine/second-page')).toBeInTheDocument();
    expect(screen.getByText('mine/first-page')).toBeInTheDocument();
    expect(screen.getByText(/the last page/)).toBeInTheDocument();
  });

  it('reads the sums of every tenant from the cross-tenant route', async () => {
    const gateway = fakeGateway({
      'GET /manage/usage/sums': () =>
        json([{ group: { Tenant: 'acme' }, calls: 3, attempts: 3, inputTokens: 30, outputTokens: 3, cost: null, currency: '', unpricedCalls: 3, duration: '00:00:01' }]),
    });
    renderConsole('/usage', gateway.fetchImpl);
    const table = await screen.findByRole('table', { name: 'Usage sums' });
    expect(within(table).getByText('acme')).toBeInTheDocument();
    expect(gateway.calls[0]!.query.get('groupBy')).toBe('tenant');
    expect(screen.getByText('calls without a price')).toBeInTheDocument();
  });
});

describe('connections', () => {
  it('checks a connection named in the settings and shows the result', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({
      'GET /manage/tenants/acme/settings': () => json(settingsVersion),
      'POST /manage/tenants/acme/connections/mine/check': () =>
        json({ connection: 'mine', reachable: true, authenticated: false, errorCode: 'model.auth_failed', detail: 'The credential was refused.', modelsFound: null, duration: '00:00:00.2500000' }),
    });
    renderConsole('/tenants/acme/connections', gateway.fetchImpl);
    await user.click(await screen.findByRole('button', { name: 'Check mine' }));
    expect(await screen.findByText('Reachable')).toBeInTheDocument();
    expect(screen.getByText('Credential not accepted')).toBeInTheDocument();
    expect(screen.getByText('model.auth_failed')).toBeInTheDocument();
    expect(screen.getByText('took 250 ms')).toBeInTheDocument();
  });
});

describe('deleting a tenant', () => {
  it('stays disabled until the id is typed exactly, then deletes and reports what was removed', async () => {
    const user = userEvent.setup();
    localStorage.setItem('prism-gateway.recent-tenants', JSON.stringify(['Acme', 'other']));
    const gateway = fakeGateway({
      'DELETE /manage/tenants/Acme': () => json({ settingsVersions: 4, usage: { records: 120, dailyRows: 9, counters: 4 } }),
    });
    renderConsole('/tenants/Acme/data', gateway.fetchImpl);
    const button = screen.getByRole('button', { name: 'Delete this tenant' });
    expect(button).toBeDisabled();
    const input = screen.getByLabelText(/to confirm/);
    await user.type(input, 'acme');
    expect(button).toBeDisabled();
    await user.clear(input);
    await user.type(input, 'Acme');
    expect(button).toBeEnabled();
    await user.click(button);
    expect(await screen.findByText("The tenant's data was deleted")).toBeInTheDocument();
    expect(screen.getByText('120 usage records')).toBeInTheDocument();
    expect(gateway.calls.filter((c) => c.method === 'DELETE')).toHaveLength(1);
    await waitFor(() => expect(JSON.parse(localStorage.getItem('prism-gateway.recent-tenants') ?? '[]')).toEqual(['other']));
  });
});

describe('navigation', () => {
  it('opens a tenant from the home page and remembers it', async () => {
    const user = userEvent.setup();
    const gateway = fakeGateway({ 'GET /manage/tenants/globex/settings': () => json(settingsVersion) });
    renderConsole('/', gateway.fetchImpl);
    await user.type(screen.getByLabelText('Tenant id'), 'globex');
    await user.click(screen.getByRole('button', { name: 'Open' }));
    expect(await screen.findByRole('heading', { level: 1, name: 'globex' })).toBeInTheDocument();
    expect(window.location.pathname).toBe(href('/tenants/globex/settings'));
    expect(JSON.parse(localStorage.getItem('prism-gateway.recent-tenants') ?? '[]')).toEqual(['globex']);
  });
});
