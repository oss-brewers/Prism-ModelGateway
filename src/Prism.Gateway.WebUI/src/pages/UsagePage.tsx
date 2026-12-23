import { useEffect, useId, useState, type FormEvent } from 'react';
import {
  enumName,
  modelKinds,
  toNumber,
  usageDimensions,
  usageOutcomes,
  type UsageDimensionName,
  type UsageFilter,
  type UsageRecord,
  type UsageSum,
} from '../api/types';
import { useApi } from '../auth';
import { Badge, BarTable, ErrorMessage, Loading, Panel, useAsync } from '../components/common';
import { dayRange, daysAgo, formatCompact, formatCost, formatDateTime, formatDuration, formatInteger } from '../format';

type Measure = 'calls' | 'tokens' | 'cost';

const measures: { value: Measure; label: string }[] = [
  { value: 'calls', label: 'Calls' },
  { value: 'tokens', label: 'Tokens' },
  { value: 'cost', label: 'Cost' },
];

const dimensionLabels: Record<UsageDimensionName, string> = {
  tenant: 'Tenant',
  day: 'Day',
  model: 'Model',
  connection: 'Connection',
  feature: 'Feature',
  kind: 'Kind',
  outcome: 'Outcome',
  user: 'User',
  session: 'Session',
  run: 'Run',
  agent: 'Agent',
  resource: 'Resource',
};

function tokensOf(s: UsageSum): number {
  return (toNumber(s.inputTokens) ?? 0) + (toNumber(s.outputTokens) ?? 0);
}

function groupValue(sum: UsageSum, dimension: UsageDimensionName): string {
  const group = (sum.group ?? {}) as Record<string, string>;
  const key = Object.keys(group).find((k) => k.toLowerCase() === dimension);
  const value = key === undefined ? undefined : group[key];
  if (value === undefined || value === null || value === '') return '—';
  if (dimension === 'kind') return enumName(modelKinds, value);
  if (dimension === 'outcome') return enumName(usageOutcomes, value);
  return value;
}

/** Usage of one tenant, or of every tenant when `tenant` is null. */
export function UsagePage({ tenant }: { tenant: string | null }) {
  return (
    <div className="stack">
      <SumsPanel tenant={tenant} />
      {tenant !== null && <RecordsPanel tenant={tenant} />}
    </div>
  );
}

function SumsPanel({ tenant }: { tenant: string | null }) {
  const api = useApi();
  const id = useId();
  const allowed: UsageDimensionName[] = tenant === null ? ['tenant', ...usageDimensions] : [...usageDimensions];
  const [form, setForm] = useState({ from: daysAgo(29), to: daysAgo(0), groupBy: [tenant === null ? 'tenant' : 'model'] as UsageDimensionName[] });
  const [applied, setApplied] = useState(form);
  const [measure, setMeasure] = useState<Measure>('tokens');
  const [problem, setProblem] = useState<string | null>(null);

  useEffect(() => {
    const initial = { from: daysAgo(29), to: daysAgo(0), groupBy: [tenant === null ? 'tenant' : 'model'] as UsageDimensionName[] };
    setForm(initial);
    setApplied(initial);
  }, [tenant]);

  const filter: UsageFilter = dayRange(applied.from, applied.to);
  const { data, error, loading } = useAsync(
    (signal) => api.sumUsage(tenant, filter, applied.groupBy, signal),
    [api, tenant, applied.from, applied.to, applied.groupBy.join(',')],
  );

  const submit = (event: FormEvent) => {
    event.preventDefault();
    if (form.from && form.to && form.from > form.to) {
      setProblem('The first day is after the last.');
      return;
    }
    setProblem(null);
    setApplied(form);
  };

  const toggle = (dimension: UsageDimensionName) =>
    setForm((f) => ({
      ...f,
      groupBy: f.groupBy.includes(dimension) ? f.groupBy.filter((d) => d !== dimension) : [...f.groupBy, dimension],
    }));

  const rows = [...(data ?? [])];
  const currencies = new Set(rows.map((r) => r.currency).filter((c): c is string => typeof c === 'string' && c !== ''));
  const costComparable = currencies.size <= 1;
  const effectiveMeasure: Measure = measure === 'cost' && !costComparable ? 'tokens' : measure;
  const measureOf = (s: UsageSum) => (effectiveMeasure === 'calls' ? toNumber(s.calls) ?? 0 : effectiveMeasure === 'tokens' ? tokensOf(s) : toNumber(s.cost) ?? 0);
  if (applied.groupBy.length === 1 && applied.groupBy[0] === 'day') {
    rows.sort((a, b) => groupValue(a, 'day').localeCompare(groupValue(b, 'day')));
  } else {
    rows.sort((a, b) => measureOf(b) - measureOf(a));
  }
  const totals = rows.reduce(
    (t, s) => ({ calls: t.calls + (toNumber(s.calls) ?? 0), tokens: t.tokens + tokensOf(s), unpriced: t.unpriced + (toNumber(s.unpricedCalls) ?? 0) }),
    { calls: 0, tokens: 0, unpriced: 0 },
  );

  return (
    <Panel
      title={tenant === null ? 'Usage of all tenants' : 'Usage sums'}
      description={tenant === null ? 'A cross-tenant read: it needs its own permission and is audited.' : 'Sums over UTC days, grouped as you choose.'}
    >
      <form className="filter-form" onSubmit={submit} noValidate>
        <div className="field">
          <label htmlFor={`${id}-from`}>First day (UTC)</label>
          <input id={`${id}-from`} type="date" value={form.from} onChange={(e) => setForm((f) => ({ ...f, from: e.target.value }))} />
        </div>
        <div className="field">
          <label htmlFor={`${id}-to`}>Last day (UTC)</label>
          <input id={`${id}-to`} type="date" value={form.to} onChange={(e) => setForm((f) => ({ ...f, to: e.target.value }))} />
        </div>
        <fieldset className="field field-wide">
          <legend>Group by</legend>
          <div className="toggle-group">
            {allowed.map((d) => (
              <label key={d} className="toggle">
                <input type="checkbox" checked={form.groupBy.includes(d)} onChange={() => toggle(d)} />
                <span>{dimensionLabels[d]}</span>
              </label>
            ))}
          </div>
        </fieldset>
        <div className="filter-actions">
          <button type="submit" className="button button-primary">
            Show
          </button>
        </div>
      </form>
      {problem && (
        <p className="field-error" role="alert">
          {problem}
        </p>
      )}

      {loading && !data ? (
        <Loading label="Summing usage…" />
      ) : error ? (
        <ErrorMessage error={error} />
      ) : rows.length === 0 ? (
        <p className="muted">No usage in this period.</p>
      ) : (
        <>
          <div className="summary-row" aria-live="polite">
            <div className="stat">
              <span className="stat-value">{formatCompact(totals.calls)}</span>
              <span className="stat-label">calls</span>
            </div>
            <div className="stat">
              <span className="stat-value">{formatCompact(totals.tokens)}</span>
              <span className="stat-label">tokens</span>
            </div>
            {[...currencies].map((c) => (
              <div className="stat" key={c}>
                <span className="stat-value">{formatCost(rows.filter((r) => r.currency === c).reduce((t, r) => t + (toNumber(r.cost) ?? 0), 0), c)}</span>
                <span className="stat-label">cost</span>
              </div>
            ))}
            {totals.unpriced > 0 && (
              <div className="stat">
                <span className="stat-value">{formatCompact(totals.unpriced)}</span>
                <span className="stat-label">calls without a price</span>
              </div>
            )}
          </div>
          <div className="measure-switch" role="radiogroup" aria-label="Bars show">
            {measures.map((m) => (
              <label key={m.value} className="toggle">
                <input
                  type="radio"
                  name={`${id}-measure`}
                  value={m.value}
                  checked={effectiveMeasure === m.value}
                  disabled={m.value === 'cost' && !costComparable}
                  onChange={() => setMeasure(m.value)}
                />
                <span>{m.label}</span>
              </label>
            ))}
            {!costComparable && <span className="muted small">Costs are in more than one currency, so they are not compared.</span>}
          </div>
          <BarTable
            caption="Usage sums"
            rows={rows}
            rowKey={(row, i) => `${applied.groupBy.map((d) => groupValue(row, d)).join('|')}#${i}`}
            columns={[
              ...applied.groupBy.map((d) => ({ header: dimensionLabels[d], cell: (r: UsageSum) => groupValue(r, d) })),
              ...(applied.groupBy.length === 0 ? [{ header: 'All', cell: () => 'Everything' }] : []),
              { header: 'Calls', cell: (r: UsageSum) => formatInteger(r.calls), numeric: true },
              { header: 'Input', cell: (r: UsageSum) => formatInteger(r.inputTokens), numeric: true },
              { header: 'Output', cell: (r: UsageSum) => formatInteger(r.outputTokens), numeric: true },
              { header: 'Cost', cell: (r: UsageSum) => formatCost(r.cost, r.currency), numeric: true },
            ]}
            measure={measureOf}
            measureLabel={measures.find((m) => m.value === effectiveMeasure)?.label ?? ''}
            formatMeasure={(n) => (effectiveMeasure === 'cost' ? formatCost(n, [...currencies][0]) : formatCompact(n))}
          />
        </>
      )}
    </Panel>
  );
}

const pageSizes = [25, 50, 100, 200];

const emptyRecordFilter = { from: '', to: '', kind: '', connection: '', model: '', feature: '', outcome: '', run: '', session: '', user: '' };

function RecordsPanel({ tenant }: { tenant: string }) {
  const api = useApi();
  const id = useId();
  const [form, setForm] = useState({ ...emptyRecordFilter, from: daysAgo(6), to: daysAgo(0) });
  const [pageSize, setPageSize] = useState(50);
  const [records, setRecords] = useState<UsageRecord[]>([]);
  const [cursor, setCursor] = useState<string | null>(null);
  const [state, setState] = useState<{ loading: boolean; error: unknown; loaded: boolean }>({ loading: false, error: null, loaded: false });

  const filterOf = (f: typeof form): UsageFilter => {
    const { from, to, ...rest } = f;
    return { ...rest, ...dayRange(from, to) };
  };

  const load = async (next: string | null, f = form, size = pageSize) => {
    setState({ loading: true, error: null, loaded: next !== null });
    try {
      const page = await api.queryUsage(tenant, filterOf(f), size, next);
      setRecords((r) => (next ? [...r, ...page.records] : page.records));
      setCursor(page.nextCursor ?? null);
      setState({ loading: false, error: null, loaded: true });
    } catch (error) {
      setState({ loading: false, error, loaded: true });
    }
  };

  useEffect(() => {
    const initial = { ...emptyRecordFilter, from: daysAgo(6), to: daysAgo(0) };
    setForm(initial);
    setRecords([]);
    setCursor(null);
    void load(null, initial);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [api, tenant]);

  const submit = (event: FormEvent) => {
    event.preventDefault();
    void load(null);
  };

  const text = (key: keyof typeof form, label: string) => (
    <div className="field">
      <label htmlFor={`${id}-${key}`}>{label}</label>
      <input id={`${id}-${key}`} value={form[key]} onChange={(e) => setForm((f) => ({ ...f, [key]: e.target.value }))} autoComplete="off" spellCheck={false} />
    </div>
  );

  return (
    <Panel title="Usage records" description="One record per call, newest first. Records hold amounts and identifiers, never content.">
      <form className="filter-form" onSubmit={submit} noValidate>
        <div className="field">
          <label htmlFor={`${id}-from`}>First day (UTC)</label>
          <input id={`${id}-from`} type="date" value={form.from} onChange={(e) => setForm((f) => ({ ...f, from: e.target.value }))} />
        </div>
        <div className="field">
          <label htmlFor={`${id}-to`}>Last day (UTC)</label>
          <input id={`${id}-to`} type="date" value={form.to} onChange={(e) => setForm((f) => ({ ...f, to: e.target.value }))} />
        </div>
        <div className="field">
          <label htmlFor={`${id}-kind`}>Kind</label>
          <select id={`${id}-kind`} value={form.kind} onChange={(e) => setForm((f) => ({ ...f, kind: e.target.value }))}>
            <option value="">Any</option>
            <option value="chat">Chat</option>
            <option value="embedding">Embedding</option>
            <option value="rerank">Rerank</option>
          </select>
        </div>
        <div className="field">
          <label htmlFor={`${id}-outcome`}>Outcome</label>
          <select id={`${id}-outcome`} value={form.outcome} onChange={(e) => setForm((f) => ({ ...f, outcome: e.target.value }))}>
            <option value="">Any</option>
            <option value="succeeded">Succeeded</option>
            <option value="failed">Failed</option>
            <option value="cancelled">Cancelled</option>
            <option value="failed_over">Failed over</option>
          </select>
        </div>
        {text('connection', 'Connection')}
        {text('model', 'Model')}
        {text('feature', 'Feature')}
        {text('run', 'Run')}
        {text('session', 'Session')}
        {text('user', 'User')}
        <div className="field">
          <label htmlFor={`${id}-size`}>Page size</label>
          <select id={`${id}-size`} value={pageSize} onChange={(e) => setPageSize(Number(e.target.value))}>
            {pageSizes.map((n) => (
              <option key={n} value={n}>
                {n}
              </option>
            ))}
          </select>
        </div>
        <div className="filter-actions">
          <button type="submit" className="button button-primary" disabled={state.loading}>
            Search
          </button>
          <button
            type="button"
            className="button"
            onClick={() => {
              const cleared = { ...emptyRecordFilter };
              setForm(cleared);
              void load(null, cleared);
            }}
          >
            Clear
          </button>
        </div>
      </form>

      <ErrorMessage error={state.error} />
      {state.loading && records.length === 0 ? (
        <Loading label="Loading records…" />
      ) : state.loaded && records.length === 0 && !state.error ? (
        <p className="muted">No records match.</p>
      ) : (
        records.length > 0 && (
          <>
            <div className="table-wrap">
              <table className="data-table">
                <caption className="visually-hidden">Usage records</caption>
                <thead>
                  <tr>
                    <th scope="col">When</th>
                    <th scope="col">Model</th>
                    <th scope="col">Kind</th>
                    <th scope="col">Outcome</th>
                    <th scope="col" className="num">
                      Input
                    </th>
                    <th scope="col" className="num">
                      Output
                    </th>
                    <th scope="col" className="num">
                      Cost
                    </th>
                    <th scope="col" className="num">
                      Duration
                    </th>
                    <th scope="col">Feature</th>
                  </tr>
                </thead>
                <tbody>
                  {records.map((r) => {
                    const outcome = enumName(usageOutcomes, r.outcome);
                    return (
                      <tr key={r.id}>
                        <td className="nowrap">{formatDateTime(r.occurredAt)}</td>
                        <td>
                          <code>
                            {r.connection}/{r.model}
                          </code>
                        </td>
                        <td>{enumName(modelKinds, r.kind)}</td>
                        <td>
                          <Badge tone={outcome === 'Succeeded' ? 'ok' : outcome === 'FailedOver' || outcome === 'Cancelled' ? 'warn' : 'bad'}>{outcome}</Badge>
                          {r.errorCode && (
                            <>
                              {' '}
                              <code className="small">{r.errorCode}</code>
                            </>
                          )}
                        </td>
                        <td className="num">{formatInteger(r.inputTokens)}</td>
                        <td className="num">{formatInteger(r.outputTokens)}</td>
                        <td className="num">{formatCost(r.cost, r.currency)}</td>
                        <td className="num">{formatDuration(r.duration)}</td>
                        <td>{r.feature || <span className="muted">—</span>}</td>
                      </tr>
                    );
                  })}
                </tbody>
              </table>
            </div>
            <div className="button-row">
              <span className="muted small" aria-live="polite">
                {records.length} record{records.length === 1 ? '' : 's'}
                {cursor ? '' : ', the last page'}
              </span>
              {cursor && (
                <button type="button" className="button" onClick={() => void load(cursor)} disabled={state.loading}>
                  {state.loading ? 'Loading…' : 'Load more'}
                </button>
              )}
            </div>
          </>
        )
      )}
    </Panel>
  );
}
