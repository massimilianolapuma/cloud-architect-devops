import { test } from 'node:test';
import assert from 'node:assert/strict';
import { parseMemory, splitDocs, workloadsOf, summarize } from './chart-memory.mjs';

const MI = 1024 * 1024;

test('parseMemory reads binary, decimal and plain quantities', () => {
  assert.equal(parseMemory('512Mi'), 512 * MI);
  assert.equal(parseMemory('1Gi'), 1024 * MI);
  assert.equal(parseMemory('1.5Gi'), 1536 * MI);
  assert.equal(parseMemory('64Ki'), 64 * 1024);
  assert.equal(parseMemory('1G'), 1e9);
  assert.equal(parseMemory('100M'), 1e8);
  assert.equal(parseMemory('128974848'), 128974848);
  assert.equal(parseMemory(268435456), 268435456);
});

test('parseMemory rejects what is not a quantity', () => {
  assert.throws(() => parseMemory('lots'), /not a memory quantity/);
  assert.throws(() => parseMemory(''), /not a memory quantity/);
});

test('splitDocs parses every document and drops empty ones', () => {
  const docs = splitDocs('---\n# Source: a\nkind: A\n---\n\n---\nkind: B\nmetadata:\n  name: b\n');
  assert.deepEqual(docs.map((d) => d.kind), ['A', 'B']);
});

const deployment = (containers, replicas) => ({
  kind: 'Deployment',
  metadata: { name: 'web', namespace: 'ns' },
  spec: { ...(replicas === undefined ? {} : { replicas }), template: { spec: { containers } } },
});
const c = (name, req, lim = req) => ({
  name,
  resources: { requests: { cpu: '10m', memory: req }, limits: { cpu: '100m', memory: lim } },
});

test('a Deployment counts its containers times its replicas', () => {
  const [w] = workloadsOf(deployment([c('a', '64Mi'), c('b', '32Mi')], 2));
  assert.equal(w.memoryRequest, 192 * MI);
  assert.equal(w.replicas, 2);
});

test('a Deployment without replicas counts one', () => {
  const [w] = workloadsOf(deployment([c('a', '64Mi')]));
  assert.equal(w.memoryRequest, 64 * MI);
});

test('an init container counts only when it is larger than the containers', () => {
  const doc = deployment([c('a', '64Mi')]);
  doc.spec.template.spec.initContainers = [c('init', '256Mi')];
  assert.equal(workloadsOf(doc)[0].memoryRequest, 256 * MI);
  doc.spec.template.spec.initContainers = [c('init', '16Mi')];
  assert.equal(workloadsOf(doc)[0].memoryRequest, 64 * MI);
});

test('a Job counts its pod template', () => {
  const doc = { kind: 'Job', metadata: { name: 'j' }, spec: { template: { spec: { containers: [c('a', '96Mi')] } } } };
  assert.equal(workloadsOf(doc)[0].memoryRequest, 96 * MI);
});

test('a CloudNativePG Cluster counts its resources times its instances', () => {
  const doc = {
    apiVersion: 'postgresql.cnpg.io/v1',
    kind: 'Cluster',
    metadata: { name: 'pg' },
    spec: { instances: 2, resources: { requests: { cpu: '100m', memory: '256Mi' }, limits: { cpu: '1', memory: '256Mi' } } },
  };
  const [w] = workloadsOf(doc);
  assert.equal(w.memoryRequest, 512 * MI);
  assert.deepEqual(w.missing, []);
});

test('objects that run nothing are not workloads', () => {
  assert.deepEqual(workloadsOf({ kind: 'ConfigMap', metadata: { name: 'x' } }), []);
});

test('a container without a memory or cpu request or limit is reported missing', () => {
  const [w] = workloadsOf(deployment([{ name: 'a', resources: { requests: { memory: '64Mi' } } }]));
  assert.deepEqual(w.missing, ['a: requests.cpu', 'a: limits.cpu', 'a: limits.memory']);
});

test('summarize adds every workload and lists what is missing', () => {
  const text = [
    'kind: Deployment\nmetadata:\n  name: one\nspec:\n  template:\n    spec:\n      containers:\n'
      + '        - name: a\n          resources:\n            requests: {cpu: 10m, memory: 64Mi}\n            limits: {cpu: 50m, memory: 64Mi}\n',
    'kind: Job\nmetadata:\n  name: two\nspec:\n  template:\n    spec:\n      containers:\n        - name: b\n',
  ].join('---\n');
  const s = summarize(text);
  assert.equal(s.total, 64 * MI);
  assert.equal(s.workloads.length, 2);
  assert.deepEqual(s.missing, ['Job/two b: requests.cpu', 'Job/two b: requests.memory', 'Job/two b: limits.cpu', 'Job/two b: limits.memory']);
});
