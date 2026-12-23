/** A failed call to the gateway, with the gateway's error body when it sent one. */
export class GatewayError extends Error {
  readonly status: number;
  readonly code: string | null;
  readonly retryable: boolean;

  constructor(status: number, message: string, code: string | null = null, retryable = false) {
    super(message);
    this.name = 'GatewayError';
    this.status = status;
    this.code = code;
    this.retryable = retryable;
  }

  /** The settings were changed by someone else since they were read (412), or the call named no version (428). */
  get isConflict(): boolean {
    return this.status === 409 || this.status === 412 || (this.status !== 428 && this.code === 'settings.version_conflict');
  }
}

/** What each status means to an operator, when the gateway sent no body of its own. */
export function describeStatus(status: number): string {
  switch (status) {
    case 0:
      return 'The gateway could not be reached.';
    case 400:
      return 'The gateway refused the request as malformed.';
    case 401:
      return 'The token was refused: it is missing, expired or not issued for this gateway. Sign in again.';
    case 403:
      return 'The token does not grant this permission for this tenant.';
    case 404:
      return 'Not found.';
    case 409:
    case 412:
      return 'Someone changed this since you read it.';
    case 428:
      return 'The update must name the version it replaces.';
    case 429:
      return 'Too many requests. Try again shortly.';
    case 503:
      return 'The gateway or its store is unavailable.';
    default:
      return `The gateway answered ${status}.`;
  }
}

interface ErrorBody {
  error?: { message?: unknown; code?: unknown; retryable?: unknown };
}

export async function errorFrom(response: Response): Promise<GatewayError> {
  let message = describeStatus(response.status);
  let code: string | null = null;
  let retryable = false;
  try {
    const text = await response.text();
    if (text) {
      const body = JSON.parse(text) as ErrorBody;
      if (body.error) {
        if (typeof body.error.message === 'string' && body.error.message) message = body.error.message;
        if (typeof body.error.code === 'string') code = body.error.code;
        retryable = body.error.retryable === true;
      }
    }
  } catch {
    // no body, or not the gateway's: keep the status's description
  }
  return new GatewayError(response.status, message, code, retryable);
}

export interface ClientOptions {
  /** The bearer token, read at each call. */
  getToken: () => string | null;
  /** Called on 401, so the console can ask for a new token. */
  onUnauthorized?: () => void;
  /** For tests. */
  fetchImpl?: typeof fetch;
}

export type Client = (path: string, init?: RequestInit) => Promise<Response>;

/** Sends a request to the gateway with the bearer token, and turns a failure into a GatewayError. The token never goes into a URL. */
export function createClient({ getToken, onUnauthorized, fetchImpl }: ClientOptions): Client {
  return async (path, init = {}) => {
    const headers = new Headers(init.headers);
    const token = getToken();
    if (token) headers.set('Authorization', `Bearer ${token}`);
    if (!headers.has('Accept')) headers.set('Accept', 'application/json');
    let response: Response;
    try {
      response = await (fetchImpl ?? fetch)(path, { ...init, headers, credentials: 'omit', cache: 'no-store' });
    } catch (cause) {
      if (cause instanceof DOMException && cause.name === 'AbortError') throw cause;
      throw new GatewayError(0, describeStatus(0));
    }
    if (!response.ok) {
      const error = await errorFrom(response);
      if (response.status === 401) onUnauthorized?.();
      throw error;
    }
    return response;
  };
}
