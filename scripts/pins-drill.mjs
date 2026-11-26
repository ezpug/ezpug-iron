#!/usr/bin/env node
// `pnpm pins:drill` — a legitimate pin bump must leave every test green.
//
//   pnpm pins:drill              bump a copy of the tree, run the pin-reading suites in it
//   pnpm pins:drill --keep       …and leave the copy behind, printing where
//   pnpm pins:drill --json       one JSON report on stdout (what the guard test reads)
//
// `pnpm game:follow` bumps the homes (`HOMES` in `scripts/game-follow.mjs`)
// and *then* runs `pnpm verify` as its proof. So a test that reads a live home
// and compares it with something recorded for one version — a fixture, a sha,
// a literal row — is a follow that can never pass its own proof. On 2026-11-26
// `game-follow.test.ts` was exactly that: it derived its tree from the live
// Dockerfile and its fixtures from 1.0.378, and the hand bump to 1.0.381 turned
// verify red. Nothing had said so in the month it was true.
//
// The drill is that bump rehearsed on every verify, on a copy: every tracked
// (and untracked, not ignored) file of the working tree into a temporary
// directory, each workspace's `node_modules` linked back, the homes rewritten
// by the follow's own `planHomes` to a fictional next patch of every followable
// pin (CounterStrikeSharp, Metamod, MultiAddonManager), and then
//
// - `scripts/check-pins.mjs` in the copy: the homes still agree with each
//   other and with `docs/pins.md` (the intentional consistency check, which
//   must compare homes to homes and never to a number), and
// - Vitest in the copy over every test file that can see a pin: one that names
//   a home's path, imports `GAME_PINS`, or names a script that reads a home.
//   `*.extended.test.ts` stays out (it needs the live world; `pnpm
//   game:rehearse` derives everything from `GAME_PINS` and is its own drill).
//
// Not drilled: `dotnet build`/`dotnet test`. A fictional CounterStrikeSharp
// cannot be restored from NuGet, and that refusal is the intentional check
// (`SdkInfoTests` holds the restored assembly to the props, so it moves with a
// real bump by construction).
//
// Exit 0 green, 1 red (the report names which step and which file).
import { spawnSync } from 'node:child_process'
import {
  copyFileSync,
  existsSync,
  mkdirSync,
  mkdtempSync,
  readdirSync,
  readFileSync,
  rmSync,
  symlinkSync,
  writeFileSync,
} from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join, relative } from 'node:path'
import process from 'node:process'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { HOMES, metamodBuild, metamodVersion, planHomes, versionTriple } from './game-follow.mjs'

const repo = join(dirname(fileURLToPath(import.meta.url)), '..')

/** The env a drilled suite runs under; the guard test skips itself when it sees it. */
export const DRILL_ENV = 'EZPUG_IRON_PIN_DRILL'
/** Where test files live, relative to the repo. */
const TEST_ROOTS = ['apps', 'packages', 'scripts', 'gamemode-kit', 'gamemodes', 'hud']
/** The day a drilled row is stamped with: a constant, so the drill never reads a clock. */
const DRILL_DAY = '2000-01-01'
const SKIP_DIRS = new Set(['node_modules', 'dist', 'bin', 'obj', '.turbo', '__fixtures__'])
/** A copy's directory names the drill that made it: `ezpug-iron-pin-drill-<pid>-XXXXXX`. */
const COPY_PREFIX = 'ezpug-iron-pin-drill-'

/**
 * The copies of drills that died before their `finally` (a verify stopped
 * mid-run kills the test that spawned it): each is ~40 MB, and its name says
 * whose it was. A live pid's copy is somebody's running drill and stays.
 */
export function sweepDeadCopies(dir = tmpdir()) {
  const swept = []
  for (const name of readdirSync(dir)) {
    const pid = Number(
      name.startsWith(COPY_PREFIX) ? name.slice(COPY_PREFIX.length).split('-')[0] : NaN,
    )
    if (!Number.isInteger(pid) || pid <= 0) continue
    try {
      process.kill(pid, 0)
      continue // alive
    } catch (error) {
      if (error.code !== 'ESRCH') continue
    }
    rmSync(join(dir, name), { recursive: true, force: true })
    swept.push(name)
  }
  return swept
}

/** The four texts `planHomes` reads, from a tree rooted at `root`. */
export function readTree(root) {
  const read = path => readFileSync(join(root, path), 'utf8')
  return {
    dockerfile: read('docker/cs2/Dockerfile'),
    props: read('plugins/Directory.Build.props'),
    pinsTs: read('apps/orchestrator/src/game/pins.ts'),
    pinsMd: read('docs/pins.md'),
  }
}

const dockerArg = (dockerfile, name) =>
  dockerfile.match(new RegExp(`^ARG ${name}=(\\S+)$`, 'm'))?.[1] ?? null

/** `1.0.381` → `1.0.382`; `1.7` → `1.7.1`. */
export function nextPatch(version) {
  const triple = versionTriple(version)
  if (!triple) throw new Error(`the drill cannot take the next patch of ${version}`)
  return `${triple[0]}.${triple[1]}.${triple[2] + 1}`
}

/** A release as a feed would offer it: fictional, and saying so. */
function fictionalRelease(repoName, tag) {
  return {
    tag_name: tag,
    name: tag,
    published_at: `${DRILL_DAY}T00:00:00Z`,
    html_url: `https://github.com/${repoName}/releases/tag/${tag}`,
    body: '* fix: the pin drill (fictional)',
    assets: [],
  }
}

/**
 * **The fictional bump**: the next patch of every pin a follow can move, in
 * the shape `runFollow` hands `planHomes` — so the drill writes exactly what a
 * real follow would, apart from the numbers.
 */
export function drillBumps(tree) {
  const css = dockerArg(tree.dockerfile, 'COUNTER_STRIKE_SHARP_VERSION')
  const metamod = dockerArg(tree.dockerfile, 'METAMOD_VERSION')
  const mam = dockerArg(tree.dockerfile, 'MULTIADDONMANAGER_VERSION')
  if (!css || !metamod || !mam)
    throw new Error('docker/cs2/Dockerfile does not carry the three followable pins')
  const cssTo = nextPatch(css)
  const metamodTo = metamodVersion(String(metamodBuild(metamod) + 1))
  const submoduleSha = 'd7111d7111d7111d7111d7111d7111d7111d7111'
  return [
    {
      spec: 'css',
      from: css,
      to: cssTo,
      sha256: 'c'.repeat(64),
      release: fictionalRelease('roflmuffin/CounterStrikeSharp', `v${cssTo}`),
      submoduleSha,
    },
    {
      spec: 'metamod',
      from: metamod,
      to: metamodTo,
      sha256: 'd'.repeat(64),
      release: null,
      submoduleSha,
    },
    {
      spec: 'mam',
      from: mam,
      to: nextPatch(mam),
      sha256: 'e'.repeat(64),
      release: fictionalRelease('Source2ZE/MultiAddonManager', `v${nextPatch(mam)}`),
    },
  ]
}

function walk(dir, out = []) {
  let entries
  try {
    entries = readdirSync(dir, { withFileTypes: true })
  } catch {
    return out
  }
  for (const entry of entries) {
    if (SKIP_DIRS.has(entry.name)) continue
    const path = join(dir, entry.name)
    if (entry.isDirectory()) walk(path, out)
    else out.push(path)
  }
  return out
}

/** The scripts that read a home (by naming its path), by file name. */
export function homeReadingScripts(root) {
  return readdirSync(join(root, 'scripts'))
    .filter(name => name.endsWith('.mjs') && name !== 'pins-drill.mjs')
    .filter(name => {
      const text = readFileSync(join(root, 'scripts', name), 'utf8')
      return HOMES.some(home => text.includes(home))
    })
    .sort()
}

/**
 * **Every test file that can see a pin**: it names a home's path, imports
 * `GAME_PINS`, or names a script that reads a home. The extended tier and the
 * guard itself stay out.
 */
export function pinReadingTests(root) {
  const scripts = homeReadingScripts(root)
  const markers = [...HOMES, 'GAME_PINS', ...scripts]
  return TEST_ROOTS.flatMap(top => walk(join(root, top)))
    .filter(path => /\.test\.(ts|mts|mjs|js)$/.test(path))
    .filter(path => !/\.extended\.test\./.test(path) && !path.endsWith('pins-drill.test.ts'))
    .filter(path => {
      const text = readFileSync(path, 'utf8')
      return markers.some(marker => text.includes(marker))
    })
    .map(path => relative(root, path))
    .sort()
}

/** The nearest directory above `file` with a `package.json`: the workspace whose Vitest runs it. */
function workspaceOf(root, file) {
  let dir = dirname(join(root, file))
  while (dir.startsWith(root) && dir !== root) {
    if (existsSync(join(dir, 'package.json'))) return relative(root, dir)
    dir = dirname(dir)
  }
  return '.'
}

/** The working tree as git sees it: tracked files plus untracked ones that are not ignored. */
function treeFiles(root) {
  const result = spawnSync(
    'git',
    ['ls-files', '-z', '--cached', '--others', '--exclude-standard'],
    { cwd: root, encoding: 'utf8' },
  )
  if (result.status !== 0) throw new Error(`git ls-files failed: ${result.stderr}`)
  return [...new Set(result.stdout.split('\0').filter(Boolean))]
}

/** The copy: every file, `.env` when there is one, and each workspace's `node_modules` linked back. */
export function copyTree(root, into) {
  const files = treeFiles(root)
  for (const file of [...files, '.env']) {
    const from = join(root, file)
    if (!existsSync(from)) continue // deleted in the working tree, or no .env
    mkdirSync(dirname(join(into, file)), { recursive: true })
    copyFileSync(from, join(into, file))
  }
  const workspaces = new Set(['.'])
  for (const file of files) if (file.endsWith('package.json')) workspaces.add(dirname(file))
  for (const workspace of workspaces) {
    const modules = join(root, workspace, 'node_modules')
    if (existsSync(modules) && existsSync(join(into, workspace)))
      symlinkSync(modules, join(into, workspace, 'node_modules'), 'dir')
  }
  return files.length
}

/** An env for a child that is a fresh Vitest, not a worker of this one. */
function childEnv() {
  const env = { ...process.env, [DRILL_ENV]: '1' }
  for (const key of Object.keys(env)) if (key.startsWith('VITEST')) delete env[key]
  return env
}

/** The drill, start to end; never throws for a red step, only for a drill that could not run. */
export function runDrill({ root = repo, keep = false, say = () => {} } = {}) {
  const tree = readTree(root)
  const bumps = drillBumps(tree)
  const homes = planHomes(tree, bumps, { day: DRILL_DAY, proof: 'the pin drill, never committed' })
  const moved = homes.filter(home => home.before !== home.after).map(home => home.path)
  const tests = pinReadingTests(root)
  sweepDeadCopies()
  const scratch = mkdtempSync(join(tmpdir(), `${COPY_PREFIX}${process.pid}-`))
  const report = {
    ok: false,
    bumps: bumps.map(({ spec, from, to }) => ({ spec, from, to })),
    moved,
    scripts: homeReadingScripts(root),
    tests,
    steps: [],
    copy: keep ? scratch : null,
  }
  try {
    const copied = copyTree(root, scratch)
    say(`pins:drill: ${copied} files copied to ${scratch}`)
    for (const home of homes) writeFileSync(join(scratch, home.path), home.after)
    say(`pins:drill: ${bumps.map(b => `${b.spec} ${b.from} → ${b.to}`).join(', ')}`)

    const check = spawnSync(process.execPath, ['scripts/check-pins.mjs'], {
      cwd: scratch,
      encoding: 'utf8',
      env: childEnv(),
    })
    report.steps.push({
      step: 'check-pins',
      code: check.status,
      output: `${check.stdout}${check.stderr}`.trim(),
    })

    const byWorkspace = new Map()
    for (const test of tests) {
      const workspace = workspaceOf(root, test)
      byWorkspace.set(workspace, [...(byWorkspace.get(workspace) ?? []), test])
    }
    for (const [workspace, files] of byWorkspace) {
      say(`pins:drill: vitest in ${workspace} over ${files.length} files`)
      const cwd = join(scratch, workspace)
      const vitest = spawnSync(
        join(cwd, 'node_modules/.bin/vitest'),
        ['run', '--reporter=dot', ...files.map(file => relative(workspace, file))],
        { cwd, encoding: 'utf8', env: childEnv(), maxBuffer: 64 * 1024 * 1024 },
      )
      report.steps.push({
        step: `vitest ${workspace}`,
        code: vitest.status,
        output: `${vitest.stdout}${vitest.stderr}`.trim(),
      })
    }
    report.ok =
      moved.length === 4 &&
      tests.length > 0 &&
      report.steps.length > 1 &&
      report.steps.every(step => step.code === 0)
  } finally {
    if (!keep) rmSync(scratch, { recursive: true, force: true })
  }
  return report
}

function main(argv) {
  const json = argv.includes('--json')
  const keep = argv.includes('--keep')
  const say = json ? () => {} : line => process.stdout.write(`${line}\n`)
  const report = runDrill({ keep, say })
  if (json) process.stdout.write(`${JSON.stringify(report)}\n`)
  else {
    for (const step of report.steps) {
      const verdict = step.code === 0 ? 'green' : `red (exit ${step.code})`
      process.stdout.write(`pins:drill: ${step.step} ${verdict}\n`)
      if (step.code !== 0) process.stdout.write(`${step.output}\n`)
    }
    if (report.copy) process.stdout.write(`pins:drill: the copy is kept at ${report.copy}\n`)
    process.stdout.write(
      report.ok
        ? `pins:drill: green — a bump of every followable pin leaves ${report.tests.length} pin-reading test files and check-pins green\n`
        : 'pins:drill: red — a legitimate bump would turn verify red; the test that objects reads a live pin and compares it with a recorded one\n',
    )
  }
  return report.ok ? 0 : 1
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  process.exitCode = main(process.argv.slice(2))
}
