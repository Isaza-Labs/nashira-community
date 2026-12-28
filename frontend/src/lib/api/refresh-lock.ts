// One refresh (or sign-in, or sign-out) at a time across every tab of this browser.
//
// Tabs share one refresh cookie, and the backend treats a cookie token that was already
// rotated as stolen (replay: every session of the user is revoked). So a tab must never
// present the cookie while another tab's refresh is still in flight: it has to wait,
// then either adopt the session the other tab announced or refresh with the cookie the
// other tab's response stored.
//
// Web Locks does exactly that, but only in secure contexts (HTTPS or localhost). Where it
// is missing (a deployment reached over plain HTTP), a lease in localStorage stands in:
// write { owner, until }, wait a moment, and own the lock only if the lease still names
// this tab. The lease holds no session data, only an id and a deadline.
//
// The owner renews the lease for as long as the operation runs (a sign-in can take its
// full request timeout, after finishing a pending sign-out first), so another tab never
// sees it expire while the cookie can still change. A lease that is no longer renewed (the
// tab died holding it) expires on its own. A tab that cannot obtain the lease in time does
// not run the operation at all: it fails with SessionLockUnavailableError, which callers
// treat as a transient failure. Two tabs can still collide in a narrow window when both
// write the lease at the same moment; the backend's atomic rotation answers a true
// collision with `refresh_superseded` and revokes nothing.
//
// When neither Web Locks nor a writable localStorage exists there is nothing the tabs can
// share, so operations are serialized within this tab only.
//
// No Svelte or SvelteKit imports: the auth checks run this in plain node.

export const LOCK_NAME = 'nashira:auth-refresh';
export const LEASE_KEY = 'nashira:refresh-lease';

export interface LockEnv {
	locks?: { request<T>(name: string, fn: () => Promise<T>): Promise<T> } | null;
	storage?: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'> | null;
	now?: () => number;
	sleep?: (ms: number) => Promise<void>;
	random?: () => number;
}

// The lease is written with this much life and renewed every RENEW_MS while the owner
// works. The longest operation (a sign-in after a pending sign-out: 15 s plus 30 s) is
// covered by renewal, not by the lease length; the length only bounds how long a dead
// tab's lease blocks the others.
export const LEASE_MS = 20_000;
export const RENEW_MS = 5_000;
const SETTLE_MS = 40;
// Longer than the longest operation another tab can hold the lease for, so a waiter gives
// up only when the holder is stuck, not merely slow.
export const GIVE_UP_MS = 60_000;

export class SessionLockUnavailableError extends Error {
	constructor() {
		super('Another tab is still signing in, signing out or refreshing the session.');
		this.name = 'SessionLockUnavailableError';
	}
}

class StorageUnusable extends Error {}

export async function withRefreshLock<T>(fn: () => Promise<T>, env: LockEnv): Promise<T> {
	if (env.locks) return env.locks.request(LOCK_NAME, fn);
	const storage = env.storage;
	if (!storage) return withLocalMutex(fn);
	try {
		return await withLease(fn, storage, env);
	} catch (err) {
		if (err instanceof StorageUnusable) return withLocalMutex(fn);
		throw err;
	}
}

async function withLease<T>(
	fn: () => Promise<T>,
	storage: Pick<Storage, 'getItem' | 'setItem' | 'removeItem'>,
	env: LockEnv
): Promise<T> {
	const now = env.now ?? (() => Date.now());
	const sleep = env.sleep ?? ((ms: number) => new Promise<void>((r) => setTimeout(r, ms)));
	const random = env.random ?? Math.random;
	const owner = `${now().toString(36)}-${Math.floor(random() * 1e9).toString(36)}`;
	const started = now();
	const write = () => {
		try {
			storage.setItem(LEASE_KEY, JSON.stringify({ owner, until: now() + LEASE_MS }));
		} catch {
			throw new StorageUnusable();
		}
	};

	let owned = false;
	while (now() - started < GIVE_UP_MS) {
		const lease = readLease(storage);
		if (!lease || lease.until <= now()) {
			write();
			await sleep(SETTLE_MS);
			owned = readLease(storage)?.owner === owner;
			if (owned) break;
		}
		await sleep(50 + Math.floor(random() * 100));
	}
	// Never run without the lease: the operation can change the shared cookie.
	if (!owned) throw new SessionLockUnavailableError();

	let done = false;
	const renewal = (async () => {
		while (!done) {
			await sleep(RENEW_MS);
			if (done) break;
			// Renew only a lease this tab still holds.
			if (readLease(storage)?.owner !== owner) break;
			try {
				write();
			} catch {
				break; // storage went away: the lease expires on its own
			}
		}
	})();

	try {
		return await fn();
	} finally {
		done = true;
		void renewal;
		if (readLease(storage)?.owner === owner) {
			try {
				storage.removeItem(LEASE_KEY);
			} catch {
				// it expires on its own
			}
		}
	}
}

// Serializes operations inside this tab when there is no shared mechanism at all.
let localTail: Promise<unknown> = Promise.resolve();

function withLocalMutex<T>(fn: () => Promise<T>): Promise<T> {
	const run = localTail.then(fn, fn);
	localTail = run.catch(() => undefined);
	return run;
}

function readLease(storage: Pick<Storage, 'getItem'>): { owner: string; until: number } | null {
	try {
		const raw = storage.getItem(LEASE_KEY);
		if (!raw) return null;
		const parsed = JSON.parse(raw) as { owner?: unknown; until?: unknown };
		return typeof parsed.owner === 'string' && typeof parsed.until === 'number'
			? { owner: parsed.owner, until: parsed.until }
			: null;
	} catch {
		return null;
	}
}
