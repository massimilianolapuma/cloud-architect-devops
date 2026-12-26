import { test } from 'node:test';
import assert from 'node:assert/strict';
import { schemasOf, strict } from './crd-schemas.mjs';

const crd = {
  apiVersion: 'apiextensions.k8s.io/v1',
  kind: 'CustomResourceDefinition',
  spec: {
    group: 'example.io',
    names: { kind: 'Widget' },
    versions: [
      {
        name: 'v1',
        served: true,
        schema: {
          openAPIV3Schema: {
            type: 'object',
            properties: {
              spec: {
                type: 'object',
                properties: { size: { type: 'integer' }, extra: { type: 'object', 'x-kubernetes-preserve-unknown-fields': true } },
              },
            },
          },
        },
      },
      { name: 'v1beta1', served: false, schema: { openAPIV3Schema: { type: 'object' } } },
    ],
  },
};

test('one schema per served version, named as kubeconform looks it up', () => {
  const out = schemasOf(crd);
  assert.deepEqual(out.map((s) => s.path), ['example.io/widget_v1.json']);
});

test('objects with properties refuse unknown fields', () => {
  const [{ schema }] = schemasOf(crd);
  assert.equal(schema.additionalProperties, false);
  assert.equal(schema.properties.spec.additionalProperties, false);
});

test('objects that preserve unknown fields stay open', () => {
  const [{ schema }] = schemasOf(crd);
  assert.equal(schema.properties.spec.properties.extra.additionalProperties, undefined);
});

test('strict leaves an explicit additionalProperties alone', () => {
  const s = strict({ type: 'object', properties: { a: { type: 'string' } }, additionalProperties: { type: 'string' } });
  assert.deepEqual(s.additionalProperties, { type: 'string' });
});

test('a field literally named "properties" is a field, not a schema keyword', () => {
  const s = strict({
    type: 'object',
    properties: { properties: { type: 'object', properties: { a: { type: 'string' } } } },
  });
  assert.equal(Object.hasOwn(s.properties, 'additionalProperties'), false);
  assert.equal(s.properties.properties.additionalProperties, false);
});

test('schemas under items and allOf are made strict too', () => {
  const s = strict({
    type: 'array',
    items: { type: 'object', properties: { a: { type: 'string' } } },
    allOf: [{ type: 'object', properties: { b: { type: 'string' } } }],
  });
  assert.equal(s.items.additionalProperties, false);
  assert.equal(s.allOf[0].additionalProperties, false);
});

test('a document that is not a CRD gives nothing', () => {
  assert.deepEqual(schemasOf({ kind: 'ConfigMap' }), []);
});
