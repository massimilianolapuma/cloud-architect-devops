// Prints how many cases there are and the SHA-256 of the verdicts that the model of the design gives to
// every combination of voices, in the order of JudgementTests.EveryCombination. Not run by the tests:
//   node model-verdicts.mjs <path of model.mjs of .work/platform-recovery/model>
import { createHash } from 'node:crypto';
import { pathToFileURL } from 'node:url';
const { compare, FIELDS, I, FINAL } = await import(pathToFileURL(process.argv[2]));
const pairs = (levels) => [[0, 0], ...[1, 2].flatMap((g) => levels.map((l) => [l, g]))];
// State, generation, held mark, who suspended (2: an approved offboarding).
const rows = [...pairs([1, 2, 3, 4]).map((p) => [...p, 0, p[0] === 2 ? 1 : 0]), [2, 1, 1, 0], [2, 2, 1, 0], [2, 1, 0, 2], [2, 2, 0, 2]];
// State, generation, whether the list says that a purge waits.
const lists = [...pairs([1, 2, 3, 4]).map((p) => [...p, 0]), [2, 1, 1], [2, 2, 1]];
const h = createHash('sha256');
let n = 0;
for (const lost of [0, 1]) for (const [rst, rg, held, rev] of rows) for (const [fl, fg] of pairs([1, 2, 3])) for (const off of [0, 1, 2])
  for (const [lst, lg, lw] of lists) for (const [cl, cg] of lost ? [[0, 0]] : pairs([1, 2, 3]))
    for (const nc of [0, 5, 6, 9, 10]) for (const dec of [0, 1, 2]) {
      const s = new Array(FIELDS.length).fill(0);
      s[I.Rst] = rst; s[I.Rg] = rg; s[I.Rheld] = held; s[I.Rev] = rev; s[I.Fl] = fl; s[I.Fg] = fg; s[I.Off] = off;
      s[I.lT] = lst ? 1 : 0; s[I.lst] = lst; s[I.lg] = lg; s[I.lw] = lw; s[I.Cl] = cl; s[I.Cg] = cg; s[I.nc] = nc; s[I.dec] = dec;
      const c = compare(s, FINAL, { stamp: lost });
      h.update(`${c.v},${c.g};`); n++;
    }
console.log(n, h.digest('hex'));
