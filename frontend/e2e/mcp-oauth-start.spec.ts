import { expect, test, type Page, type Route } from '@playwright/test';
import { mockBrowserSession } from './session';

import { mockManifest } from './deployment';
import {
	AUTHORIZATION_ENDPOINT_REFUSED_MESSAGE,
	checkedAuthorizationUrl
} from '../src/lib/api/oauth-authorization-url';

// The MCP admin page sends the browser to the authorization URL the backend returns
// for OAuth start. The page checks that URL by the backend's rule before following
// it: anything but a plain absolute https URL (no user information, no fragment, no
// whitespace, control characters or backslashes) is refused with fixed text, and the
// browser goes nowhere. The rule is tested on its own first (no browser), then
// through the page with a mocked API.

// ── the rule ───────────────────────────────────────────────────────────────

const REFUSED: [string, unknown][] = [
	['javascript', 'javascript:alert(document.domain)//'],
	['JAVASCRIPT upper case', 'JAVASCRIPT:alert(1)//'],
	['JavaScript mixed case', 'JavaScript:alert(1)'],
	['data', 'data:text/html,<script>alert(1)</script>'],
	['vbscript', 'vbscript:msgbox(1)'],
	['relative path', '/authorize'],
	['bare relative', 'authorize'],
	['scheme-relative', '//evil.example/authorize'],
	['http, not loopback', 'http://evil.example/authorize'],
	['http loopback', 'http://127.0.0.1/authorize'],
	['user and password', 'https://user:pw@evil.example/authorize'],
	['user only', 'https://user@evil.example/authorize'],
	['empty user information', 'https://@as.example/authorize'],
	['fragment', 'https://as.example/authorize#fragment'],
	['empty fragment', 'https://as.example/authorize#'],
	['leading C0 control', '\u0001https://as.example/authorize'],
	['leading space', ' https://as.example/authorize'],
	['leading tab', '\thttps://as.example/authorize'],
	['leading newline before javascript', '\njavascript:alert(1)//'],
	['tab inside javascript', 'java\tscript:alert(1)//'],
	['tab in the host name', 'https://as.ex\tample/authorize'],
	['newline in the host name', 'https://as.ex\nample/authorize'],
	['inner space', 'https://as.example/auth orize'],
	['no-break space in front', '\u00a0https://as.example/authorize'],
	['DEL', 'https://as.example/authorize\u007f'],
	['C1 control', 'https://as.example/authorize\u0080'],
	['NEL', 'https://as.example/authorize\u0085'],
	['backslash path', 'https://evil.example\\authorize'],
	['backslash before user information', 'https://good.example\\@evil.example/authorize'],
	['backslash in the path', 'https://as.example/authorize\\x'],
	['backslash in the query', 'https://as.example/authorize?x=a\\b'],
	['backslash scheme', 'https:\\\\evil.example\\authorize'],
	['https without slashes', 'https:evil.example/authorize'],
	['https with one slash', 'https:/evil.example/authorize'],
	['empty host', 'https:///authorize'],
	['bare https', 'https://'],
	['empty string', ''],
	['not a string', 42],
	['missing', undefined]
];

for (const [name, raw] of REFUSED) {
	test(`the authorization URL rule refuses: ${name}`, () => {
		expect(checkedAuthorizationUrl(raw)).toBeNull();
	});
}

const ACCEPTED: [string, string][] = [
	['https://as.example/authorize', 'https://as.example/authorize'],
	['https://as.example/authorize?client_id=cid&state=s', 'https://as.example/authorize?client_id=cid&state=s'],
	['HTTPS://AS.Example:8443/authorize', 'https://as.example:8443/authorize'],
	['https://as.example', 'https://as.example/']
];

for (const [raw, href] of ACCEPTED) {
	test(`the authorization URL rule accepts ${raw} as ${href}`, () => {
		expect(checkedAuthorizationUrl(raw)).toBe(href);
	});
}

// ── through the page ───────────────────────────────────────────────────────

const TS = '2026-12-01T12:00:00Z';

const SERVER = {
	mcp_server_id: '11111111-1111-1111-1111-111111111111',
	name: 'oauth-srv',
	description: null,
	url: 'https://mcp.example/mcp',
	transport: 'streamable_http',
	auth_type: 'oauth_authorization_code',
	has_credentials: true,
	auth_credential_id: null,
	auth_credential_name: null,
	tls_skip_verify: false,
	allow_private_network: false,
	trust_tool_hints: false,
	status: 'needs_authorization',
	last_check_error: null,
	last_checked_at: null,
	tools_synced_at: null,
	tool_count: 0,
	enabled: true,
	created_at: TS,
	updated_at: TS
};

const json = (route: Route, body: unknown, status = 200) =>
	route.fulfill({ status, contentType: 'application/json', body: JSON.stringify(body) });

/** Signs in an admin, answers the MCP list and OAuth start, and records every request to an outside host. */
async function mockMcpPage(page: Page, authorizationUrl: string) {
	const outside: string[] = [];
	const session = {
		accessToken: 'dev.fake.token',
		refreshToken: 'dev.fake.refresh',
		userId: '00000000-0000-0000-0000-000000000001',
		username: 'admin',
		role: 'admin',
		expiresAt: 4102444800000
	};
	await page.route('**/api/**', (route) => route.abort());
	// After the catch-all: Playwright tries the most recently registered route first.
	await mockBrowserSession(page, session);
	await mockManifest(page);
	await page.route('**/api/navigation-permissions/me', (route) => json(route, []));
	await page.route('**/api/mcp/servers?**', (route) =>
		json(route, { total: 1, limit: 100, offset: 0, items: [SERVER] })
	);
	await page.route('**/api/mcp/servers/*/oauth/start', (route) =>
		json(route, { authorization_url: authorizationUrl })
	);
	for (const host of ['https://as.example/**', 'https://evil.example/**']) {
		await page.route(host, (route) => {
			outside.push(route.request().url());
			return route.fulfill({ status: 200, contentType: 'text/html', body: '<p>authorization server</p>' });
		});
	}
	return outside;
}

async function clickAuthorize(page: Page) {
	await page.goto('/admin/mcp');
	await page.getByRole('button', { name: 'Authorize oauth-srv' }).click();
}

const REFUSED_BY_THE_PAGE: [string, string][] = [
	['javascript', 'javascript:window.__oauthRan=1//'],
	['leading control character', '\u0001https://evil.example/authorize'],
	['empty user information', 'https://@evil.example/authorize'],
	['fragment', 'https://evil.example/authorize#x'],
	['tab in the host name', 'https://evil.ex\tample/authorize']
];

for (const [name, url] of REFUSED_BY_THE_PAGE) {
	test(`the MCP page does not follow a refused authorization URL: ${name}`, async ({ page }) => {
		const outside = await mockMcpPage(page, url);

		await clickAuthorize(page);

		await expect(page.getByText(AUTHORIZATION_ENDPOINT_REFUSED_MESSAGE)).toBeVisible();
		await expect(page).toHaveURL(/\/admin\/mcp$/);
		expect(await page.evaluate(() => (window as unknown as { __oauthRan?: number }).__oauthRan)).toBeUndefined();
		expect(outside).toEqual([]);
	});
}

test('the MCP page follows a valid https authorization URL', async ({ page }) => {
	const outside = await mockMcpPage(page, 'https://as.example/authorize?client_id=cid&state=s');

	await clickAuthorize(page);

	await expect(page).toHaveURL('https://as.example/authorize?client_id=cid&state=s');
	expect(outside).toEqual(['https://as.example/authorize?client_id=cid&state=s']);
});
