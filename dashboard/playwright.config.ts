import { defineConfig, devices } from '@playwright/test';

// The browser test (npx task test-e2e). Chromium only. It is not part of `ng test` or CI: it needs Docker for Postgres.
// global-setup starts tests/Nightshift.E2eHost, which serves the built dashboard and the Api on a loopback port.
export default defineConfig({
  testDir: './e2e',
  testMatch: '**/*.e2e.ts',
  globalSetup: './e2e/global-setup.ts',
  timeout: 60_000,
  expect: { timeout: 15_000 },
  fullyParallel: false,
  workers: 1,
  retries: 0,
  reporter: [['list']],
  use: { trace: 'retain-on-failure' },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
});
