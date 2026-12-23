import { useId, useState, type FormEvent } from 'react';
import type { ConnectionCheck } from '../api/types';
import { toNumber } from '../api/types';
import { useApi } from '../auth';
import { Badge, ErrorMessage, Loading, Panel, useAsync } from '../components/common';
import { formatDuration } from '../format';

type Outcome = { state: 'running' } | { state: 'done'; result: ConnectionCheck } | { state: 'failed'; error: unknown };

export function ConnectionsPage({ tenant }: { tenant: string }) {
  const api = useApi();
  const settings = useAsync((signal) => api.getSettings(tenant, signal), [api, tenant]);
  const [outcomes, setOutcomes] = useState<Record<string, Outcome>>({});
  const [extra, setExtra] = useState<string[]>([]);
  const [name, setName] = useState('');
  const inputId = useId();

  const named = new Set<string>([
    ...Object.keys(settings.data?.settings.connections ?? {}),
    ...(settings.data?.settings.permitted_connections ?? []),
    ...extra,
  ]);
  const names = [...named].sort((a, b) => a.localeCompare(b));

  const check = async (connection: string) => {
    setOutcomes((o) => ({ ...o, [connection]: { state: 'running' } }));
    try {
      const result = await api.checkConnection(tenant, connection);
      setOutcomes((o) => ({ ...o, [connection]: { state: 'done', result } }));
    } catch (error) {
      setOutcomes((o) => ({ ...o, [connection]: { state: 'failed', error } }));
    }
  };

  const add = (event: FormEvent) => {
    event.preventDefault();
    const value = name.trim();
    if (!value) return;
    if (!named.has(value)) setExtra((e) => [...e, value]);
    setName('');
    void check(value);
  };

  return (
    <div className="stack">
      <Panel
        title="Check a connection"
        description="Asks the provider as the tenant would, with the tenant's credential. A provider's failure is a result, not an error."
      >
        <form className="inline-form" onSubmit={add}>
          <div className="field">
            <label htmlFor={inputId}>Connection name</label>
            <input id={inputId} value={name} onChange={(e) => setName(e.target.value)} autoComplete="off" spellCheck={false} />
          </div>
          <button type="submit" className="button button-primary" disabled={!name.trim()}>
            Check
          </button>
        </form>
      </Panel>

      <Panel title="Connections in the tenant's settings" description="Deployment connections the tenant uses without settings of its own are not listed: check them by name above.">
        {settings.loading && !settings.data ? (
          <Loading label="Loading connections…" />
        ) : settings.error && settings.data === undefined ? (
          <ErrorMessage error={settings.error} />
        ) : names.length === 0 ? (
          <p className="muted">The tenant's settings name no connection.</p>
        ) : (
          <ul className="check-list">
            {names.map((connection) => (
              <li key={connection} className="check-item">
                <div className="check-head">
                  <code className="check-name">{connection}</code>
                  <button
                    type="button"
                    className="button"
                    onClick={() => void check(connection)}
                    disabled={outcomes[connection]?.state === 'running'}
                    aria-label={`Check ${connection}`}
                  >
                    {outcomes[connection]?.state === 'running' ? 'Checking…' : 'Check'}
                  </button>
                </div>
                <CheckResult outcome={outcomes[connection]} />
              </li>
            ))}
          </ul>
        )}
      </Panel>
    </div>
  );
}

function CheckResult({ outcome }: { outcome: Outcome | undefined }) {
  if (!outcome) return null;
  if (outcome.state === 'running') return <Loading label="Checking…" />;
  if (outcome.state === 'failed') return <ErrorMessage error={outcome.error} title="The check could not run" />;
  const r = outcome.result;
  const models = toNumber(r.modelsFound);
  return (
    <div className="check-result" role="status">
      <Badge tone={r.reachable ? 'ok' : 'bad'}>{r.reachable ? 'Reachable' : 'Not reachable'}</Badge>
      <Badge tone={r.authenticated ? 'ok' : r.reachable ? 'bad' : 'neutral'}>{r.authenticated ? 'Credential accepted' : 'Credential not accepted'}</Badge>
      {models !== null && <span className="muted">{models} models listed</span>}
      <span className="muted">took {formatDuration(r.duration)}</span>
      {(r.errorCode || r.detail) && (
        <p className="check-detail">
          {r.errorCode && <code>{r.errorCode}</code>} {r.detail}
        </p>
      )}
    </div>
  );
}
