/**
 * Contoso Coffee cart API: Redis-backed shopping carts with a 30-minute sliding expiry.
 *
 * instrumentation.js is preloaded through NODE_OPTIONS (see apphost.mts). YARP forwards `/api/*`
 * here with the prefix removed, so routes have no `/api` prefix, and passes the removed prefix in
 * `X-Forwarded-Prefix`. The `Location` header, the `/` redirect and the OpenAPI document's server
 * include it, so they point back through the proxy.
 */
import { STATUS_CODES } from 'node:http';
import { setTimeout as delay } from 'node:timers/promises';
import { apiReference } from '@scalar/express-api-reference';
import express from 'express';
import { findProduct, MAX_LINE_QUANTITY, PRODUCTS, SKUS, toProductDto } from './catalog.js';
import {
  addItem,
  checkout,
  createCart,
  deleteCart,
  getCart,
  peekCart,
  recentOrders,
  redis,
  removeItem,
  setItemQuantity,
  startExpirySweep,
} from './carts.js';
import { logger } from './logger.js';
import { buildOpenApiDocument } from './openapi.js';
import { ProblemError, validationProblem, writeProblem } from './problems.js';
import { simulateShoppers } from './simulate.js';

const app = express();
const port = Number(process.env.PORT ?? 3000);
const simulationEnabled = process.env.ENABLE_SHOPPER_SIMULATION === 'true';
const openApiDocument = buildOpenApiDocument({ simulation: simulationEnabled });

const UUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const BODY_LIMIT_KB = 10;
const HEALTH_TIMEOUT_MS = 2000;
const PATH_PREFIX = /^(\/[\w-]+)+$/;

app.disable('x-powered-by');
app.use(express.json({ limit: `${BODY_LIMIT_KB}kb` }));

/**
 * The path prefix a reverse proxy serves the API under (`/api` through YARP), or '' when the API
 * is called directly. Only a plain path is used, since it ends up in headers and the Scalar page.
 * @param {import('express').Request} req
 */
function proxyPrefix(req) {
  const prefix = req.get('x-forwarded-prefix') ?? '';
  return PATH_PREFIX.test(prefix) ? prefix : '';
}

/**
 * The OpenAPI document with this request's prefix as its server, so Scalar's requests go back
 * through the proxy the page was loaded from.
 * @param {import('express').Request} req
 */
function openApiDocumentFor(req) {
  const prefix = proxyPrefix(req);
  if (!prefix) return openApiDocument;
  return { ...openApiDocument, servers: [{ url: prefix, description: `This API, through the proxy at ${prefix}` }] };
}

/** @param {import('express').Request} req */
function cartIdOf(req) {
  const { cartId } = req.params;
  if (!UUID.test(cartId)) throw validationProblem({ cartId: ['cartId must be a UUID returned by POST /carts.'] });
  return cartId;
}

/** @param {string} sku */
function productOf(sku) {
  const product = findProduct(sku);
  if (!product) throw new ProblemError(404, 'Product not found', `No product has the SKU '${sku}'. GET /products lists them.`);
  return product;
}

/**
 * Parses an optional whole number within bounds, recording a validation error otherwise.
 * @param {unknown} value
 * @param {{ name: string, min: number, max: number, fallback?: number }} options
 * @param {Record<string, string[]>} errors
 */
function wholeNumber(value, { name, min, max, fallback }, errors) {
  if (value === undefined && fallback !== undefined) return fallback;
  const number = typeof value === 'string' && value.trim() !== '' ? Number(value) : value;
  if (typeof number !== 'number' || !Number.isInteger(number) || number < min || number > max) {
    errors[name] = [`${name} must be a whole number from ${min} to ${max}.`];
    return min;
  }
  return number;
}

/** @param {Record<string, string[]>} errors */
function throwIfInvalid(errors) {
  if (Object.keys(errors).length) throw validationProblem(errors);
}

/**
 * Wraps a handler so expected problems (4xx) are written right away. They don't reach Express's
 * error handling, so the request-handler span isn't marked as failed for a client error.
 * @param {(req: import('express').Request, res: import('express').Response) => Promise<void> | void} handler
 * @returns {import('express').RequestHandler}
 */
const route = (handler) => async (req, res, next) => {
  try {
    await handler(req, res);
  } catch (err) {
    if (err instanceof ProblemError && err.status < 500) writeProblem(req, res, err);
    else next(err);
  }
};

app.get('/', (req, res) => {
  res.redirect(`${proxyPrefix(req)}/scalar`);
});

app.get('/health', async (_req, res) => {
  try {
    // The client doesn't queue commands while it's disconnected, so PING fails right away when
    // Redis is down; the timeout covers a connection that's open but not answering.
    await Promise.race([
      redis.ping(),
      delay(HEALTH_TIMEOUT_MS, undefined, { ref: false }).then(() => Promise.reject(new Error('Redis PING timed out'))),
    ]);
    res.json({ status: 'healthy', redis: 'connected' });
  } catch {
    res.status(503).json({ status: 'unhealthy', redis: 'disconnected' });
  }
});

app.get('/products', (_req, res) => {
  res.json(PRODUCTS.map(toProductDto));
});

app.post('/carts', route(async (req, res) => {
  const cart = await createCart();
  res.status(201).location(`${proxyPrefix(req)}/carts/${cart.id}`).json(cart);
}));

app.get('/carts/:cartId', route(async (req, res) => {
  const cartId = cartIdOf(req);
  const { renew = 'true' } = req.query;
  if (renew !== 'true' && renew !== 'false') throw validationProblem({ renew: ['renew must be true or false.'] });
  res.json(renew === 'true' ? await getCart(cartId) : await peekCart(cartId));
}));

app.delete('/carts/:cartId', route(async (req, res) => {
  await deleteCart(cartIdOf(req));
  res.status(204).end();
}));

app.post('/carts/:cartId/items', route(async (req, res) => {
  const cartId = cartIdOf(req);
  const body = req.body ?? {};
  /** @type {Record<string, string[]>} */
  const errors = {};
  if (!SKUS.includes(body.sku)) errors.sku = [`sku must be one of: ${SKUS.join(', ')}.`];
  const quantity = wholeNumber(body.quantity, { name: 'quantity', min: 1, max: MAX_LINE_QUANTITY, fallback: 1 }, errors);
  throwIfInvalid(errors);
  res.json(await addItem(cartId, productOf(body.sku), quantity));
}));

app.put('/carts/:cartId/items/:sku', route(async (req, res) => {
  const cartId = cartIdOf(req);
  const product = productOf(req.params.sku);
  /** @type {Record<string, string[]>} */
  const errors = {};
  const quantity = wholeNumber(req.body?.quantity, { name: 'quantity', min: 0, max: MAX_LINE_QUANTITY }, errors);
  throwIfInvalid(errors);
  res.json(await setItemQuantity(cartId, product, quantity));
}));

app.delete('/carts/:cartId/items/:sku', route(async (req, res) => {
  res.json(await removeItem(cartIdOf(req), productOf(req.params.sku)));
}));

app.post('/carts/:cartId/checkout', route(async (req, res) => {
  const order = await checkout(cartIdOf(req));
  res.status(201).json(order);
}));

app.get('/orders/recent', route(async (req, res) => {
  /** @type {Record<string, string[]>} */
  const errors = {};
  const limit = wholeNumber(req.query.limit, { name: 'limit', min: 1, max: 20, fallback: 5 }, errors);
  throwIfInvalid(errors);
  res.json(await recentOrders(limit));
}));

if (simulationEnabled) {
  // Also exposed as the "Simulate shoppers" dashboard command (run mode only, see apphost.mts).
  app.post('/simulate/shoppers', route(async (req, res) => {
    /** @type {Record<string, string[]>} */
    const errors = {};
    const shoppers = wholeNumber(req.query.shoppers, { name: 'shoppers', min: 1, max: 25, fallback: 8 }, errors);
    throwIfInvalid(errors);
    res.json(await simulateShoppers(shoppers));
  }));
}

app.get('/openapi.json', (req, res) => {
  res.json(openApiDocumentFor(req));
});

app.use('/scalar', (req, res) =>
  apiReference({
    content: openApiDocumentFor(req),
    theme: 'purple',
    _integration: 'express',
    metaData: { title: 'Contoso Coffee Cart API reference' },
    // Load a fixed Scalar release from the CDN and keep its usage reporting off.
    cdn: 'https://cdn.jsdelivr.net/npm/@scalar/api-reference@1.86.1/dist/browser/standalone.min.js',
    telemetry: false,
  })(req, res),
);

app.use((req, res) => {
  writeProblem(req, res, new ProblemError(404, 'Not found', `${req.method} ${req.originalUrl} is not an API operation. See /scalar.`));
});

/** @type {import('express').ErrorRequestHandler} */
const errorHandler = (err, req, res, _next) => {
  if (err instanceof ProblemError) {
    writeProblem(req, res, err);
    return;
  }
  // Malformed JSON is a validation problem. Other client errors from Express and the body parser
  // keep their status, such as 413 for a body over the limit or 415 for an unsupported charset.
  if (err?.type === 'entity.parse.failed') {
    writeProblem(req, res, validationProblem({ body: ['The request body is not valid JSON.'] }));
    return;
  }
  if (typeof err?.status === 'number' && err.status >= 400 && err.status < 500) {
    const detail = err.type === 'entity.too.large' ? `The request body is over the ${BODY_LIMIT_KB} KB limit.` : String(err.message);
    writeProblem(req, res, new ProblemError(err.status, STATUS_CODES[err.status] ?? 'Bad Request', detail));
    return;
  }
  if (!redis.isReady) {
    logger.error({ error: err?.message }, 'Cart store unavailable');
    writeProblem(req, res, new ProblemError(503, 'Cart store unavailable', 'Redis is not reachable. Try again shortly.'));
    return;
  }
  logger.error({ error: err?.message }, 'Unhandled error');
  writeProblem(req, res, new ProblemError(500, 'Unexpected error', 'The server failed to process the request.'));
};
app.use(errorHandler);

await redis.connect();
await startExpirySweep();

export const server = app.listen(port, () => {
  const listeningPort = server.address().port;
  logger.info({ port: listeningPort, simulationEnabled }, `Contoso Coffee cart API listening on port ${listeningPort}`);
});
