// Checks the security headers of the built frontend server (server.js around the
// adapter-node handler), end to end over HTTP, against a mock backend:
//   - rendered pages: the baseline headers, a nonce CSP, HSTS once;
//   - responses SvelteKit builds itself (a trailing-slash redirect, the cross-site form
//     refusal) and static assets: the baseline headers too;
//   - proxied backend responses: the backend's own headers kept, nothing duplicated;
//   - one HSTS policy (HSTS_MAX_AGE_SECONDS: default, custom, 0 = off), on pages and on
//     proxied responses alike;
//   - a streamed (SSE) response through the proxy is not buffered: the first event
//     arrives while the backend is still holding the second.
//
// Run with `npm run check:headers` after `npm run build`.

import http from 'node:http';
import { readdirSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';

const root = join(dirname(fileURLToPath(import.meta.url)), '..');
const problems = [];
const check = (ok, message) => {
	if (!ok) problems.push(message);
};

const listen = (server) =>
	new Promise((resolve) => server.listen(0, '127.0.0.1', () => resolve(server.address().port)));

// ── a backend ───────────────────────────────────────────────────────────────

let releaseSecondEvent;
const secondEventGate = new Promise((r) => (releaseSecondEvent = r));
const upstream = http.createServer(async (req, res) => {
	if (req.url.startsWith('/api/stream')) {
		res.writeHead(200, { 'content-type': 'text/event-stream', 'cache-control': 'no-cache' });
		res.write('data: one\n\n');
		await secondEventGate;
		res.end('data: two\n\n');
		return;
	}
	const headers = {
		'content-type': 'application/json',
		'content-security-policy': "default-src 'none'; frame-ancestors 'none'",
		'x-frame-options': 'DENY',
		'x-content-type-options': 'nosniff'
	};
	if (req.url.startsWith('/api/hsts')) headers['strict-transport-security'] = 'max-age=999';
	res.writeHead(200, headers);
	res.end('{}');
});
const upstreamPort = await listen(upstream);

process.env.ORIGIN = 'https://app.example.test';
process.env.BACKEND_URL = `http://127.0.0.1:${upstreamPort}`;
delete process.env.HSTS_MAX_AGE_SECONDS;

const { createServer } = await import(join(root, 'server.js'));
const { requestIsHttps, parseHstsMaxAge, DEFAULT_HSTS_MAX_AGE } = await import(join(root, 'security-headers.js'));

// Strict decimal parity with the backend's Security:HstsMaxAgeSeconds (SecurityHeaders.ParseHstsMaxAge): the same
// table as SecurityHeadersTests.The_hsts_setting_is_read_like_the_frontend_reads_it.
{
	const D = DEFAULT_HSTS_MAX_AGE;
	const table = [
		[undefined, D], ['', D], ['  ', D], ['120', 120], [' 120 ', 120], ['0', 0], ['-5', D], ['1.5', D], ['a year', D],
		['\t120\n', 120], ['00', 0], ['0120', 120], ['+5', D], ['0.0', D], ['0x0', D], ['0x10', D], ['1e3', D],
		['1_000', D], ['12 0', D], ['2147483647', 2147483647], ['2147483648', D], ['99999999999999999999', D],
		['\u0661\u0662\u0660', D], ['\u00a0120', D], ['\uff11\uff12\uff10', D]
	];
	for (const [value, expected] of table) {
		const got = parseHstsMaxAge(value);
		check(got === expected, `HSTS parse ${JSON.stringify(value)}: expected ${expected}, got ${got}`);
	}
}
const server = await createServer();
const port = await listen(server);

function request(path, { method = 'GET', headers = {}, body } = {}) {
	return new Promise((resolve, reject) => {
		const req = http.request({ host: '127.0.0.1', port, path, method, headers }, (res) => {
			const chunks = [];
			res.on('data', (c) => chunks.push(c));
			res.on('end', () => resolve({ status: res.statusCode, raw: res.rawHeaders, headers: res.headers, body: Buffer.concat(chunks).toString() }));
		});
		req.on('error', reject);
		if (body) req.write(body);
		req.end();
	});
}

const count = (raw, name) => raw.filter((v, i) => i % 2 === 0 && v.toLowerCase() === name).length;

function baseline(res, label, { hsts = 'max-age=31536000' } = {}) {
	check(res.headers['x-content-type-options'] === 'nosniff', `${label}: nosniff missing`);
	check(res.headers['x-frame-options'] === 'DENY', `${label}: X-Frame-Options missing`);
	check(res.headers['referrer-policy'] === 'no-referrer', `${label}: Referrer-Policy missing`);
	check(res.headers['permissions-policy'] === 'camera=(), microphone=(), geolocation=()', `${label}: Permissions-Policy missing`);
	for (const name of ['x-content-type-options', 'x-frame-options', 'referrer-policy', 'permissions-policy', 'content-security-policy', 'strict-transport-security'])
		check(count(res.raw, name) <= 1, `${label}: ${name} sent more than once`);
	if (hsts === null) check(res.headers['strict-transport-security'] === undefined, `${label}: HSTS should be off (got ${res.headers['strict-transport-security']})`);
	else check(res.headers['strict-transport-security'] === hsts, `${label}: HSTS should be '${hsts}' (got ${res.headers['strict-transport-security']})`);
}

// Pages.
const page = await request('/login');
check(page.status === 200, `page: status ${page.status}`);
baseline(page, 'page');
const csp = page.headers['content-security-policy'] ?? '';
check(/script-src 'self' 'nonce-[^']+'/.test(csp), `page: CSP without a script nonce (${csp})`);
check(csp.includes("frame-ancestors 'none'") && !csp.includes('unsafe-eval'), `page: CSP frame-ancestors / unsafe-eval (${csp})`);
const nonce = /'nonce-([^']+)'/.exec(csp)?.[1];
check(nonce && page.body.includes(`nonce="${nonce}"`), 'page: the inline scripts should carry the response nonce');
check(!page.body.includes('%sveltekit.nonce%'), 'page: an unreplaced nonce placeholder');

// Responses SvelteKit builds itself.
const redirect = await request('/login/');
check(redirect.status === 308 || redirect.status === 301, `trailing slash: expected a redirect, got ${redirect.status}`);
baseline(redirect, 'framework redirect');
const csrf = await request('/', {
	method: 'POST',
	headers: { 'content-type': 'application/x-www-form-urlencoded', origin: 'https://elsewhere.example' },
	body: 'a=1'
});
check(csrf.status === 403, `cross-site form: expected 403, got ${csrf.status}`);
baseline(csrf, 'framework form refusal');

// Static assets.
const entryDir = join(root, 'build', 'client', '_app', 'immutable', 'entry');
const asset = readdirSync(entryDir).find((f) => f.endsWith('.js'));
const assetRes = await request(`/_app/immutable/entry/${asset}`);
check(assetRes.status === 200, `static asset: status ${assetRes.status}`);
baseline(assetRes, 'static asset');

// Proxied backend responses keep the backend's headers, once.
const proxied = await request('/api/ok');
baseline(proxied, 'proxied');
check(proxied.headers['content-security-policy'] === "default-src 'none'; frame-ancestors 'none'", 'proxied: the backend CSP should be kept as it is');

// One HSTS policy: custom and off, on pages and proxied responses (the backend's own value replaced).
process.env.HSTS_MAX_AGE_SECONDS = '120';
baseline(await request('/login'), 'page (HSTS 120)', { hsts: 'max-age=120' });
baseline(await request('/api/hsts'), 'proxied (HSTS 120)', { hsts: 'max-age=120' });
baseline(await request('/login/'), 'framework redirect (HSTS 120)', { hsts: 'max-age=120' });
process.env.HSTS_MAX_AGE_SECONDS = '0';
baseline(await request('/login'), 'page (HSTS off)', { hsts: null });
baseline(await request('/api/hsts'), 'proxied (HSTS off)', { hsts: null });
baseline(await request(`/_app/immutable/entry/${asset}`), 'static asset (HSTS off)', { hsts: null });
// A negative or unreadable value is the default, as the backend reads Security:HstsMaxAgeSeconds.
process.env.HSTS_MAX_AGE_SECONDS = '-5';
baseline(await request('/login'), 'page (HSTS negative)', { hsts: 'max-age=31536000' });
process.env.HSTS_MAX_AGE_SECONDS = 'a year';
baseline(await request('/login'), 'page (HSTS unreadable)', { hsts: 'max-age=31536000' });
delete process.env.HSTS_MAX_AGE_SECONDS;

// The https decision.
const fakeReq = (headers = {}) => ({ headers, socket: {} });
process.env.ORIGIN = 'http://app.example.test';
check(requestIsHttps(fakeReq()) === false, 'an http ORIGIN is not https');
process.env.ORIGIN = 'https://app.example.test';
check(requestIsHttps(fakeReq()) === true, 'an https ORIGIN is https');
delete process.env.ORIGIN;
process.env.PROTOCOL_HEADER = 'x-forwarded-proto';
check(requestIsHttps(fakeReq({ 'x-forwarded-proto': 'https' })) === true, 'PROTOCOL_HEADER https is https');
check(requestIsHttps(fakeReq({ 'x-forwarded-proto': 'http' })) === false, 'PROTOCOL_HEADER http is not https');
delete process.env.PROTOCOL_HEADER;
check(requestIsHttps(fakeReq()) === false, 'a plain socket is not https');
process.env.ORIGIN = 'https://app.example.test';

// SSE through the proxy is streamed, not buffered.
await new Promise((resolve) => {
	const req = http.request({ host: '127.0.0.1', port, path: '/api/stream', method: 'GET' }, (res) => {
		baseline({ status: res.statusCode, raw: res.rawHeaders, headers: res.headers }, 'proxied stream');
		let text = '';
		let released = false;
		const timer = setTimeout(() => {
			check(false, 'stream: the first event did not arrive while the backend held the second (buffered)');
			releaseSecondEvent();
		}, 3000);
		res.on('data', (chunk) => {
			text += chunk.toString();
			if (!released && text.includes('data: one')) {
				released = true;
				clearTimeout(timer);
				check(!text.includes('data: two'), 'stream: the second event cannot have arrived yet');
				releaseSecondEvent();
			}
		});
		res.on('end', () => {
			check(text.includes('data: two'), 'stream: the second event should arrive after release');
			resolve();
		});
	});
	req.end();
});

server.close();
upstream.close();

if (problems.length > 0) {
	console.error('check:headers failed:');
	for (const p of problems) console.error(`  - ${p}`);
	process.exit(1);
}
console.log('check:headers: pages, framework responses, static assets, proxied responses and streams carry one consistent set of headers');
process.exit(0);
