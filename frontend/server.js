// Production entry for the frontend container: the adapter-node handler behind a plain Node HTTP server
// that writes the baseline security headers on every response first (security-headers.js). Without
// this, static assets and responses SvelteKit builds on its own (redirects, the cross-site form
// refusal) would go out without them. Reads PORT and HOST like `node build` does; everything else
// (ORIGIN, PROTOCOL_HEADER, BODY_SIZE_LIMIT, ...) is read by the handler itself.

import http from 'node:http';
import { fileURLToPath } from 'node:url';
import { baselineHeaders, requestIsHttps } from './security-headers.js';

export async function createServer() {
	const { handler } = await import('./build/handler.js');
	return http.createServer((req, res) => {
		for (const [name, value] of Object.entries(baselineHeaders(requestIsHttps(req)))) {
			res.setHeader(name, value);
		}
		handler(req, res, () => {
			res.statusCode = 404;
			res.end('Not found');
		});
	});
}

if (process.argv[1] && fileURLToPath(import.meta.url) === process.argv[1]) {
	const port = Number(process.env.PORT ?? 3000);
	const host = process.env.HOST ?? '0.0.0.0';
	const server = await createServer();
	server.listen(port, host, () => console.log(`Listening on http://${host}:${port}`));
	const stop = () => server.close(() => process.exit(0));
	process.on('SIGTERM', stop);
	process.on('SIGINT', stop);
}
