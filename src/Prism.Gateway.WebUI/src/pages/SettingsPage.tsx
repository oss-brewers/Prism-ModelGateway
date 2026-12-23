import { useEffect, useId, useState, type FormEvent } from 'react';
import { GatewayError } from '../api/client';
import type { SettingsVersion, TenantModelSettings } from '../api/types';
import { useApi } from '../auth';
import { Badge, ErrorMessage, Loading, Panel, useAsync } from '../components/common';
import { formatCost, formatDateTime, formatInteger } from '../format';

export function SettingsPage({ tenant }: { tenant: string }) {
  const api = useApi();
  const { data, error, loading, reload } = useAsync((signal) => api.getSettings(tenant, signal), [api, tenant]);
  const [editing, setEditing] = useState(false);
  const [saved, setSaved] = useState<number | null>(null);

  useEffect(() => {
    setEditing(false);
    setSaved(null);
  }, [tenant]);

  if (loading && data === undefined) return <Loading label="Loading settings…" />;
  if (error && data === undefined) return <ErrorMessage error={error} />;

  const current = data ?? null;
  return (
    <div className="stack">
      {saved !== null && (
        <div className="notice notice-ok" role="status">
          <p>Saved as version {saved}.</p>
        </div>
      )}
      {editing ? (
        <SettingsEditor
          tenant={tenant}
          current={current}
          onCancel={() => setEditing(false)}
          onSaved={(version) => {
            setSaved(version);
            setEditing(false);
            reload();
          }}
        />
      ) : (
        <SettingsView
          current={current}
          onEdit={() => {
            setSaved(null);
            setEditing(true);
          }}
          onReload={reload}
          loading={loading}
        />
      )}
      {error !== null && data !== undefined && <ErrorMessage error={error} />}
    </div>
  );
}

function SettingsView({ current, onEdit, onReload, loading }: { current: SettingsVersion | null; onEdit: () => void; onReload: () => void; loading: boolean }) {
  const actions = (
    <>
      <button type="button" className="button" onClick={onReload} disabled={loading}>
        Reload
      </button>
      <button type="button" className="button button-primary" onClick={onEdit}>
        {current ? 'Edit settings' : 'Create settings'}
      </button>
    </>
  );

  if (!current) {
    return (
      <Panel title="Settings" actions={actions}>
        <p>This tenant has no settings of its own, so the deployment's settings apply to it.</p>
      </Panel>
    );
  }

  const s = current.settings ?? {};
  const connections = Object.entries(s.connections ?? {});
  return (
    <>
      <Panel
        title="Settings"
        actions={actions}
        description={
          <>
            Version {current.version}
            {current.changed_at && <> · changed {formatDateTime(current.changed_at)}</>}
            {current.changed_by && <> by {current.changed_by}</>}
          </>
        }
      >
        <dl className="facts">
          <dt>Permitted connections</dt>
          <dd>{listOrAll(s.permitted_connections, 'Every connection the deployment permits')}</dd>
          <dt>Permitted models</dt>
          <dd>{listOrAll(s.permitted_models, 'Every model')}</dd>
          <dt>Content in telemetry</dt>
          <dd>{s.capture_content ? <Badge tone="warn">Consented (takes effect only with the deployment's switch)</Badge> : 'Not consented'}</dd>
          <dt>Retention of usage records</dt>
          <dd>{s.retention_days ? `${formatInteger(s.retention_days)} days` : "The deployment's"}</dd>
          <dt>The tenant's own quota cap</dt>
          <dd>
            {s.quotas && Object.values(s.quotas).some((v) => v !== null && v !== undefined) ? (
              <ul className="plain-list">
                {s.quotas.tokens_per_day != null && <li>{formatInteger(s.quotas.tokens_per_day)} tokens a day</li>}
                {s.quotas.tokens_per_month != null && <li>{formatInteger(s.quotas.tokens_per_month)} tokens a month</li>}
                {s.quotas.cost_per_day != null && <li>{formatCost(s.quotas.cost_per_day)} a day</li>}
                {s.quotas.cost_per_month != null && <li>{formatCost(s.quotas.cost_per_month)} a month</li>}
              </ul>
            ) : (
              'None'
            )}
          </dd>
        </dl>
      </Panel>

      <Panel title="Connections" description="A connection of the tenant's own, or an overlay that gives a deployment connection the tenant's credential. Credentials are references to secrets, never values.">
        {connections.length === 0 ? (
          <p className="muted">None: the tenant uses the deployment's connections.</p>
        ) : (
          <div className="table-wrap">
            <table className="data-table">
              <caption className="visually-hidden">Connections in the tenant's settings</caption>
              <thead>
                <tr>
                  <th scope="col">Name</th>
                  <th scope="col">Kind</th>
                  <th scope="col">Endpoint</th>
                  <th scope="col">Credential</th>
                  <th scope="col">Provider settings</th>
                </tr>
              </thead>
              <tbody>
                {connections.map(([name, c]) => (
                  <tr key={name}>
                    <th scope="row">
                      <code>{name}</code>
                    </th>
                    <td>{c.provider ? <>Own · {c.provider}</> : 'Overlay'}</td>
                    <td className="break">
                      {c.endpoint ?? <span className="muted">{c.provider ? "Provider's default" : "Deployment's"}</span>}
                      {c.allow_insecure_transport && (
                        <>
                          {' '}
                          <Badge tone="warn">insecure transport allowed</Badge>
                        </>
                      )}
                    </td>
                    <td>{c.credential?.name ? <>Secret <code>{c.credential.name}</code></> : <span className="muted">None</span>}</td>
                    <td>
                      {c.settings && Object.keys(c.settings).length > 0 ? (
                        <ul className="plain-list">
                          {Object.entries(c.settings).map(([k, v]) => (
                            <li key={k}>
                              <code>{k}</code> = {v}
                            </li>
                          ))}
                        </ul>
                      ) : (
                        <span className="muted">—</span>
                      )}
                    </td>
                  </tr>
                ))}
              </tbody>
            </table>
          </div>
        )}
      </Panel>

      <div className="grid-2">
        <Panel title="Routes">
          <KeyList entries={Object.entries(s.routes ?? {}).map(([k, v]) => [k, v.join(' → ')])} empty="No routes." />
        </Panel>
        <Panel title="Default models">
          <KeyList entries={Object.entries(s.defaults ?? {})} empty="The deployment's defaults." />
        </Panel>
      </div>

      <Panel title="Rate limits" description="The tenant's limits on a connection, within the deployment's.">
        <KeyList
          entries={Object.entries(s.rate_limits ?? {}).map(([k, v]) => [
            k,
            [v.requests_per_minute != null ? `${formatInteger(v.requests_per_minute)} requests/min` : null, v.tokens_per_minute != null ? `${formatInteger(v.tokens_per_minute)} tokens/min` : null]
              .filter(Boolean)
              .join(', ') || 'No limit',
          ])}
          empty="None of the tenant's own."
        />
      </Panel>
    </>
  );
}

function listOrAll(list: string[] | null | undefined, all: string) {
  if (list === null || list === undefined) return all;
  if (list.length === 0) return 'None';
  return (
    <ul className="chip-list">
      {list.map((item) => (
        <li key={item}>
          <code className="chip chip-static">{item}</code>
        </li>
      ))}
    </ul>
  );
}

function KeyList({ entries, empty }: { entries: [string, string][]; empty: string }) {
  if (entries.length === 0) return <p className="muted">{empty}</p>;
  return (
    <dl className="facts">
      {entries.map(([k, v]) => (
        <div key={k} className="facts-row">
          <dt>
            <code>{k}</code>
          </dt>
          <dd>
            <code>{v}</code>
          </dd>
        </div>
      ))}
    </dl>
  );
}

const template: TenantModelSettings = {
  connections: {},
  permitted_connections: null,
  permitted_models: null,
  routes: {},
  defaults: {},
  rate_limits: {},
  quotas: null,
  capture_content: false,
  retention_days: null,
};

function SettingsEditor({
  tenant,
  current,
  onCancel,
  onSaved,
}: {
  tenant: string;
  current: SettingsVersion | null;
  onCancel: () => void;
  onSaved: (version: number) => void;
}) {
  const api = useApi();
  const [text, setText] = useState(() => JSON.stringify(current?.settings ?? template, null, 2));
  const [baseVersion, setBaseVersion] = useState(current?.version ?? 0);
  const [problem, setProblem] = useState<string | null>(null);
  const [error, setError] = useState<unknown>(null);
  const [conflict, setConflict] = useState<{ version: number | null } | null>(null);
  const [saving, setSaving] = useState(false);
  const editorId = useId();
  const helpId = useId();

  const save = async (event: FormEvent) => {
    event.preventDefault();
    let parsed: unknown;
    try {
      parsed = JSON.parse(text);
    } catch (e) {
      setProblem(`The settings are not valid JSON: ${(e as Error).message}`);
      return;
    }
    if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) {
      setProblem('The settings must be a JSON object.');
      return;
    }
    setProblem(null);
    setError(null);
    setConflict(null);
    setSaving(true);
    try {
      const version = await api.putSettings(tenant, parsed, baseVersion);
      onSaved(version);
    } catch (e) {
      if (e instanceof GatewayError && e.isConflict) {
        let latest: number | null = null;
        try {
          latest = (await api.getSettings(tenant))?.version ?? 0;
        } catch {
          // the version stays unknown
        }
        setConflict({ version: latest });
      } else {
        setError(e);
      }
    } finally {
      setSaving(false);
    }
  };

  const takeLatest = async (keepMine: boolean) => {
    setError(null);
    try {
      const latest = await api.getSettings(tenant);
      setBaseVersion(latest?.version ?? 0);
      if (!keepMine) setText(JSON.stringify(latest?.settings ?? template, null, 2));
      setConflict(null);
    } catch (e) {
      setError(e);
    }
  };

  return (
    <Panel
      title={current ? `Edit settings (version ${baseVersion})` : 'Create settings'}
      description="The whole settings document, snake-case keys. Name credentials by secret reference, such as { &quot;name&quot;: &quot;openai-key&quot; }: never paste a secret value here."
    >
      <form onSubmit={save} className="stack">
        <label htmlFor={editorId} className="visually-hidden">
          Settings as JSON
        </label>
        <textarea
          id={editorId}
          className="code-editor"
          value={text}
          onChange={(e) => setText(e.target.value)}
          rows={Math.min(32, Math.max(12, text.split('\n').length + 1))}
          spellCheck={false}
          autoCapitalize="off"
          autoComplete="off"
          aria-describedby={helpId}
          aria-invalid={problem ? true : undefined}
        />
        <p id={helpId} className="field-help">
          Saving replaces version {baseVersion}. If someone saved since you opened this, the gateway refuses the save and nothing is lost.
        </p>
        {problem && (
          <p className="field-error" role="alert">
            {problem}
          </p>
        )}
        {conflict && (
          <div className="notice notice-warn" role="alert">
            <p className="notice-title">Someone changed these settings</p>
            <p>
              You edited version {baseVersion}; the latest is {conflict.version === null ? 'newer' : `version ${conflict.version}`}. Your edit is kept below.
            </p>
            <div className="button-row">
              <button type="button" className="button" onClick={() => void takeLatest(true)}>
                Keep my edit, then review and save it over the latest
              </button>
              <button type="button" className="button" onClick={() => void takeLatest(false)}>
                Discard my edit and load the latest
              </button>
            </div>
          </div>
        )}
        <ErrorMessage error={error} title="The settings were not saved" />
        <div className="button-row">
          <button type="submit" className="button button-primary" disabled={saving}>
            {saving ? 'Saving…' : 'Save'}
          </button>
          <button type="button" className="button" onClick={onCancel} disabled={saving}>
            Cancel
          </button>
        </div>
      </form>
    </Panel>
  );
}
