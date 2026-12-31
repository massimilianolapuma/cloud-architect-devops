// One image, three modes (design "Planned runnable piece"):
//   service    a tenant's service: validates the token itself and compares its tenant
//   validator  the ForwardAuth contract of D2 (/verify) and the token check alone (/verify-token)
//   echo       checks nothing, answers with the headers it received
// A SAMPLE that shows the mechanism, not the platform's validator.
import { createServer, type IncomingMessage, type Server } from 'node:http';
import type { JWTVerifyGetKey } from 'jose';
import { tenantOfHost } from './host.ts';
import { checkToken } from './token.ts';

export interface AppOptions {
  mode: 'service' | 'validator' | 'echo';
  issuer: string;
  audience: string;
  keys: JWTVerifyGetKey;
  /** Mode service: the one tenant this instance serves. */
  tenantId: string;
  /** Mode validator: tenant hosts are one label under it. */
  baseDomain: string;
  /** True once the issuer's keys are loaded. */
  ready: () => Promise<boolean>;
  log: (entry: Record<string, unknown>) => void;
}

interface Answer {
  status: number;
  headers?: Record<string, string>;
  body: Record<string, unknown>;
  /** Logged, not sent to the client. */
  reason?: string;
}

export function createApp(options: AppOptions): Server {
  const answerer = { service, validator, echo }[options.mode];
  return createServer(async (req, res) => {
    const path = new URL(req.url ?? '/', 'http://local').pathname;
    let answer: Answer;
    if (path === '/livez') answer = { status: 200, body: { live: true } };
    else if (path === '/readyz') {
      const ready = await options.ready().catch(() => false);
      answer = { status: ready ? 200 : 503, body: { ready } };
    } else {
      answer = await answerer(req, path, options)
        .catch((): Answer => ({ status: 500, body: { error: 'internal error' }, reason: 'internal error' }));
      options.log({
        mode: options.mode, path, status: answer.status, host: req.headers.host,
        forwardedHost: req.headers['x-forwarded-host'], reason: answer.reason,
      });
    }
    res.writeHead(answer.status, { 'content-type': 'application/json', ...answer.headers });
    res.end(JSON.stringify(answer.body));
  });
}

function refuse(by: 'service' | 'validator', status: number, reason: string): Answer {
  const error = status === 401 ? 'unauthorized' : status === 403 ? 'forbidden' : 'unavailable';
  return { status, headers: { 'x-refused-by': by }, body: { error }, reason };
}

async function service(req: IncomingMessage, _path: string, options: AppOptions): Promise<Answer> {
  const token = await checkToken(req.headers.authorization, options);
  if (!token.ok) return refuse('service', token.status, token.reason);
  if (token.tenant === undefined) return refuse('service', 403, 'no tenant claim');
  if (token.tenant !== options.tenantId) return refuse('service', 403, 'the token is for another tenant');
  // X-Tenant-Id is shown, never used to authorise (D11).
  return { status: 200, body: { tenant: token.tenant, sub: token.claims.sub, xTenantId: req.headers['x-tenant-id'] ?? null } };
}

async function validator(req: IncomingMessage, path: string, options: AppOptions): Promise<Answer> {
  if (path !== '/verify' && path !== '/verify-token') return { ...refuse('validator', 404, 'unknown path'), body: { error: 'not found' } };
  const token = await checkToken(req.headers.authorization, options);
  if (!token.ok) return refuse('validator', token.status, token.reason);
  if (path === '/verify-token') return { status: 200, body: { valid: true } };
  if (token.tenant === undefined) return refuse('validator', 403, 'no tenant claim');
  const forwarded = req.headers['x-forwarded-host'];
  const tenant = tenantOfHost(typeof forwarded === 'string' ? forwarded : undefined, options.baseDomain);
  if (tenant === undefined) return refuse('validator', 403, 'the host names no tenant');
  if (token.tenant !== tenant) return refuse('validator', 403, 'the token is for another tenant');
  return { status: 200, headers: { 'x-tenant-id': tenant }, body: { valid: true } };
}

async function echo(req: IncomingMessage): Promise<Answer> {
  const headers = { ...req.headers };
  if (headers.authorization !== undefined) headers.authorization = '(present, not repeated)';
  return { status: 200, body: { headers } };
}
