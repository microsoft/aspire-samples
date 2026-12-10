/**
 * Bundles the API into a single self-contained file, dist/server.cjs, that the AppHost publishes
 * with publishAsNodeServer: the container runs `node dist/server.cjs` with no node_modules.
 *
 * Run mode doesn't use this bundle: `npm start` runs the TypeScript sources with tsx.
 *
 * OpenTelemetry instrumentations normally patch packages as Node loads them from node_modules,
 * which can't happen once Express and pino are inlined into the bundle. The
 * opentelemetry-esbuild-plugin-node plugin applies the same instrumentations at build time
 * instead. The output is CommonJS so the SDK's require() hooks still patch node:http(s).
 * The plugin only recognizes POSIX node_modules paths, so build on Linux or macOS (as the published
 * container build does): a bundle built on Windows runs, but without Express and pino telemetry.
 */
import { build } from 'esbuild';
import { openTelemetryPlugin } from 'opentelemetry-esbuild-plugin-node';
import { ExpressInstrumentation, ExpressLayerType } from '@opentelemetry/instrumentation-express';
import { PinoInstrumentation } from '@opentelemetry/instrumentation-pino';

await build({
  // Load instrumentation.ts first so the SDK starts before the app's modules are evaluated.
  stdin: {
    contents: "import './src/instrumentation.ts';\nimport './src/index.ts';",
    resolveDir: import.meta.dirname,
    sourcefile: 'server.ts',
    loader: 'ts',
  },
  bundle: true,
  platform: 'node',
  target: 'node22',
  format: 'cjs',
  outfile: 'dist/server.cjs',
  sourcemap: true,
  // CommonJS has no import.meta: leave import.meta.url undefined so instrumentation.ts skips the
  // ES module loader hook (it isn't needed, or shipped, in the bundle).
  define: {
    'import.meta.url': 'undefined',
  },
  plugins: [
    openTelemetryPlugin({
      // Keep these in sync with the instrumentations configured in src/instrumentation.ts.
      instrumentations: [
        new ExpressInstrumentation({ ignoreLayersType: [ExpressLayerType.MIDDLEWARE] }),
        new PinoInstrumentation(),
      ],
    }),
  ],
  logLevel: 'info',
});
