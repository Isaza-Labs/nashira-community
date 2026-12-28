// Module hooks that let plain node load the real browser auth code: the store
// (auth.svelte.ts, a Svelte runes module), the API client and their helpers.
//
//   - `$app/environment` and `$app/navigation` resolve to small stubs (browser = true,
//     goto recorded);
//   - `$lib/...` resolves into src/lib, and extensionless relative imports find their
//     .ts / .svelte.ts file;
//   - TypeScript is stripped (node:module stripTypeScriptTypes), and a .svelte.ts module is
//     then compiled by the Svelte compiler, exactly as Vite would;
//   - a `?tab=<name>` query on the entry is carried to every module it imports, so each
//     simulated tab gets its own copy of the store and the client, as a real tab does.

import { readFile, stat } from 'node:fs/promises';
import { stripTypeScriptTypes } from 'node:module';
import { fileURLToPath } from 'node:url';

const ROOT = new URL('../../', import.meta.url);
const STUBS = {
	'$app/environment': new URL('./stubs/environment.mjs', import.meta.url),
	'$app/navigation': new URL('./stubs/navigation.mjs', import.meta.url)
};

async function exists(url) {
	try {
		return (await stat(fileURLToPath(url))).isFile();
	} catch {
		return false;
	}
}

async function pick(base) {
	const href = base.href;
	const candidates = /\.(ts|js|mjs)$/.test(href)
		? [href]
		: [`${href}.ts`, `${href}.svelte.ts`, `${href}.js`, `${href}/index.ts`];
	for (const c of candidates) if (await exists(new URL(c))) return c;
	return null;
}

function tabOf(parentURL) {
	if (!parentURL?.startsWith('file:')) return null;
	return new URL(parentURL).searchParams.get('tab');
}

function withTab(href, tab) {
	if (!tab) return href;
	const u = new URL(href);
	if (u.pathname.includes('/node_modules/')) return href;
	u.searchParams.set('tab', tab);
	return u.href;
}

export async function resolve(specifier, context, next) {
	const tab = tabOf(context.parentURL);
	if (STUBS[specifier]) return { url: STUBS[specifier].href, shortCircuit: true };
	if (specifier.startsWith('$lib/')) {
		const found = await pick(new URL(`src/lib/${specifier.slice(5)}`, ROOT));
		if (found) return { url: withTab(found, tab), shortCircuit: true };
	}
	if (specifier.startsWith('.') && context.parentURL?.startsWith('file:') && !context.parentURL.includes('/node_modules/')) {
		const found = await pick(new URL(specifier, context.parentURL));
		if (found) return { url: withTab(found, tab), shortCircuit: true };
	}
	return next(specifier, context);
}

export async function load(url, context, next) {
	const path = url.startsWith('file:') ? fileURLToPath(url.split('?')[0]) : null;
	if (path && path.endsWith('.ts')) {
		let source = stripTypeScriptTypes(await readFile(path, 'utf8'), { mode: 'strip' });
		if (path.endsWith('.svelte.ts')) {
			const { compileModule } = await import('svelte/compiler');
			source = compileModule(source, { generate: 'client', filename: path, dev: false }).js.code;
		}
		return { format: 'module', source, shortCircuit: true };
	}
	return next(url, context);
}
