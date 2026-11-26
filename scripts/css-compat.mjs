#!/usr/bin/env node
// `pnpm css:compat` — do the plugins we never compiled still link against this
// CounterStrikeSharp? (decision 39 as amended 2026-11-26)
//
//   pnpm css:compat                    the recorded vendored references against the pinned API
//                                      (what `pnpm verify`'s EZPug.CssCompat.Tests does), offline
//   pnpm css:compat --image [<tag>]    every plugin and shared assembly in a built CS2 image
//                                      against the API in that same image: `pnpm game:follow`'s
//                                      `compat` phase, after `cs2:build` and before anything ships
//   pnpm css:compat --api <dll> <path>…   any assemblies (or folders of them) against any API
//   pnpm css:compat --refresh          re-record plugins/vendor/binary-refs.json from the
//                                      sha-pinned artifacts (the network; run it after a bump
//                                      of a vendored plugin, in the same commit)
//   --json                             the report as JSON on stdout
//
// MatchZy-Enhanced, the retakes allocator (and its PanoramaManager) are release
// binaries the image downloads, and cs2-retakes is source that builds against its
// own older CounterStrikeSharp.API: nothing here compiles any of them against our
// pin, so a CounterStrikeSharp release that removes or changes an API they use was
// found by a server failing to load them. The tool under `plugins/EZPug.CssCompat`
// reads each assembly's references into the API with System.Reflection.Metadata and
// resolves them: a reference that no longer resolves is red, a reference to an
// `[Obsolete]` member a warning with its count.
//
// **Offline in verify.** A binary's references are a pure function of its bytes,
// and the bytes are pinned by a sha in `docker/cs2/Dockerfile` (or by the commit in
// `plugins/vendor/vendored.json` for source), so the record in
// `plugins/vendor/binary-refs.json` is judged instead of the binary, against the
// API restore put beside the tests. `scripts/check-pins.mjs` holds every record to
// its pin, so a bump that forgot `--refresh` is red by name.
//
// Exit 0 green (obsolete references are warnings), 1 red (something no longer
// resolves), 2 usage, 3 could not check (no image, no dotnet, a download refused).
import { spawnSync } from 'node:child_process'
import { createHash } from 'node:crypto'
import { existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import process from 'node:process'
import { fileURLToPath, pathToFileURL } from 'node:url'

const repo = join(dirname(fileURLToPath(import.meta.url)), '..')

export const CHECK_UNABLE_EXIT = 3
/** The tool, and the copy of the pinned API restore puts beside its tests. */
export const TOOL_PROJECT = 'plugins/EZPug.CssCompat.Tests/EZPug.CssCompat.Tests.csproj'
export const TOOL_DLL = 'plugins/EZPug.CssCompat/bin/Debug/net10.0/EZPug.CssCompat.dll'
export const PINNED_API =
  'plugins/EZPug.CssCompat.Tests/bin/Debug/net10.0/CounterStrikeSharp.API.dll'
export const RECORD = 'plugins/vendor/binary-refs.json'
export const DEFAULT_IMAGE = 'ghcr.io/ezpug/ezpug-iron/cs2:dev'
/** Where CounterStrikeSharp sits inside the image's artifact tree. */
export const CSS_DIR = 'addons/counterstrikesharp'

/**
 * **The release binaries the image downloads**, by the Dockerfile `ARG` pair that pins
 * each (`<arg>_VERSION`, `<arg>_SHA256`): where the zip is, which folder of it lands
 * where in the image, and what the image drops. `css-compat.test.ts` holds each URL
 * to the Dockerfile's own `curl` line, and `check-pins` holds the record to the pair.
 */
export const VENDORED_RELEASES = [
  {
    id: 'MatchZy-Enhanced',
    arg: 'MATCHZY',
    url: version =>
      `https://github.com/ezpug/MatchZy-Enhanced/releases/download/v${version}/MatchZy-${version}.zip`,
    folders: version => ({
      [`MatchZy-${version}/addons/counterstrikesharp/plugins/MatchZy`]: 'plugins/disabled/MatchZy',
    }),
    drop: [],
  },
  {
    id: 'cs2-retakes-weapon-allocator',
    arg: 'RETAKES_ALLOCATOR',
    url: version =>
      `https://github.com/Ravid-A/cs2-retakes-weapon-allocator/releases/download/v${version}/RetakesAllocator-v${version}.zip`,
    folders: () => ({
      'addons/counterstrikesharp/plugins/RetakesAllocator': 'plugins/disabled/RetakesAllocator',
    }),
    // The image removes it: cs2-retakes' build puts the one copy in shared/.
    drop: ['RetakesPluginShared.dll'],
  },
]

/** The Dockerfile's `_SHA256` pairs that are not CounterStrikeSharp plugins. */
export const NOT_PLUGINS = ['METAMOD', 'COUNTER_STRIKE_SHARP', 'MULTIADDONMANAGER']

/**
 * **The vendored source trees that do not build against our pin** (stock, with
 * upstream's own `PackageReference`): the folder `plugins/vendor/build.sh` copies
 * into the image and where it lands. The WeaponPaints fork is not here: it is in
 * `EZPug.sln`, compiled against the pin by every verify.
 */
export const VENDORED_SOURCES = [
  {
    id: 'cs2-retakes',
    directory: 'cs2-retakes',
    project: 'plugins/vendor/cs2-retakes/RetakesPlugin/RetakesPlugin.csproj',
    folders: {
      'plugins/vendor/cs2-retakes/build-output/addons/counterstrikesharp/plugins/RetakesPlugin':
        'plugins/disabled/RetakesPlugin',
      'plugins/vendor/cs2-retakes/build-output/addons/counterstrikesharp/shared/RetakesPluginShared':
        'shared/RetakesPluginShared',
    },
  },
]

/** The value of an `ARG NAME=value` line, or null. */
export const dockerArg = (dockerfile, name) =>
  dockerfile.match(new RegExp(`^ARG ${name}=(\\S+)$`, 'm'))?.[1] ?? null

/**
 * **What `check-pins` refuses about the record**: an entry whose pin is not the
 * Dockerfile's or `vendored.json`'s, a vendored release binary or source tree with
 * no entry, an entry for something the image no longer carries.
 */
export function recordProblems({ record, dockerfile, vendored, solution }) {
  const problems = []
  const refresh = '`pnpm css:compat --refresh` re-records it'
  const plugins = record?.plugins ?? []
  for (const entry of plugins) {
    const source = entry.source ?? {}
    if (source.kind === 'release') {
      const version = dockerArg(dockerfile, `${source.arg}_VERSION`)
      const sha = dockerArg(dockerfile, `${source.arg}_SHA256`)
      if (version === null || sha === null)
        problems.push(
          `${RECORD} records ${entry.id} (${source.arg}), which docker/cs2/Dockerfile no longer pins`,
        )
      else if (source.version !== version || source.sha256 !== sha)
        problems.push(
          `${RECORD} records ${entry.id} ${source.version} (sha256 ${String(source.sha256).slice(0, 12)}…) but ` +
            `docker/cs2/Dockerfile ships ${version} (sha256 ${sha.slice(0, 12)}…): ${refresh}`,
        )
    } else if (source.kind === 'source') {
      const vendor = vendored.plugins.find(p => p.directory === source.directory)
      if (!vendor)
        problems.push(
          `${RECORD} records ${entry.id} (${source.directory}), which plugins/vendor/vendored.json no longer vendors`,
        )
      else if (vendor.commit !== source.commit)
        problems.push(
          `${RECORD} records ${entry.id} at ${String(source.commit).slice(0, 8)} but plugins/vendor/vendored.json ` +
            `vendors ${vendor.commit.slice(0, 8)}: ${refresh}`,
        )
    } else problems.push(`${RECORD}: ${entry.id ?? 'an entry'} names no source kind`)
    if (!Array.isArray(entry.assemblies) || entry.assemblies.length === 0)
      problems.push(`${RECORD}: ${entry.id} records no assembly that references the API`)
  }
  // A vendored binary the image downloads has to be recorded, or verify never judges it.
  for (const [, arg] of dockerfile.matchAll(/^ARG (\w+)_SHA256=\S+$/gm)) {
    if (NOT_PLUGINS.includes(arg)) continue
    if (!plugins.some(p => p.source?.kind === 'release' && p.source.arg === arg))
      problems.push(
        `docker/cs2/Dockerfile pins ${arg}_SHA256, a downloaded plugin ${RECORD} does not record: ` +
          'add it to VENDORED_RELEASES in scripts/css-compat.mjs and run `pnpm css:compat --refresh`',
      )
  }
  for (const vendor of vendored.plugins) {
    if (solution.includes(`vendor\\${vendor.directory}\\`)) continue
    if (!plugins.some(p => p.source?.kind === 'source' && p.source.directory === vendor.directory))
      problems.push(
        `plugins/vendor/${vendor.directory} is built outside EZPug.sln (not against the pin) and ${RECORD} ` +
          'does not record it: add it to VENDORED_SOURCES in scripts/css-compat.mjs and run `pnpm css:compat --refresh`',
      )
  }
  return problems
}

/**
 * **The tool's JSON, read for a follow**: `{ state, line, unresolved[], obsolete[] }`.
 * `state` is `green`, `red` or `unable` (exit 3, or anything unreadable). `line` is
 * the sentence the proof, the commit and the issue carry.
 */
export function compatVerdict({ code, stdout }) {
  let report = null
  try {
    report = JSON.parse(String(stdout ?? '').trim() || 'null')
  } catch {
    report = null
  }
  if (code === CHECK_UNABLE_EXIT || report === null || typeof report.state !== 'string') {
    const why =
      report?.why ??
      String(stdout ?? '')
        .trim()
        .split('\n')
        .pop() ??
      ''
    return {
      state: 'unable',
      why: why || `css:compat exited ${code}`,
      line: null,
      unresolved: [],
      obsolete: [],
    }
  }
  const assemblies = report.assemblies ?? []
  const unresolved = assemblies.flatMap(a =>
    (a.unresolved ?? []).map(u => `${a.file}: ${u.kind} ${u.reference} — ${u.why}`),
  )
  const obsolete = assemblies
    .filter(a => (a.obsolete ?? []).length > 0)
    .map(a => ({
      file: a.file,
      references: a.obsolete.length,
      uses: a.obsolete.reduce((sum, o) => sum + (o.uses ?? 0), 0),
      top: a.obsolete.slice(0, 5).map(o => `${o.reference} ×${o.uses}`),
      messages: [...new Set(a.obsolete.map(o => o.message))],
    }))
  const where = obsolete.map(o => `${o.file.split('/').pop()} ${o.uses}`).join(', ')
  const line =
    `css:compat ${report.state} on ${report.api} ${report.apiVersion}: ${assemblies.length} assemblies, ` +
    `${report.unresolved} unresolved, ${report.obsoleteReferences} obsolete references` +
    (report.obsoleteReferences > 0 ? ` (${report.obsoleteUses} uses: ${where})` : '')
  return {
    state: report.state === 'red' || report.unresolved > 0 ? 'red' : 'green',
    why: null,
    line,
    unresolved,
    obsolete,
  }
}

// ---------------------------------------------------------------------------
// The box
// ---------------------------------------------------------------------------

/** A failure that is "could not check" (exit 3), said by name. */
class Unable extends Error {}

const say = line => process.stderr.write(`\x1b[36m[css:compat]\x1b[0m ${line}\n`)

function run(command, args, options = {}) {
  return spawnSync(command, args, { cwd: repo, encoding: 'utf8', ...options })
}

/** Builds the tool (and restores the pinned API beside its tests); incremental. */
function buildTool() {
  const built = run('dotnet', ['build', TOOL_PROJECT, '--nologo', '-v', 'quiet'])
  if (built.error) throw new Unable(`dotnet is not on this PATH (${built.error.message})`)
  if (built.status !== 0)
    throw new Unable(
      `the compat tool did not build: ${`${built.stdout}${built.stderr}`.trim().split('\n').slice(-3).join(' ')}`,
    )
}

function tool(args) {
  return run('dotnet', [join(repo, TOOL_DLL), ...args], { maxBuffer: 64 * 1024 * 1024 })
}

async function download(url, dir) {
  say(`downloading ${url}`)
  let response
  try {
    response = await fetch(url, { signal: AbortSignal.timeout(5 * 60_000) })
  } catch (error) {
    throw new Unable(`${url}: ${error.message}`)
  }
  if (!response.ok) throw new Unable(`${url} answered ${response.status}`)
  const bytes = Buffer.from(await response.arrayBuffer())
  const path = join(dir, url.split('/').pop())
  writeFileSync(path, bytes)
  return { path, sha256: createHash('sha256').update(bytes).digest('hex') }
}

/** The references of every assembly under `folder`, their files named as they land in the image. */
function extract(folder, installedAs) {
  const result = tool(['extract', '--root', folder, folder])
  if (result.status !== 0) throw new Unable(`extract ${folder}: ${result.stderr.trim()}`)
  return JSON.parse(result.stdout).assemblies.map(a => ({ ...a, file: `${installedAs}/${a.file}` }))
}

/** `--refresh`: the record, re-read from the pinned artifacts. */
async function refresh() {
  buildTool()
  const dockerfile = readFileSync(join(repo, 'docker/cs2/Dockerfile'), 'utf8')
  const vendored = JSON.parse(readFileSync(join(repo, 'plugins/vendor/vendored.json'), 'utf8'))
  const scratch = mkdtempSync(join(tmpdir(), 'css-compat-'))
  try {
    const plugins = []
    for (const release of VENDORED_RELEASES) {
      const version = dockerArg(dockerfile, `${release.arg}_VERSION`)
      const sha256 = dockerArg(dockerfile, `${release.arg}_SHA256`)
      if (version === null || sha256 === null)
        throw new Unable(`docker/cs2/Dockerfile pins no ${release.arg}_VERSION/_SHA256`)
      const dir = join(scratch, release.arg)
      const zip = await download(release.url(version), scratch)
      if (zip.sha256 !== sha256)
        throw new Unable(
          `${release.url(version)} downloaded with sha256 ${zip.sha256}, and docker/cs2/Dockerfile says ${sha256}`,
        )
      const unzipped = run('unzip', ['-q', '-o', zip.path, '-d', dir])
      if (unzipped.status !== 0) throw new Unable(`unzip ${zip.path}: ${unzipped.stderr.trim()}`)
      const assemblies = []
      for (const [from, installedAs] of Object.entries(release.folders(version))) {
        for (const name of release.drop) rmSync(join(dir, from, name), { force: true })
        assemblies.push(...extract(join(dir, from), installedAs))
      }
      plugins.push({
        id: release.id,
        source: { kind: 'release', arg: release.arg, version, sha256, url: release.url(version) },
        assemblies,
      })
    }
    for (const source of VENDORED_SOURCES) {
      const vendor = vendored.plugins.find(p => p.directory === source.directory)
      if (!vendor) throw new Unable(`plugins/vendor/vendored.json vendors no ${source.directory}`)
      say(`building ${source.project} (upstream's own properties, as plugins/vendor/build.sh does)`)
      const built = run('dotnet', [
        'build',
        source.project,
        '-c',
        'Release',
        '--nologo',
        '-v',
        'quiet',
      ])
      if (built.status !== 0) throw new Unable(`${source.project} did not build`)
      const assemblies = []
      for (const [from, installedAs] of Object.entries(source.folders))
        assemblies.push(...extract(join(repo, from), installedAs))
      plugins.push({
        id: source.id,
        source: { kind: 'source', directory: source.directory, commit: vendor.commit },
        assemblies,
      })
    }
    const record = {
      $comment:
        'The references every vendored plugin binary the CS2 image carries makes into CounterStrikeSharp.API, read off the pinned bytes by `pnpm css:compat --refresh` (scripts/css-compat.mjs, decision 39 as amended 2026-11-26). Machine-written; never edit by hand. EZPug.CssCompat.Tests judges it against the pinned API on every verify, offline; scripts/check-pins.mjs holds each entry to the Dockerfile sha or vendored.json commit it was read from.',
      api: 'CounterStrikeSharp.API',
      plugins,
    }
    writeFileSync(join(repo, RECORD), stringifyRecord(record))
    const count = plugins.reduce((sum, p) => sum + p.assemblies.length, 0)
    say(`recorded ${count} assemblies of ${plugins.length} plugins in ${RECORD}`)
    return 0
  } finally {
    rmSync(scratch, { recursive: true, force: true })
  }
}

/**
 * The record as text: indented, with every reference (an object of plain values) on
 * one line, so a diff after `--refresh` reads one reference per line.
 */
export function stringifyRecord(value) {
  const scalar = v => v === null || typeof v !== 'object'
  const scalars = v => Array.isArray(v) && v.every(scalar)
  // A reference: a value, a list of values, or an object of those.
  const leaf = v =>
    scalar(v) ||
    scalars(v) ||
    (!Array.isArray(v) && Object.values(v).every(x => scalar(x) || scalars(x)))
  const write = (v, indent) => {
    if (leaf(v)) return JSON.stringify(v)
    const inner = `${indent}  `
    if (Array.isArray(v)) return `[\n${v.map(x => inner + write(x, inner)).join(',\n')}\n${indent}]`
    const entries = Object.entries(v).map(
      ([k, x]) => `${inner}${JSON.stringify(k)}: ${write(x, inner)}`,
    )
    return `{\n${entries.join(',\n')}\n${indent}}`
  }
  return `${write(value, '')}\n`
}

export function parseArgs(argv) {
  const options = { mode: 'pinned', image: null, api: null, paths: [], json: false, help: false }
  for (let i = 0; i < argv.length; i++) {
    const arg = argv[i]
    if (arg === '--json') options.json = true
    else if (arg === '--help' || arg === '-h') options.help = true
    else if (arg === '--refresh') options.mode = 'refresh'
    else if (arg === '--image') {
      options.mode = 'image'
      if (argv[i + 1] && !argv[i + 1].startsWith('--')) options.image = argv[++i]
    } else if (arg === '--api') {
      options.mode = 'files'
      options.api = argv[++i] ?? null
    } else if (arg.startsWith('--')) throw new Error(`unknown flag ${arg}`)
    else options.paths.push(arg)
  }
  if (options.mode === 'files' && (!options.api || options.paths.length === 0))
    throw new Error('--api needs an API assembly and at least one path')
  return options
}

export async function main(argv = process.argv.slice(2)) {
  let options
  try {
    options = parseArgs(argv)
  } catch (error) {
    process.stderr.write(`css:compat: ${error.message}\n`)
    return 2
  }
  if (options.help) {
    process.stdout.write(
      `${readFileSync(fileURLToPath(import.meta.url), 'utf8')
        .split('\n')
        .slice(1, 18)
        .map(l => l.replace(/^\/\/ ?/, ''))
        .join('\n')}\n`,
    )
    return 0
  }
  const unable = why => {
    if (options.json) process.stdout.write(`${JSON.stringify({ state: 'unable', why })}\n`)
    process.stderr.write(`css:compat could not check: ${why}\n`)
    return CHECK_UNABLE_EXIT
  }
  try {
    if (options.mode === 'refresh') return await refresh()
    buildTool()
    let args
    if (options.mode === 'pinned')
      args = ['check', '--api', join(repo, PINNED_API), '--refs', join(repo, RECORD)]
    else if (options.mode === 'files') args = ['check', '--api', options.api, ...options.paths]
    else {
      const { extractTree } = await import('./dathost-image.mjs')
      let tree
      try {
        tree = extractTree(options.image ?? imageName(), say)
      } catch (error) {
        throw new Unable(error.message)
      }
      const css = join(tree.dir, CSS_DIR)
      if (!existsSync(join(css, 'api/CounterStrikeSharp.API.dll')))
        throw new Unable(`${tree.image} carries no ${CSS_DIR}/api/CounterStrikeSharp.API.dll`)
      say(
        `judging every assembly under ${CSS_DIR}/plugins and /shared of ${tree.image} against its own api/`,
      )
      args = [
        'check',
        '--api',
        join(css, 'api/CounterStrikeSharp.API.dll'),
        '--root',
        css,
        join(css, 'plugins'),
        join(css, 'shared'),
      ]
    }
    const result = tool([...args, ...(options.json ? ['--json'] : [])])
    process.stdout.write(result.stdout)
    if (result.stderr) process.stderr.write(result.stderr)
    return result.status === 0 || result.status === 1 ? result.status : CHECK_UNABLE_EXIT
  } catch (error) {
    if (error instanceof Unable) return unable(error.message)
    throw error
  }
}

/** The image `pnpm cs2:build` writes: `EZPUG_IRON_CS2_IMAGE` from the checkout's `.env`, else the default. */
function imageName() {
  if (process.env.EZPUG_IRON_CS2_IMAGE) return process.env.EZPUG_IRON_CS2_IMAGE
  const envPath = join(repo, '.env')
  if (existsSync(envPath)) {
    const line = readFileSync(envPath, 'utf8')
      .match(/^EZPUG_IRON_CS2_IMAGE=(.+)$/m)?.[1]
      ?.trim()
    if (line) return line.replace(/^['"]|['"]$/g, '')
  }
  return DEFAULT_IMAGE
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  process.exitCode = await main()
}
