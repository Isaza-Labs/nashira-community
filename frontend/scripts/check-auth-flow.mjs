// Exercises the real browser session code: the store (src/lib/stores/auth.svelte.ts,
// compiled by the Svelte compiler), the refresh coordinator and the request
// interceptor (src/lib/api/client.ts), sign-in/out (auth.api.ts) and the chat stream
// (ai-stream.ts), across simulated tabs that share one cookie jar and one localStorage,
// against a fake backend that enforces the same rules as the real one: a refresh token
// is rotated atomically, and a token that was already rotated is replay, which revokes
// every session of the user.
//
// Run with `npm run check:auth` (after check-auth-storage.mjs), under the loader in
// scripts/auth-harness. No dependencies beyond the app's own (svelte/compiler).

const problems = [];
const check = (ok, message) => {
	if (!ok) problems.push(message);
};
const sleep = (ms) => new Promise((r) => setTimeout(r, ms));

// ── a browser ────────────────────────────────────────────────────────────────

class MemoryStorage {
	#m = new Map();
	getItem(k) {
		return this.#m.has(k) ? this.#m.get(k) : null;
	}
	setItem(k, v) {
		this.#m.set(k, String(v));
	}
	removeItem(k) {
		this.#m.delete(k);
	}
	clear() {
		this.#m.clear();
	}
}

function webLocks() {
	const tails = new Map();
	return {
		async request(name, fn) {
			const previous = tails.get(name) ?? Promise.resolve();
			let release;
			const mine = new Promise((r) => (release = r));
			tails.set(name, previous.then(() => mine));
			await previous;
			try {
				return await fn();
			} finally {
				release();
			}
		}
	};
}

const storage = new MemoryStorage();
globalThis.localStorage = storage;
globalThis.window = { location: { pathname: '/devices', search: '' }, addEventListener() {}, removeEventListener() {} };
Object.defineProperty(globalThis, 'navigator', { value: { locks: webLocks() }, configurable: true, writable: true });

// ── a backend ────────────────────────────────────────────────────────────────

const json = (status, body) =>
	new Response(body === undefined ? null : JSON.stringify(body), {
		status,
		headers: { 'content-type': 'application/json' }
	});

class Backend {
	tokens = new Map(); // refresh token -> { user, revoked, replacedBy }
	access = new Map(); // access token -> user
	jar = null; // the browser's refresh cookie
	n = 0;
	refreshCalls = 0;
	logoutCalls = 0;
	loginCalls = 0;
	replays = 0;
	requests = []; // { path, method, bearer }
	requestDelay = 0; // ms a refresh spends on the way to the server
	responseDelay = 0; // ms a processed refresh spends on the way back (Set-Cookie lands at the end)
	refreshStatus = null; // force an HTTP status for the next refreshes
	supersedeNext = 0; // answer this many refreshes with refresh_superseded
	failLogouts = 0; // answer this many logouts with 500
	stallLoginBody = null; // answer sign-ins with this status and a body that never arrives

	issue(user) {
		const raw = `rt-${++this.n}`;
		this.tokens.set(raw, { user, revoked: false, replacedBy: null });
		return raw;
	}
	signIn(user) {
		this.jar = this.issue(user);
	}
	newAccess(user) {
		const token = `at-${user}-${++this.n}`;
		this.access.set(token, user);
		return token;
	}
	liveTokens() {
		return [...this.tokens.values()].filter((t) => !t.revoked).length;
	}

	async fetch(url, init = {}) {
		const path = new URL(url, 'http://app.example.test').pathname;
		const headers = init.headers ?? {};
		const bearer = (headers.Authorization ?? headers.authorization ?? '').replace(/^Bearer /, '') || null;
		if (path === '/api/auth/refresh') return this.refresh();
		if (path === '/api/auth/logout') return this.logout();
		if (path === '/api/auth/login') return this.login(init);
		this.requests.push({ path, method: init.method ?? 'GET', bearer });
		if (!bearer || !this.access.has(bearer)) return json(401, { error: 'unauthorized' });
		if (path === '/api/ai/chat') {
			return new Response('data: {"type":"done","tokens_in":0,"tokens_out":0,"tokens_cache_read":0,"iterations":1}\n\n', {
				status: 200,
				headers: { 'content-type': 'text/event-stream' }
			});
		}
		return json(200, { user: this.access.get(bearer) });
	}

	async refresh() {
		this.refreshCalls++;
		const presented = this.jar; // the cookie the browser attached when it sent the request
		if (this.requestDelay) await sleep(this.requestDelay);
		if (this.refreshStatus) return json(this.refreshStatus, { error: 'unavailable' });
		if (this.supersedeNext > 0) {
			this.supersedeNext--;
			return json(401, { error: 'refresh_superseded' });
		}
		const token = presented ? this.tokens.get(presented) : null;
		if (!token) return json(401, { error: 'invalid_credentials' });
		if (token.revoked) {
			this.replays++;
			for (const t of this.tokens.values()) if (t.user === token.user) t.revoked = true;
			this.jar = null;
			return json(401, { error: 'invalid_credentials' });
		}
		token.revoked = true;
		const next = this.issue(token.user);
		token.replacedBy = next;
		const access = this.newAccess(token.user);
		if (this.responseDelay) await sleep(this.responseDelay);
		this.jar = next;
		return json(200, { access_token: access, user_id: token.user, username: token.user, role: 'operator', expires_in: 900 });
	}

	async login(init) {
		this.loginCalls++;
		const { username } = JSON.parse(init.body ?? '{}');
		if (this.requestDelay) await sleep(this.requestDelay);
		if (this.stallLoginBody !== null) {
			// The headers arrive, the body never does, and the stream ignores the request's
			// signal: only the caller's own deadline can end the read.
			return new Response(new ReadableStream({ start() {} }), {
				status: this.stallLoginBody,
				headers: { 'content-type': 'application/json' }
			});
		}
		const next = this.issue(username);
		const access = this.newAccess(username);
		this.jar = next; // Set-Cookie lands with the response
		return json(200, { access_token: access, user_id: username, username, role: 'operator', expires_in: 900 });
	}

	async logout() {
		this.logoutCalls++;
		const presented = this.jar;
		if (this.requestDelay) await sleep(this.requestDelay);
		if (this.failLogouts > 0) {
			this.failLogouts--;
			return json(500, { error: 'server_error' });
		}
		let token = presented ? this.tokens.get(presented) : null;
		while (token) {
			token.revoked = true;
			token = token.replacedBy ? this.tokens.get(token.replacedBy) : null;
		}
		this.jar = null;
		return json(204);
	}
}

let backend;
function freshBrowser({ locks = true } = {}) {
	backend = new Backend();
	storage.clear();
	navigator.locks = locks ? webLocks() : undefined;
	globalThis.fetch = (url, init) => backend.fetch(url, init);
	globalThis.__gotoCalls = [];
	return backend;
}

let tabCounter = 0;
async function openTab() {
	const tab = `t${++tabCounter}`;
	const mod = (p) => import(new URL(`../src/lib/${p}?tab=${tab}`, import.meta.url).href);
	const client = await mod('api/client.ts');
	const store = await mod('stores/auth.svelte.ts');
	const authApi = await mod('api/auth.api.ts');
	const stream = await mod('api/ai-stream.ts');
	return { client, authStore: store.authStore, authApi, stream };
}

function sessionFor(user, accessToken, expiresInMs = 600_000) {
	return { accessToken, userId: user, username: user, role: 'operator', expiresAt: Date.now() + expiresInMs };
}

async function apiStatus(tab, path, init) {
	try {
		await tab.client.api(path, init);
		return 200;
	} catch (err) {
		return err?.status ?? -1;
	}
}

// ── the fake detects what it should (control) ───────────────────────────────

{
	const b = freshBrowser();
	b.signIn('user-a');
	b.responseDelay = 30;
	const { refreshWithCookie } = await import(new URL('../src/lib/api/cookie-refresh.ts?tab=control', import.meta.url).href);
	const f = (u, i) => b.fetch(u, i);
	await Promise.all([refreshWithCookie('/api/auth/refresh', { fetch: f }), sleep(5).then(() => refreshWithCookie('/api/auth/refresh', { fetch: f }))]);
	check(b.replays === 1, 'control: two uncoordinated refreshes with one cookie should be replay in the fake backend');
}

// ── a burst of 401s, then another expiry, still refreshes ────────────────────

{
	const b = freshBrowser();
	const tab = await openTab();
	b.signIn('user-a');
	const first = b.newAccess('user-a');
	tab.authStore.set(sessionFor('user-a', first));
	b.access.delete(first);

	const burst = await Promise.all([
		apiStatus(tab, '/things', { method: 'POST', body: '{}' }),
		apiStatus(tab, '/things', { method: 'POST', body: '{}' }),
		apiStatus(tab, '/things', { method: 'POST', body: '{}' })
	]);
	check(burst.every((s) => s === 200), `401 burst: every request of a 401 burst should succeed after one refresh (got ${burst})`);
	check(b.refreshCalls === 1, `401 burst: a 401 burst should cause exactly one refresh (got ${b.refreshCalls})`);

	const second = tab.authStore.accessToken;
	b.access.delete(second);
	tab.authStore.set({ ...tab.authStore.session, expiresAt: Date.now() - 1 });
	const after = await apiStatus(tab, '/things', { method: 'GET' });
	check(after === 200, '401 burst: a request after the next expiry should succeed');
	check(b.refreshCalls === 2, `401 burst: the next expiry must refresh again, not reuse a settled flight (refreshes: ${b.refreshCalls})`);
	check(tab.authStore.accessToken !== second, '401 burst: the expired token should have been replaced');

	// The chat stream path: same coordinator.
	const streamToken = tab.authStore.accessToken;
	b.access.delete(streamToken);
	const events = [];
	for await (const e of tab.stream.streamChat({ message: 'hi' })) events.push(e);
	check(events.some((e) => e.type === 'done'), '401 burst: the chat stream should retry once after a refresh');
	check(b.refreshCalls === 3, `401 burst: the chat stream should refresh exactly once (refreshes: ${b.refreshCalls})`);
}

// ── never replayed under another user's identity ─────────────────────────────

{
	const b = freshBrowser();
	const tab = await openTab();
	const tokenA = b.newAccess('user-a');
	tab.authStore.set(sessionFor('user-a', tokenA));
	b.signIn('user-b'); // another tab signed in as user-b: the shared cookie is user-b's now
	b.access.delete(tokenA);

	const status = await apiStatus(tab, '/things', { method: 'POST', body: '{"delete":true}' });
	const posts = b.requests.filter((r) => r.path === '/api/things' && r.method === 'POST');
	check(status === 401, `identity: a request of user-a must not succeed under user-b (status ${status})`);
	check(posts.length === 1, `identity: the POST must not be replayed under another identity (sent ${posts.length} times)`);
	check(posts.every((p) => p.bearer === tokenA), 'identity: the only POST must carry user-a\'s token');
	check(tab.authStore.session?.userId === 'user-b', 'identity: the tab should now show the account the cookie belongs to');

	// The chat stream too.
	const tab2 = await openTab();
	const tokenA2 = b.newAccess('user-a');
	tab2.authStore.set(sessionFor('user-a', tokenA2));
	b.signIn('user-b');
	b.access.delete(tokenA2);
	const before = b.requests.filter((r) => r.path === '/api/ai/chat').length;
	for await (const _ of tab2.stream.streamChat({ message: 'delete everything' })) {
		// drain
	}
	const chatRequests = b.requests.filter((r) => r.path === '/api/ai/chat').slice(before);
	check(chatRequests.length === 1, `identity: the chat turn must not be replayed under another identity (sent ${chatRequests.length} times)`);
	check(chatRequests.every((r) => r.bearer === tokenA2), "identity: the only chat turn must carry user-a's token");
}

// A near-expiry token makes the chat stream refresh before it sends. If that refresh comes back
// with another account's session (another tab signed in as user-b, so the shared cookie is
// user-b's), the turn must not go out at all: not under user-b's token, not under user-a's.
{
	const b = freshBrowser();
	const tab = await openTab();
	const tokenA = b.newAccess('user-a');
	tab.authStore.set(sessionFor('user-a', tokenA, 1_000));
	b.signIn('user-b');
	const events = [];
	for await (const e of tab.stream.streamChat({ message: 'delete everything' })) events.push(e);
	const chats = b.requests.filter((r) => r.path === '/api/ai/chat');
	check(b.refreshCalls === 1, `identity (near expiry): the stream should refresh first (refreshes ${b.refreshCalls})`);
	check(chats.length === 0, `identity (near expiry): no chat turn may be sent after an account switch (sent ${chats.length}, bearers ${chats.map((c) => c.bearer)})`);
	check(events.length === 1 && events[0].type === 'error' && events[0].code === 'account_changed', `identity (near expiry): the turn should end with an account_changed error (got ${JSON.stringify(events)})`);
}

{
	// The same account after the proactive refresh: the turn is sent once, with the new token.
	const b = freshBrowser();
	const tab = await openTab();
	b.signIn('user-a');
	tab.authStore.set(sessionFor('user-a', b.newAccess('user-a'), 1_000));
	const events = [];
	for await (const e of tab.stream.streamChat({ message: 'hi' })) events.push(e);
	const chats = b.requests.filter((r) => r.path === '/api/ai/chat');
	check(chats.length === 1 && chats[0].bearer === tab.authStore.accessToken, 'identity (near expiry): the same account sends the turn once, with the refreshed token');
	check(events.some((e) => e.type === 'done'), 'identity (near expiry): the same account gets its answer');
}

// The proactive refresh before a chat turn comes back transient (superseded, and the winner's
// announcement did not arrive in time). The turn must not be sent with the expired token, which
// would only refresh a second time on the 401 and could present the rotated cookie.
{
	const b = freshBrowser();
	const tab = await openTab();
	b.signIn('user-a');
	const nearExpiry = b.newAccess('user-a');
	tab.authStore.set(sessionFor('user-a', nearExpiry, 1_000));
	b.access.delete(nearExpiry);
	b.supersedeNext = 1;
	const events = [];
	for await (const e of tab.stream.streamChat({ message: 'hi' })) events.push(e);
	const chats = b.requests.filter((r) => r.path === '/api/ai/chat');
	check(b.refreshCalls === 1, `chat (transient proactive refresh): exactly one refresh (refreshes ${b.refreshCalls})`);
	check(chats.length === 0, `chat (transient proactive refresh): the turn must not be sent (sent ${chats.length})`);
	check(events.length === 1 && events[0].type === 'error' && events[0].code === 'session_unavailable', `chat (transient proactive refresh): one session_unavailable error (got ${JSON.stringify(events)})`);
	check(tab.authStore.session?.accessToken === nearExpiry && b.replays === 0, 'chat (transient proactive refresh): the session is kept and nothing is revoked');
}

// ── tabs refreshing together never replay the shared cookie ──────────────────

for (const locks of [true, false]) {
	const label = locks ? 'Web Locks' : 'lease fallback';
	const b = freshBrowser({ locks });
	b.signIn('user-a');
	b.requestDelay = 10;
	b.responseDelay = 30;
	const tabs = await Promise.all([openTab(), openTab(), openTab()]);
	for (const t of tabs) t.authStore.set(sessionFor('user-a', 'expired', -1000));
	const results = await Promise.all(tabs.map((t) => t.client.tryRefresh()));
	check(b.replays === 0, `multi-tab (${label}): tabs refreshing together must not replay the cookie (replays ${b.replays})`);
	check(results.every(Boolean), `multi-tab (${label}): every tab should end with a session (${results})`);
	check(tabs.every((t) => t.authStore.isAuthenticated && t.authStore.accessToken !== 'expired'), `multi-tab (${label}): every tab should hold a fresh token`);
	check(b.liveTokens() === 1, `multi-tab (${label}): exactly one refresh token should be live (${b.liveTokens()})`);
}

// A concurrent claim answered "superseded": the tab adopts the winner's announced session.
{
	const b = freshBrowser();
	b.signIn('user-a');
	const loser = await openTab();
	const winner = await openTab();
	loser.authStore.set(sessionFor('user-a', 'expired', -1000));
	b.supersedeNext = 1;
	const pending = loser.client.tryRefresh();
	await sleep(20);
	winner.authStore.set(sessionFor('user-a', b.newAccess('user-a')));
	winner.authStore.announceSession();
	const ok = await pending;
	check(ok, 'superseded: the losing tab should adopt the winner\'s session');
	check(loser.authStore.accessToken === winner.authStore.accessToken, 'superseded: the adopted token should be the winner\'s');
	check(b.refreshCalls === 1, `superseded: the loser must not present the cookie again (refreshes ${b.refreshCalls})`);
}

// Superseded, and the winner's session was announced while the losing request was still on its
// way: it is already in the store, so the loser uses it at once instead of waiting.
{
	const b = freshBrowser();
	b.signIn('user-a');
	b.requestDelay = 60;
	const loser = await openTab();
	const winner = await openTab();
	loser.authStore.set(sessionFor('user-a', 'expired', -1000));
	b.supersedeNext = 1;
	const started = Date.now();
	const pending = loser.client.refreshSession();
	await sleep(15);
	winner.authStore.set(sessionFor('user-a', b.newAccess('user-a')));
	winner.authStore.announceSession();
	const outcome = await pending;
	const elapsed = Date.now() - started;
	check(outcome === 'ok', `superseded, already announced: the outcome should be ok (got ${outcome})`);
	check(elapsed < 1_000, `superseded, already announced: no wait for an announcement that already arrived (${elapsed} ms)`);
	check(loser.authStore.accessToken === winner.authStore.accessToken, 'superseded, already announced: the loser holds the winner\'s token');
	check(b.refreshCalls === 1, `superseded, already announced: the cookie is presented once (refreshes ${b.refreshCalls})`);
}

// Superseded and no announcement in time: the winner's rotation may be committed while its
// Set-Cookie is still on the way, so the loser must not present the cookie again (that could
// be the rotated token: replay, every session revoked). The request fails as transient and the
// session is kept.
for (const locks of [true, false]) {
	const label = locks ? 'Web Locks' : 'lease fallback';
	const b = freshBrowser({ locks });
	b.signIn('user-a');
	const tab = await openTab();
	tab.authStore.set(sessionFor('user-a', 'expired', -1000));
	b.supersedeNext = 1;
	const outcome = await tab.client.refreshSession();
	check(outcome === 'transient', `superseded, no announcement (${label}): the outcome should be transient (got ${outcome})`);
	check(b.refreshCalls === 1, `superseded, no announcement (${label}): the cookie must be presented once only (refreshes ${b.refreshCalls})`);
	check(b.replays === 0 && b.liveTokens() === 1, `superseded, no announcement (${label}): nothing may be revoked (replays ${b.replays}, live ${b.liveTokens()})`);
	check(tab.authStore.session?.accessToken === 'expired', `superseded, no announcement (${label}): the session is kept`);
}

// ── sign-in is serialized with refresh across tabs ───────────────────────────
// Tab A refreshes account A; its response (and the Set-Cookie with A's successor) is slow.
// Meanwhile tab B signs in as account B. Sign-in waits for the refresh, so B's cookie is the
// last one written, and a reload restores B, not A.
for (const locks of [true, false]) {
	const label = locks ? 'Web Locks' : 'lease fallback';
	const b = freshBrowser({ locks });
	b.signIn('user-a');
	b.responseDelay = 80;
	const tabA = await openTab();
	const tabB = await openTab();
	tabA.authStore.set(sessionFor('user-a', 'expired', -1000));
	const refreshing = tabA.client.tryRefresh();
	// Sign in only once the refresh has reached the server (its answer is still on the way).
	while (b.refreshCalls === 0) await sleep(2);
	await sleep(5);
	await tabB.authApi.login('user-b', 'not-a-real-password');
	await refreshing;
	await sleep(5);
	check(tabB.authStore.session?.userId === 'user-b', `account switch (${label}): the tab that signed in shows user-b`);
	check(tabA.authStore.session?.userId === 'user-b', `account switch (${label}): the other tab follows to user-b (got ${tabA.authStore.session?.userId})`);
	check(b.jar !== null && b.tokens.get(b.jar)?.user === 'user-b', `account switch (${label}): the cookie jar must hold user-b's token (holds ${b.tokens.get(b.jar)?.user})`);
	const reload = await openTab();
	const restored = await reload.client.restoreSession();
	check(restored && reload.authStore.session?.userId === 'user-b', `account switch (${label}): a reload must restore user-b (got ${reload.authStore.session?.userId})`);
	check(b.replays === 0, `account switch (${label}): no replay (${b.replays})`);
}

{
	// Sign-in with a sign-out still pending finishes that sign-out first, inside the same lock
	// (no deadlock: the lock is not taken twice).
	const b = freshBrowser();
	b.signIn('user-a');
	storage.setItem('nashira:signout-pending', '1');
	const tab = await openTab();
	const done = await Promise.race([tab.authApi.login('user-b', 'not-a-real-password').then(() => true), sleep(2_000).then(() => false)]);
	check(done, 'sign-in with a pending sign-out must not deadlock on the session lock');
	check(b.logoutCalls === 1 && b.loginCalls === 1, `sign-in with a pending sign-out: one sign-out, then one sign-in (logouts ${b.logoutCalls}, logins ${b.loginCalls})`);
	check(storage.getItem('nashira:signout-pending') === null && tab.authStore.session?.userId === 'user-b', 'sign-in with a pending sign-out: signed in as user-b, flag cleared');
}

// A reload that found a sign-out pending queues its retry behind a sign-in in another tab. The
// sign-in finishes that sign-out and signs in; the queued retry must then not revoke the new
// session (the pending flag is checked again once the lock is held).
for (const locks of [true, false]) {
	const label = locks ? 'Web Locks' : 'lease fallback';
	const b = freshBrowser({ locks });
	b.signIn('user-a');
	b.requestDelay = 30;
	storage.setItem('nashira:signout-pending', 'older-sign-out');
	const signingIn = await openTab();
	const reload = await openTab();
	const login = signingIn.authApi.login('user-b', 'not-a-real-password');
	await sleep(5);
	const restored = await reload.client.restoreSession();
	await login;
	await sleep(5);
	check(b.logoutCalls === 1, `queued sign-out (${label}): only the sign-in's own sign-out may reach the server (logouts ${b.logoutCalls})`);
	check(b.jar !== null && b.tokens.get(b.jar)?.user === 'user-b' && !b.tokens.get(b.jar)?.revoked, `queued sign-out (${label}): user-b's new session must stay live`);
	check(signingIn.authStore.session?.userId === 'user-b', `queued sign-out (${label}): the tab that signed in shows user-b`);
	check(restored === true && reload.authStore.session?.userId === 'user-b', `queued sign-out (${label}): the reloaded tab ends up with user-b (restored ${restored}, ${reload.authStore.session?.userId})`);
	check(storage.getItem('nashira:signout-pending') === null, `queued sign-out (${label}): nothing left pending`);
	check(b.replays === 0, `queued sign-out (${label}): no replay (${b.replays})`);
}

// A sign-out asked for in another tab while a sign-in is in flight is newer than that sign-in:
// the sign-in must not publish its session over it, and the new session is ended on the server.
{
	const b = freshBrowser();
	b.requestDelay = 40;
	const signingIn = await openTab();
	const other = await openTab();
	const login = signingIn.authApi.login('user-b', 'not-a-real-password').then(
		() => null,
		(err) => err
	);
	while (b.loginCalls === 0) await sleep(1);
	const confirmed = await other.authApi.logout();
	const failure = await login;
	await sleep(5);
	check(failure?.kind === 'cancelled', `sign-out during sign-in: the sign-in should fail as cancelled (got ${failure?.kind ?? 'success'})`);
	check(signingIn.authStore.session === null && other.authStore.session === null, `sign-out during sign-in: no tab may show the new session (${signingIn.authStore.session?.userId}, ${other.authStore.session?.userId})`);
	check(b.liveTokens() === 0 && b.jar === null, `sign-out during sign-in: the new session must be ended on the server (live ${b.liveTokens()})`);
	check(confirmed === true, 'sign-out during sign-in: the sign-out is reported as done');
	check(b.logoutCalls === 1, `sign-out during sign-in: one server sign-out, not a second one on a cleared cookie (logouts ${b.logoutCalls})`);
	check(storage.getItem('nashira:signout-pending') === null, 'sign-out during sign-in: nothing left pending');
}

// A sign-in that finds an older sign-out pending finishes it first. Another tab signs out while
// that cleanup is still on the way: its mark is newer than the sign-in, so the cleanup must not
// clear it, the sign-in must not go ahead, and the other tab's sign-out must really reach the
// server instead of reporting success on a mark the cleanup removed.
for (const locks of [true, false]) {
	const label = locks ? 'Web Locks' : 'lease fallback';
	const b = freshBrowser({ locks });
	b.signIn('user-a');
	b.requestDelay = 40;
	storage.setItem('nashira:signout-pending', 'older-sign-out');
	const signingIn = await openTab();
	const other = await openTab();
	const login = signingIn.authApi.login('user-b', 'not-a-real-password').then(
		() => null,
		(err) => err
	);
	// The cleanup sign-out has reached the server; its answer is still on the way.
	while (b.logoutCalls === 0) await sleep(1);
	const confirmed = await other.authApi.logout();
	const failure = await login;
	await sleep(5);
	check(failure?.kind === 'cancelled', `sign-out during sign-in cleanup (${label}): the sign-in should fail as cancelled (got ${failure?.kind ?? 'success'})`);
	check(b.loginCalls === 0, `sign-out during sign-in cleanup (${label}): no sign-in request may be sent (sent ${b.loginCalls})`);
	check(signingIn.authStore.session === null && other.authStore.session === null, `sign-out during sign-in cleanup (${label}): no tab may show a session (${signingIn.authStore.session?.userId}, ${other.authStore.session?.userId})`);
	check(confirmed === true, `sign-out during sign-in cleanup (${label}): the sign-out is reported as done`);
	check(b.logoutCalls === 2, `sign-out during sign-in cleanup (${label}): the other tab's sign-out must reach the server itself (logouts ${b.logoutCalls})`);
	check(b.liveTokens() === 0 && b.jar === null, `sign-out during sign-in cleanup (${label}): nothing may stay live (live ${b.liveTokens()})`);
	check(storage.getItem('nashira:signout-pending') === null, `sign-out during sign-in cleanup (${label}): nothing left pending`);
}

// A stalled sign-in answer (headers arrive, the body never does) must not hold the cross-tab
// session lock: the sign-in's deadline covers the body, so it fails and the lock is released for
// the other tabs. The request timeout (30 s) is shortened for this case only.
for (const locks of [true, false]) {
	for (const status of [200, 401]) {
		const label = `${locks ? 'Web Locks' : 'lease fallback'}, ${status}`;
		const b = freshBrowser({ locks });
		b.stallLoginBody = status;
		const signingIn = await openTab();
		const other = await openTab();
		const realSetTimeout = globalThis.setTimeout;
		globalThis.setTimeout = (fn, ms, ...args) => realSetTimeout(fn, ms >= 30_000 ? 80 : ms, ...args);
		try {
			const outcome = await Promise.race([
				signingIn.authApi.login('user-b', 'not-a-real-password').then(
					() => 'signed in',
					(err) => err
				),
				sleep(3_000).then(() => 'stuck')
			]);
			const expected = status === 200 ? 'timeout' : 'unauthorized';
			check(outcome?.kind === expected, `stalled sign-in body (${label}): the sign-in should fail as ${expected} (got ${outcome?.kind ?? outcome})`);
			check(signingIn.authStore.session === null, `stalled sign-in body (${label}): nothing may be published`);
			const freed = await Promise.race([other.authApi.logout().then(() => true), sleep(3_000).then(() => false)]);
			check(freed, `stalled sign-in body (${label}): the session lock must be released for another tab's sign-out`);
		} finally {
			globalThis.setTimeout = realSetTimeout;
		}
	}
}

// ── cross-tab ordering: a newer announcement that is not installed still counts ─
// The tab holds user-a. A newer announcement of user-a whose token expires sooner is not taken,
// but it is newer, so another account's announcement stamped between the two and delivered late
// must not install itself. A waiter for a peer session is woken only by a session actually
// installed.
{
	freshBrowser();
	const tab = await openTab();
	const peer = new BroadcastChannel('nashira:auth');
	tab.authStore.set(sessionFor('user-a', 'at-a-held'));
	const held = tab.authStore.session.expiresAt;
	const base = performance.timeOrigin + performance.now();
	const announced = (accessToken, user, expiresAt, since) => ({
		type: 'session',
		session: { accessToken, userId: user, username: user, role: 'operator', expiresAt },
		since
	});
	const waiting = tab.authStore.waitForPeerSession('at-a-held', 300);
	peer.postMessage(announced('at-a-sooner', 'user-a', held - 60_000, base + 1_000));
	peer.postMessage(announced('at-b-late', 'user-b', held + 60_000, base + 500));
	const woken = await waiting;
	await sleep(10);
	check(tab.authStore.session?.userId === 'user-a' && tab.authStore.accessToken === 'at-a-held', `peer ordering: a late, older announcement of another account must not replace the session (holds ${tab.authStore.session?.userId} ${tab.authStore.accessToken})`);
	check(woken === false, 'peer ordering: an announcement that was not installed must not wake a waiter');

	// Control: a newer announcement that is installed wakes the waiter with the installed token.
	const waitingAgain = tab.authStore.waitForPeerSession('at-a-held', 1_000);
	peer.postMessage(announced('at-a-later', 'user-a', held + 120_000, base + 2_000));
	check((await waitingAgain) === true && tab.authStore.accessToken === 'at-a-later', 'peer ordering: a newer, longer-lived announcement is installed and wakes the waiter');
	peer.close();
}

// ── chat after a refused session ends the session like the API client ────────

{
	// The proactive refresh before a chat turn is refused: nothing is sent, the session is
	// cleared and the user is sent to sign in.
	const b = freshBrowser();
	const tab = await openTab();
	b.signIn('user-a');
	tab.authStore.set(sessionFor('user-a', b.newAccess('user-a'), 1_000));
	b.refreshStatus = 401;
	const events = [];
	for await (const e of tab.stream.streamChat({ message: 'hi' })) events.push(e);
	const chats = b.requests.filter((r) => r.path === '/api/ai/chat');
	check(chats.length === 0, `chat (refused proactive refresh): the turn must not be sent (sent ${chats.length})`);
	check(events.length === 1 && events[0].code === 'session_expired', `chat (refused proactive refresh): one session_expired error (got ${JSON.stringify(events)})`);
	check(tab.authStore.session === null, 'chat (refused proactive refresh): the session must be cleared');
	check(globalThis.__gotoCalls.some((u) => u.startsWith('/login?redirect=')), `chat (refused proactive refresh): the user is sent to sign in (${globalThis.__gotoCalls})`);
}

{
	// The refused proactive refresh races another tab signing in as user-b: that newer state is
	// left alone (no clear, no redirect), and the turn ends as account_changed.
	const b = freshBrowser();
	const tab = await openTab();
	const other = await openTab();
	b.signIn('user-a');
	b.requestDelay = 30;
	tab.authStore.set(sessionFor('user-a', b.newAccess('user-a'), 1_000));
	b.refreshStatus = 401;
	const events = [];
	const draining = (async () => {
		for await (const e of tab.stream.streamChat({ message: 'hi' })) events.push(e);
	})();
	while (b.refreshCalls === 0) await sleep(1);
	other.authStore.set(sessionFor('user-b', b.newAccess('user-b')));
	other.authStore.announceSession();
	await draining;
	check(events.length === 1 && events[0].code === 'account_changed', `chat (refused refresh, account switched): one account_changed error (got ${JSON.stringify(events)})`);
	check(tab.authStore.session?.userId === 'user-b', `chat (refused refresh, account switched): user-b's session stays (holds ${tab.authStore.session?.userId})`);
	check(globalThis.__gotoCalls.length === 0, `chat (refused refresh, account switched): no redirect (${globalThis.__gotoCalls})`);
}

{
	// The turn is answered 401 and the refresh after it is refused: the same transition.
	const b = freshBrowser();
	const tab = await openTab();
	b.signIn('user-a');
	const token = b.newAccess('user-a');
	tab.authStore.set(sessionFor('user-a', token));
	b.access.delete(token);
	b.refreshStatus = 401;
	const events = [];
	for await (const e of tab.stream.streamChat({ message: 'hi' })) events.push(e);
	const chats = b.requests.filter((r) => r.path === '/api/ai/chat');
	check(chats.length === 1, `chat (401, refused refresh): the turn is not replayed (sent ${chats.length})`);
	check(events.length === 1 && events[0].code === 'session_expired', `chat (401, refused refresh): one session_expired error (got ${JSON.stringify(events)})`);
	check(tab.authStore.session === null, 'chat (401, refused refresh): the session must be cleared');
	check(globalThis.__gotoCalls.some((u) => u.startsWith('/login?redirect=')), 'chat (401, refused refresh): the user is sent to sign in');
}

// ── logout ends the session even against a refresh in flight ─────────────────

{
	const b = freshBrowser();
	b.signIn('user-a');
	b.requestDelay = 30;
	const tab = await openTab();
	tab.authStore.set(sessionFor('user-a', 'expired', -1000));
	const refreshing = tab.client.tryRefresh();
	await sleep(5);
	const confirmed = await tab.authApi.logout();
	const refreshed = await refreshing;
	check(confirmed === true, 'sign-out: the server should confirm the sign-out');
	check(refreshed === false, 'sign-out: a refresh that lands after sign-out must not count as success');
	check(tab.authStore.session === null, 'sign-out: a late refresh response must not restore the session');
	check(b.liveTokens() === 0, `sign-out: no refresh token may stay live after sign-out (${b.liveTokens()})`);
	check(b.jar === null, 'sign-out: the cookie should be cleared');
	check(tab.authStore.signOutPending === false, 'sign-out: a confirmed sign-out clears the pending flag');
	check((await tab.client.tryRefresh()) === false, 'sign-out: no refresh after sign-out');
}

{
	// The other order: sign-out first, a refresh asked for while it runs.
	const b = freshBrowser();
	b.signIn('user-a');
	b.requestDelay = 30;
	const tab = await openTab();
	tab.authStore.set(sessionFor('user-a', 'expired', -1000));
	const out = tab.authApi.logout();
	await sleep(5);
	const refreshed = await tab.client.tryRefresh();
	await out;
	check(refreshed === false && tab.authStore.session === null, 'sign-out: a refresh asked for during sign-out must not sign back in');
	check(b.liveTokens() === 0, 'sign-out: nothing live after sign-out (refresh during sign-out)');
}

// ── a failed sign-out is not undone by a reload ──────────────────────────────

{
	const b = freshBrowser();
	b.signIn('user-a');
	const tab = await openTab();
	tab.authStore.set(sessionFor('user-a', b.newAccess('user-a')));
	b.failLogouts = 1;
	const confirmed = await tab.authApi.logout();
	check(confirmed === false, 'sign-out: a failed server sign-out must be reported as not confirmed');
	check(tab.authStore.session === null, 'sign-out: the tab is signed out locally regardless');
	check(storage.getItem('nashira:signout-pending') !== null, 'sign-out: the pending flag must survive for the next load');

	const reload = await openTab();
	const refreshesBefore = b.refreshCalls;
	const restored = await reload.client.restoreSession();
	check(restored === false && reload.authStore.session === null, 'sign-out: a reload after a failed sign-out must not sign back in');
	check(b.refreshCalls === refreshesBefore, 'sign-out: the reload must not present the old cookie for a refresh');
	check(b.logoutCalls === 2, `sign-out: the reload should retry the server sign-out (logout calls ${b.logoutCalls})`);
	check(b.liveTokens() === 0 && storage.getItem('nashira:signout-pending') === null, 'sign-out: the retried sign-out ends the session and clears the flag');
	check(reload.authStore.restoring === false, 'sign-out: restore should finish');
}

{
	// Still failing on reload: still signed out.
	const b = freshBrowser();
	b.signIn('user-a');
	const tab = await openTab();
	tab.authStore.set(sessionFor('user-a', b.newAccess('user-a')));
	b.failLogouts = 5;
	await tab.authApi.logout();
	const reload = await openTab();
	const restored = await reload.client.restoreSession();
	check(restored === false && reload.authStore.session === null, 'sign-out: still signed out while the server sign-out keeps failing');
	check(storage.getItem('nashira:signout-pending') !== null, 'sign-out: the flag stays until the server confirms');
}

// ── a transient failure keeps the session ────────────────────────────────────

{
	const b = freshBrowser();
	b.signIn('user-a');
	const tab = await openTab();
	const token = b.newAccess('user-a');
	tab.authStore.set(sessionFor('user-a', token));
	b.access.delete(token);
	b.refreshStatus = 503;
	const status = await apiStatus(tab, '/things', { method: 'GET' });
	check(status === 401, 'transient: the request fails while the server is unavailable');
	check(tab.authStore.session?.accessToken === token, 'transient: a transient refresh failure must not end the session');
	check(globalThis.__gotoCalls.length === 0, 'transient: no redirect to sign-in on a transient failure');

	b.refreshStatus = 401;
	await apiStatus(tab, '/things', { method: 'GET' });
	check(tab.authStore.session === null, 'transient: a definite refusal does end the session');
	check(globalThis.__gotoCalls.some((u) => u.startsWith('/login')), 'transient: and sends the user to sign in');
}

{
	// A restore that failed transiently can be tried again without a reload.
	const b = freshBrowser();
	b.signIn('user-a');
	const tab = await openTab();
	b.refreshStatus = 503;
	const first = await tab.client.restoreSession();
	b.refreshStatus = null;
	const second = await tab.client.restoreSession();
	check(first === false, 'transient: a restore while the server is unavailable fails');
	check(second === true && tab.authStore.session?.userId === 'user-a', 'transient: a later restore tries again and succeeds');
	check(b.refreshCalls === 2, `transient: the second restore presents the cookie again (refreshes ${b.refreshCalls})`);
}

{
	// A refresh that never answers is bounded.
	const { refreshWithCookie } = await import(new URL('../src/lib/api/cookie-refresh.ts?tab=timeout', import.meta.url).href);
	const hanging = (_u, init) =>
		new Promise((_, reject) => init.signal.addEventListener('abort', () => reject(new DOMException('aborted', 'AbortError'))));
	const outcome = await refreshWithCookie('/api/auth/refresh', { fetch: hanging, timeoutMs: 50 });
	check(outcome.kind === 'transient', 'transient: a stalled refresh must end as transient after its timeout');
}

if (problems.length > 0) {
	console.error('check:auth (flow) failed:');
	for (const p of problems) console.error(`  - ${p}`);
	process.exit(1);
}
console.log('check:auth (flow): coordinator, interceptor, multi-tab, sign-out and replay rules hold against the real store');
process.exit(0);
