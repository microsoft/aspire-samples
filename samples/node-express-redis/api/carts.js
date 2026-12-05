/**
 * Redis-backed shopping carts with a sliding expiry.
 *
 * - `contoso-coffee:cart:{id}` is a hash with `createdAt`, the W3C `traceparent` of the request
 *   that created the cart, and one `item:{sku}` field per line holding its quantity. Every read
 *   or write renews the key's TTL (30 minutes by default), so idle carts clean themselves up.
 *   Only `peekCart` reads a cart without renewing it.
 * - `contoso-coffee:carts:expiry` is a sorted set of cart ids scored by expiry time. A background
 *   sweep uses it to count carts that expired before checkout (abandoned carts) and to report
 *   how many carts are active.
 * - `contoso-coffee:orders:recent` is a capped list of the latest orders.
 *
 * Renewing a cart, changing its lines and placing an order run as Lua scripts, which Redis
 * executes atomically. Each script checks that the cart still exists (for checkout, that it's
 * unchanged) before it writes, so a request that races a checkout or delete gets a 404 instead
 * of recreating part of the cart, and concurrent requests for the same cart can't lose units,
 * overshoot a line limit or turn one cart into two orders. The expiry sweep is a script too, so
 * a cart renewed while the sweep runs is never counted as expired.
 */
import { randomInt, randomUUID } from 'node:crypto';
import { context, propagation, ROOT_CONTEXT, SpanStatusCode, trace } from '@opentelemetry/api';
import { createClient } from 'redis';
import { MAX_LINE_QUANTITY, ORDER_LIMIT_CENTS, PRODUCTS, toDollars } from './catalog.js';
import { logger } from './logger.js';
import { ProblemError } from './problems.js';
import {
  activeCarts,
  cartsExpired,
  checkouts,
  itemsAdded,
  itemsRemoved,
  orderValue,
  tracer,
} from './telemetry.js';

export const CART_TTL_SECONDS = Number(process.env.CART_TTL_SECONDS ?? 1800);

const KEY_PREFIX = 'contoso-coffee:';
const EXPIRY_INDEX = `${KEY_PREFIX}carts:expiry`;
const RECENT_ORDERS = `${KEY_PREFIX}orders:recent`;
const RECENT_ORDERS_MAX = 20;
const ITEM_PREFIX = 'item:';
const ORDER_ID_ALPHABET = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789';
const CHECKOUT_ATTEMPTS = 3;

/**
 * Adds units to a line if the cart exists and the line stays within its limit, then renews the
 * expiry. Returns the cart's fields after the change, the line's current quantity when the limit
 * would be exceeded, or nil when the cart is gone (expired, checked out or deleted).
 * KEYS: cart hash, expiry index. ARGV: cart id, item field, units, max per line, TTL seconds, expiry score.
 */
const ADD_ITEM_SCRIPT = `
if redis.call('HEXISTS', KEYS[1], 'createdAt') == 0 then return nil end
local current = tonumber(redis.call('HGET', KEYS[1], ARGV[2]) or '0')
if current + tonumber(ARGV[3]) > tonumber(ARGV[4]) then return current end
redis.call('HINCRBY', KEYS[1], ARGV[2], ARGV[3])
redis.call('EXPIRE', KEYS[1], ARGV[5])
redis.call('ZADD', KEYS[2], ARGV[6], ARGV[1])
return redis.call('HGETALL', KEYS[1])
`;

/**
 * Sets a line's quantity (0 removes the line) if the cart exists, then renews the expiry.
 * Returns the line's previous quantity and the cart's fields after the change, or nil when the
 * cart is gone.
 * KEYS: cart hash, expiry index. ARGV: cart id, item field, quantity, TTL seconds, expiry score.
 */
const SET_LINE_SCRIPT = `
if redis.call('HEXISTS', KEYS[1], 'createdAt') == 0 then return nil end
local previous = tonumber(redis.call('HGET', KEYS[1], ARGV[2]) or '0')
if ARGV[3] == '0' then
  redis.call('HDEL', KEYS[1], ARGV[2])
else
  redis.call('HSET', KEYS[1], ARGV[2], ARGV[3])
end
redis.call('EXPIRE', KEYS[1], ARGV[4])
redis.call('ZADD', KEYS[2], ARGV[5], ARGV[1])
return { previous, redis.call('HGETALL', KEYS[1]) }
`;

/**
 * Renews the expiry if the cart exists. Returns the cart's fields, or nil when it's gone.
 * KEYS: cart hash, expiry index. ARGV: cart id, TTL seconds, expiry score.
 */
const RENEW_SCRIPT = `
if redis.call('HEXISTS', KEYS[1], 'createdAt') == 0 then return nil end
redis.call('EXPIRE', KEYS[1], ARGV[2])
redis.call('ZADD', KEYS[2], ARGV[3], ARGV[1])
return redis.call('HGETALL', KEYS[1])
`;

/**
 * Places an order only if the cart still holds exactly the fields the order was built from:
 * deletes the cart and its expiry entry and records the order. Returns 0 when another request
 * changed, checked out or deleted the cart since it was read.
 * KEYS: cart hash, expiry index, recent orders. ARGV: cart id, order JSON, orders to keep, then
 * the cart's fields as read (field, value, ...).
 */
const PLACE_ORDER_SCRIPT = `
if redis.call('HLEN', KEYS[1]) * 2 ~= #ARGV - 3 then return 0 end
for i = 4, #ARGV, 2 do
  if redis.call('HGET', KEYS[1], ARGV[i]) ~= ARGV[i + 1] then return 0 end
end
redis.call('DEL', KEYS[1])
redis.call('ZREM', KEYS[2], ARGV[1])
redis.call('LPUSH', KEYS[3], ARGV[2])
redis.call('LTRIM', KEYS[3], 0, tonumber(ARGV[3]) - 1)
return 1
`;

/**
 * Removes the candidate carts that are still due in the expiry index and whose hash Redis has
 * dropped, and returns their ids. A cart renewed since the sweep read the index has a later score
 * and still has its hash, so it stays; a cart another replica already removed has no score.
 * KEYS: expiry index, then each candidate's cart hash. ARGV: now (epoch ms), then each candidate's id.
 */
const EXPIRE_CARTS_SCRIPT = `
local expired = {}
for i = 2, #KEYS do
  local score = tonumber(redis.call('ZSCORE', KEYS[1], ARGV[i]))
  if score and score <= tonumber(ARGV[1]) and redis.call('EXISTS', KEYS[i]) == 0 then
    redis.call('ZREM', KEYS[1], ARGV[i])
    expired[#expired + 1] = ARGV[i]
  end
end
return expired
`;

/** @param {string} id */
const cartKey = (id) => `${KEY_PREFIX}cart:${id}`;

/** The cart's score in the expiry index: when it expires, in epoch milliseconds. */
const expiryScore = (ttlSeconds = CART_TTL_SECONDS) => Date.now() + ttlSeconds * 1000;

// Aspire injects the connection URI (including the password) through `withReference(redis)`.
// With the offline queue disabled, commands fail right away while the connection is down rather
// than waiting for a reconnect: requests get a 503 instead of hanging, and a cart write whose
// request already failed can't run later when Redis comes back.
export const redis = createClient({ url: process.env.REDIS_URI, disableOfflineQueue: true });
redis.on('error', (err) => logger.error({ error: err.message }, 'Redis connection error'));

/** @typedef {import('./catalog.js').Product} Product */

/** @param {string} cartId */
const cartNotFound = (cartId) =>
  new ProblemError(
    404,
    'Cart not found',
    `Cart '${cartId}' doesn't exist or expired after ${Math.round(CART_TTL_SECONDS / 60)} minutes without activity. Create a new cart with POST /carts.`,
  );

/** @param {number} cents */
const formatUsd = (cents) => `$${(cents / 100).toFixed(2)}`;

/**
 * Runs `fn` in a new active span. Expected outcomes (problem details) are left to the caller to
 * describe with events; anything else marks the span as failed.
 * @template T
 * @param {string} name
 * @param {import('@opentelemetry/api').Attributes} attributes
 * @param {(span: import('@opentelemetry/api').Span) => Promise<T>} fn
 * @returns {Promise<T>}
 */
function inSpan(name, attributes, fn) {
  return tracer.startActiveSpan(name, { attributes }, async (span) => {
    try {
      return await fn(span);
    } catch (err) {
      if (!(err instanceof ProblemError)) {
        span.recordException(/** @type {Error} */ (err));
        span.setStatus({ code: SpanStatusCode.ERROR, message: /** @type {Error} */ (err).message });
      }
      throw err;
    } finally {
      span.end();
    }
  });
}

/** @param {string} id */
async function loadFields(id) {
  const fields = await redis.hGetAll(cartKey(id));
  if (!fields.createdAt) throw cartNotFound(id);
  return /** @type {Record<string, string>} */ ({ ...fields });
}

/** @param {string[]} reply a flat HGETALL reply from a script: field, value, field, value, ... */
function toFields(reply) {
  /** @type {Record<string, string>} */
  const fields = {};
  for (let i = 0; i < reply.length; i += 2) fields[reply[i]] = reply[i + 1];
  return fields;
}

/**
 * Renews a cart's expiry (TTL on the hash, score in the expiry index) and returns its fields.
 * @param {string} id
 * @param {number} [ttlSeconds]
 */
async function renew(id, ttlSeconds = CART_TTL_SECONDS) {
  const reply = /** @type {string[] | null} */ (
    await redis.eval(RENEW_SCRIPT, {
      keys: [cartKey(id), EXPIRY_INDEX],
      arguments: [id, String(ttlSeconds), String(expiryScore(ttlSeconds))],
    })
  );
  if (reply === null) throw cartNotFound(id);
  return toFields(reply);
}

/**
 * Sets a line's quantity (0 removes the line) and renews the cart's expiry.
 * @param {string} id
 * @param {string} field
 * @param {number} quantity
 */
async function setLine(id, field, quantity) {
  const reply = /** @type {[number, string[]] | null} */ (
    await redis.eval(SET_LINE_SCRIPT, {
      keys: [cartKey(id), EXPIRY_INDEX],
      arguments: [id, field, String(quantity), String(CART_TTL_SECONDS), String(expiryScore())],
    })
  );
  if (reply === null) throw cartNotFound(id);
  return { previous: reply[0], fields: toFields(reply[1]) };
}

/** @param {Record<string, string>} fields */
function summarize(fields) {
  const lines = [];
  let itemCount = 0;
  let subtotalCents = 0;
  for (const product of PRODUCTS) {
    const quantity = Number(fields[ITEM_PREFIX + product.sku] ?? 0);
    if (!(quantity > 0)) continue;
    lines.push({
      sku: product.sku,
      name: product.name,
      category: product.category,
      unitPrice: toDollars(product.priceCents),
      quantity,
      lineTotal: toDollars(product.priceCents * quantity),
    });
    itemCount += quantity;
    subtotalCents += product.priceCents * quantity;
  }
  return { lines, itemCount, subtotalCents };
}

/**
 * @param {string} id
 * @param {Record<string, string>} fields
 * @param {number} [ttlSeconds]
 */
function toCart(id, fields, ttlSeconds = CART_TTL_SECONDS) {
  const { lines, itemCount, subtotalCents } = summarize(fields);
  return {
    id,
    lines,
    itemCount,
    subtotal: toDollars(subtotalCents),
    currency: 'USD',
    orderLimit: toDollars(ORDER_LIMIT_CENTS),
    createdAt: fields.createdAt,
    expiresAt: new Date(Date.now() + ttlSeconds * 1000).toISOString(),
    ttlSeconds,
  };
}

/** @param {ReturnType<typeof toCart>} cart */
const cartAttributes = (cart) => ({
  'cart.line_count': cart.lines.length,
  'cart.item_count': cart.itemCount,
  'cart.subtotal': cart.subtotal,
});

export function createCart() {
  return inSpan('cart.create', {}, async (span) => {
    const id = randomUUID();
    // Keep the creating request's trace context with the cart, so checkout can link back to it.
    /** @type {Record<string, string>} */
    const carrier = {};
    propagation.inject(context.active(), carrier);
    const fields = { createdAt: new Date().toISOString(), traceparent: carrier.traceparent ?? '' };
    await redis
      .multi()
      .hSet(cartKey(id), fields)
      .expire(cartKey(id), CART_TTL_SECONDS)
      .zAdd(EXPIRY_INDEX, { score: expiryScore(), value: id })
      .exec();
    span.setAttribute('cart.id', id);
    logger.info({ cartId: id, ttlSeconds: CART_TTL_SECONDS }, 'Cart created');
    return toCart(id, fields);
  });
}

/**
 * Reads a cart and renews its expiry.
 * @param {string} id
 */
export async function getCart(id) {
  return toCart(id, await renew(id));
}

/**
 * Reads a cart without renewing its expiry: `ttlSeconds` and `expiresAt` report the time Redis
 * has left on it (`PTTL`). The storefront uses this when its countdown runs out, so checking on
 * an idle cart never keeps it alive.
 * @param {string} id
 */
export async function peekCart(id) {
  const [fields, ttlMs] = /** @type {[Record<string, string>, number]} */ (
    await redis.multi().hGetAll(cartKey(id)).pTTL(cartKey(id)).exec()
  );
  if (!fields.createdAt) throw cartNotFound(id);
  return toCart(id, fields, Math.max(1, Math.ceil(ttlMs / 1000)));
}

/**
 * @param {string} id
 * @param {Product} product
 * @param {number} quantity
 */
export function addItem(id, product, quantity) {
  const attributes = {
    'cart.id': id,
    'product.sku': product.sku,
    'product.category': product.category,
    'cart.item.quantity': quantity,
  };
  return inSpan('cart.add_item', attributes, async (span) => {
    const field = ITEM_PREFIX + product.sku;
    const reply = /** @type {string[] | number | null} */ (
      await redis.eval(ADD_ITEM_SCRIPT, {
        keys: [cartKey(id), EXPIRY_INDEX],
        arguments: [id, field, String(quantity), String(MAX_LINE_QUANTITY), String(CART_TTL_SECONDS), String(expiryScore())],
      })
    );
    if (reply === null) throw cartNotFound(id);
    if (typeof reply === 'number') {
      span.addEvent('cart.line_limit_reached', { 'cart.line.quantity': reply, 'cart.line.max_quantity': MAX_LINE_QUANTITY });
      throw new ProblemError(
        409,
        'Line quantity limit reached',
        `A cart can hold at most ${MAX_LINE_QUANTITY} of '${product.name}', and this cart already has ${reply}.`,
        { sku: product.sku, quantity: reply, maxQuantity: MAX_LINE_QUANTITY },
      );
    }

    const fields = toFields(reply);
    const cart = toCart(id, fields);
    itemsAdded.add(quantity, { 'product.category': product.category });
    span.setAttributes(cartAttributes(cart));
    logger.info(
      { cartId: id, sku: product.sku, quantity, lineQuantity: Number(fields[field]), subtotal: cart.subtotal },
      `Added ${quantity} × ${product.name} to cart`,
    );
    return cart;
  });
}

/**
 * Sets a line's quantity; 0 removes the line.
 * @param {string} id
 * @param {Product} product
 * @param {number} quantity
 */
export function setItemQuantity(id, product, quantity) {
  const attributes = {
    'cart.id': id,
    'product.sku': product.sku,
    'product.category': product.category,
    'cart.item.quantity': quantity,
  };
  return inSpan('cart.update_item', attributes, async (span) => {
    const { previous, fields } = await setLine(id, ITEM_PREFIX + product.sku, quantity);

    const delta = quantity - previous;
    const category = { 'product.category': product.category };
    if (delta > 0) itemsAdded.add(delta, category);
    if (delta < 0) itemsRemoved.add(-delta, category);
    const cart = toCart(id, fields);
    span.setAttributes(cartAttributes(cart));
    logger.info(
      { cartId: id, sku: product.sku, previousQuantity: previous, quantity, subtotal: cart.subtotal },
      `Changed ${product.name} from ${previous} to ${quantity}`,
    );
    return cart;
  });
}

/**
 * @param {string} id
 * @param {Product} product
 */
export function removeItem(id, product) {
  const attributes = { 'cart.id': id, 'product.sku': product.sku, 'product.category': product.category };
  return inSpan('cart.remove_item', attributes, async (span) => {
    const { previous, fields } = await setLine(id, ITEM_PREFIX + product.sku, 0);
    if (!previous) {
      throw new ProblemError(404, 'Item not in cart', `Cart '${id}' has no '${product.name}' line.`, { sku: product.sku });
    }

    itemsRemoved.add(previous, { 'product.category': product.category });
    const cart = toCart(id, fields);
    span.setAttributes(cartAttributes(cart));
    logger.info({ cartId: id, sku: product.sku, quantity: previous, subtotal: cart.subtotal }, `Removed ${product.name} from cart`);
    return cart;
  });
}

/** @param {string} id */
export function deleteCart(id) {
  return inSpan('cart.delete', { 'cart.id': id }, async () => {
    const [deleted] = await redis.multi().del(cartKey(id)).zRem(EXPIRY_INDEX, id).exec();
    if (!deleted) throw cartNotFound(id);
    logger.info({ cartId: id }, 'Cart deleted');
  });
}

/** Links the checkout span to the trace that created the cart (stored in Redis as `traceparent`). */
function linkToCreation(span, traceparent) {
  if (!traceparent) return;
  const created = trace.getSpanContext(propagation.extract(ROOT_CONTEXT, { traceparent }));
  if (created) span.addLink({ context: created, attributes: { 'cart.link.reason': 'cart created' } });
}

const newOrderId = () =>
  `CC-${Array.from({ length: 6 }, () => ORDER_ID_ALPHABET[randomInt(ORDER_ID_ALPHABET.length)]).join('')}`;

/** @param {string} id */
export function checkout(id) {
  return inSpan('cart.checkout', { 'cart.id': id }, async (span) => {
    let fields = await loadFields(id);
    linkToCreation(span, fields.traceparent);
    const ageSeconds = Math.max(0, Math.round((Date.now() - Date.parse(fields.createdAt)) / 1000));
    span.setAttribute('cart.age_seconds', ageSeconds);

    for (let attempt = 1; ; attempt++) {
      const { lines, itemCount, subtotalCents } = summarize(fields);
      const subtotal = toDollars(subtotalCents);
      span.setAttributes({ 'cart.line_count': lines.length, 'cart.item_count': itemCount, 'cart.subtotal': subtotal });

      if (lines.length === 0) {
        checkouts.add(1, { 'cart.checkout.outcome': 'empty' });
        span.addEvent('checkout.rejected', { 'checkout.reason': 'empty' });
        throw new ProblemError(409, 'Cart is empty', `Cart '${id}' has no items to check out.`);
      }
      if (subtotalCents > ORDER_LIMIT_CENTS) {
        const overBy = subtotalCents - ORDER_LIMIT_CENTS;
        checkouts.add(1, { 'cart.checkout.outcome': 'over_limit' });
        span.addEvent('checkout.rejected', {
          'checkout.reason': 'over_limit',
          'cart.subtotal': subtotal,
          'order.limit': toDollars(ORDER_LIMIT_CENTS),
        });
        logger.warn(
          { cartId: id, subtotal, orderLimit: toDollars(ORDER_LIMIT_CENTS), itemCount },
          `Checkout rejected: ${formatUsd(subtotalCents)} is over the ${formatUsd(ORDER_LIMIT_CENTS)} order limit`,
        );
        throw new ProblemError(
          409,
          'Order limit exceeded',
          `Orders are limited to ${formatUsd(ORDER_LIMIT_CENTS)} and this cart comes to ${formatUsd(subtotalCents)}. Remove at least ${formatUsd(overBy)} of items to check out.`,
          { subtotal, orderLimit: toDollars(ORDER_LIMIT_CENTS) },
        );
      }

      const order = {
        orderId: newOrderId(),
        cartId: id,
        placedAt: new Date().toISOString(),
        lines,
        itemCount,
        subtotal,
        currency: 'USD',
      };
      const placed = await redis.eval(PLACE_ORDER_SCRIPT, {
        keys: [cartKey(id), EXPIRY_INDEX, RECENT_ORDERS],
        arguments: [id, JSON.stringify(order), String(RECENT_ORDERS_MAX), ...Object.entries(fields).flat()],
      });

      if (placed === 1) {
        checkouts.add(1, { 'cart.checkout.outcome': 'completed' });
        orderValue.record(subtotal);
        span.setAttribute('order.id', order.orderId);
        span.addEvent('order.placed', { 'order.id': order.orderId, 'order.total': subtotal, 'order.item_count': itemCount });
        logger.info(
          { orderId: order.orderId, cartId: id, itemCount, lineCount: lines.length, subtotal, cartAgeSeconds: ageSeconds },
          `Order ${order.orderId} placed: ${itemCount} items, ${formatUsd(subtotalCents)}`,
        );
        return order;
      }

      if (attempt === CHECKOUT_ATTEMPTS) {
        span.addEvent('checkout.rejected', { 'checkout.reason': 'cart_changed' });
        throw new ProblemError(409, 'Cart changed during checkout', `Cart '${id}' kept changing while it was being checked out. Try again.`);
      }
      // Another request changed the cart after it was read: read it again. If it was checked out
      // or deleted in the meantime this is a 404, so one cart never becomes two orders.
      span.addEvent('checkout.retry', { 'checkout.attempt': attempt });
      fields = await loadFields(id);
    }
  });
}

/** @param {number} limit */
export async function recentOrders(limit) {
  const entries = await redis.lRange(RECENT_ORDERS, 0, limit - 1);
  return entries.map((entry) => JSON.parse(entry));
}

/**
 * Shortens a cart's expiry (used by the shopper simulation for abandoned carts).
 * @param {string} id
 * @param {number} ttlSeconds
 */
export async function expireSoon(id, ttlSeconds) {
  await renew(id, ttlSeconds);
}

let activeCartCount = 0;
activeCarts.addCallback((result) => result.observe(activeCartCount));

/**
 * Removes the due candidates that really expired and counts them, in a `cart.expire` span.
 * @param {number} now the time the candidates were read as due, in epoch milliseconds
 * @param {string[]} candidates
 */
function expireCarts(now, candidates) {
  return inSpan('cart.expire', { 'cart.expired.candidates': candidates.length }, async (span) => {
    // A shopper may renew a candidate after it was read, so the script checks each one again and
    // removes it in the same step. Only this process's removals count: replicas never double count.
    const expired = /** @type {string[]} */ (
      await redis.eval(EXPIRE_CARTS_SCRIPT, {
        keys: [EXPIRY_INDEX, ...candidates.map(cartKey)],
        arguments: [String(now), ...candidates],
      })
    );
    span.setAttribute('cart.expired.count', expired.length);
    for (const cartId of expired) span.addEvent('cart.expired', { 'cart.id': cartId });
    if (expired.length > 0) {
      cartsExpired.add(expired.length);
      logger.info(
        { expiredCarts: expired.length, ttlSeconds: CART_TTL_SECONDS },
        `${expired.length} abandoned ${expired.length === 1 ? 'cart' : 'carts'} expired before checkout`,
      );
    }
    return expired;
  });
}

/**
 * Counts carts whose expiry passed (Redis already dropped their hashes), refreshes the
 * active-cart gauge and returns the expired cart ids. Redis calls outside a span aren't traced
 * (requireParentSpan), so idle sweeps stay out of the trace list; a sweep that finds expired
 * carts gets its own trace.
 */
export async function sweepExpiredCarts() {
  const now = Date.now();
  const candidates = await redis.zRange(EXPIRY_INDEX, '-inf', now, {
    BY: 'SCORE',
    LIMIT: { offset: 0, count: 100 },
  });
  const expired = candidates.length ? await expireCarts(now, candidates) : [];
  activeCartCount = await redis.zCard(EXPIRY_INDEX);
  return expired;
}

export function startExpirySweep(intervalMs = 5000) {
  const run = () => sweepExpiredCarts().catch((err) => logger.warn({ error: err.message }, 'Expired-cart sweep failed'));
  setInterval(run, intervalMs).unref();
  return run();
}
