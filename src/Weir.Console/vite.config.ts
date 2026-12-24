import react from '@vitejs/plugin-react';
import { defineConfig } from 'vitest/config';

// Only the two variables below are read; declared here so the config needs no @types/node.
declare const process: { env: Record<string, string | undefined> };

// The AppHost passes the gateway's address and the port it allocated for this app (SPEC §14.2). Run by hand
// (`npm run dev` next to `dotnet run --project src/Weir.Gateway`), the gateway's launch-profile address is the default.
const gatewayUrl = process.env['WEIR_GATEWAY_URL'] ?? 'http://localhost:5080';
const port = Number(process.env['PORT'] ?? 5070);

// The browser talks to one origin: the dev server forwards the gateway's two surfaces, so the gateway needs no CORS.
// No X-Forwarded-For (`xfwd` off): the gateway's per-IP limiter sees the dev server, as it would any local client.
const gatewayProxy = { target: gatewayUrl, changeOrigin: false, xfwd: false };

export default defineConfig({
  plugins: [react()],
  server: {
    port,
    strictPort: true,
    proxy: {
      '/v1/': gatewayProxy,
      '/admin': gatewayProxy,
    },
  },
  test: {
    environment: 'jsdom',
    // e2e/ holds the Playwright smoke test, run by `scripts/verify.sh e2e` against a running AppHost.
    include: ['src/**/*.test.{ts,tsx}'],
    setupFiles: ['./src/test/setup.ts'],
    restoreMocks: true,
    unstubGlobals: true,
    unstubEnvs: true,
  },
});
