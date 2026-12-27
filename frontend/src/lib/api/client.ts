// nashira API client. The backend is mounted at /api (snake_case JSON, JWT bearer).
// In dev the Vite proxy forwards /api -> http://localhost:5280; in prod the SPA is
// served same-origin from the backend, so the relative path works unchanged.
//
// This is the auth-slice core lifted/adapted from flow-weaver: the fetch wrapper
// (bearer + rotating-refresh interceptor), typed errors, and the list envelope.
// Per-domain entity clients are added in their own slices. nashira surfaces errors
// as RFC 7807 problem+json, so the message is read from `detail`/`title`.

import { browser } from '$app/environment';
import { goto } from '$app/navigation';
import { authStore, sessionFromResponse } from '$lib/stores/auth.svelte';
import { refreshWithCookie, sessionHeaders, withinDeadline } from '$lib/api/cookie-refresh';
import { SessionLockUnavailableError, withRefreshLock, type LockEnv } from '$lib/api/refresh-lock';

const BASE = '/api';

// nashira list endpoints return this envelope.
export interface ListResponse<T> {
	items: T[];
	total: number;
	limit: number;
	offset: number;
}

export type ApiErrorKind =
	| 'network'
	| 'timeout'
	| 'cancelled'
	| 'unauthorized'
	| 'forbidden'
	| 'not_found'
	| 'conflict'
	| 'validation'
	| 'rate_limited'
	| 'server'
	| 'unknown';

export class ApiError extends Error {
	kind: ApiErrorKind;
	status: number;
	body: unknown;
	userMessage: string;

	constructor(opts: {
		kind: ApiErrorKind;
		status: number;
		message: string;
		userMessage: string;
		body?: unknown;
	}) {
		super(opts.message);
		this.name = 'ApiError';
		this.kind = opts.kind;
		this.status = opts.status;
		this.body = opts.body;
		this.userMessage = opts.userMessage;
	}
}

function userMessageFor(kind: ApiErrorKind, status: number): string {
	switch (kind) {
		case 'network':
			return 'Could not reach the server. Check your connection or try again in a few minutes.';
		case 'timeout':
			return 'The request took too long. Please try again.';
		case 'cancelled':
			return 'Request cancelled.';
		case 'unauthorized':
			return 'Your session has expired. Please sign in again.';
		case 'forbidden':
			return 'You don’t have permission to perform this action.';
		case 'not_found':
			return 'We couldn’t find what you’re looking for. It may have been deleted.';
		case 'conflict':
			return 'There’s a conflict with the current state. Refresh the page and try again.';
		case 'validation':
			return 'The submitted data is invalid. Please review the form.';
		case 'rate_limited':
			return 'Too many requests. Wait a few seconds and try again.';
		case 'server':
			return 'The server had a problem processing your request. Please try again in a few minutes.';
		default:
			return `Something went wrong (code ${status || 'unknown'}). Please try again.`;
	}
}

// Flattens ASP.NET's `errors` map into one sentence. Field names are kept: `$.headers`
// or `password` is the difference between "the data is invalid" and knowing which box
// to go back to. Capped, because a bulk endpoint can reject fifty rows at once and a
// wall of text is read as no message at all.
function fieldErrors(errors: Record<string, string[] | string> | undefined): string | null {
	if (!errors || typeof errors !== 'object') return null;

	const parts: string[] = [];
	for (const [field, value] of Object.entries(errors)) {
		const messages = (Array.isArray(value) ? value : [value]).filter(
			(m): m is string => typeof m === 'string' && m.length > 0
		);
		if (messages.length === 0) continue;
		// A field named "" (or the JSON-path root) is about the body as a whole, so
		// naming it would be noise.
		const name = field.replace(/^\$\./, '').trim();
		parts.push(name && name !== '$' ? `${name}: ${messages.join(' ')}` : messages.join(' '));
	}

	if (parts.length === 0) return null;
	const shown = parts.slice(0, 3).join(' · ');
	return parts.length > 3 ? `${shown} (+${parts.length - 3} more)` : shown;
}

function kindForStatus(status: number): ApiErrorKind {
	if (status === 401) return 'unauthorized';
	if (status === 403) return 'forbidden';
	if (status === 404) return 'not_found';
	if (status === 409) return 'conflict';
	if (status === 400 || status === 422) return 'validation';
	if (status === 429) return 'rate_limited';
	if (status >= 500 && status <= 599) return 'server';
	return 'unknown';
}

const DEFAULT_TIMEOUT_MS = 30_000;

interface ApiOptions extends Omit<RequestInit, 'signal'> {
	signal?: AbortSignal;
	timeoutMs?: number;
	// The timeout also covers reading the response body, not just the wait for its headers.
	// For a caller that holds the cross-tab session lock (sign-in): a stalled body must not
	// keep the lock, and with it every other tab's refresh and sign-out, forever.
	bodyWithinTimeout?: boolean;
}

// Endpoints that must bypass the auth interceptor: hitting them with a stale token
// and then refreshing inside would loop.
const UNAUTHENTICATED_PATHS = ['/auth/login', '/auth/refresh', '/auth/bootstrap'];

function isUnauthenticatedPath(path: string): boolean {
	return UNAUTHENTICATED_PATHS.some((p) => path.startsWith(p));
}

// The refresh coordinator. One refresh at a time in this tab (single flight) and across
// tabs (withRefreshLock). Inside the lock a tab first looks whether another tab already
// refreshed (its session arrives over the BroadcastChannel, see auth.svelte.ts) and adopts
// it instead of presenting the shared cookie again; the backend treats a cookie token that
// was already rotated as stolen.
//
// Every request that makes the server set or clear the refresh cookie (sign-in, refresh,
// sign-out) runs under that same lock. A browser applies a response's Set-Cookie when the
// response arrives, before any script can look at it, so a refresh still in flight when
// another tab signs in would otherwise put the previous account's successor token back in
// the jar after the new account's, and the next reload would restore the previous account.
//
// Outcomes:
//   ok         a usable session is in the store;
//   dead       the server refused the session: sign in again;
//   transient  the server could not be reached, a concurrent refresh could not be
//              resolved in time, or the cross-tab lock could not be obtained: the
//              session is kept, only this request fails.
export type RefreshResult = 'ok' | 'dead' | 'transient';

let refreshInFlight: Promise<RefreshResult> | null = null;

// A token with more than this much life left is "fresh enough": a caller that did
// not see it rejected has nothing to refresh.
const REFRESH_FRESH_MARGIN_MS = 30_000;
// How long a refresh that lost a concurrent claim waits for the winner's announcement.
const PEER_WAIT_MS = 3_000;

function lockEnv(): LockEnv {
	let storage: Storage | null = null;
	try {
		storage = browser ? localStorage : null;
	} catch {
		storage = null;
	}
	const locks = browser && typeof navigator !== 'undefined' && navigator.locks ? navigator.locks : null;
	return { locks, storage };
}

function freshFor(rejected: string | null | undefined): boolean {
	const current = authStore.session;
	if (!current || current.expiresAt - Date.now() <= REFRESH_FRESH_MARGIN_MS) return false;
	return rejected === undefined || current.accessToken !== rejected;
}

// `rejected` is the access token a request was refused with: when the store already holds
// a different, fresh one (another call or another tab refreshed meanwhile), that one is
// used instead of rotating again.
export function refreshSession(rejected?: string | null): Promise<RefreshResult> {
	// Decided before any flight exists, so a shortcut can never leave a settled promise
	// behind as the "in-flight" refresh.
	if (freshFor(rejected)) return Promise.resolve('ok');
	if (refreshInFlight) return refreshInFlight;
	// A lock that could not be obtained means the cookie was not presented: transient.
	const flight = withRefreshLock(() => refreshCore(rejected), lockEnv()).catch(
		(): RefreshResult => 'transient'
	);
	refreshInFlight = flight;
	// Cleared only after the assignment above, and only if no newer flight replaced it.
	void flight.finally(() => {
		if (refreshInFlight === flight) refreshInFlight = null;
	});
	return flight;
}

export async function tryRefresh(rejected?: string | null): Promise<boolean> {
	return (await refreshSession(rejected)) === 'ok';
}

// The server refused the session (a dead refresh) of a request sent in `generation`: the
// session is cleared and the user is sent to sign in, unless the identity changed meanwhile
// (a sign-in or sign-out in another tab), whose state is newer and is left alone.
export function endRefusedSession(generation: number): void {
	if (!browser || authStore.generation !== generation) return;
	authStore.clear();
	const current = window.location.pathname + window.location.search;
	if (!current.startsWith('/login')) {
		void goto(`/login?redirect=${encodeURIComponent(current)}`);
	}
}

// Runs `fn` holding the cross-tab session lock (see above). `fn` must not take the lock
// again (Web Locks are not reentrant): inside it, use serverSignOutLocked, not serverSignOut.
// When the lock cannot be obtained `fn` is not run, and this rejects with a timeout ApiError.
export async function withSessionLock<T>(fn: () => Promise<T>): Promise<T> {
	try {
		return await withRefreshLock(fn, lockEnv());
	} catch (err) {
		if (err instanceof SessionLockUnavailableError) {
			throw new ApiError({
				kind: 'timeout',
				status: 0,
				message: err.message,
				userMessage: 'Another tab is still signing in or out. Try again in a moment.'
			});
		}
		throw err;
	}
}

async function refreshCore(rejected?: string | null): Promise<RefreshResult> {
	try {
		// Another tab may have refreshed while this one waited for the lock.
		if (freshFor(rejected)) return 'ok';
		if (authStore.signOutPending) return 'dead';
		const generation = authStore.generation;

		const outcome = await refreshWithCookie(`${BASE}/auth/refresh`, { fetch: (u, i) => fetch(u, i) });
		// Signed out (or in as someone else) while this was in flight: its answer is dropped.
		if (generation !== authStore.generation || authStore.signOutPending) return 'dead';
		if (outcome.kind === 'ok') {
			authStore.set(sessionFromResponse(outcome.body));
			authStore.announceSession();
			return 'ok';
		}
		if (outcome.kind === 'dead') return 'dead';
		if (outcome.kind === 'transient') return 'transient';
		// Superseded: another request won the same cookie token at the same moment. Its session
		// is announced as soon as its response lands, and may already have arrived while this
		// request was on the way (then it is in the store and nothing is waited for). Without
		// that announcement this tab has no
		// evidence of which token the jar holds: the winner's rotation may be committed while its
		// Set-Cookie is still on the way, so presenting the cookie again could present the rotated
		// token, which the server treats as replay and answers by ending every session of the
		// user. So the cookie is not presented again here; the request fails as transient, and
		// the next refresh (after the winner's response has landed) uses the cookie it stored.
		if (freshFor(rejected)) return 'ok';
		if (await authStore.waitForPeerSession(rejected, PEER_WAIT_MS)) return 'ok';
		return 'transient';
	} catch {
		return 'transient';
	}
}

// Called by the root layout on page load: the access token is in memory only, so a
// reload starts signed out until one silent refresh against the cookie answers. A
// sign-out the server never confirmed is retried first, and the old session is not
// restored. The pending flag is checked again once the lock is held: a sign-in in
// another tab may have finished that sign-out and signed in meanwhile, and its new
// session must not be revoked by a retry queued before it. Concurrent calls share one
// attempt; once it has settled, a later call starts a new one (a restore that failed,
// for example while the server was unreachable, can be tried again without a reload).
let restoreFlight: Promise<boolean> | null = null;

export function restoreSession(): Promise<boolean> {
	if (restoreFlight) return restoreFlight;
	const flight = (async () => {
		try {
			if (authStore.isAuthenticated) return true;
			if (authStore.signOutPending) {
				const outcome = await signOutIfStillPending();
				if (outcome !== 'skipped') return false;
				// Finished by another tab meanwhile: restore whatever session the cookie holds now.
			}
			// A peer's session adopted while this ran (another tab signed in) also counts.
			return (await refreshSession()) === 'ok' || authStore.isAuthenticated;
		} catch {
			return false;
		} finally {
			authStore.finishRestore();
		}
	})();
	restoreFlight = flight;
	void flight.finally(() => {
		if (restoreFlight === flight) restoreFlight = null;
	});
	return flight;
}

// Ends the browser session on the server: the cookie's token and every successor of it
// (a refresh racing this one included). Cookie only, no access token needed, under the
// same cross-tab lock as refreshes so no refresh is in flight while it runs. True when
// the server confirmed it; the pending flag is cleared only then.
//
// `mark` is the pending-sign-out mark the caller wrote (auth.svelte.ts). If that mark is
// gone once the lock is held, the sign-out it asked for was already carried out by another
// tab (a sign-in finishes a pending sign-out before it signs in), and the cookie may now
// belong to a newer session, so nothing is sent. A null mark (storage could not hold one)
// always signs out.
export async function serverSignOut(mark: string | null = null): Promise<boolean> {
	try {
		return await withSessionLock(async () => {
			const current = authStore.signOutMark;
			if (mark !== null && current === null) return true;
			return serverSignOutLocked(current);
		});
	} catch {
		return false;
	}
}

// The reload path: signs out only if a sign-out is still pending once the lock is held.
async function signOutIfStillPending(): Promise<'skipped' | 'confirmed' | 'failed'> {
	try {
		return await withSessionLock(async () => {
			const current = authStore.signOutMark;
			if (current === null) return 'skipped' as const;
			return (await serverSignOutLocked(current)) ? ('confirmed' as const) : ('failed' as const);
		});
	} catch {
		return 'failed';
	}
}

// The same, for a caller that already holds the session lock (sign-in). `expected` is the
// pending-sign-out mark this sign-out carries out, read under the lock: once the server has
// confirmed, only that mark is cleared. A sign-out another tab asked for while this one was
// on the way writes a newer mark first, and that mark stays pending for its own sign-out
// (and tells a sign-in that is about to happen that it was overtaken).
export async function serverSignOutLocked(expected: string | null): Promise<boolean> {
	try {
		const controller = new AbortController();
		const timer = setTimeout(() => controller.abort(), 15_000);
		try {
			const res = await fetch(`${BASE}/auth/logout`, {
				method: 'POST',
				credentials: 'same-origin',
				headers: sessionHeaders(),
				body: '{}',
				signal: controller.signal
			});
			if (!res.ok) return false;
			authStore.clearSignOutPending(expected);
			return true;
		} finally {
			clearTimeout(timer);
		}
	} catch {
		return false;
	}
}

async function doFetch(path: string, options: ApiOptions, signal: AbortSignal): Promise<Response> {
	const headers: Record<string, string> = {
		'Content-Type': 'application/json',
		...(options.headers as Record<string, string> | undefined)
	};
	const token = authStore.accessToken;
	if (token && !isUnauthenticatedPath(path)) {
		headers['Authorization'] = `Bearer ${token}`;
	}
	return fetch(`${BASE}${path}`, { ...options, headers, signal });
}

// Turns a failure of fetch (or of a body read under the request's deadline) into an ApiError.
function failureFor(err: unknown, controller: AbortController, userSignal: AbortSignal | undefined): ApiError {
	if (err instanceof DOMException) {
		if (err.name === 'TimeoutError') {
			return new ApiError({
				kind: 'timeout',
				status: 0,
				message: 'Request timed out',
				userMessage: userMessageFor('timeout', 0)
			});
		}
		if (err.name === 'AbortError') {
			const cancelledByUs = controller.signal.aborted && !userSignal?.aborted;
			const kind: ApiErrorKind = cancelledByUs ? 'timeout' : 'cancelled';
			return new ApiError({
				kind,
				status: 0,
				message: err.message || 'Aborted',
				userMessage: userMessageFor(kind, 0)
			});
		}
	}
	return new ApiError({
		kind: 'network',
		status: 0,
		message: err instanceof Error ? err.message : 'Network error',
		userMessage: userMessageFor('network', 0)
	});
}

// Core request: bearer + rotating-refresh interceptor, timeout/abort, and typed
// ApiError on !ok. `read` decodes the successful response (JSON, text, blob). The
// timeout covers the wait for the response and the reading of an error body; it covers
// `read` too only with `bodyWithinTimeout` (see ApiOptions).
async function request<T>(path: string, options: ApiOptions | undefined, read: (res: Response) => Promise<T>): Promise<T> {
	const { signal: userSignal, timeoutMs = DEFAULT_TIMEOUT_MS, bodyWithinTimeout = false, ...rest } = options ?? {};

	const controller = new AbortController();
	const timeoutHandle = setTimeout(
		() => controller.abort(new DOMException('Timeout', 'TimeoutError')),
		timeoutMs
	);
	if (userSignal) {
		if (userSignal.aborted) controller.abort(userSignal.reason);
		else
			userSignal.addEventListener('abort', () => controller.abort(userSignal.reason), { once: true });
	}

	try {
		let res: Response;
		try {
			// Who sent it: the request is replayed after a refresh only for the same user in the
			// same generation, never under an identity another tab switched to meanwhile.
			const sent = authStore.accessToken;
			const sentUser = authStore.session?.userId ?? null;
			const sentGeneration = authStore.generation;
			res = await doFetch(path, rest, controller.signal);

			// One retry on 401: refresh the token, then replay the request. Skip for
			// unauthenticated paths: they legitimately 401 on bad creds.
			if (res.status === 401 && !isUnauthenticatedPath(path) && sentUser !== null) {
				const outcome = sentGeneration === authStore.generation ? await refreshSession(sent) : 'dead';
				const sameIdentity =
					authStore.generation === sentGeneration && authStore.session?.userId === sentUser;
				if (outcome === 'ok' && sameIdentity) {
					res = await doFetch(path, rest, controller.signal);
				} else if (outcome === 'dead') {
					// The server refused the session. Clear + kick to login.
					endRefusedSession(sentGeneration);
				}
				// Otherwise (transient, or the identity changed) the 401 is returned as it is:
				// nothing is replayed and the session is kept.
			}
		} catch (err) {
			throw failureFor(err, controller, userSignal);
		}

		if (!res.ok) {
			// Still under the timeout: an error body that stalls is given up on, not waited for.
			const body = await withinDeadline(res.json(), controller.signal).catch(() => ({}));
			// nashira returns RFC 7807 problem+json: the actionable text is in `detail`
			// (or `title`); tolerate a bare `{ error }` too.
			const problem = body as {
				detail?: string;
				title?: string;
				error?: string;
				errors?: Record<string, string[] | string>;
			};
			// ASP.NET's own model-binding 400 carries no `detail` at all: the useful part
			// is the per-field `errors` map, under a `title` that only says "One or more
			// validation errors occurred." Reading just the title turns a precise
			// complaint about one field into a shrug, which is how a rejected form ends
			// up looking like a bug in the app.
			const serverMessage = problem.detail || problem.error || fieldErrors(problem.errors) || problem.title;
			const kind = kindForStatus(res.status);
			// Prefer the server's message for any 4xx (deliberately actionable); fall
			// back to the generic message for 5xx (may leak internals).
			const passThroughServerMessage =
				typeof serverMessage === 'string' &&
				serverMessage.length > 0 &&
				res.status >= 400 &&
				res.status < 500;
			throw new ApiError({
				kind,
				status: res.status,
				message: serverMessage || res.statusText || `HTTP ${res.status}`,
				userMessage: passThroughServerMessage ? serverMessage! : userMessageFor(kind, res.status),
				body
			});
		}

		if (!bodyWithinTimeout) {
			clearTimeout(timeoutHandle);
			return read(res);
		}
		try {
			return await withinDeadline(read(res), controller.signal);
		} catch (err) {
			// Only a deadline or an abort becomes an ApiError; a body that is not valid JSON
			// fails as it always has.
			if (controller.signal.aborted) throw failureFor(err, controller, userSignal);
			throw err;
		}
	} finally {
		clearTimeout(timeoutHandle);
	}
}

export async function api<T>(path: string, options?: ApiOptions): Promise<T> {
	return request(path, options, async (res) => (res.status === 204 ? ({} as T) : ((await res.json()) as T)));
}

// Text variant for non-JSON endpoints (e.g. the workflow YAML compiler output).
export async function apiText(path: string, options?: ApiOptions): Promise<string> {
	return request(path, options, async (res) => (res.status === 204 ? '' : res.text()));
}

// Blob variant for authenticated binary downloads (e.g. export artifacts).
export async function apiBlob(path: string, options?: ApiOptions): Promise<Blob> {
	return request(path, options, (res) => res.blob());
}

// Same, but also recovers the name the server attached. Callers that reach a
// download through a link the agent wrote (chat) have no metadata of their own,
// so without this the file would be saved under a made-up name.
export async function apiFile(
	path: string,
	options?: ApiOptions
): Promise<{ blob: Blob; fileName: string | null }> {
	return request(path, options, async (res) => ({
		blob: await res.blob(),
		fileName: fileNameFromDisposition(res.headers.get('content-disposition'))
	}));
}

// Content-Disposition is same-origin here, so the header is readable. RFC 5987's
// `filename*=UTF-8''…` wins when present — it is the one that survives accents.
function fileNameFromDisposition(header: string | null): string | null {
	if (!header) return null;

	const encoded = /filename\*\s*=\s*([^;]+)/i.exec(header);
	if (encoded) {
		const raw = encoded[1].trim().replace(/^utf-8''/i, '');
		try {
			return decodeURIComponent(raw) || null;
		} catch {
			return raw || null;
		}
	}

	const plain = /filename\s*=\s*(?:"([^"]*)"|([^;]*))/i.exec(header);
	const name = (plain?.[1] ?? plain?.[2] ?? '').trim();
	return name || null;
}

export function errorMessage(err: unknown): string {
	if (err instanceof ApiError) return err.userMessage;
	return 'Something went wrong. Please try again.';
}

export function isOfflineError(err: unknown): boolean {
	return err instanceof ApiError && (err.kind === 'network' || err.kind === 'timeout');
}
