/// <reference types="vitest/config" />
// Spec live-dashboard L2, L3, L16. `vite build` writes dist/, which Rpg.Analytics serves (Analytics:DashboardPath). `vite dev`
// serves on 127.0.0.1:5173 with live reload and forwards only /api/v1/analytics/ to the host-run Analytics on :5200: the
// dashboard talks to nothing else (L3).
import react from '@vitejs/plugin-react';
import { defineConfig } from 'vite';

export const analyticsTarget = 'http://127.0.0.1:5200';

export default defineConfig({
  plugins: [react()],
  server: {
    host: '127.0.0.1',
    port: 5173,
    strictPort: true,
    proxy: {
      '/api/v1/analytics/': { target: analyticsTarget, changeOrigin: false },
    },
  },
  build: {
    outDir: 'dist',
    emptyOutDir: true,
    assetsDir: 'assets',
    sourcemap: false,
    // One bundle for a staff tool (React, the router, the query cache, the chart): about 880 kB, 260 kB compressed, cached for
    // good under its hashed name. Not worth splitting.
    chunkSizeWarningLimit: 1024,
  },
  test: {
    environment: 'jsdom',
    setupFiles: ['./src/test/setup.ts'],
    restoreMocks: true,
  },
});
