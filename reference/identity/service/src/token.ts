// The token check shared by the service and the validator (design D6): signature against the
// issuer's keys, issuer, audience, expiry. The tenant is compared by the caller.
import { errors, jwtVerify, type JWTPayload, type JWTVerifyGetKey } from 'jose';

export interface TokenContract {
  issuer: string;
  audience: string;
  keys: JWTVerifyGetKey;
}

export type TokenResult =
  | { ok: true; claims: JWTPayload; tenant: string | undefined }
  | { ok: false; status: 401 | 503; reason: string };

// What is wrong with the token. Anything else (the keys cannot be fetched) is not the
// caller's fault: it is refused too, with 503.
const TOKEN_FAULTS = [
  errors.JWTExpired, errors.JWTClaimValidationFailed, errors.JWTInvalid, errors.JWSInvalid,
  errors.JWSSignatureVerificationFailed, errors.JWKSNoMatchingKey, errors.JOSEAlgNotAllowed,
  errors.JOSENotSupported,
];

export async function checkToken(authorization: string | undefined, contract: TokenContract): Promise<TokenResult> {
  const token = /^Bearer +(\S+)$/i.exec(authorization ?? '')?.[1];
  if (token === undefined) return { ok: false, status: 401, reason: 'no bearer token' };
  try {
    const { payload } = await jwtVerify(token, contract.keys, {
      issuer: contract.issuer,
      audience: contract.audience,
      algorithms: ['RS256'],
      requiredClaims: ['exp'],
    });
    const tenant = typeof payload.tenant === 'string' && payload.tenant !== '' ? payload.tenant : undefined;
    return { ok: true, claims: payload, tenant };
  } catch (error) {
    if (TOKEN_FAULTS.some((fault) => error instanceof fault)) {
      return { ok: false, status: 401, reason: describe(error as errors.JOSEError) };
    }
    return { ok: false, status: 503, reason: 'the issuer\'s keys are not available' };
  }
}

function describe(error: errors.JOSEError): string {
  const claim = error instanceof errors.JWTClaimValidationFailed || error instanceof errors.JWTExpired ? ` (${error.claim})` : '';
  return `${error.code}${claim}`;
}
