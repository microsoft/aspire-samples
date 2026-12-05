import assert from 'node:assert/strict';
import { once } from 'node:events';
import { after, before, test } from 'node:test';

assert.ok(process.env.TEST_REDIS_URL, 'Set TEST_REDIS_URL to a dedicated, disposable Redis instance. Tests create carts and orders.');
process.env.REDIS_URI = process.env.TEST_REDIS_URL;
process.env.PORT = '0';

const { server } = await import('../index.js');
const {
  addItem, checkout, createCart, deleteCart, expireSoon, getCart, redis, removeItem, setItemQuantity, sweepExpiredCarts,
} = await import('../carts.js');
const { PRODUCTS } = await import('../catalog.js');
const { ProblemError } = await import('../problems.js');
const product = PRODUCTS[0];
const expiryIndex = 'contoso-coffee:carts:expiry';
/** Resolves on the emitter's next `name` event (unlike events.once, an 'error' event doesn't reject it). */
const next = (emitter, name) => new Promise((resolve) => emitter.once(name, resolve));
let baseUrl;

before(async () => {
  if (!server.listening) await once(server, 'listening');
  baseUrl = `http://127.0.0.1:${server.address().port}`;
});

after(async () => {
  await new Promise((resolve, reject) => server.close((err) => err ? reject(err) : resolve()));
  await redis.quit();
});

test('body-parser preserves 413 and 415 while malformed JSON is a 400 validation problem', async () => {
  const cases = [
    { body: JSON.stringify({ padding: 'x'.repeat(11 * 1024) }), contentType: 'application/json', status: 413 },
    { body: '{}', contentType: 'application/json; charset=unsupported', status: 415 },
    { body: '{"quantity":', contentType: 'application/json', status: 400 },
  ];
  for (const { body, contentType, status } of cases) {
    const response = await fetch(`${baseUrl}/carts/00000000-0000-0000-0000-000000000000/items`, {
      method: 'POST', headers: { 'Content-Type': contentType }, body,
    });
    assert.equal(response.status, status);
    assert.match(response.headers.get('content-type'), /^application\/problem\+json/);
    const problem = await response.json();
    assert.equal(problem.status, status);
    if (status === 400) assert.deepEqual(problem.errors.body, ['The request body is not valid JSON.']);
    else assert.equal(problem.errors, undefined);
  }
});

test('concurrent adds retain every accepted unit and enforce the line limit', async () => {
  const cart = await createCart();
  try {
    const results = await Promise.allSettled(Array.from({ length: 12 }, () => addItem(cart.id, product, 1)));
    assert.equal(results.filter((result) => result.status === 'fulfilled').length, 10);
    const rejected = results.filter((result) => result.status === 'rejected');
    assert.equal(rejected.length, 2);
    for (const result of rejected) assert.equal(result.reason.status, 409);
    assert.equal((await getCart(cart.id)).lines[0].quantity, 10);
  } finally {
    await deleteCart(cart.id);
  }
});

test('concurrent checkouts place exactly one order', async () => {
  const cart = await createCart();
  await addItem(cart.id, product, 1);
  const results = await Promise.allSettled(Array.from({ length: 8 }, () => checkout(cart.id)));
  assert.equal(results.filter((result) => result.status === 'fulfilled').length, 1);
  for (const result of results.filter((result) => result.status === 'rejected')) {
    assert.equal(result.reason.status, 404);
  }
  const orders = (await redis.lRange('contoso-coffee:orders:recent', 0, -1)).map((entry) => JSON.parse(entry));
  assert.equal(orders.filter((order) => order.cartId === cart.id).length, 1);
  assert.equal(await redis.exists(`contoso-coffee:cart:${cart.id}`), 0);
  assert.equal(await redis.zScore(expiryIndex, cart.id), null);
});

test('a checkout or delete just before a cart write cannot resurrect the cart or its expiry entry', async (t) => {
  const operations = {
    read: (id) => getCart(id),
    set: (id) => setItemQuantity(id, product, 2),
    remove: (id) => removeItem(id, product),
    expire: (id) => expireSoon(id, 45),
    add: (id) => addItem(id, product, 1),
  };
  for (const finish of [deleteCart, checkout]) {
    for (const [name, operation] of Object.entries(operations)) {
      await t.test(`${finish.name} races ${name}`, async (t) => {
        const cart = await createCart();
        await addItem(cart.id, product, 1);

        // Complete the competing request at the write boundary, after any non-atomic read.
        // Cover both Lua and MULTI so the old read-then-write implementation fails this test.
        let armed = true;
        const finishBeforeWrite = async () => {
          if (!armed) return;
          armed = false;
          await finish(cart.id);
        };
        const evalCommand = redis.eval.bind(redis);
        const multi = redis.multi.bind(redis);
        t.mock.method(redis, 'eval', async (...args) => {
          await finishBeforeWrite();
          return evalCommand(...args);
        });
        t.mock.method(redis, 'multi', (...args) => {
          const transaction = multi(...args);
          const exec = transaction.exec.bind(transaction);
          t.mock.method(transaction, 'exec', async (...execArgs) => {
            await finishBeforeWrite();
            return exec(...execArgs);
          });
          return transaction;
        });

        await assert.rejects(operation(cart.id), (err) => err instanceof ProblemError && err.status === 404);
        assert.equal(armed, false, 'The competing request must execute before the write');
        assert.equal(await redis.exists(`contoso-coffee:cart:${cart.id}`), 0);
        assert.equal(await redis.zScore(expiryIndex, cart.id), null);
      });
    }
  }
});

test('the expiry sweep counts carts Redis dropped, not a cart renewed while the sweep runs', async (t) => {
  const renewed = await createCart();
  const dropped = await createCart();
  // Both carts look due in the expiry index, but Redis has only dropped one of them.
  const due = Date.now() - 1000;
  await redis.zAdd(expiryIndex, [{ score: due, value: renewed.id }, { score: due, value: dropped.id }]);
  await redis.del(`contoso-coffee:cart:${dropped.id}`);

  // A shopper's request renews the live cart right after the sweep reads the index.
  const zRange = redis.zRange.bind(redis);
  t.mock.method(redis, 'zRange', async (...args) => {
    const ids = await zRange(...args);
    await getCart(renewed.id);
    return ids;
  });
  try {
    const expired = await sweepExpiredCarts();
    assert.ok((await redis.zScore(expiryIndex, renewed.id)) > Date.now(), 'The renewed cart must stay in the expiry index');
    assert.equal(await redis.zScore(expiryIndex, dropped.id), null);
    assert.ok(expired.includes(dropped.id));
    assert.ok(!expired.includes(renewed.id));
  } finally {
    await deleteCart(renewed.id);
  }
});

test('while Redis is unreachable, health and cart writes fail fast and the write is not replayed later', async () => {
  const cart = await createCart();
  const admin = redis.duplicate();
  admin.on('error', () => {});
  await admin.connect();
  try {
    // Drop the API's connection and pause Redis in one transaction, which holds the reconnect for a second.
    const reconnecting = next(redis, 'reconnecting');
    await admin
      .multi()
      .addCommand(['CLIENT', 'KILL', 'ID', String(await redis.clientId())])
      .addCommand(['CLIENT', 'PAUSE', '1000'])
      .exec();
    await reconnecting;

    const started = Date.now();
    const health = await fetch(`${baseUrl}/health`);
    const write = await fetch(`${baseUrl}/carts/${cart.id}/items`, {
      method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ sku: product.sku, quantity: 1 }),
    });
    assert.equal(health.status, 503);
    assert.equal(write.status, 503);
    assert.equal((await write.json()).title, 'Cart store unavailable');
    assert.ok(Date.now() - started < 500, 'Requests must not wait for Redis to come back');

    if (!redis.isReady) await next(redis, 'ready');
    assert.equal((await getCart(cart.id)).itemCount, 0, 'The rejected write must not run after the reconnect');
  } finally {
    if (!redis.isReady) await next(redis, 'ready');
    await admin.quit();
    await deleteCart(cart.id);
  }
});

test('Location, the root redirect and the API reference honor X-Forwarded-Prefix', async () => {
  const cases = [
    { headers: {}, prefix: '' },
    { headers: { 'X-Forwarded-Prefix': '/api' }, prefix: '/api' },
    // Anything but a plain path is ignored, since the prefix ends up in headers and the Scalar page.
    { headers: { 'X-Forwarded-Prefix': '/api"><script>' }, prefix: '' },
  ];
  for (const { headers, prefix } of cases) {
    const created = await fetch(`${baseUrl}/carts`, { method: 'POST', headers });
    const cart = await created.json();
    await deleteCart(cart.id);
    assert.equal(created.headers.get('location'), `${prefix}/carts/${cart.id}`);

    const root = await fetch(`${baseUrl}/`, { headers, redirect: 'manual' });
    assert.equal(root.headers.get('location'), `${prefix}/scalar`);

    const document = await (await fetch(`${baseUrl}/openapi.json`, { headers })).json();
    assert.deepEqual(document.servers.map((server) => server.url), [prefix || '/']);

    const page = await (await fetch(`${baseUrl}/scalar`, { headers })).text();
    assert.equal(page.match(/"servers": \[\s*\{\s*"url": "([^"]*)"/)?.[1], prefix || '/');
  }
});
