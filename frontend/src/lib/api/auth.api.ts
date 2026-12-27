// Auth-specific API calls, mapped to nashira's AuthController (/api/auth).

import { api, ApiError, serverSignOut, serverSignOutLocked, withSessionLock } from '$lib/api/client';
import { sessionHeaders } from '$lib/api/cookie-refresh';
import { authStore, sessionFromResponse, type LoginResponseShape } from '$lib/stores/auth.svelte';

export interface MeResponse {
	user_id: string;
	username: string;
	email: string;
	role: string;
	password_changed_at: string;
}

// POST /api/auth/login (anonymous). Asks for the browser session: the backend sets
// the HttpOnly refresh cookie and returns only the access token and identity.
//
// Runs under the cross-tab session lock, like refresh and sign-out (client.ts): a refresh
// another tab started before this sign-in finishes, and its Set-Cookie lands, before the
// sign-in is sent, so the new account's cookie is the last one written and a reload
// restores the new account. The request's timeout also covers reading its body, so a
// stalled answer cannot keep the lock from the other tabs.
//
// The pending-sign-out mark is read once the lock is held, before anything else. A
// sign-out the server never confirmed (that mark) is finished first, and only that mark is
// cleared. A sign-out asked for (in any tab) after that point writes a different mark, and
// is newer than the sign-in: if it arrived while the old sign-out was being finished,
// nothing is sent; if it arrived while the sign-in request was in flight, the new session
// is ended on the server right away. Either way nothing is published and the sign-in fails
// as cancelled.
export const SIGNED_OUT_DURING_SIGN_IN = 'Signed out in another tab while signing in. Sign in again.';

function signedOutDuringSignIn(): ApiError {
	return new ApiError({
		kind: 'cancelled',
		status: 0,
		message: 'signed out during sign-in',
		userMessage: SIGNED_OUT_DURING_SIGN_IN
	});
}

export function login(username: string, password: string): Promise<void> {
	return withSessionLock(async () => {
		// What is pending as this sign-in starts: nothing, or an older sign-out the server did
		// not confirm.
		const started = authStore.signOutMark;
		if (started !== null) {
			// Finished first (best effort): the old session's tokens are revoked rather than just
			// overwritten by the new cookie. Already inside the lock, so the variant that does not
			// take it again; it clears `started` only.
			await serverSignOutLocked(started);
		}
		// Settled by this sign-in: nothing pending (the old sign-out was confirmed) or still the
		// old mark (it could not be). Any other mark is a newer sign-out.
		const before = authStore.signOutMark;
		if (before !== null && before !== started) throw signedOutDuringSignIn();
		const body = await api<LoginResponseShape>('/auth/login', {
			method: 'POST',
			headers: sessionHeaders(),
			body: JSON.stringify({ username, password }),
			bodyWithinTimeout: true
		});
		const after = authStore.signOutMark;
		if (after !== before) {
			await serverSignOutLocked(after);
			throw signedOutDuringSignIn();
		}
		authStore.clearSignOutPending(before);
		authStore.set(sessionFromResponse(body));
		authStore.announceSession();
	});
}

// POST /api/auth/logout. The session ends here and now: the in-memory session is
// cleared (any refresh still in flight is then discarded, see client.ts), the other
// tabs are told, and a "sign-out pending" flag is set before the server is asked. The
// server revokes the cookie's token with every successor a concurrent refresh made, and
// clears the cookie; only its confirmation clears the flag. Page script cannot delete the
// HttpOnly cookie, so if the server could not be reached the flag stays, and a reload
// retries the sign-out instead of restoring the old session. Resolves to whether the
// server confirmed it.
export async function logout(): Promise<boolean> {
	const mark = authStore.markSignOutPending();
	authStore.clear();
	authStore.announceSignOut();
	return serverSignOut(mark);
}

// GET /api/auth/me — full identity (adds email + password_changed_at beyond what
// the login response carries).
export function me(): Promise<MeResponse> {
	return api<MeResponse>('/auth/me');
}

// POST /api/auth/change-password.
export function changePassword(currentPassword: string, newPassword: string): Promise<unknown> {
	return api<unknown>('/auth/change-password', {
		method: 'POST',
		body: JSON.stringify({ current_password: currentPassword, new_password: newPassword })
	});
}
