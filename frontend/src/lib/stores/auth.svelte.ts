// Authentication store. Holds the JWT access token and the identity of the logged-in
// user, in memory only. The refresh token lives in an HttpOnly cookie the backend sets
// (Path=/api/auth, SameSite=Strict, Secure over HTTPS), which page script can never
// read, so no token is ever written to browser storage. Lifted/adapted from flow-weaver.
//
// A page load therefore starts with no session in memory: the layout calls
// restoreSession() (client.ts), which does one silent refresh against the cookie, and
// waits for it (`restoring`) before deciding whether to show the app or the login page.
//
// Tabs. Every tab holds its own access token but they share the cookie, so they talk over
// a BroadcastChannel (memory only, same origin, nothing persisted):
//   - a tab that refreshed or signed in announces its new session; the others adopt it,
//     which is how a tab that was waiting for another tab's refresh avoids presenting the
//     cookie again;
//   - a tab that signs out announces it, and the others drop their session.
// `generation` changes whenever the signed-in identity changes (sign-in as someone else,
// sign-out, a peer's session for another user). A request remembers the generation it
// was sent under and is never replayed under another one (client.ts).
//
// Every message carries when its sender obtained (or ended) that session. A tab ignores a
// message older than the newest event it has accepted: a broadcast is delivered
// asynchronously, so a session or sign-out a peer announced just before this tab signed in
// can arrive after the sign-in, and must not replace the newer session. A newer
// announcement of the same account whose token this tab does not take (its own token lasts
// as long or longer) still counts as accepted, so an older announcement delivered after it
// cannot then install its session, another account's included.
//
// Sign-out pending. Page script cannot delete the HttpOnly cookie; only the server can.
// While a sign-out has not been confirmed by the server, a mark stays in localStorage so
// that a reload does not silently sign the user back in with the old cookie:
// restoreSession() retries the server sign-out instead of refreshing. The mark holds no
// token or identity, only a fresh random id per sign-out, so a sign-in can tell whether a
// new sign-out was asked for while it was in flight (auth.api.ts) and a queued retry can
// tell whether its sign-out was already carried out (client.ts).
//
// Earlier versions persisted both tokens in localStorage; the constructor removes that
// entry (see auth-storage.ts). Users sign in once after that upgrade.
//
// This is a client-only SPA (ssr=false), but we still guard on `browser` so the
// build/prerender step never touches browser APIs.

import { browser } from '$app/environment';
import { purgeLegacyAuthStorage } from './auth-storage';
import type { CookieRefreshBody } from '$lib/api/cookie-refresh';

export interface AuthSession {
	accessToken: string;
	userId: string;
	username: string;
	role: string;
	// Epoch ms when the access token stops being valid.
	expiresAt: number;
}

const CHANNEL = 'nashira:auth';
export const SIGN_OUT_PENDING_KEY = 'nashira:signout-pending';

type PeerMessage =
	| { type: 'session'; session: AuthSession; since?: number }
	| { type: 'signed-out'; since?: number };

// Wall-clock milliseconds with sub-millisecond resolution, comparable across tabs.
function stamp(): number {
	try {
		return performance.timeOrigin + performance.now();
	} catch {
		return Date.now();
	}
}

function localStorageOrNull(): Storage | null {
	try {
		return localStorage;
	} catch {
		return null;
	}
}

class AuthStore {
	session = $state<AuthSession | null>(null);
	// True from page load until the first silent refresh has answered.
	restoring = $state(browser);
	// Changes whenever the signed-in identity changes; see the header comment.
	generation = 0;

	#channel: BroadcastChannel | null = null;
	#peerWaiters = new Set<(s: AuthSession) => void>();
	// When the current session (or the sign-out that ended it) was obtained; see the header.
	#since = 0;

	constructor() {
		if (!browser) return;
		purgeLegacyAuthStorage(localStorageOrNull());
		if (typeof BroadcastChannel !== 'undefined') {
			this.#channel = new BroadcastChannel(CHANNEL);
			this.#channel.onmessage = (e: MessageEvent<PeerMessage>) => this.#onPeer(e.data);
		}
	}

	get isAuthenticated(): boolean {
		return this.session !== null && this.session.accessToken !== '';
	}

	get accessToken(): string | null {
		return this.session?.accessToken ?? null;
	}

	// True when the access token expires within the next 30 seconds. The
	// interceptor uses this to preemptively refresh instead of paying a 401.
	get isExpiringSoon(): boolean {
		if (!this.session) return false;
		return this.session.expiresAt - Date.now() < 30_000;
	}

	set(session: AuthSession, since: number = stamp()): void {
		if (this.session?.userId !== session.userId) this.generation++;
		this.session = session;
		this.#since = since;
	}

	clear(since: number = stamp()): void {
		if (this.session !== null) this.generation++;
		this.session = null;
		this.#since = since;
	}

	// Tell the other tabs about a session this tab just obtained (refresh or sign-in).
	announceSession(): void {
		// A plain copy: the store's value is a reactive proxy, which postMessage cannot clone.
		const s = this.session;
		if (s) {
			this.#post({
				type: 'session',
				session: { accessToken: s.accessToken, userId: s.userId, username: s.username, role: s.role, expiresAt: s.expiresAt },
				since: this.#since
			});
		}
	}

	// Called by the tab that signed out, after clear().
	announceSignOut(): void {
		this.#post({ type: 'signed-out', since: this.#since });
	}

	// Resolves true as soon as a peer's announcement installs a session whose access token is
	// not `rejected`, false after `ms`. An announcement this tab did not install wakes nobody.
	waitForPeerSession(rejected: string | null | undefined, ms: number): Promise<boolean> {
		return new Promise((resolve) => {
			const done = (ok: boolean) => {
				clearTimeout(timer);
				this.#peerWaiters.delete(waiter);
				resolve(ok);
			};
			const waiter = (s: AuthSession) => {
				if (s.accessToken !== rejected) done(true);
			};
			const timer = setTimeout(() => done(false), ms);
			this.#peerWaiters.add(waiter);
		});
	}

	get signOutPending(): boolean {
		return this.signOutMark !== null;
	}

	// The current pending-sign-out mark, or null when none is pending.
	get signOutMark(): string | null {
		try {
			const value = localStorageOrNull()?.getItem(SIGN_OUT_PENDING_KEY);
			return value ? value : null;
		} catch {
			return null;
		}
	}

	// Records a pending sign-out and returns its mark, or null when storage could not hold it.
	markSignOutPending(): string | null {
		const mark = `${Math.floor(stamp()).toString(36)}-${Math.floor(Math.random() * 1e9).toString(36)}`;
		try {
			localStorageOrNull()?.setItem(SIGN_OUT_PENDING_KEY, mark);
			return this.signOutMark === mark ? mark : null;
		} catch {
			// storage unavailable: the in-memory sign-out still holds for this page
			return null;
		}
	}

	// Clears the pending sign-out. With `expected`, only if the mark is still that one (or
	// already gone): a newer sign-out asked for meanwhile stays pending.
	clearSignOutPending(expected?: string | null): void {
		if (expected !== undefined && this.signOutMark !== expected) return;
		try {
			localStorageOrNull()?.removeItem(SIGN_OUT_PENDING_KEY);
		} catch {
			// nothing to clear
		}
	}

	finishRestore(): void {
		this.restoring = false;
	}

	// Overwrite the identity fields with server-verified values. The role drives
	// what the UI offers; the API still refuses forbidden calls, but the UI would
	// render admin chrome full of 403s if it drifted. On boot the app asks /auth/me
	// who this token really belongs to and corrects any local drift here.
	reconcile(fields: { username: string; role: string }): void {
		if (!this.session) return;
		if (this.session.username === fields.username && this.session.role === fields.role) return;
		this.session = { ...this.session, ...fields };
	}

	#onPeer(message: PeerMessage): void {
		if (!message || typeof message !== 'object') return;
		const since = typeof message.since === 'number' ? message.since : 0;
		// Older than what this tab holds now: it was overtaken here (see the header).
		if (since < this.#since) return;
		if (message.type === 'signed-out') {
			this.clear(since);
			return;
		}
		if (message.type !== 'session' || !message.session?.accessToken) return;
		// A sign-out not yet confirmed by the server wins over a peer's session.
		if (this.signOutPending) return;
		const current = this.session;
		if (current && current.userId === message.session.userId && message.session.expiresAt <= current.expiresAt) {
			// The same account with a token that lasts no longer than the one held: the token is
			// kept, but the event is newer, so older ones are now overtaken too.
			this.#since = since;
			return;
		}
		this.set(message.session, since);
		const installed = this.session;
		if (!installed) return;
		for (const waiter of [...this.#peerWaiters]) waiter(installed);
	}

	#post(message: PeerMessage): void {
		try {
			this.#channel?.postMessage(message);
		} catch {
			// a closed channel is not worth failing over
		}
	}
}

export const authStore = new AuthStore();

// Shape of the backend LoginResponse DTO (snake_case). A browser session gets no
// refresh_token in it (the token is in the HttpOnly cookie).
export type LoginResponseShape = CookieRefreshBody;

export function sessionFromResponse(r: LoginResponseShape): AuthSession {
	return {
		accessToken: r.access_token,
		userId: r.user_id,
		username: r.username,
		role: r.role,
		expiresAt: Date.now() + r.expires_in * 1000
	};
}
