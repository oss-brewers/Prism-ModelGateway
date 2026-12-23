import { useEffect, useId, useState, type FormEvent } from 'react';
import type { QuotaLimits } from '../api/gateway';
import { enumName, quotaKinds, toNumber, type QuotaKindName, type QuotaSnapshot } from '../api/types';
import { useApi } from '../auth';
import { Badge, ErrorMessage, Loading, Panel, UsageMeter, useAsync } from '../components/common';
import { formatCost, formatDateTime, formatInteger } from '../format';

const quotaRows: { kind: QuotaKindName; field: keyof QuotaLimits; label: string; cost: boolean }[] = [
  { kind: 'TokensPerDay', field: 'tokensPerDay', label: 'Tokens per UTC day', cost: false },
  { kind: 'TokensPerMonth', field: 'tokensPerMonth', label: 'Tokens per UTC month', cost: false },
  { kind: 'CostPerDay', field: 'costPerDay', label: 'Cost per UTC day', cost: true },
  { kind: 'CostPerMonth', field: 'costPerMonth', label: 'Cost per UTC month', cost: true },
];

function limitsOf(snapshot: QuotaSnapshot): QuotaLimits {
  const l = snapshot.limits;
  return {
    tokensPerDay: toNumber(l.tokensPerDay),
    tokensPerMonth: toNumber(l.tokensPerMonth),
    costPerDay: toNumber(l.costPerDay),
    costPerMonth: toNumber(l.costPerMonth),
  };
}

export function QuotasPage({ tenant }: { tenant: string }) {
  const api = useApi();
  const { data, error, loading, reload } = useAsync((signal) => api.getQuotas(tenant, signal), [api, tenant]);
  const [editing, setEditing] = useState(false);
  const [saved, setSaved] = useState(false);

  useEffect(() => {
    setEditing(false);
    setSaved(false);
  }, [tenant]);

  if (loading && !data) return <Loading label="Loading quotas…" />;
  if (!data) return <ErrorMessage error={error} />;

  const limits = limitsOf(data);
  const counters = new Map(data.counters.map((c) => [enumName(quotaKinds, c.kind), c]));

  return (
    <div className="stack">
      {saved && (
        <div className="notice notice-ok" role="status">
          <p>The quotas were saved.</p>
        </div>
      )}
      <Panel
        title="Quotas"
        description={<>The limits the operator assigns, and what the tenant has used in the current period. Read {formatDateTime(data.readAt)}.</>}
        actions={
          <>
            <button type="button" className="button" onClick={reload} disabled={loading}>
              Reload
            </button>
            {!editing && (
              <button
                type="button"
                className="button button-primary"
                onClick={() => {
                  setSaved(false);
                  setEditing(true);
                }}
              >
                Edit limits
              </button>
            )}
          </>
        }
      >
        <div className="quota-grid">
          {quotaRows.map((row) => {
            const counter = counters.get(row.kind);
            const used = toNumber(counter?.used) ?? 0;
            const format = row.cost ? (n: number) => formatCost(n) : (n: number) => formatInteger(n);
            return (
              <div key={row.kind} className="quota-card">
                <h3>{row.label}</h3>
                <UsageMeter used={used} limit={limits[row.field]} label={row.label} format={format} />
                <p className="muted small">
                  {counter?.periodStart ? <>Period from {counter.periodStart}</> : 'No use this period'}
                  {counter?.warnedAt && (
                    <>
                      {' '}
                      <Badge tone="warn">warned {formatDateTime(counter.warnedAt)}</Badge>
                    </>
                  )}
                </p>
              </div>
            );
          })}
        </div>
        <p className="muted small">The tenant can also set a lower cap of its own in its settings; the lower of the two applies.</p>
      </Panel>
      {editing && (
        <QuotaEditor
          tenant={tenant}
          initial={limits}
          onCancel={() => setEditing(false)}
          onSaved={() => {
            setEditing(false);
            setSaved(true);
            reload();
          }}
        />
      )}
      {error !== null && data && <ErrorMessage error={error} />}
    </div>
  );
}

function QuotaEditor({ tenant, initial, onCancel, onSaved }: { tenant: string; initial: QuotaLimits; onCancel: () => void; onSaved: () => void }) {
  const api = useApi();
  const [values, setValues] = useState<Record<keyof QuotaLimits, string>>(() => ({
    tokensPerDay: initial.tokensPerDay?.toString() ?? '',
    tokensPerMonth: initial.tokensPerMonth?.toString() ?? '',
    costPerDay: initial.costPerDay?.toString() ?? '',
    costPerMonth: initial.costPerMonth?.toString() ?? '',
  }));
  const [problems, setProblems] = useState<Partial<Record<keyof QuotaLimits, string>>>({});
  const [error, setError] = useState<unknown>(null);
  const [saving, setSaving] = useState(false);
  const baseId = useId();

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    const found: Partial<Record<keyof QuotaLimits, string>> = {};
    const limits = {} as QuotaLimits;
    for (const row of quotaRows) {
      const text = values[row.field].trim();
      if (text === '') {
        limits[row.field] = null;
        continue;
      }
      const n = Number(text);
      if (!Number.isFinite(n) || n < 0 || (!row.cost && !Number.isInteger(n))) {
        found[row.field] = row.cost ? 'A cost of 0 or more.' : 'A whole number of 0 or more.';
      } else {
        limits[row.field] = n;
      }
    }
    setProblems(found);
    if (Object.keys(found).length > 0) return;
    setSaving(true);
    setError(null);
    try {
      await api.putQuotas(tenant, limits);
      onSaved();
    } catch (e) {
      setError(e);
    } finally {
      setSaving(false);
    }
  };

  return (
    <Panel title="Edit limits" description="Leave a field empty for no limit. Costs are in the deployment's currency.">
      <form onSubmit={submit} className="stack" noValidate>
        <div className="form-grid">
          {quotaRows.map((row) => {
            const id = `${baseId}-${row.field}`;
            const problem = problems[row.field];
            return (
              <div className="field" key={row.field}>
                <label htmlFor={id}>{row.label}</label>
                <input
                  id={id}
                  inputMode={row.cost ? 'decimal' : 'numeric'}
                  value={values[row.field]}
                  onChange={(e) => setValues((v) => ({ ...v, [row.field]: e.target.value }))}
                  placeholder="No limit"
                  aria-invalid={problem ? true : undefined}
                  aria-describedby={problem ? `${id}-error` : undefined}
                />
                {problem && (
                  <p id={`${id}-error`} className="field-error">
                    {problem}
                  </p>
                )}
              </div>
            );
          })}
        </div>
        <ErrorMessage error={error} title="The quotas were not saved" />
        <div className="button-row">
          <button type="submit" className="button button-primary" disabled={saving}>
            {saving ? 'Saving…' : 'Save limits'}
          </button>
          <button type="button" className="button" onClick={onCancel} disabled={saving}>
            Cancel
          </button>
        </div>
      </form>
    </Panel>
  );
}
