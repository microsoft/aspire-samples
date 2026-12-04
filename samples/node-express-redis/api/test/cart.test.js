import assert from 'node:assert/strict';
import { once } from 'node:events';
import { after, before, test } from 'node:test';

assert.ok(process.env.TEST_REDIS_URL, 'Set TEST_REDIS_URL to a dedicated, disposable Redis instance. Tests create carts and orders.');
process.env.REDIS_URI = process.env.TEST_REDIS_URL;
process.env.PORT = '0';

const { server } = await import('../index.js');
const {
  addItem, checkout, createCart, deleteCart, expireSoon, getCart, redis, removeItem, setItemQuantity,
} = await import('../carts.js');
const { PRODUCTS } = await import('../catalog.js');
const { ProblemError } = await import('../problems.js');
const product = PRODUCTS[0];
const expiryIndex = 'contoso-coffee:carts:expiry';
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
