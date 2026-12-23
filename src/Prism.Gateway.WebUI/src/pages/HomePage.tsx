import { useId, useState, type FormEvent } from 'react';
import { readClaims, useAuth } from '../auth';
import { Panel } from '../components/common';
import { Link, navigate, tenantHref } from '../router';
import { recentTenants } from '../storage';

export function HomePage() {
  const { token } = useAuth();
  const claims = token ? readClaims(token) : null;
  const [tenant, setTenant] = useState(claims?.tenant ?? '');
  const [problem, setProblem] = useState<string | null>(null);
  const recent = recentTenants();
  const inputId = useId();

  const open = (event: FormEvent) => {
    event.preventDefault();
    const id = tenant.trim();
    if (!id) {
      setProblem('Enter a tenant id.');
      return;
    }
    navigate(tenantHref(id));
  };

  return (
    <div className="stack">
      <Panel title="Open a tenant" description="Tenant ids are case-sensitive. The gateway keeps no list of tenants: a tenant exists once it has settings or usage.">
        <form className="inline-form" onSubmit={open} noValidate>
          <div className="field">
            <label htmlFor={inputId}>Tenant id</label>
            <input
              id={inputId}
              value={tenant}
              onChange={(e) => setTenant(e.target.value)}
              autoComplete="off"
              spellCheck={false}
              aria-invalid={problem ? true : undefined}
              aria-describedby={problem ? `${inputId}-error` : undefined}
            />
          </div>
          <button type="submit" className="button button-primary">
            Open
          </button>
        </form>
        {problem && (
          <p id={`${inputId}-error`} className="field-error" role="alert">
            {problem}
          </p>
        )}
        {recent.length > 0 && (
          <nav aria-label="Recent tenants" className="recent">
            <h3>Recent</h3>
            <ul className="chip-list">
              {recent.map((t) => (
                <li key={t}>
                  <Link className="chip" to={tenantHref(t)}>
                    {t}
                  </Link>
                </li>
              ))}
            </ul>
          </nav>
        )}
      </Panel>

      <Panel title="Every tenant" description="Usage summed across tenants. A cross-tenant read needs its own permission and is audited.">
        <Link className="button" to="/usage">
          Usage of all tenants
        </Link>
      </Panel>

      {claims && (
        <Panel title="Your token" description="As the token states it; the gateway decides what it grants.">
          <dl className="facts">
            <dt>Subject</dt>
            <dd>{claims.subject ?? '—'}</dd>
            <dt>Scope</dt>
            <dd>{claims.operator ? 'Every tenant (operator)' : claims.tenant ? `Tenant ${claims.tenant}` : 'No tenant claim'}</dd>
            <dt>Permissions</dt>
            <dd>
              {claims.permissions.length === 0 ? (
                'None stated'
              ) : (
                <ul className="plain-list">
                  {claims.permissions.map((p) => (
                    <li key={p}>
                      <code>{p}</code>
                    </li>
                  ))}
                </ul>
              )}
            </dd>
            <dt>Expires</dt>
            <dd>{claims.expires ? claims.expires.toLocaleString() : '—'}</dd>
          </dl>
        </Panel>
      )}
    </div>
  );
}
