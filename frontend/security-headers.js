// Security headers shared by the custom Node entry (server.js), which applies them to every response
// before SvelteKit or the static file handler writes anything, and by src/hooks.server.ts.
//
// server.js covers what the hooks never see: static assets under /_app, and responses SvelteKit builds
// itself (trailing-slash redirects, the cross-site form refusal). A handler that sets one of these
// headers replaces the value (setHeader), so nothing is sent twice. The page Content-Security-Policy
// with its per-response nonce comes from kit.csp and is not set here.
//
// One HSTS setting for the whole deployment: HSTS_MAX_AGE_SECONDS (default one year, 0 turns it off), the
// same value the backend reads as Security:HstsMaxAgeSeconds, by the same rules (docker-compose wires both from
// one variable). After trimming spaces, tabs and line breaks the value must be plain ASCII decimal digits no
// larger than 2147483647; anything else (a sign, a decimal point, hex, an exponent, other digits or spaces, an
// out-of-range number) falls back to the default on both sides. Read on every call, so a test can change it.

export const DEFAULT_HSTS_MAX_AGE = 31536000;

/** @type {Readonly<Record<string, string>>} */
export const BASELINE_HEADERS = {
	'x-content-type-options': 'nosniff',
	'x-frame-options': 'DENY',
	'referrer-policy': 'no-referrer',
	'permissions-policy': 'camera=(), microphone=(), geolocation=()'
};

const MAX_HSTS_MAX_AGE = 2147483647;

export function hstsMaxAge() {
	return parseHstsMaxAge(process.env.HSTS_MAX_AGE_SECONDS);
}

/**
 * @param {string | undefined | null} value
 * @returns {number}
 */
export function parseHstsMaxAge(value) {
	const raw = (value ?? '').replace(/^[ \t\r\n]+|[ \t\r\n]+$/g, '');
	if (raw === '' || !/^[0-9]+$/.test(raw)) return DEFAULT_HSTS_MAX_AGE;
	const n = Number(raw);
	return n <= MAX_HSTS_MAX_AGE ? n : DEFAULT_HSTS_MAX_AGE;
}

/**
 * The headers every response gets. `https` is whether the browser-facing URL is https.
 * @param {boolean} https
 * @returns {Record<string, string>}
 */
export function baselineHeaders(https) {
	/** @type {Record<string, string>} */
	const headers = { ...BASELINE_HEADERS };
	const maxAge = hstsMaxAge();
	if (https && maxAge > 0) headers['strict-transport-security'] = `max-age=${maxAge}`;
	return headers;
}

/**
 * Whether a request reached the browser over https, decided the way adapter-node decides the URL:
 * ORIGIN when it is set, otherwise PROTOCOL_HEADER (a header only a trusted proxy in front sets),
 * otherwise the socket itself.
 * @param {import('node:http').IncomingMessage} req
 * @returns {boolean}
 */
export function requestIsHttps(req) {
	const origin = process.env.ORIGIN;
	if (origin) {
		try {
			return new URL(origin).protocol === 'https:';
		} catch {
			return false;
		}
	}
	const header = process.env.PROTOCOL_HEADER?.toLowerCase();
	if (header) return String(req.headers[header] ?? '').toLowerCase() === 'https';
	return Boolean(/** @type {{ encrypted?: boolean }} */ (req.socket)?.encrypted);
}
