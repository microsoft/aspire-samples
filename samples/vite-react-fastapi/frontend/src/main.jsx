import { StrictMode } from 'react';
import { createRoot } from 'react-dom/client';
import App from './App';
import './style.css';

function render() {
  createRoot(document.getElementById('root')).render(
    <StrictMode>
      <App />
    </StrictMode>
  );
}

// Start browser telemetry before the first render so the first fetches are traced.
// Only the Vite dev server (run mode) proxies `/otlp` to the dashboard, so production builds
// never load the SDK, even if the build shell exports OTEL_EXPORTER_OTLP_ENDPOINT.
if (import.meta.env.DEV && import.meta.env.VITE_OTEL_ENABLED) {
  import('./telemetry.js')
    .then(({ initializeTelemetry }) => initializeTelemetry())
    .catch((err) => console.warn('[telemetry] disabled:', err))
    .finally(render);
} else {
  render();
}
