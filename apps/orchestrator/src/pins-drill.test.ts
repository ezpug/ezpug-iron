import { spawnSync } from 'node:child_process'
import { existsSync, mkdirSync, mkdtempSync, rmSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

/**
 * **A legitimate pin bump leaves verify green** (`pnpm pins:drill`).
 *
 * `pnpm game:follow` rewrites the homes and *then* runs `pnpm verify` as its
 * proof, so any test that reads a live pin and compares it with something
 * recorded for one version is a follow that can never pass. On 2026-11-26 the
 * hand bump to CounterStrikeSharp 1.0.381 found two: `game-follow.test.ts`
 * built its tree from the live Dockerfile against 1.0.378's fixtures, and the
 * watcher's fake Metamod drop was the literal of the day's pin. Each had been
 * true for a month, green on every verify, because nothing bumped a pin.
 *
 * So this bumps one, on every verify: the drill copies the working tree,
 * rewrites its homes with the follow's own `planHomes` to a fictional next
 * patch of every followable pin, and runs `check-pins` and every pin-reading
 * test file inside the copy. It is the follow's proof, rehearsed before the
 * follow needs it. This file is also the one place the live homes are read
 * for their own sake, and it reads them without naming a version.
 */

type Tree = { dockerfile: string; props: string; pinsTs: string; pinsMd: string }
type Bump = { spec: string; from: string; to: string }
type Home = { path: string; before: string; after: string }
type Step = { step: string; code: number | null; output: string }
type DrillModule = {
  DRILL_ENV: string
  readTree: (root: string) => Tree
  drillBumps: (tree: Tree) => (Bump & Record<string, unknown>)[]
  nextPatch: (version: string) => string
  homeReadingScripts: (root: string) => string[]
  pinReadingTests: (root: string) => string[]
  sweepDeadCopies: (dir?: string) => string[]
}
type FollowModule = {
  planHomes: (tree: Tree, bumps: Bump[], options: { day: string }) => Home[]
}

const REPO = fileURLToPath(new URL('../../../', import.meta.url))
// Variable paths: operator scripts outside this app's tsconfig (as game-follow.test.ts).
const drillPath = `${REPO}scripts/pins-drill.mjs`
const followPath = `${REPO}scripts/game-follow.mjs`
const drill = (await import(drillPath)) as DrillModule
const follow = (await import(followPath)) as FollowModule

/** Inside a drill, this file stays out: the drill does not drill itself. */
const drilled = Boolean(process.env[drill.DRILL_ENV])

const arg = (dockerfile: string, name: string): string | undefined =>
  dockerfile.match(new RegExp(`^ARG ${name}=(\\S+)$`, 'm'))?.[1]
const pinCell = (markdown: string, what: string): string | undefined =>
  markdown
    .split('\n')
    .find(line => line.startsWith(`| ${what} | `))
    ?.split(' | ')[1]

describe.skipIf(drilled)('the pin drill', () => {
  it('sweeps the copy a killed drill left behind, and never a running one’s', () => {
    const dir = mkdtempSync(join(tmpdir(), 'ezpug-iron-sweep-'))
    try {
      // A pid above the kernel's ceiling (2^22) is never alive.
      const dead = 'ezpug-iron-pin-drill-4194305-abc123'
      const alive = `ezpug-iron-pin-drill-${process.pid}-def456`
      for (const name of [dead, alive, 'unrelated']) mkdirSync(join(dir, name))
      expect(drill.sweepDeadCopies(dir)).toEqual([dead])
      expect(existsSync(join(dir, alive))).toBe(true)
      expect(existsSync(join(dir, 'unrelated'))).toBe(true)
    } finally {
      rmSync(dir, { recursive: true, force: true })
    }
  })

  it('takes the next patch of a pin', () => {
    expect(drill.nextPatch('1.0.381')).toBe('1.0.382')
    expect(drill.nextPatch('1.7')).toBe('1.7.1')
    expect(() => drill.nextPatch('1.4.32-ezpug.1')).toThrow(/next patch/)
  })

  it('rewrites every live home with the follow’s own planHomes, whatever is pinned today', () => {
    const tree = drill.readTree(REPO)
    const bumps = drill.drillBumps(tree)
    expect(bumps.map(b => b.spec)).toEqual(['css', 'metamod', 'mam'])
    for (const bump of bumps) expect(bump.to).not.toBe(bump.from)
    const homes = follow.planHomes(tree, bumps, { day: '2000-01-01' })
    expect(homes.filter(h => h.before !== h.after).map(h => h.path)).toEqual([
      'docker/cs2/Dockerfile',
      'plugins/Directory.Build.props',
      'apps/orchestrator/src/game/pins.ts',
      'docs/pins.md',
    ])
    const after = (path: string) => homes.find(h => h.path === path)?.after ?? ''
    const [css, metamod, mam] = bumps as [Bump, Bump, Bump]
    const dockerfile = after('docker/cs2/Dockerfile')
    expect(arg(dockerfile, 'COUNTER_STRIKE_SHARP_VERSION')).toBe(css.to)
    expect(arg(dockerfile, 'METAMOD_VERSION')).toBe(metamod.to)
    expect(arg(dockerfile, 'MULTIADDONMANAGER_VERSION')).toBe(mam.to)
    expect(after('plugins/Directory.Build.props')).toContain(
      `<CounterStrikeSharpApiVersion>${css.to}</CounterStrikeSharpApiVersion>`,
    )
    expect(after('apps/orchestrator/src/game/pins.ts')).toContain(
      `counterStrikeSharp: '${css.to}',`,
    )
    const pinsMd = after('docs/pins.md')
    for (const [what, bump] of [
      ['CounterStrikeSharp.API', css],
      ['CounterStrikeSharp (the release)', css],
      ['Metamod:Source', metamod],
      ['MultiAddonManager', mam],
    ] as const)
      expect(pinCell(pinsMd, what), what).toContain(`\`${bump.to}\``)
  })

  it('finds the test files that can see a pin, and the scripts that read a home', () => {
    expect(drill.homeReadingScripts(REPO)).toEqual(
      expect.arrayContaining(['check-pins.mjs', 'game-follow.mjs', 'dathost-image.mjs']),
    )
    const tests = drill.pinReadingTests(REPO)
    expect(tests).toEqual(
      expect.arrayContaining([
        'apps/orchestrator/src/game-follow.test.ts',
        'apps/orchestrator/src/game/watcher.test.ts',
        'apps/orchestrator/src/providers/dathost/image-script.test.ts',
      ]),
    )
    expect(tests.some(t => t.includes('.extended.test.'))).toBe(false)
    expect(tests).not.toContain('apps/orchestrator/src/pins-drill.test.ts')
  })

  it('bumps a copy of the tree and finds check-pins and every pin-reading test green in it', () => {
    const run = spawnSync(process.execPath, [drillPath, '--json'], {
      cwd: REPO,
      encoding: 'utf8',
      maxBuffer: 64 * 1024 * 1024,
    })
    const report = JSON.parse(run.stdout.trim().split('\n').at(-1) ?? '{}') as {
      ok: boolean
      tests: string[]
      steps: Step[]
    }
    const red = (report.steps ?? []).filter(step => step.code !== 0)
    // A red step's own output is the message: which file, which assertion, which pin.
    expect(
      red.map(step => `${step.step}:\n${step.output.slice(-6000)}`).join('\n\n'),
      run.stderr,
    ).toBe('')
    expect(report.ok).toBe(true)
    expect(report.steps.map(step => step.step)).toEqual(
      expect.arrayContaining(['check-pins', 'vitest apps/orchestrator']),
    )
    expect(run.status).toBe(0)
  }, 180_000)
})
