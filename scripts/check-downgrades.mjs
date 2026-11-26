#!/usr/bin/env node
// `node scripts/check-downgrades.mjs` (run by `pnpm lint`) — **a deprecation may
// wait, but never quietly** (decision 39 as amended 2026-11-26).
//
// `plugins/` builds with `-warnaserror`, so an API a CounterStrikeSharp release
// marks `[Obsolete]` (CS0618) used to stop `pnpm game:follow` cold, even when the
// release was the crash fix of the night (1.0.381 and its untyped `ConVar`). The
// owner's rule since: in a follow, and only there, a bump whose plugin build fails
// *solely* on CS0618 writes one scoped downgrade into `plugins/Directory.Build.props`
// (`<WarningsNotAsErrors>CS0618</WarningsNotAsErrors>` in a labelled group whose
// comment names a tracking issue), opens that issue with every call site, and goes
// on. Anything else stays an error.
//
// This check keeps the downgrade honest:
//
// - the follow's group is the only downgrade anywhere in the projects `EZPug.sln`
//   builds: no other `WarningsNotAsErrors`, no `NoWarn` of CS0618, no
//   `TreatWarningsAsErrors` false, and the group itself is exactly the one line;
// - the group's comment names its issue (`#n` and the issue's URL, agreeing);
// - **the issue is still open**: closing it while the group stands goes red, so
//   the downgrade cannot outlive the work it waits for. That needs GitHub and a
//   token (`EZPUG_IRON_GITHUB_TOKEN`, `GITHUB_TOKEN`, the checkout's `.env`, or the
//   box's `gh` login); without one, or without the network, it says "cannot
//   check" and stays green — a verify never fails for lack of network.
//
// Exit 0 green, 1 red.
import { spawnSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import { dirname, join } from 'node:path'
import process from 'node:process'
import { fileURLToPath, pathToFileURL } from 'node:url'
import { parseEnv } from 'node:util'

const repo = join(dirname(fileURLToPath(import.meta.url)), '..')

export const PROPS = 'plugins/Directory.Build.props'
export const DOWNGRADE_LABEL = 'game:follow CS0618 downgrade'
export const OBSOLETE = 'CS0618'
const GROUP = new RegExp(
  `<!--((?:(?!-->)[\\s\\S])*)-->\\s*<PropertyGroup Label="${DOWNGRADE_LABEL}">([\\s\\S]*?)</PropertyGroup>\\s*`,
)
const ISSUE = /Tracking: #(\d+) \(https:\/\/github\.com\/([\w.-]+\/[\w.-]+)\/issues\/(\d+)\)/

/**
 * The follow's group, written into `props` before `</Project>` (or in place of an
 * earlier one). The comment is the contract `readDowngrade` reads back: no `--`
 * anywhere in it, because XML forbids that inside a comment.
 */
export function withDowngrade(props, { issue, repo: repoName, version }) {
  const block = [
    '  <!--',
    `    ${DOWNGRADE_LABEL} (decision 39, amended 2026-11-26): CounterStrikeSharp ${version}`,
    '    marks APIs this tree calls [Obsolete], and pnpm game:follow went on with CS0618 as a',
    `    warning instead of an error. Tracking: #${issue} (https://github.com/${repoName}/issues/${issue}),`,
    '    which lists every call site. Move them, delete this group and close the issue:',
    '    pnpm verify is red while this group outlives its issue (scripts/check-downgrades.mjs).',
    '  -->',
    `  <PropertyGroup Label="${DOWNGRADE_LABEL}">`,
    `    <WarningsNotAsErrors>$(WarningsNotAsErrors);${OBSOLETE}</WarningsNotAsErrors>`,
    '  </PropertyGroup>',
    '',
  ].join('\n')
  const without = props.replace(GROUP, '')
  if (!without.includes('</Project>')) throw new Error(`${PROPS} has no </Project>`)
  return without.replace(/<\/Project>\s*$/, `${block}</Project>\n`)
}

/** The group, read back: `{ issue, repo, problems }`, or null when there is none. */
export function readDowngrade(props) {
  const match = props.match(GROUP)
  if (!match) return null
  const [, comment, body] = match
  const problems = []
  const named = comment.match(ISSUE)
  if (!named)
    problems.push(
      `the ${DOWNGRADE_LABEL} group's comment names no tracking issue (Tracking: #n (url))`,
    )
  else if (named[1] !== named[3])
    problems.push(
      `the ${DOWNGRADE_LABEL} group's comment names #${named[1]} and links issue ${named[3]}`,
    )
  const property = `<WarningsNotAsErrors>$(WarningsNotAsErrors);${OBSOLETE}</WarningsNotAsErrors>`
  if (body.trim() !== property)
    problems.push(`the ${DOWNGRADE_LABEL} group must hold exactly ${property} and nothing else`)
  return { issue: named ? Number(named[1]) : null, repo: named?.[2] ?? null, problems }
}

/**
 * What no project file may say outside the follow's group. `files` maps a path to
 * its text: `plugins/Directory.Build.props` and every project `EZPug.sln` builds.
 */
export function downgradeProblems(files) {
  const problems = []
  for (const [path, text] of Object.entries(files)) {
    const rest = path === PROPS ? text.replace(GROUP, '') : text
    if (path !== PROPS && text.includes(DOWNGRADE_LABEL))
      problems.push(`${path}: the ${DOWNGRADE_LABEL} group belongs in ${PROPS} alone`)
    if (/<(MSBuild)?WarningsNotAsErrors>/.test(rest))
      problems.push(
        `${path}: a WarningsNotAsErrors outside the follow's group; -warnaserror is the rule`,
      )
    for (const noWarn of rest.matchAll(/<NoWarn>([^<]*)<\/NoWarn>/g))
      if (noWarn[1].includes(OBSOLETE))
        problems.push(
          `${path}: <NoWarn> silences ${OBSOLETE}; a deprecation is the follow's group or an error`,
        )
    if (/<TreatWarningsAsErrors>\s*false\s*</i.test(rest))
      problems.push(`${path}: TreatWarningsAsErrors is false; -warnaserror is the rule`)
  }
  return problems
}

/** The projects `EZPug.sln` builds, as repo paths. */
export function solutionProjects(solution) {
  return [...solution.matchAll(/^Project\("[^"]+"\) = "[^"]+", "([^"]+\.csproj)"/gm)].map(
    ([, path]) => `plugins/${path.replaceAll('\\', '/')}`,
  )
}

/** A GitHub token, never printed: the env, the checkout's `.env`, then the box's `gh` login. */
function githubToken() {
  const fromEnv = process.env.EZPUG_IRON_GITHUB_TOKEN || process.env.GITHUB_TOKEN
  if (fromEnv) return fromEnv
  const envPath = join(repo, '.env')
  if (existsSync(envPath)) {
    const token = parseEnv(readFileSync(envPath, 'utf8')).EZPUG_IRON_GITHUB_TOKEN
    if (token) return token
  }
  const gh = spawnSync('gh', ['auth', 'token'], { encoding: 'utf8', timeout: 5_000 })
  return gh.status === 0 && gh.stdout.trim() ? gh.stdout.trim() : null
}

/**
 * `open`, `closed`, or `{ unable: why }`: the issue's state on GitHub, asked once
 * with a short deadline. `fetchImpl` is injectable for the tests.
 */
export async function issueState({ repo: repoName, issue, token, fetchImpl = fetch }) {
  if (!token)
    return { unable: 'no GitHub token (EZPUG_IRON_GITHUB_TOKEN, GITHUB_TOKEN or gh auth)' }
  try {
    const response = await fetchImpl(`https://api.github.com/repos/${repoName}/issues/${issue}`, {
      headers: {
        accept: 'application/vnd.github+json',
        authorization: `Bearer ${token}`,
        'user-agent': 'ezpug-iron',
        'x-github-api-version': '2022-11-28',
      },
      signal: AbortSignal.timeout(5_000),
    })
    if (response.status === 404) return 'missing'
    if (!response.ok) return { unable: `GitHub answered ${response.status}` }
    const body = await response.json()
    return body.state === 'closed' ? 'closed' : 'open'
  } catch (error) {
    return { unable: error instanceof Error ? error.message : String(error) }
  }
}

/** The whole check, over injected reads: `{ ok, lines }`. */
export async function checkDowngrades({ read, token, fetchImpl = fetch }) {
  const props = read(PROPS)
  const files = { [PROPS]: props }
  for (const project of solutionProjects(read('plugins/EZPug.sln'))) files[project] = read(project)
  const problems = downgradeProblems(files)
  const downgrade = readDowngrade(props)
  const lines = []
  if (downgrade) {
    problems.push(...downgrade.problems.map(p => `${PROPS}: ${p}`))
    if (downgrade.issue !== null && downgrade.problems.length === 0) {
      const state = await issueState({
        repo: downgrade.repo,
        issue: downgrade.issue,
        token: token(),
        fetchImpl,
      })
      const name = `${downgrade.repo}#${downgrade.issue}`
      if (state === 'closed')
        problems.push(
          `${name} is closed and ${PROPS} still downgrades ${OBSOLETE}: move the call sites it listed, ` +
            `then delete the ${DOWNGRADE_LABEL} group (or reopen the issue if the work is not done)`,
        )
      else if (state === 'missing')
        problems.push(`${PROPS} downgrades ${OBSOLETE} for ${name}, which does not exist`)
      else if (state === 'open') lines.push(`${OBSOLETE} is a warning while ${name} is open`)
      else
        lines.push(
          `${OBSOLETE} is a warning for ${name}; cannot check whether it is still open: ${state.unable}`,
        )
    }
  } else lines.push(`no warning downgrade; ${OBSOLETE} is an error like every warning`)
  return { ok: problems.length === 0, lines, problems }
}

if (process.argv[1] && pathToFileURL(process.argv[1]).href === import.meta.url) {
  const result = await checkDowngrades({
    read: path => readFileSync(join(repo, path), 'utf8'),
    token: githubToken,
  })
  for (const line of result.lines) console.log(`check-downgrades: ${line}`)
  if (!result.ok) {
    console.error(
      'check-downgrades: a warning downgrade is not the follow’s, or outlived its issue',
    )
    for (const problem of result.problems) console.error(`  - ${problem}`)
    process.exitCode = 1
  }
}
