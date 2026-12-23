import { useId, useState, type FormEvent } from 'react';
import { readClaims, useAuth } from '../auth';

export function SignInPage() {
  const { signIn, notice } = useAuth();
  const [value, setValue] = useState('');
  const [problem, setProblem] = useState<string | null>(null);
  const tokenId = useId();
  const helpId = useId();

  const submit = (event: FormEvent) => {
    event.preventDefault();
    const token = value.trim().replace(/^Bearer\s+/i, '');
    if (!token) {
      setProblem('Paste a bearer token.');
      return;
    }
    const claims = readClaims(token);
    if (claims?.expires && claims.expires.getTime() < Date.now()) {
      setProblem(`This token expired at ${claims.expires.toLocaleString()}.`);
      return;
    }
    setProblem(null);
    signIn(token);
  };

  return (
    <main className="signin" id="main">
      <div className="signin-card">
        <h1>
          <span className="brand-mark" aria-hidden="true" />
          Prism Gateway console
        </h1>
        <p className="muted">Manage tenants' settings, quotas and connections, and read their usage, through the gateway's management routes.</p>
        {notice && (
          <div className="notice notice-warn" role="status">
            <p>{notice}</p>
          </div>
        )}
        <form onSubmit={submit} noValidate>
          <label htmlFor={tokenId}>Bearer token</label>
          <textarea
            id={tokenId}
            className="token-input"
            value={value}
            onChange={(e) => setValue(e.target.value)}
            rows={4}
            autoComplete="off"
            autoCapitalize="off"
            spellCheck={false}
            aria-describedby={helpId}
            aria-invalid={problem ? true : undefined}
            required
          />
          <p id={helpId} className="field-help">
            A token your identity provider issued for the gateway, with the management permissions you need. It is kept in this tab only and sent
            only to this gateway.
          </p>
          {problem && (
            <p className="field-error" role="alert">
              {problem}
            </p>
          )}
          <button type="submit" className="button button-primary">
            Sign in
          </button>
        </form>
      </div>
    </main>
  );
}
