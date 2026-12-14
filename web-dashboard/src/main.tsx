import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import { BrowserRouter } from 'react-router';
import { Boot, type StartSession } from './app/App';
import { startSession } from './auth/session';
import './styles.css';

// Once per page load: StrictMode runs effects twice in development, and a sign-in callback can be finished only once.
let started: ReturnType<StartSession> | null = null;
const startOnce: StartSession = (config) => (started ??= startSession(config));

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <BrowserRouter>
      <Boot startSession={startOnce} />
    </BrowserRouter>
  </StrictMode>,
);
