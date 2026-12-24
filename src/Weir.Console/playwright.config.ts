import { defineConfig, devices } from '@playwright/test';

// Only process.env is used; declared here so the config needs no @types/node.
declare const process: { env: Record<string, string | undefined> };

// On a failure Playwright writes an accessibility snapshot of the page to error-context.md, and that snapshot holds the
// value of password fields (the tenant key). This switch drops the page-wide snapshot taken at the end of a failed test
// (checked on Playwright 1.66); a failed expect() still attaches its own, which no option turns off, so
// `scripts/verify.sh e2e` redacts both keys from test-results/ after every run. Set before the workers start, so they
// inherit it.
process.env['PLAYWRIGHT_NO_COPY_PROMPT'] = '1';

// The end-to-end smoke test (SPEC §14.8, C12) runs against a running AppHost, never in CI: `scripts/verify.sh e2e`
// creates its tenant and passes the keys in WEIR_E2E_* variables.
export default defineConfig({
  testDir: './e2e',
  outputDir: './test-results',
  fullyParallel: false,
  workers: 1,
  retries: 0,
  forbidOnly: true,
  timeout: 60_000,
  expect: { timeout: 10_000 },
  // `list` prints test titles only. No HTML report and no trace: both record every action's arguments, so the admin
  // key and the tenant key typed into the page would be written to disk.
  reporter: 'list',
  use: {
    baseURL: process.env['CONSOLE_URL'] ?? 'http://localhost:5070',
    trace: 'off',
    video: 'off',
    // Password fields render as dots in a screenshot.
    screenshot: 'only-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'], viewport: { width: 1440, height: 900 } } }],
});
