import type { Page } from '@playwright/test';

// The browser session for specs that run without a backend.
//
// The console keeps no session in browser storage any more: the access token lives in
// memory and the refresh token in an HttpOnly cookie, and every page load restores the
// session with POST /api/auth/refresh. This answers that refresh (and sign-out) with
// the session a spec wants, so the app comes up signed in exactly as it does for a
// real user. A spec that watches for unmocked API calls sees these as mocked.
//
// Playwright tries the most recently registered matching route first, so a spec that
// also registers a catch-all `**/api/**` route must register it before calling this;
// otherwise the catch-all answers the session restore and the app lands on sign-in.

export interface E2eSession {
	accessToken: string;
	userId: string;
	username: string;
	role: string;
}

export async function mockBrowserSession(page: Page, session: E2eSession): Promise<void> {
	await page.route('**/api/auth/refresh', (route) =>
		route.fulfill({
			contentType: 'application/json',
			body: JSON.stringify({
				access_token: session.accessToken,
				user_id: session.userId,
				username: session.username,
				role: session.role,
				expires_in: 3600
			})
		})
	);
	await page.route('**/api/auth/logout', (route) => route.fulfill({ status: 204, body: '' }));
}
