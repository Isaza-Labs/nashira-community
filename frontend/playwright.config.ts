import { defineConfig } from "@playwright/test";

// Smoke-level e2e. Builds the app and serves it with the Node adapter (the same
// `node server.js` the frontend container runs); specs assert the app shell mounts.
// Backend-dependent flows are exercised in later slices.
export default defineConfig({
  testDir: "e2e",
  webServer: {
    command: "npm run build && node server.js",
    port: 4173,
    env: { PORT: "4173", HOST: "127.0.0.1" },
    reuseExistingServer: !process.env.CI,
    timeout: 120000,
  },
  use: { baseURL: "http://localhost:4173" },
  // A fixed number of workers. The default (half the host's cores, 16 on a 32-core box) starts that many
  // browsers against the one server at once: the first render of a page then took 6.5 s (median) and up
  // to 9.6 s, past the 5 s expect timeout, and the run failed on every attempt. With 4 workers the same
  // waits took 2.8 s (median) and at most 4.0 s, also with half the cores busy elsewhere, and the
  // whole run took no longer (about 3 minutes either way).
  workers: 4,
});
