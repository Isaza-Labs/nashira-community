// The browser's silent refresh against the HttpOnly refresh cookie. No Svelte or
// SvelteKit imports, so the auth checks can run it in plain node with a fake fetch.
//
// The refresh token is never in page script: the request carries no token at all.
// The browser attaches the cookie (Path=/api/auth, SameSite=Strict, same-origin
// fetch) and the response sets the rotated one; the JSON body carries only the new
// access token and the identity. SESSION_HEADER asks for the cookie session and is
// one of the CSRF layers (a cross-site form cannot set a header).
//
// The outcome says what the caller may conclude:
//   ok          a new access token;
//   superseded  a concurrent request (another tab) claimed the same cookie token at the
//               same moment; nothing was revoked, the winner's session is on its way;
//   transient   the server could not be reached, timed out or failed (5xx, 429), or the
//               answer could not be read in full: the session may well be alive, so it
//               must not be ended over this;
//   dead        the server refused the session (401, 400, 403): sign in again. A 401 is
//               dead only once its body was read and does not say `refresh_superseded`.

export const SESSION_HEADER = 'X-Nashira-Session';
export const SESSION_HEADER_VALUE = 'cookie';
export const REFRESH_SUPERSEDED = 'refresh_superseded';

// A refresh that has not answered by then is a transient failure, so a stalled request
// cannot hold the page-load restore, or every caller waiting on the refresh lock, forever.
export const REFRESH_TIMEOUT_MS = 15_000;

// The fields of the backend LoginResponse the client keeps. refresh_token is absent
// for a browser session; if a server ever sent one, it is ignored.
export interface CookieRefreshBody {
	access_token: string;
	user_id: string;
	username: string;
	role: string;
	expires_in: number;
}

export type RefreshOutcome =
	| { kind: 'ok'; body: CookieRefreshBody }
	| { kind: 'superseded' }
	| { kind: 'transient' }
	| { kind: 'dead' };

type FetchLike = (input: string, init: RequestInit) => Promise<Response>;

export interface CookieRefreshDeps {
	fetch: FetchLike;
	timeoutMs?: number;
}

// The headers every cookie-session auth request sends (login, refresh, logout).
export function sessionHeaders(): Record<string, string> {
	return { 'Content-Type': 'application/json', [SESSION_HEADER]: SESSION_HEADER_VALUE };
}

// One silent refresh, one request. Never throws.
export async function refreshWithCookie(url: string, deps: CookieRefreshDeps): Promise<RefreshOutcome> {
	const controller = new AbortController();
	const timer = setTimeout(() => controller.abort(), deps.timeoutMs ?? REFRESH_TIMEOUT_MS);
	try {
		const res = await deps.fetch(url, {
			method: 'POST',
			credentials: 'same-origin',
			headers: sessionHeaders(),
			body: '{}',
			signal: controller.signal
		});
		if (res.ok) {
			const body = (await withinDeadline(res.json(), controller.signal)) as CookieRefreshBody;
			return body && typeof body.access_token === 'string' && body.access_token
				? { kind: 'ok', body }
				: { kind: 'transient' };
		}
		if (res.status === 401) return await classifyRefusal(res, controller.signal);
		if (res.status === 400 || res.status === 403) return { kind: 'dead' };
		return { kind: 'transient' };
	} catch {
		return { kind: 'transient' };
	} finally {
		clearTimeout(timer);
	}
}

// A 401 is either `refresh_superseded` (a concurrent claim, nothing revoked) or a refusal.
// Which one is only known from the body, so a body that could not be read (the timeout
// fired, the transfer was cut) is transient: it may have been `refresh_superseded`, and a
// live session must not be ended over a guess. A body that was read in full and does not
// carry that code is a refusal, whatever else it holds.
async function classifyRefusal(res: Response, signal: AbortSignal): Promise<RefreshOutcome> {
	let text: string;
	try {
		text = await withinDeadline(res.text(), signal);
	} catch {
		return { kind: 'transient' };
	}
	let code: unknown = null;
	try {
		code = (JSON.parse(text) as { error?: unknown } | null)?.error;
	} catch {
		code = null;
	}
	return code === REFRESH_SUPERSEDED ? { kind: 'superseded' } : { kind: 'dead' };
}

// Settles with `read` (a response body being consumed), or rejects with the signal's reason
// as soon as the signal aborts, whichever comes first. fetch already fails a body read when
// its signal aborts; this keeps the deadline even for a body that does not, so a caller
// holding the cross-tab session lock always lets it go.
export function withinDeadline<T>(read: Promise<T>, signal: AbortSignal): Promise<T> {
	const reason = () => signal.reason ?? new DOMException('Aborted', 'AbortError');
	if (signal.aborted) {
		read.catch(() => undefined);
		return Promise.reject(reason());
	}
	return new Promise<T>((resolve, reject) => {
		const onAbort = () => reject(reason());
		signal.addEventListener('abort', onAbort, { once: true });
		read.then(
			(value) => {
				signal.removeEventListener('abort', onAbort);
				resolve(value);
			},
			(err) => {
				signal.removeEventListener('abort', onAbort);
				reject(err);
			}
		);
	});
}
