// The exceptions of the scan, .trivyignore.yaml. Trivy accepts an entry without an end date and then
// never ends it, so this check comes first. The reason is written as
//   statement: "<CRITICAL|HIGH> <TICKET>: <reason>"
import { existsSync, readFileSync } from 'node:fs';
import { main, refuse, yaml } from './lib.mjs';

export const FILE = '.trivyignore.yaml';
const LIMIT_DAYS = { CRITICAL: 30, HIGH: 90 };
const KEYS = new Set(['id', 'paths', 'purls', 'expired_at', 'statement']);
const STATEMENT = /^(CRITICAL|HIGH) ([A-Z][A-Z0-9]*-\d+): (\S.{9,})$/s;

const day = (text) => {
  const d = /^\d{4}-\d{2}-\d{2}$/.test(text ?? '') ? new Date(`${text}T00:00:00Z`) : null;
  return d && !Number.isNaN(+d) && d.toISOString().startsWith(text) ? d : null;
};
export const today = () => process.env.TODAY || new Date().toISOString().slice(0, 10);
export const statedSeverity = (e) => STATEMENT.exec(e.statement ?? '')?.[1];
export const readExceptions = () => (existsSync(FILE) ? readFileSync(FILE, 'utf8') : '');

export function checkExceptions(text, now) {
  const file = yaml(text) ?? {};
  if (Array.isArray(file) || typeof file !== 'object') return ['the file is not a map'];
  const errors = Object.keys(file).filter((k) => k !== 'vulnerabilities').map((k) => `${k}: only vulnerabilities may have exceptions`);
  if (/^[\s-]*["']?expired_at["']?:\s*["']/m.test(text)) errors.push('expired_at: write the date without quotes, Trivy stops on a quoted one');
  for (const e of file.vulnerabilities ?? []) {
    const say = (what) => errors.push(`${e.id ?? 'an entry without id'}: ${what}`);
    for (const k of Object.keys(e)) if (!KEYS.has(k)) say(`unknown key ${k}`);
    if (!/^[A-Z]+-[\w-]+$/.test(e.id ?? '')) say('no id of a flaw');
    const severity = statedSeverity(e);
    if (!severity) say('the statement has to hold severity, ticket and reason: "HIGH SHOP-1: why"');
    const end = day(e.expired_at);
    if (!end) { say('no valid end date (expired_at: yyyy-mm-dd)'); continue; }
    const left = (end - day(now)) / 86_400_000;
    if (left <= 0) say(`expired on ${e.expired_at}`);
    else if (severity && left > LIMIT_DAYS[severity]) say(`ends in ${left} days, at most ${LIMIT_DAYS[severity]} days for ${severity}`);
  }
  return errors;
}

await main(import.meta.url, () => {
  const errors = checkExceptions(readExceptions(), today());
  if (errors.length) refuse(`exceptions of the scan:\n  ${errors.join('\n  ')}`);
  console.log('exceptions: all have a date, a reason and a ticket');
});
