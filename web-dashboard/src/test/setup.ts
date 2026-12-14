// Vitest setup: jest-dom matchers, and MSW with a catch-all (./server.ts): any request the tests did not expect (a path outside
// /api/v1/analytics/, another origin) fails the test (spec live-dashboard 6.4).
import '@testing-library/jest-dom/vitest';
import { cleanup } from '@testing-library/react';
import { afterAll, afterEach, beforeAll, expect, vi } from 'vitest';
import { server, unexpected } from './server';

// jsdom has no layout: the chart's ResponsiveContainer needs a ResizeObserver to exist.
class NoResizeObserver {
  observe() {}
  unobserve() {}
  disconnect() {}
}
globalThis.ResizeObserver ??= NoResizeObserver as unknown as typeof ResizeObserver;

beforeAll(() => server.listen());
afterEach(() => {
  cleanup();
  const seen = unexpected.splice(0);
  expect(seen, 'requests no handler expected').toEqual([]);
  server.resetHandlers();
  vi.useRealTimers();
});
afterAll(() => server.close());
