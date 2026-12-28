import { defineConfig } from '@playwright/test';

const baseURL = process.env.PUDDING_E2E_BASE_URL || 'http://localhost:5000';

export default defineConfig({
  testDir: '.',
  timeout: 60000,
  retries: 1,
  use: {
    baseURL,
    headless: true,
    viewport: { width: 1280, height: 720 },
    video: 'off',
  },
  webServer: {
    command: 'echo "Server already running via dev-up"',
    url: baseURL,
    reuseExistingServer: true,
  },
});
