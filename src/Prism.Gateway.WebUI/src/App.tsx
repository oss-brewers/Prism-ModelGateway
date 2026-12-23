import { useEffect, useRef } from 'react';
import { readClaims, useAuth } from './auth';
import { DataPage } from './pages/DataPage';
import { ConnectionsPage } from './pages/ConnectionsPage';
import { HomePage } from './pages/HomePage';
import { QuotasPage } from './pages/QuotasPage';
import { SettingsPage } from './pages/SettingsPage';
import { SignInPage } from './pages/SignInPage';
import { UsagePage } from './pages/UsagePage';
import { Link, matchRoute, tenantHref, usePath, type Route, type TenantSection } from './router';
import { rememberTenant } from './storage';

const sectionLabels: Record<TenantSection, string> = {
  settings: 'Settings',
  quotas: 'Quotas',
  connections: 'Connections',
  usage: 'Usage',
  data: 'Export and delete',
};

export function App() {
  const { token } = useAuth();
  return token ? <Console token={token} /> : <SignInPage />;
}

function titleOf(route: Route): string {
  switch (route.name) {
    case 'home':
      return 'Tenants';
    case 'usage':
      return 'Usage of all tenants';
    case 'tenant':
      return `${route.tenant} · ${sectionLabels[route.section]}`;
    default:
      return 'Not found';
  }
}

function Console({ token }: { token: string }) {
  const { signOut } = useAuth();
  const path = usePath();
  const route = matchRoute(path);
  const claims = readClaims(token);
  const heading = useRef<HTMLHeadingElement>(null);
  const first = useRef(true);

  useEffect(() => {
    document.title = `${titleOf(route)} · Prism Gateway`;
    // Move focus to the page's heading after a navigation, so a screen reader announces the new page.
    if (first.current) first.current = false;
    else heading.current?.focus();
    if (route.name === 'tenant') rememberTenant(route.tenant);
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [path]);

  return (
    <div className="app">
      <a className="skip-link" href="#main">
        Skip to content
      </a>
      <header className="topbar">
        <Link to="/" className="brand">
          <span className="brand-mark" aria-hidden="true" />
          Prism Gateway
        </Link>
        <nav aria-label="Main" className="topnav">
          <Link to="/" aria-current={route.name === 'home' ? 'page' : undefined}>
            Tenants
          </Link>
          <Link to="/usage" aria-current={route.name === 'usage' ? 'page' : undefined}>
            All usage
          </Link>
        </nav>
        <div className="topbar-user">
          {claims?.subject && <span className="muted small user-name">{claims.subject}</span>}
          <button type="button" className="button button-quiet" onClick={() => signOut()}>
            Sign out
          </button>
        </div>
      </header>

      <main id="main" className="content">
        {route.name === 'tenant' ? (
          <>
            <div className="page-head">
              <p className="eyebrow">Tenant</p>
              <h1 ref={heading} tabIndex={-1}>
                <code className="tenant-id">{route.tenant}</code>
              </h1>
            </div>
            <nav aria-label="Tenant sections" className="tabs">
              {(Object.keys(sectionLabels) as TenantSection[]).map((section) => (
                <Link key={section} to={tenantHref(route.tenant, section)} className="tab" aria-current={route.section === section ? 'page' : undefined}>
                  {sectionLabels[section]}
                </Link>
              ))}
            </nav>
            <TenantSectionView tenant={route.tenant} section={route.section} />
          </>
        ) : (
          <>
            <div className="page-head">
              <h1 ref={heading} tabIndex={-1}>
                {titleOf(route)}
              </h1>
            </div>
            {route.name === 'home' && <HomePage />}
            {route.name === 'usage' && <UsagePage tenant={null} />}
            {route.name === 'not-found' && (
              <p>
                There is no page here. <Link to="/">Go to the tenants</Link>.
              </p>
            )}
          </>
        )}
      </main>
    </div>
  );
}

function TenantSectionView({ tenant, section }: { tenant: string; section: TenantSection }) {
  switch (section) {
    case 'settings':
      return <SettingsPage tenant={tenant} />;
    case 'quotas':
      return <QuotasPage tenant={tenant} />;
    case 'connections':
      return <ConnectionsPage tenant={tenant} />;
    case 'usage':
      return <UsagePage tenant={tenant} />;
    case 'data':
      return <DataPage tenant={tenant} />;
  }
}
