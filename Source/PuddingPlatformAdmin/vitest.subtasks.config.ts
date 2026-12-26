import { resolve } from 'node:path';

export default {
  resolve: { alias: { '@': resolve(__dirname, 'src') } },
  test: {
    environment: 'jsdom',
    include: ['src/pages/workspace-tasks/*.vitest.tsx'],
    testTimeout: 15000,
  },
};
