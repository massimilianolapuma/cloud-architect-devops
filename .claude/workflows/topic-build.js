export const meta = {
  name: 'topic-build',
  description: 'Build an approved guideline topic: English chapter, diagrams and runnable piece, verify, adversarial review, one fix round, Italian translation, final verify',
  whenToUse: 'Second half of a guideline topic, only after the user approved the design from topic-design and it was copied to docs/designs/<section>/<topic>.md. args: { topic: "<section>/<topic>", title }. Optional: built: { task, files } when the runnable piece exists and has run already.',
  phases: [
    { title: 'Plan', detail: 'read the approved design: chapter path, ADR path, runnable piece' },
    { title: 'Build', detail: 'impl-builder first, then architect-author (chapter) and diagrammer in parallel' },
    { title: 'Verify', detail: 'verifier, pre-translation: every gate except i18n:check' },
    { title: 'Review', detail: 'adversarial-reviewer, never sees design.md' },
    { title: 'Fix', detail: 'architect-author resolves blocker and major findings, one round; diagrammer applies what they need in diagram and flow files' },
    { title: 'Translate', detail: 'translator writes the Italian chapter and ADR' },
    { title: 'Final verify', detail: 'verifier runs every gate' },
  ],
}

// Agents: plan 1 + build 3 (2 when the runnable piece is none) + verify 1 + review 1
// + fix 1 (skipped when nothing to fix) + fix diagrams 1 (only when a finding needs a change in a
// diagram or flow file) + translate 1 + final verify 1 = at most 10.
// Result: { verify, openFindings, followUps, files }. followUps are not failures: they are what the
// controller and the user still have to look at (departures from the approved design, changes nobody
// in the chain could make, problems the translator saw in the English files).
// Nothing is committed here: the controller reviews the returned files and commits them.

// Models are set per call as well as in .claude/agents/<name>.md (keep the two equal): a run on
// 2026-11-14 showed workflow agents on the session model after the agent files were changed mid-session.
// architect-author and adversarial-reviewer set none, so they run on the session model.
const TOPIC_RE = /^[a-z0-9-]+\/[a-z0-9-]+$/
const nonEmpty = (v) => typeof v === 'string' && v.trim() !== ''
const a = args || {}
const badArgs = []
if (!nonEmpty(a.topic) || !TOPIC_RE.test(a.topic)) badArgs.push('topic must match <section>/<topic> (lowercase letters, digits, hyphens), e.g. "00-foundations/docs-as-code"')
if (!nonEmpty(a.title)) badArgs.push('title must be a non-empty string')
if (a.built !== undefined && !(a.built && nonEmpty(a.built.task) && Array.isArray(a.built.files) && a.built.files.length && a.built.files.every(nonEmpty))) badArgs.push('built must be { task, files } with the task that ran and the files of the piece')
if (badArgs.length) throw new Error(`topic-build: invalid args: ${badArgs.join('; ')}`)

const topic = a.topic
const [section, t] = topic.split('/')
const work = `.work/${t}`
// The approved design, in the repository. The draft of topic-design stays in .work/ and is not read here.
const designPath = `docs/designs/${topic}.md`
const reviewPath = `${work}/review.md`
const researchPaths = ['azure', 'gcp', 'onprem'].map((lane) => `${work}/research-${lane}.md`)
const NO_COMMIT = 'Do not commit: leave your changes uncommitted for the controller to review.'

// Agents may return absolute paths. The script has no cwd, so a path is made repo-relative
// on the string alone: cut everything before the first top-level entry of this repo. The
// prefix cut the first time is the repo root; later absolute paths must start with it.
// Returns null for a path with a '..' segment or one that cannot be normalised.
const TOP_DIRS = ['.work', 'website', 'diagrams', 'reference', 'templates', 'tools', '.claude', 'docs']
const TOP_FILES = ['Taskfile.yml', 'CLAUDE.md', 'README.md', 'package.json', 'pnpm-lock.yaml', 'pnpm-workspace.yaml', '.gitignore']
let repoRoot = null
function repoPath(p) {
  if (typeof p !== 'string') return null
  const s = p.trim().replace(/^(\.\/)+/, '')
  if (!s || s.split('/').includes('..')) return null
  if (!s.startsWith('/')) return s
  if (repoRoot) return s.startsWith(repoRoot) && s.length > repoRoot.length ? s.slice(repoRoot.length) : null
  const segs = s.split('/')
  const i = segs.findIndex((x, k) => k > 0 && (k < segs.length - 1 ? TOP_DIRS.includes(x) : TOP_FILES.includes(x)))
  if (i < 0) return null
  repoRoot = `${segs.slice(0, i).join('/')}/`
  return segs.slice(i).join('/')
}
const pathProblem = (raw, expected) => (repoPath(raw) === null
  ? `returned "${raw}", which is not a path inside the repo`
  : `wrote ${repoPath(raw)}, expected ${expected}`)

const strings = { type: 'array', items: { type: 'string' } }

const PLAN_SCHEMA = {
  type: 'object',
  properties: {
    missing: { ...strings, description: 'every listed path that does not exist' },
    approved: { type: 'boolean', description: 'true only if the line under the title says "Status: approved by the user on" and a date' },
    chapterPath: { type: 'string', description: 'the "Chapter file:" path in design.md, exactly as written' },
    adrPath: { type: 'string', description: 'the ADR path in the "Draft ADR" section of design.md' },
    runnablePiece: { type: 'string', description: '"none" if "Planned runnable piece" says none; otherwise the reference/<area>/<piece>/ path it names' },
  },
  required: ['missing', 'approved', 'chapterPath', 'adrPath', 'runnablePiece'],
}

const CHAPTER_SCHEMA = {
  type: 'object',
  properties: {
    files: { ...strings, description: 'every file you created or changed' },
    gateOutput: { type: 'string', description: 'output of the gates your skills require' },
  },
  required: ['files', 'gateOutput'],
}

const DIAGRAM_SCHEMA = {
  type: 'object',
  properties: {
    files: { ...strings, description: 'every file you created or changed' },
    embedsNotInserted: { ...strings, description: 'embed lines you could not insert (chapter missing or flow needs .mdx), exactly as they must appear' },
    gateOutput: { type: 'string' },
  },
  required: ['files', 'embedsNotInserted', 'gateOutput'],
}

const IMPL_SCHEMA = {
  type: 'object',
  properties: {
    status: { type: 'string', enum: ['done', 'not exercised live', 'none', 'failed'] },
    task: { type: 'string', description: 'the ref:<piece> task name, or "" if none' },
    files: { ...strings, description: 'every file you created or changed' },
    output: { type: 'string', description: 'raw output of task ref:<piece>, or the reason it did not run' },
  },
  required: ['status', 'task', 'files', 'output'],
}

const VERIFY_SCHEMA = {
  type: 'object',
  properties: {
    verdict: { type: 'string', enum: ['PASS', 'FAIL'] },
    gates: {
      type: 'array',
      items: {
        type: 'object',
        properties: { gate: { type: 'string' }, exit: { type: 'integer' }, resultLine: { type: 'string' } },
        required: ['gate', 'exit', 'resultLine'],
      },
      description: 'one entry per gate you ran',
    },
    report: { type: 'string', description: 'your complete reply in the exact shape your instructions define, including the raw output of failing gates' },
  },
  required: ['verdict', 'gates', 'report'],
}

const REVIEW_SCHEMA = {
  type: 'object',
  properties: {
    reviewPath: { type: 'string' },
    findings: {
      type: 'array',
      items: {
        type: 'object',
        properties: {
          id: { type: 'string', description: 'R1, R2, ...' },
          severity: { type: 'string', enum: ['blocker', 'major', 'minor'] },
          summary: { type: 'string', description: 'one line: where and what is wrong' },
        },
        required: ['id', 'severity', 'summary'],
      },
    },
  },
  required: ['reviewPath', 'findings'],
}

const FIX_SCHEMA = {
  type: 'object',
  properties: {
    responses: {
      type: 'array',
      items: {
        type: 'object',
        properties: {
          id: { type: 'string' },
          resolution: {
            type: 'string',
            enum: ['fixed', 'partial', 'rejected'],
            description: 'fixed only if nothing of the finding is left in any file; partial if any part is left, including a part in a file you may not edit',
          },
          note: { type: 'string', description: 'what changed; for partial, what is left and where; for rejected, the reason and evidence' },
        },
        required: ['id', 'resolution', 'note'],
      },
      description: 'one entry per blocker and major finding, and one per minor finding you chose to fix, as in your Author response',
    },
    gateFailuresNotFixed: { ...strings, description: 'failing gates from the verifier output you could not fix, with the reason' },
    otherFiles: {
      ...strings,
      description: 'changes a finding still needs in files you may not edit (diagram sources, flow JSON, reference/). One entry per change, in this shape: "<repo-relative file path>: <finding id>: <exactly what must change, with the wording to use>"',
    },
    forUser: { ...strings, description: 'every change you made that departs from the approved design.md, and every decision only the user can take; empty if none' },
    files: { ...strings, description: 'every file you changed' },
    gateOutput: { type: 'string' },
  },
  required: ['responses', 'gateFailuresNotFixed', 'otherFiles', 'forUser', 'files', 'gateOutput'],
}

const TRANSLATE_SCHEMA = {
  type: 'object',
  properties: {
    files: { ...strings, description: 'every Italian file written' },
    stamped: strings,
    englishIssues: { ...strings, description: 'problems you noticed in the English files and did not change' },
    gateOutput: { type: 'string' },
  },
  required: ['files', 'stamped', 'englishIssues', 'gateOutput'],
}

// Collected deliverables (paths under .work/ are git-ignored and not listed).
// Lines that make the result 'fail' whatever the final verifier says.
const stepFailures = []
const files = new Set()
const addFiles = (step, list) => {
  for (const raw of list || []) {
    const f = repoPath(raw)
    if (f === null) stepFailures.push(`${step}: returned file "${raw}", which is not a path inside the repo`)
    else if (!f.startsWith('.work/')) files.add(f)
  }
}
const followUps = []
const finish = (verify, openFindings) => ({ verify, openFindings, followUps, files: [...files].sort() })

// A verifier result counts as PASS only if it says PASS and every gate it ran exited 0.
const failingGates = (v) => v.gates.filter((g) => g.exit !== 0)
const passed = (v) => v.verdict === 'PASS' && v.gates.length > 0 && failingGates(v).length === 0

// ---------------------------------------------------------------------------
phase('Plan')
// The workflow cannot read files, so one cheap read-only step extracts the facts it branches on.
const plan = await agent(
  `Read ${designPath} and report from it, without changing anything and without running any command (use only Read, Glob and Grep). ` +
  `Also check that these exist and list in "missing" any that does not: ${designPath}, ${researchPaths.join(', ')}, and the ADR path design.md names.`,
  { label: 'read design', phase: 'Plan', schema: PLAN_SCHEMA, effort: 'low', model: 'sonnet' },
)
if (!plan) throw new Error('topic-build: could not read design.md; nothing built.')
if (plan.missing.length) throw new Error(`topic-build: missing inputs, run topic-design first, and copy the design once the user approves it: ${plan.missing.join(', ')}`)
if (!plan.approved) throw new Error(`topic-build: ${designPath} does not say "Status: approved by the user on <date>"; nothing built.`)
const chapterRe = new RegExp(`^website/docs/${section}/${t}\\.mdx?$`)
const chapterPath = repoPath(plan.chapterPath)
if (!chapterPath || !chapterRe.test(chapterPath)) {
  throw new Error(`topic-build: design.md "Chapter file" is "${plan.chapterPath}", expected website/docs/${section}/${t}.md or .mdx`)
}
const adrPath = repoPath(plan.adrPath)
if (!adrPath || !/^website\/docs\/adr\/\d{4}-[a-z0-9-]+\.md$/.test(adrPath)) {
  throw new Error(`topic-build: design.md names ADR "${plan.adrPath}", expected website/docs/adr/NNNN-kebab-title.md`)
}
const runnable = !/^none\b/i.test(plan.runnablePiece.trim())
log(`chapter ${chapterPath}, ADR ${adrPath}, runnable piece: ${runnable ? plan.runnablePiece : 'none (impl-builder skipped)'}`)

// ---------------------------------------------------------------------------
phase('Build')
// The runnable piece comes first (user decision, 2026-12-22). When the three ran in parallel, the
// chapter and the diagrams of tenant-releases and identity-routing said that nothing had been run
// while the proof was passing. The result is handed over as facts; RESULTS.md is the record.
// A piece that was built and run before (args.built) is not built again: its proof can take hours and
// can delete the profile. Its RESULTS.md is the record, as for a piece built here.
const impl = runnable && a.built
  ? { status: 'done', task: a.built.task, files: a.built.files, output: 'built and run before this workflow' }
  : runnable
  ? await agent(
    `topic: ${topic}\n\n${NO_COMMIT}`,
    { agentType: 'impl-builder', model: 'opus', label: 'runnable piece', phase: 'Build', schema: IMPL_SCHEMA },
  )
  : null
let proof = 'Runnable piece: none, by design.'
if (runnable && !impl) proof = 'Runnable piece: the impl-builder did not complete. State nothing about a run; treat the piece as not exercised.'
else if (impl) {
  proof = `Runnable piece: built before you started. Status: ${impl.status}. Task: ${impl.task || 'none'}. ` +
    `Files: ${impl.files.join(', ')}. Read its RESULTS.md, if there is one, before you state what ran: ` +
    'say as proven only what it records, and as not exercised everything else.'
}
const [chapter, diagrams] = await parallel([
  () => agent(
    `mode: chapter\ntopic: ${topic}\ntitle: ${a.title}\nchapter file: ${chapterPath}\nADR: ${adrPath}\n${proof}\n\n${NO_COMMIT}`,
    { agentType: 'architect-author', label: 'chapter', phase: 'Build', schema: CHAPTER_SCHEMA },
  ),
  () => agent(
    `topic: ${topic}\nchapter file: ${chapterPath}\n${proof}\n\n${NO_COMMIT}`,
    { agentType: 'diagrammer', model: 'opus', label: 'diagrams', phase: 'Build', schema: DIAGRAM_SCHEMA },
  ),
])

if (!diagrams) stepFailures.push('build: diagrammer did not complete')
else addFiles('build: diagrammer', diagrams.files)
if (runnable) {
  if (!impl) stepFailures.push('build: impl-builder did not complete')
  else {
    addFiles('build: impl-builder', impl.files)
    if (impl.status === 'failed') stepFailures.push(`build: impl-builder failed: ${impl.output.split('\n')[0]}`)
    else log(`runnable piece: ${impl.status}${impl.task ? ` (task ${impl.task})` : ''}`)
  }
}
if (!chapter) {
  return finish('fail', [...stepFailures, 'build: architect-author (chapter) did not complete; nothing to review'])
}
addFiles('build: architect-author', [chapterPath, adrPath, ...chapter.files])

// ---------------------------------------------------------------------------
phase('Verify')
// Italian files do not exist yet, so i18n:check is excluded by design; the final verify runs it.
const firstVerify = await agent(
  `Mode: pre-translation. Run every gate except task i18n:check. List in "gates" only the gates you ran: leave task i18n:check out.`,
  { agentType: 'verifier', model: 'haiku', label: 'verify (pre-translation)', phase: 'Verify', schema: VERIFY_SCHEMA },
)
// A verifier may still list the gate it was told not to run (seen on 2026-12-04: exit -1, "not run"),
// which made a PASS count as a failure. Whatever it reports for i18n:check is ignored here.
if (firstVerify) firstVerify.gates = firstVerify.gates.filter((g) => !/i18n:check/.test(g.gate))
const firstPassed = !!firstVerify && passed(firstVerify)
if (!firstVerify) log('pre-translation verify did not complete; continuing to review')
else log(`pre-translation verify: ${firstPassed ? 'PASS' : `FAIL (${failingGates(firstVerify).map((g) => g.gate).join(', ') || 'verdict FAIL'})`}`)

// ---------------------------------------------------------------------------
phase('Review')
// Isolation: only the topic, the chapter, the ADR and the research files. No design.md, no author text.
const review = await agent(
  `mode: build-review\ntopic: ${topic}\nchapter: ${chapterPath}\nADR: ${adrPath}\nresearch files: ${researchPaths.join(', ')}`,
  { agentType: 'adversarial-reviewer', label: 'review', phase: 'Review', schema: REVIEW_SCHEMA },
)
if (!review) {
  return finish('fail', [...stepFailures, 'review: adversarial-reviewer did not complete; nothing was fixed, translated or finally verified'])
}
if (repoPath(review.reviewPath) !== reviewPath) stepFailures.push(`review: ${pathProblem(review.reviewPath, reviewPath)}`)
const reviewGot = repoPath(review.reviewPath) || review.reviewPath
const toFix = review.findings.filter((f) => f.severity === 'blocker' || f.severity === 'major')
log(`review: ${review.findings.length} findings, ${toFix.length} blocker/major`)

// ---------------------------------------------------------------------------
phase('Fix')
// An otherFiles entry is "<path>: <finding id>: <change>". The path may come back absolute.
const isDiagramChange = (c) => /^(diagrams|website\/src\/data\/flows|website\/static\/diagrams)\//.test(repoPath(c.split(':')[0].replace(/[`"']/g, '')) || '')
const idsIn = (c) => c.match(/\bR\d+\b/g) || []
const diagramFixedIds = new Set()
const leftOpenIds = new Set()
let fix = null
const pendingEmbeds = diagrams ? diagrams.embedsNotInserted : []
const needsFix = toFix.length > 0 || !firstPassed || pendingEmbeds.length > 0
if (needsFix) {
  const verifierInput = !firstVerify
    ? 'The pre-translation verifier did not complete: there is no gate output.'
    : firstPassed
      ? 'The pre-translation verifier passed every gate it ran.'
      : 'The pre-translation verifier (every gate except task i18n:check) failed. Fix the failures in files you may edit ' +
        `and list the others in gateFailuresNotFixed. Its raw output:\n\n${firstVerify.report}`
  const extra = []
  if (pendingEmbeds.length) {
    extra.push(`The diagrammer could not insert these embed lines; make sure each is in the chapter:\n${pendingEmbeds.join('\n')}`)
  }
  // The findings are named in the prompt, before the verifier output: on 2026-12-09 a fix agent
  // that received a failing gate and only the path of the review addressed the gate and no finding.
  const findingsInput = toFix.length
    ? `Resolve every blocker and major finding of the review: ${toFix.map((f) => f.id).join(', ')}. ` +
      'This holds whatever the verifier says below; write the Author response in the review file.'
    : 'The review has no blocker or major finding.'
  fix = await agent(
    `mode: fix\ntopic: ${topic}\ntitle: ${a.title}\nchapter: ${chapterPath}\nADR: ${adrPath}\nreview: ${reviewGot}\n\n` +
    `${findingsInput}\n\n${verifierInput}` +
    `${extra.length ? `\n\n${extra.join('\n\n')}` : ''}\n\n${NO_COMMIT}`,
    { agentType: 'architect-author', label: 'fix', phase: 'Fix', schema: FIX_SCHEMA },
  )
  if (!fix) {
    return finish('fail', [...stepFailures, ...toFix.map((f) => `${f.id} (${f.severity}): ${f.summary} — not addressed: fix step did not complete`)])
  }
  addFiles('fix: architect-author', fix.files)
  fix.gateFailuresNotFixed.forEach((g) => log(`fix: gate failure not fixed: ${g}`))
  fix.forUser.forEach((u) => followUps.push(`for the user: ${u}`))

  // The author may not edit diagram or flow files. What a finding needs there goes to the diagrammer;
  // what it needs anywhere else (reference/, tools) stays open as a follow-up.
  const forDiagrammer = fix.otherFiles.filter(isDiagramChange)
  fix.otherFiles.filter((c) => !isDiagramChange(c)).forEach((c) => {
    idsIn(c).forEach((id) => leftOpenIds.add(id))
    followUps.push(`not applied, no agent in this workflow edits that file: ${c}`)
  })
  if (forDiagrammer.length) {
    const diagramFix = await agent(
      `mode: fix\ntopic: ${topic}\nchapter file: ${chapterPath}\n\n` +
      `The review of the chapter needs these changes in diagram or flow files. Make exactly these changes and no other:\n` +
      `${forDiagrammer.map((c) => `- ${c}`).join('\n')}\n\n${NO_COMMIT}`,
      { agentType: 'diagrammer', model: 'opus', label: 'fix diagrams', phase: 'Fix', schema: DIAGRAM_SCHEMA },
    )
    if (diagramFix) {
      addFiles('fix: diagrammer', diagramFix.files)
      forDiagrammer.forEach((c) => idsIn(c).forEach((id) => diagramFixedIds.add(id)))
      log(`fix: diagrammer applied ${forDiagrammer.length} change(s) in diagram or flow files`)
    } else {
      stepFailures.push('fix: diagrammer did not complete; changes in diagram or flow files not applied')
      forDiagrammer.forEach((c) => {
        idsIn(c).forEach((id) => leftOpenIds.add(id))
        followUps.push(`not applied, diagrammer did not complete: ${c}`)
      })
    }
  }
} else {
  log('fix skipped: no blocker or major finding, no pending diagram embed, and the pre-translation verify passed')
}

// Findings that stay open after the single fix round. A finding counts as resolved if the author's
// response marks it fixed, or marks it partial and the diagrammer applied everything that was left.
// A minor finding with no response was outside the fix round. The reasons are in review.md "Author response".
const responseById = new Map(((fix && fix.responses) || []).map((r) => [r.id, r]))
const openFindings = []
let openBlockers = 0
for (const f of review.findings) {
  const r = responseById.get(f.id)
  if (r && r.resolution === 'fixed') continue
  if (r && r.resolution === 'partial' && diagramFixedIds.has(f.id) && !leftOpenIds.has(f.id)) continue
  if (!r && f.severity === 'minor') {
    openFindings.push(`${f.id} (minor): ${f.summary} — not in fix scope`)
    continue
  }
  if (f.severity === 'blocker') openBlockers++
  openFindings.push(`${f.id} (${f.severity}): ${f.summary} — ${r ? `${r.resolution}: ${r.note}` : 'not addressed'}`)
}

// ---------------------------------------------------------------------------
phase('Translate')
const translation = await agent(
  `Translate these English files:\n${chapterPath}\n${adrPath}\n\n${NO_COMMIT}`,
  { agentType: 'translator', model: 'sonnet', label: 'translate', phase: 'Translate', schema: TRANSLATE_SCHEMA },
)
if (!translation) {
  return finish('fail', [...stepFailures, ...openFindings, 'translate: translator did not complete; final verify not run'])
}
addFiles('translate: translator', translation.files)
translation.englishIssues.forEach((i) => followUps.push(`translator noted in the English files: ${i}`))

// ---------------------------------------------------------------------------
phase('Final verify')
const finalVerify = await agent(
  'Run every gate. All steps, including the translation, have run.',
  { agentType: 'verifier', model: 'haiku', label: 'final verify', phase: 'Final verify', schema: VERIFY_SCHEMA },
)
if (!finalVerify) {
  return finish('fail', [...stepFailures, ...openFindings, 'final verify: verifier did not complete'])
}
const finalPassed = passed(finalVerify)
const gateLines = failingGates(finalVerify).map((g) => `gate ${g.gate} failed (exit ${g.exit}): ${g.resultLine}`)
if (!finalPassed && !gateLines.length) gateLines.push(`final verify: ${finalVerify.verdict} without a failing gate listed; see the verifier report`)

const ok = finalPassed && openBlockers === 0 && stepFailures.length === 0
log(`final verify: ${finalPassed ? 'PASS' : 'FAIL'}; open blockers: ${openBlockers}`)
return finish(ok ? 'pass' : 'fail', [...stepFailures, ...gateLines, ...openFindings])
