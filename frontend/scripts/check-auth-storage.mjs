// Guards where the browser session lives.
//
// The refresh token lives in an HttpOnly cookie that page script cannot read, and the
// access token lives in memory only. Nothing about the session may be written to
// browser storage, the legacy persisted session ('nashira:auth') must be removed on
// start, and the silent refresh must send no token of its own, ask for the cookie
// session, and retry a "superseded" answer (two tabs refreshing at once) instead of
// signing the user out.
//
// Run with `npm run check:auth`. No dependencies: plain node with type stripping, the
// same as check:modules.

import { readdirSync, readFileSync, statSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join, relative } from 'node:path';

import { LEGACY_AUTH_KEY, purgeLegacyAuthStorage } from '../src/lib/stores/auth-storage.ts';
import {
	REFRESH_SUPERSEDED,
	SESSION_HEADER,
	SESSION_HEADER_VALUE,
	refreshWithCookie
} from '../src/lib/api/cookie-refresh.ts';
import {
	GIVE_UP_MS,
	LEASE_KEY,
	LEASE_MS,
	SessionLockUnavailableError,
	withRefreshLock
} from '../src/lib/api/refresh-lock.ts';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const problems = [];
const check = (ok, message) => {
	if (!ok) problems.push(message);
};

// ── the legacy entry is removed, and that never throws ───────────────────────

class FakeStorage {
	constructor(entries = {}) {
		this.map = new Map(Object.entries(entries));
	}
	getItem(k) {
		return this.map.has(k) ? this.map.get(k) : null;
	}
	setItem(k, v) {
		this.map.set(k, String(v));
	}
	removeItem(k) {
		this.map.delete(k);
	}
}

const legacy = new FakeStorage({
	[LEGACY_AUTH_KEY]: JSON.stringify({ accessToken: 'a', refreshToken: 'r', userId: 'u' }),
	'nashira:prefs': '{"mode":"light"}'
});
check(purgeLegacyAuthStorage(legacy) === true, 'purgeLegacyAuthStorage did not report the legacy entry');
check(legacy.getItem(LEGACY_AUTH_KEY) === null, 'the legacy session entry (with its refresh token) was not removed');
check(legacy.getItem('nashira:prefs') !== null, 'purgeLegacyAuthStorage removed an unrelated entry');
check(purgeLegacyAuthStorage(new FakeStorage()) === false, 'purgeLegacyAuthStorage reported an entry that was not there');
check(purgeLegacyAuthStorage(null) === false, 'purgeLegacyAuthStorage(null) should be a no-op');
const throwing = {
	getItem() {
		throw new Error('denied');
	},
	removeItem() {
		throw new Error('denied');
	}
};
let threw = false;
try {
	purgeLegacyAuthStorage(throwing);
} catch {
	threw = true;
}
check(!threw, 'purgeLegacyAuthStorage threw when storage is unavailable');

// ── the silent refresh (one request; the coordinator is covered by check-auth-flow.mjs) ──

const json = (status, body) =>
	new Response(JSON.stringify(body), { status, headers: { 'content-type': 'application/json' } });
const ok = { access_token: 'A', user_id: 'u', username: 'alice', role: 'viewer', expires_in: 900 };

function fakeFetch(answer) {
	const calls = [];
	const fn = async (url, init) => {
		calls.push({ url, init });
		if (answer instanceof Error) throw answer;
		return answer;
	};
	return { fn, calls };
}

{
	const f = fakeFetch(json(200, ok));
	const outcome = await refreshWithCookie('/api/auth/refresh', { fetch: f.fn });
	check(outcome.kind === 'ok' && outcome.body.access_token === 'A', 'a successful refresh did not return the body');
	const call = f.calls[0];
	check(call.init.method === 'POST', 'refresh must be a POST');
	check(call.init.credentials === 'same-origin', 'refresh must send the cookie (credentials: same-origin)');
	check(call.init.headers?.[SESSION_HEADER] === SESSION_HEADER_VALUE, `refresh must send ${SESSION_HEADER}: ${SESSION_HEADER_VALUE}`);
	check(!String(call.init.body ?? '').includes('refresh_token'), 'refresh must not send a refresh token in the body');
	check(call.init.signal instanceof AbortSignal, 'refresh must be bounded by a timeout signal');
}
const cases = [
	[json(401, { error: REFRESH_SUPERSEDED }), 'superseded'],
	[json(401, { error: 'invalid_credentials' }), 'dead'],
	[json(400, { error: 'refresh_token is required' }), 'dead'],
	[json(403, { error: 'cross_site_request_refused' }), 'dead'],
	[json(503, { error: 'unavailable' }), 'transient'],
	[json(429, { error: 'rate_limited' }), 'transient'],
	[new TypeError('network down'), 'transient']
];
for (const [answer, kind] of cases) {
	const outcome = await refreshWithCookie('/x', { fetch: fakeFetch(answer).fn });
	check(outcome.kind === kind, `a refresh answered ${answer instanceof Error ? 'with a network error' : answer.status} should be '${kind}', got '${outcome.kind}'`);
}

// A 401 is classified by its body. A body that could not be read (cut off, or the refresh
// timeout fired while it was arriving) may have said refresh_superseded, so it is transient;
// only a body that was read and does not carry that code is dead.
{
	const bytes = (text) => new TextEncoder().encode(text);
	const cutOff = () =>
		new Response(
			new ReadableStream({
				start(c) {
					c.enqueue(bytes('{"error":"refresh_sup'));
					c.error(new TypeError('terminated'));
				}
			}),
			{ status: 401 }
		);
	// As fetch does: the body stream fails when the request's signal aborts.
	const stalledFollowingSignal = (_u, init) =>
		Promise.resolve(
			new Response(
				new ReadableStream({
					start(c) {
						init.signal.addEventListener('abort', () => c.error(new DOMException('aborted', 'AbortError')));
					}
				}),
				{ status: 401 }
			)
		);
	// A body that ignores the signal altogether: the deadline still ends the read.
	const stalledIgnoringSignal = () => Promise.resolve(new Response(new ReadableStream({ start() {} }), { status: 401 }));
	const readCases = [
		['a 401 whose body was cut off', { fetch: async () => cutOff() }, 'transient'],
		['a 401 whose body was still arriving at the timeout', { fetch: stalledFollowingSignal, timeoutMs: 50 }, 'transient'],
		['a 401 whose body ignores the abort', { fetch: stalledIgnoringSignal, timeoutMs: 50 }, 'transient'],
		['a 401 with a body that is not JSON', { fetch: async () => new Response('<html>no</html>', { status: 401 }) }, 'dead'],
		['a 401 with an empty body', { fetch: async () => new Response(null, { status: 401 }) }, 'dead']
	];
	for (const [what, deps, kind] of readCases) {
		const outcome = await Promise.race([
			refreshWithCookie('/x', deps),
			new Promise((r) => setTimeout(() => r({ kind: 'stuck' }), 2_000))
		]);
		check(outcome.kind === kind, `${what} should be '${kind}', got '${outcome.kind}'`);
	}
}

// ── the cross-tab lock fallback serializes and keeps no session data ──

{
	const leaseStorage = new FakeStorage();
	let inside = 0;
	let maxInside = 0;
	const run = (ms) =>
		withRefreshLock(async () => {
			inside++;
			maxInside = Math.max(maxInside, inside);
			const lease = leaseStorage.getItem(LEASE_KEY);
			check(lease === null || !/token|access|refresh/i.test(lease), 'the refresh lease must hold no session data');
			await new Promise((r) => setTimeout(r, ms));
			inside--;
			return true;
		}, { storage: leaseStorage });
	await Promise.all([run(30), run(30), run(30)]);
	check(maxInside === 1, `the lease fallback should run one holder at a time (saw ${maxInside})`);
	check(leaseStorage.getItem(LEASE_KEY) === null, 'the lease should be released');
}

// ── the lease holds for a slow sign-in, and nothing runs without it ─────────────
// A virtual clock: sleep(ms) wakes at now + ms, and time jumps to the next wake-up only when
// nothing else can run, so a 45 s sign-in takes no real time.

class VirtualClock {
	t = 1_000_000;
	timers = [];
	now = () => this.t;
	sleep = (ms) => new Promise((r) => this.timers.push({ at: this.t + ms, r }));
	async runUntil(promise) {
		let settled = false;
		promise.then(
			() => (settled = true),
			() => (settled = true)
		);
		for (let i = 0; i < 1_000_000 && !settled; i++) {
			await new Promise((r) => setImmediate(r));
			if (settled) break;
			this.timers.sort((a, b) => a.at - b.at);
			const next = this.timers.shift();
			if (!next) continue;
			this.t = Math.max(this.t, next.at);
			next.r();
		}
		return promise;
	}
}

{
	// Tab A signs in, and its sign-in (a pending sign-out first, then the sign-in itself) takes
	// 45 s, longer than the lease is written for. Tab B wants the lock 1 s later. B must not run
	// until A is done: A renews its lease while it works.
	const clock = new VirtualClock();
	const shared = new FakeStorage();
	const env = { storage: shared, now: clock.now, sleep: clock.sleep };
	let aInside = false;
	let bRanWhileAInside = null;
	let longestUntil = 0;
	const signIn = withRefreshLock(async () => {
		aInside = true;
		for (let elapsed = 0; elapsed < 45_000; elapsed += 1_000) {
			await clock.sleep(1_000);
			const lease = JSON.parse(shared.getItem(LEASE_KEY) ?? '{}');
			longestUntil = Math.max(longestUntil, lease.until ?? 0);
		}
		aInside = false;
		return 'a';
	}, env);
	const refresh = clock.sleep(1_000).then(() =>
		withRefreshLock(async () => {
			bRanWhileAInside = aInside;
			return 'b';
		}, env)
	);
	const both = Promise.all([signIn, refresh]);
	const [a, b] = await clock.runUntil(both);
	check(a === 'a' && b === 'b', `lease (slow sign-in): both operations should finish (got ${a}, ${b})`);
	check(bRanWhileAInside === false, 'lease (slow sign-in): another tab must not run while a slow sign-in still holds the lease');
	check(longestUntil > 1_000_000 + LEASE_MS, 'lease (slow sign-in): the holder should renew its lease while it works');
	check(shared.getItem(LEASE_KEY) === null, 'lease (slow sign-in): the lease should be released afterwards');
}

{
	// A holder stuck for longer than a waiter is willing to wait: the waiter fails, and never runs
	// its operation without the lease.
	const clock = new VirtualClock();
	const shared = new FakeStorage();
	const env = { storage: shared, now: clock.now, sleep: clock.sleep };
	let release;
	const stuck = withRefreshLock(() => new Promise((r) => (release = r)), env);
	let waiterRan = false;
	const waiter = clock.sleep(1_000).then(() =>
		withRefreshLock(async () => {
			waiterRan = true;
		}, env)
	);
	let failure = null;
	await clock.runUntil(waiter.catch((err) => (failure = err)));
	check(failure instanceof SessionLockUnavailableError, `lease (give up): a waiter that cannot get the lease should fail (got ${failure})`);
	check(waiterRan === false, 'lease (give up): the operation must not run without the lease');
	check(clock.t - 1_000_000 >= GIVE_UP_MS, 'lease (give up): the waiter should wait out its full budget first');
	release('done');
	await clock.runUntil(stuck);
}

{
	// A lease whose holder died (no renewal) expires, and the next tab gets it.
	const clock = new VirtualClock();
	const shared = new FakeStorage();
	shared.setItem(LEASE_KEY, JSON.stringify({ owner: 'dead-tab', until: clock.t + LEASE_MS }));
	const ran = await clock.runUntil(withRefreshLock(async () => true, { storage: shared, now: clock.now, sleep: clock.sleep }));
	check(ran === true, 'lease (dead holder): an abandoned lease should expire and be taken over');
}

// ── nothing writes the session to storage ────────────────────────────────────

function walk(dir, out = []) {
	for (const name of readdirSync(dir)) {
		const p = join(dir, name);
		if (statSync(p).isDirectory()) walk(p, out);
		else if (/\.(ts|js|svelte)$/.test(name)) out.push(p);
	}
	return out;
}

const store = readFileSync(join(root, 'src/lib/stores/auth.svelte.ts'), 'utf8');
// The only thing the store may write is the sign-out-pending mark (a random id), never a token.
const writes = store.match(/setItem\([^)]*\)/g) ?? [];
check(writes.length > 0 && writes.every((w) => w === 'setItem(SIGN_OUT_PENDING_KEY, mark)'),
	`auth.svelte.ts may only write the sign-out-pending mark to storage (found: ${writes.join(', ') || 'none'})`);
check(/const mark = `\$\{Math\.floor\(stamp\(\)\)\.toString\(36\)\}-\$\{Math\.floor\(Math\.random\(\) \* 1e9\)\.toString\(36\)\}`;/.test(store),
	'auth.svelte.ts: the sign-out-pending mark must be built from a time stamp and a random number only');
check(!/\bsessionStorage\b/.test(store), 'auth.svelte.ts uses sessionStorage');
check(!/refreshToken/.test(store), 'auth.svelte.ts still holds a refreshToken');
check(/purgeLegacyAuthStorage\(/.test(store), 'auth.svelte.ts no longer removes the legacy session entry');

for (const file of walk(join(root, 'src'))) {
	const rel = relative(root, file);
	const text = readFileSync(file, 'utf8');
	// Only auth-storage.ts may name the legacy entry in a storage call (to remove it). The cross-tab
	// sign-out channel shares the name, which is fine: it is not storage.
	if (rel !== join('src', 'lib', 'stores', 'auth-storage.ts') && /(local|session)Storage[^\n]*nashira:auth/.test(text))
		problems.push(`${rel} touches the legacy session entry`);
	if (/JSON\.stringify\(\s*\{\s*refresh_token/.test(text)) problems.push(`${rel} sends a refresh token from page script`);
	if (/(local|session)Storage\s*\.\s*setItem\([^)]*(token|auth)/i.test(text))
		problems.push(`${rel} writes a token-like value to browser storage`);
}

if (problems.length > 0) {
	console.error('check:auth failed:');
	for (const p of problems) console.error(`  - ${p}`);
	process.exit(1);
}
console.log('check:auth: session stays out of browser storage; legacy entry purged; refresh outcomes and the cross-tab lease hold');
