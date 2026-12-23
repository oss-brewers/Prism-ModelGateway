import { useCallback, useEffect, useRef, useState, type ReactNode } from 'react';
import { GatewayError } from '../api/client';

export interface AsyncState<T> {
  data: T | undefined;
  error: unknown;
  loading: boolean;
  reload: () => void;
}

/** Runs a load when its keys change, cancels the one before, and offers a reload. */
export function useAsync<T>(load: (signal: AbortSignal) => Promise<T>, keys: readonly unknown[]): AsyncState<T> {
  const [state, setState] = useState<{ data: T | undefined; error: unknown; loading: boolean }>({ data: undefined, error: null, loading: true });
  const [generation, setGeneration] = useState(0);
  const loadRef = useRef(load);
  loadRef.current = load;

  useEffect(() => {
    const controller = new AbortController();
    setState((s) => ({ data: s.data, error: null, loading: true }));
    loadRef.current(controller.signal).then(
      (data) => {
        if (!controller.signal.aborted) setState({ data, error: null, loading: false });
      },
      (error: unknown) => {
        if (!controller.signal.aborted) setState((s) => ({ data: s.data, error, loading: false }));
      },
    );
    return () => controller.abort();
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [...keys, generation]);

  const reload = useCallback(() => setGeneration((g) => g + 1), []);
  return { ...state, reload };
}

/** A failure, with the gateway's code and message when it sent them. */
export function ErrorMessage({ error, title }: { error: unknown; title?: string }) {
  if (!error) return null;
  const gateway = error instanceof GatewayError ? error : null;
  const message = gateway ? gateway.message : error instanceof Error ? error.message : String(error);
  return (
    <div className="notice notice-error" role="alert">
      <p className="notice-title">{title ?? (gateway?.status === 403 ? 'Not permitted' : 'Something went wrong')}</p>
      <p>{message}</p>
      {gateway && (gateway.code || gateway.status > 0) && (
        <p className="notice-meta">
          {gateway.code && (
            <>
              Code <code>{gateway.code}</code>
            </>
          )}
          {gateway.code && gateway.status > 0 && ' · '}
          {gateway.status > 0 && <>HTTP {gateway.status}</>}
          {gateway.retryable && ' · can be retried'}
        </p>
      )}
    </div>
  );
}

export function Loading({ label = 'Loading…' }: { label?: string }) {
  return (
    <p className="loading" role="status" aria-live="polite">
      <span className="spinner" aria-hidden="true" />
      {label}
    </p>
  );
}

export function Panel({ title, actions, children, description }: { title: string; actions?: ReactNode; children: ReactNode; description?: ReactNode }) {
  return (
    <section className="panel" aria-label={title}>
      <header className="panel-header">
        <div>
          <h2>{title}</h2>
          {description && <p className="panel-description">{description}</p>}
        </div>
        {actions && <div className="panel-actions">{actions}</div>}
      </header>
      {children}
    </section>
  );
}

/** Use against a limit. `limit` null: no limit. */
export function UsageMeter({ used, limit, label, format }: { used: number; limit: number | null; label: string; format: (n: number) => string }) {
  const ratio = limit && limit > 0 ? Math.min(used / limit, 1) : 0;
  const level = limit === null ? 'none' : ratio >= 1 ? 'over' : ratio >= 0.8 ? 'warn' : 'ok';
  return (
    <div className="meter">
      <div className="meter-text">
        <span>{format(used)}</span>
        <span className="muted">{limit === null ? 'no limit' : `of ${format(limit)}`}</span>
      </div>
      {limit !== null && (
        <div
          className={`meter-track meter-${level}`}
          role="meter"
          aria-label={label}
          aria-valuemin={0}
          aria-valuemax={limit}
          aria-valuenow={Math.min(used, limit)}
          aria-valuetext={`${format(used)} of ${format(limit)} (${Math.round((used / limit) * 100)}%)`}
        >
          <div className="meter-fill" style={{ width: `${ratio * 100}%` }} />
        </div>
      )}
    </div>
  );
}

/** A table whose rows carry a bar for one measure. The numbers are in the table, so the bars are decoration. */
export function BarTable<T>({
  caption,
  rows,
  columns,
  measure,
  measureLabel,
  formatMeasure,
  rowKey,
}: {
  caption: string;
  rows: T[];
  columns: { header: string; cell: (row: T) => ReactNode; numeric?: boolean }[];
  measure: (row: T) => number;
  measureLabel: string;
  formatMeasure: (n: number) => string;
  rowKey: (row: T, index: number) => string;
}) {
  const max = Math.max(0, ...rows.map(measure));
  return (
    <div className="table-wrap">
      <table className="data-table">
        <caption className="visually-hidden">{caption}</caption>
        <thead>
          <tr>
            {columns.map((c) => (
              <th key={c.header} scope="col" className={c.numeric ? 'num' : undefined}>
                {c.header}
              </th>
            ))}
            <th scope="col" className="bar-col">
              {measureLabel}
            </th>
          </tr>
        </thead>
        <tbody>
          {rows.map((row, i) => {
            const value = measure(row);
            return (
              <tr key={rowKey(row, i)}>
                {columns.map((c) => (
                  <td key={c.header} className={c.numeric ? 'num' : undefined}>
                    {c.cell(row)}
                  </td>
                ))}
                <td className="bar-col">
                  <div className="bar">
                    <div className="bar-fill" style={{ width: max > 0 ? `${(value / max) * 100}%` : '0%' }} aria-hidden="true" />
                    <span className="bar-value">{formatMeasure(value)}</span>
                  </div>
                </td>
              </tr>
            );
          })}
        </tbody>
      </table>
    </div>
  );
}

export function Badge({ tone, children }: { tone: 'ok' | 'warn' | 'bad' | 'neutral'; children: ReactNode }) {
  return <span className={`badge badge-${tone}`}>{children}</span>;
}
