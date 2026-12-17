// The admin page sends the browser to the authorization URL the backend returns for
// an MCP server's OAuth start (`window.location.href = ...`). A `javascript:`,
// `data:` or `vbscript:` value there would run in this origin, so the URL is
// checked here as well as by the backend, by the same rule
// (AuthorizationEndpointPolicy): the RAW text must
//   - contain no whitespace, control character (C0, DEL, C1) or backslash, which a
//     browser strips or reinterprets before it reads the scheme and host;
//   - start with `https://` (any case);
//   - have a non-empty authority with no `@` (no user information, empty included);
//   - have no `#` (no fragment);
// and it must parse as an https URL with a host and no username, password or hash.
// `new URL()` alone is not enough: it strips tabs, newlines and leading controls and
// drops an empty user information before anything could be checked.
//
// No `$lib` imports: the test loads this module without SvelteKit.

export const AUTHORIZATION_ENDPOINT_REFUSED_CODE = 'authorization_endpoint_refused';

export const AUTHORIZATION_ENDPOINT_REFUSED_MESSAGE =
	'The authorization URL is not an absolute https URL without user information, so it was not opened. Fix the server\u2019s OAuth settings.';

// C0 controls and space, DEL, C1 controls, any Unicode whitespace, backslash.
const FORBIDDEN = /[\u0000-\u0020\u007f-\u009f\s\\]/u;
const HTTPS_PREFIX = /^https:\/\//i;

/**
 * The URL to send the browser to, built from the checked value, or null when the
 * raw text breaks the rule above.
 */
export function checkedAuthorizationUrl(raw: unknown): string | null {
	if (typeof raw !== 'string' || raw.length === 0) return null;
	if (FORBIDDEN.test(raw)) return null;
	if (!HTTPS_PREFIX.test(raw)) return null;
	if (raw.includes('#')) return null;

	const rest = raw.slice('https://'.length);
	const end = rest.search(/[/?]/);
	const authority = end < 0 ? rest : rest.slice(0, end);
	if (authority.length === 0 || authority.includes('@')) return null;

	let url: URL;
	try {
		url = new URL(raw);
	} catch {
		return null;
	}
	if (url.protocol !== 'https:' || url.hostname === '') return null;
	if (url.username !== '' || url.password !== '' || url.hash !== '') return null;
	return url.href;
}
