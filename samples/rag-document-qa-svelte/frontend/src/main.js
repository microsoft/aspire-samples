import './app.css'
import App from './App.svelte'
import { mount } from 'svelte'

// Start browser telemetry before the first render so the app's first fetches are traced.
// Dev server only: it proxies /otlp to the dashboard, which the published FastAPI host doesn't.
// The SDK is loaded lazily, so production builds don't ship it.
if (import.meta.env.DEV && import.meta.env.VITE_OTEL_ENABLED) {
  try {
    const { initializeTelemetry } = await import('./telemetry.js')
    initializeTelemetry()
  } catch (err) {
    console.warn('[telemetry] disabled:', err)
  }
}

const app = mount(App, {
  target: document.getElementById('app')
})

export default app
