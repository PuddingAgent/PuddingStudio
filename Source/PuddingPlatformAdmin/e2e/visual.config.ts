import { defineConfig } from '@playwright/test';

// A single run directory is shared by the runner and all worker processes.
const run = (process.env.PUDDING_VISUAL_RUN ??= String(Date.now()));

if (!/^\d+$/.test(run)) throw new Error('Expected a numeric visual run id');

export default defineConfig({
  fullyParallel: true,
  testDir: '.',
  testMatch: 'visual.smoke.ts',
  outputDir: '../../../.work/frontend-visual/' + run,
  timeout: 30000,
  expect: { timeout: 8000 },
  workers: 2,
  reporter: 'list',
  forbidOnly: true,
  use: {
    browserName: 'chromium',
    baseURL: 'http://localhost',
    locale: 'zh-CN',
    contextOptions: { reducedMotion: 'reduce', serviceWorkers: 'block' },
    screenshot: 'on',
    trace: 'retain-on-failure',
  },
});
