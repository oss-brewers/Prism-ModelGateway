import { createContext, useCallback, useContext, useMemo, useRef, useState, type ReactNode } from 'react';
import { createClient } from './api/client';
import { createGatewayApi, type GatewayApi } from './api/gateway';

/** The token lives in this tab's session storage only: never in local storage, a cookie, a URL or a log. */
export const TOKEN_KEY = 'prism-gateway.token';

interface AuthState {
  token: string | null;
  /** Why the last session ended, when the console ended it. */
  notice: string | null;
  signIn: (token: string) => void;
  signOut: (notice?: string) => void;
  api: GatewayApi;
}

const AuthContext = createContext<AuthState | null>(null);

function readToken(): string | null {
  try {
    return sessionStorage.getItem(TOKEN_KEY);
  } catch {
    return null;
  }
}

export function AuthProvider({ children, fetchImpl }: { children: ReactNode; fetchImpl?: typeof fetch }) {
  const [token, setToken] = useState<string | null>(readToken);
  const [notice, setNotice] = useState<string | null>(null);
  const tokenRef = useRef(token);
  tokenRef.current = token;

  const signIn = useCallback((value: string) => {
    const trimmed = value.trim().replace(/^Bearer\s+/i, '');
    try {
      sessionStorage.setItem(TOKEN_KEY, trimmed);
    } catch {
      // storage refused: the token lasts until the page is reloaded
    }
    tokenRef.current = trimmed;
    setNotice(null);
    setToken(trimmed);
  }, []);

  const signOut = useCallback((reason?: string) => {
    try {
      sessionStorage.removeItem(TOKEN_KEY);
    } catch {
      // nothing stored
    }
    tokenRef.current = null;
    setNotice(reason ?? null);
    setToken(null);
  }, []);

  const api = useMemo(
    () =>
      createGatewayApi(
        createClient({
          getToken: () => tokenRef.current,
          onUnauthorized: () => signOut('The gateway refused the token: it is missing, expired or not issued for this gateway. Sign in again.'),
          ...(fetchImpl ? { fetchImpl } : {}),
        }),
      ),
    [fetchImpl, signOut],
  );

  const value = useMemo(() => ({ token, notice, signIn, signOut, api }), [token, notice, signIn, signOut, api]);
  return <AuthContext.Provider value={value}>{children}</AuthContext.Provider>;
}

export function useAuth(): AuthState {
  const state = useContext(AuthContext);
  if (!state) throw new Error('useAuth is used outside AuthProvider');
  return state;
}

export function useApi(): GatewayApi {
  return useAuth().api;
}

/** What a JWT says about its holder, read without verifying it: for display only. The gateway verifies the token. */
export interface TokenClaims {
  subject: string | null;
  expires: Date | null;
  tenant: string | null;
  operator: boolean;
  permissions: string[];
}

export function readClaims(token: string): TokenClaims | null {
  const parts = token.split('.');
  if (parts.length !== 3 || !parts[1]) return null;
  try {
    const json = atob(parts[1].replace(/-/g, '+').replace(/_/g, '/').padEnd(Math.ceil(parts[1].length / 4) * 4, '='));
    const payload = JSON.parse(new TextDecoder().decode(Uint8Array.from(json, (c) => c.charCodeAt(0)))) as Record<string, unknown>;
    const permission = payload['prism_permission'];
    return {
      subject: typeof payload['sub'] === 'string' ? payload['sub'] : null,
      expires: typeof payload['exp'] === 'number' ? new Date(payload['exp'] * 1000) : null,
      tenant: typeof payload['prism_tenant'] === 'string' ? payload['prism_tenant'] : null,
      operator: payload['prism_operator'] === 'true' || payload['prism_operator'] === true,
      permissions: Array.isArray(permission) ? permission.filter((p): p is string => typeof p === 'string') : typeof permission === 'string' ? [permission] : [],
    };
  } catch {
    return null;
  }
}
