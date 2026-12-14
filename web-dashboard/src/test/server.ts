import { http, HttpResponse } from 'msw';
import { setupServer } from 'msw/node';

/**
 * Spec live-dashboard 6.4: every request no test handler answers is caught here (the server's initial handlers come after the
 * ones a test adds) and recorded; setup.ts fails the test that made it. So a request to any path outside what a test expects,
 * another service or another origin, is a failure, not a silent network error.
 */
export const unexpected: string[] = [];

export const server = setupServer(
  http.all('*', ({ request }) => {
    unexpected.push(`${request.method} ${request.url}`);
    return HttpResponse.error();
  }),
);
