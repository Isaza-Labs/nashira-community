// Browser storage rules for the session, kept free of Svelte and SvelteKit imports so
// scripts/check-auth-storage.mjs can run it in plain node.
//
// The session is never written to browser storage. The access token lives in memory
// only; the refresh token lives in an HttpOnly cookie that page script cannot read.
// Earlier versions persisted both tokens in localStorage under LEGACY_AUTH_KEY, so on
// start the client removes that entry (and its tokens with it). The old refresh token
// is not sent anywhere: the user signs in once after the upgrade.

export const LEGACY_AUTH_KEY = 'nashira:auth';

// The subset of the Web Storage API this module needs, so tests can pass a fake.
export interface StorageLike {
	getItem(key: string): string | null;
	removeItem(key: string): void;
}

// Removes the legacy persisted session. Returns true when an entry was there.
// Never throws: storage may be disabled or full, and none of that may block start-up.
export function purgeLegacyAuthStorage(storage: StorageLike | null | undefined): boolean {
	if (!storage) return false;
	try {
		const had = storage.getItem(LEGACY_AUTH_KEY) !== null;
		storage.removeItem(LEGACY_AUTH_KEY);
		return had;
	} catch {
		return false;
	}
}
