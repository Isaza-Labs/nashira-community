import adapter from '@sveltejs/adapter-node';
import { vitePreprocess } from '@sveltejs/vite-plugin-svelte';

/** @type {import("@sveltejs/kit").Config} */
const config = {
	preprocess: vitePreprocess(),
	kit: {
		// Node server in its own container (`node build`). Routes stay client-rendered
		// (SSR disabled in src/routes/+layout.ts); src/hooks.server.ts proxies /api,
		// /health, /openapi and /scalar to the backend so the browser stays same-origin.
		adapter: adapter({ out: 'build' }),
		// Content-Security-Policy for the app shell. Every page is rendered per request
		// (SSR off, no prerender), so 'auto' gives each response a fresh nonce for
		// SvelteKit's own bootstrap script and for the theme script in app.html
		// (nonce="%sveltekit.nonce%"), and sends the policy as a response header, so
		// frame-ancestors applies. No 'unsafe-eval' anywhere.
		//
		// style-src keeps 'unsafe-inline': Svelte transitions, Mermaid diagrams, the
		// environment ribbon (hooks.server.ts) and component style attributes all add
		// inline styles at runtime, and inline style cannot run script. SvelteKit adds
		// no nonce to a directive that already allows inline.
		// connect-src 'self': the app only talks to its own origin (/api, proxied).
		// img-src data:/blob: and font-src data: cover inlined assets, generated
		// images and object URLs for downloads.
		csp: {
			mode: 'auto',
			directives: {
				'default-src': ['self'],
				'script-src': ['self'],
				'style-src': ['self', 'unsafe-inline'],
				'img-src': ['self', 'data:', 'blob:'],
				'font-src': ['self', 'data:'],
				'connect-src': ['self'],
				'worker-src': ['self', 'blob:'],
				'object-src': ['none'],
				'base-uri': ['self'],
				'form-action': ['self'],
				'frame-ancestors': ['none']
			}
		}
	}
};

export default config;
