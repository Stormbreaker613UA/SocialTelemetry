import { createRoot } from 'react-dom/client';
import { App } from './App';

const root = document.getElementById('root');

if (!root) {
  throw new Error('SocialTelemetry requires a root element.');
}

createRoot(root).render(<App />);
