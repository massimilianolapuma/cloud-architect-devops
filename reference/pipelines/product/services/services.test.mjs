// The product's own tests: code of the product, which only Build and a pull request may run.
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const read = (path) => readFileSync(new URL(path, import.meta.url), 'utf8');
test('orders have an item and a price', () => {
  for (const o of JSON.parse(read('orders/www/orders.json'))) assert.ok(o.item && o.price > 0);
});
test('the storefront links to the orders', () => assert.match(read('storefront/www/index.html'), /href="\/orders\.json"/));
