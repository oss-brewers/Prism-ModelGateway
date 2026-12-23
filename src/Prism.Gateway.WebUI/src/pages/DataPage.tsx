import { useEffect, useId, useState, type FormEvent } from 'react';
import type { TenantDeletion } from '../api/types';
import { useApi } from '../auth';
import { ErrorMessage, Panel } from '../components/common';
import { formatInteger } from '../format';
import { forgetTenant } from '../storage';

export function DataPage({ tenant }: { tenant: string }) {
  return (
    <div className="stack">
      <ExportPanel tenant={tenant} />
      <DeletePanel tenant={tenant} />
    </div>
  );
}

function ExportPanel({ tenant }: { tenant: string }) {
  const api = useApi();
  const [state, setState] = useState<{ running: boolean; error: unknown; done: string | null }>({ running: false, error: null, done: null });

  const run = async () => {
    setState({ running: true, error: null, done: null });
    try {
      const { blob, fileName } = await api.exportTenant(tenant);
      const url = URL.createObjectURL(blob);
      const anchor = document.createElement('a');
      anchor.href = url;
      anchor.download = fileName;
      document.body.append(anchor);
      anchor.click();
      anchor.remove();
      setTimeout(() => URL.revokeObjectURL(url), 1000);
      setState({ running: false, error: null, done: fileName });
    } catch (error) {
      setState({ running: false, error, done: null });
    }
  };

  return (
    <Panel
      title="Export"
      description="A ZIP archive of everything the gateway holds for the tenant: its settings and their history, its quotas and its usage. Secrets are references only. The export is audited."
    >
      <div className="button-row">
        <button type="button" className="button" onClick={() => void run()} disabled={state.running}>
          {state.running ? 'Preparing…' : 'Download export'}
        </button>
        {state.done && (
          <span className="muted" role="status">
            Downloaded {state.done}.
          </span>
        )}
      </div>
      <ErrorMessage error={state.error} title="The export failed" />
    </Panel>
  );
}

function DeletePanel({ tenant }: { tenant: string }) {
  const api = useApi();
  const [typed, setTyped] = useState('');
  const [state, setState] = useState<{ running: boolean; error: unknown; result: TenantDeletion | null }>({ running: false, error: null, result: null });
  const inputId = useId();
  const helpId = useId();
  const matches = typed === tenant;

  useEffect(() => {
    setTyped('');
    setState({ running: false, error: null, result: null });
  }, [tenant]);

  const submit = async (event: FormEvent) => {
    event.preventDefault();
    if (!matches) return;
    setState({ running: true, error: null, result: null });
    try {
      const result = await api.deleteTenant(tenant);
      forgetTenant(tenant);
      setTyped('');
      setState({ running: false, error: null, result });
    } catch (error) {
      setState({ running: false, error, result: null });
    }
  };

  return (
    <Panel title="Delete the tenant" description="Deletes the tenant's settings, quotas, counters and usage records from the gateway. It cannot be undone. Export first if you need a copy.">
      {state.result ? (
        <div className="notice notice-ok" role="status">
          <p className="notice-title">The tenant's data was deleted</p>
          <ul className="plain-list">
            <li>{formatInteger(state.result.settingsVersions)} settings versions</li>
            <li>{formatInteger(state.result.usage.records)} usage records</li>
            <li>{formatInteger(state.result.usage.dailyRows)} daily roll-up rows</li>
            <li>{formatInteger(state.result.usage.counters)} quota counters</li>
          </ul>
        </div>
      ) : (
        <form onSubmit={submit} className="danger-zone">
          <label htmlFor={inputId}>
            Type <code className="tenant-id">{tenant}</code> to confirm
          </label>
          <input
            id={inputId}
            value={typed}
            onChange={(e) => setTyped(e.target.value)}
            autoComplete="off"
            spellCheck={false}
            aria-describedby={helpId}
          />
          <p id={helpId} className="field-help">
            The id must match exactly, case included.
          </p>
          <button type="submit" className="button button-danger" disabled={!matches || state.running}>
            {state.running ? 'Deleting…' : 'Delete this tenant'}
          </button>
        </form>
      )}
      <ErrorMessage error={state.error} title="The tenant was not deleted" />
    </Panel>
  );
}
