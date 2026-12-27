// Records navigations instead of performing them.
export function goto(url) {
	(globalThis.__gotoCalls ??= []).push(String(url));
	return Promise.resolve();
}
