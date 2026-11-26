import { readFileSync } from 'node:fs'
import { fileURLToPath } from 'node:url'
import { describe, expect, it } from 'vitest'

/**
 * **The two halves of decision 39's 2026-11-26 amendment that are scripts**:
 * `scripts/css-compat.mjs` (the vendored binaries' recorded references, held to
 * their pins, and the tool's report read for a follow) and
 * `scripts/check-downgrades.mjs` (the one CS0618 downgrade a follow may write, and
 * the red when it outlives its issue). The C# tool's own judgement is
 * `plugins/EZPug.CssCompat.Tests`. Live homes are read only to assert agreement,
 * never a number, so `pnpm pins:drill` stays green (docs/operations.md).
 */

const REPO = fileURLToPath(new URL('../../../', import.meta.url))
const read = (path: string) => readFileSync(`${REPO}${path}`, 'utf8')

type Release = {
  id: string
  arg: string
  url: (version: string) => string
  folders: (version: string) => Record<string, string>
  drop: string[]
}
type Compat = {
  RECORD: string
  VENDORED_RELEASES: Release[]
  VENDORED_SOURCES: { id: string; directory: string; folders: Record<string, string> }[]
  dockerArg: (dockerfile: string, name: string) => string | null
  recordProblems: (input: {
    record: unknown
    dockerfile: string
    vendored: { plugins: { directory: string; commit: string }[] }
    solution: string
  }) => string[]
  compatVerdict: (result: { code: number; stdout: string }) => {
    state: string
    why: string | null
    line: string | null
    unresolved: string[]
    obsolete: { file: string; references: number; uses: number; top: string[] }[]
  }
  stringifyRecord: (value: unknown) => string
  parseArgs: (argv: string[]) => Record<string, unknown>
}
type Downgrades = {
  PROPS: string
  withDowngrade: (props: string, input: { issue: number; repo: string; version: string }) => string
  readDowngrade: (
    props: string,
  ) => { issue: number | null; repo: string | null; problems: string[] } | null
  downgradeProblems: (files: Record<string, string>) => string[]
  solutionProjects: (solution: string) => string[]
  checkDowngrades: (input: {
    read: (path: string) => string
    token: () => string | null
    fetchImpl?: (
      url: string,
      init: unknown,
    ) => Promise<{ ok: boolean; status: number; json: () => Promise<unknown> }>
  }) => Promise<{ ok: boolean; lines: string[]; problems: string[] }>
}

// Variable paths: operator scripts outside this app's tsconfig (as game-follow.test.ts).
const compat = (await import(`${REPO}scripts/css-compat.mjs`)) as Compat
const downgrades = (await import(`${REPO}scripts/check-downgrades.mjs`)) as Downgrades

const DOCKERFILE = read('docker/cs2/Dockerfile')
const VENDORED = JSON.parse(read('plugins/vendor/vendored.json'))
const SOLUTION = read('plugins/EZPug.sln')
const RECORD = JSON.parse(read(compat.RECORD))
const clone = <T>(value: T): T => JSON.parse(JSON.stringify(value))

describe('the vendored binaries’ recorded references', () => {
  it('names every release binary by the URL the image downloads it from', () => {
    for (const release of compat.VENDORED_RELEASES) {
      const version = compat.dockerArg(DOCKERFILE, `${release.arg}_VERSION`) as string
      expect(version, release.arg).toBeTruthy()
      // The Dockerfile's curl line, with its ARG spelled out, is the URL the table builds.
      const curl = DOCKERFILE.replaceAll(`\${${release.arg}_VERSION}`, version)
      expect(curl).toContain(`"${release.url(version)}"`)
      for (const folder of Object.values(release.folders(version)))
        expect(DOCKERFILE).toContain(`/out/addons/counterstrikesharp/${folder}`)
    }
  })

  it('records every vendored plugin at the pins this tree ships (check-pins holds it)', () => {
    expect(
      compat.recordProblems({
        record: RECORD,
        dockerfile: DOCKERFILE,
        vendored: VENDORED,
        solution: SOLUTION,
      }),
    ).toEqual([])
    const files = RECORD.plugins.flatMap((p: { assemblies: { file: string }[] }) =>
      p.assemblies.map(a => a.file),
    )
    expect(files).toEqual(
      expect.arrayContaining([
        'plugins/disabled/MatchZy/MatchZy.dll',
        'plugins/disabled/RetakesPlugin/RetakesPlugin.dll',
      ]),
    )
  })

  it('goes red by name when a pin moves without --refresh, or a plugin arrives unrecorded', () => {
    const problems = (
      record: unknown,
      dockerfile = DOCKERFILE,
      vendored = VENDORED,
      solution = SOLUTION,
    ) => compat.recordProblems({ record, dockerfile, vendored, solution })

    const bumped = DOCKERFILE.replace(
      /^ARG MATCHZY_SHA256=\S+$/m,
      `ARG MATCHZY_SHA256=${'a'.repeat(64)}`,
    )
    expect(problems(RECORD, bumped).join('\n')).toMatch(
      /records MatchZy-Enhanced .* but docker\/cs2\/Dockerfile ships .*\(sha256 aaaaaaaaaaaa…\): `pnpm css:compat --refresh` re-records it/,
    )

    const another = `${DOCKERFILE}\nARG SOME_PLUGIN_VERSION=1.0.0\nARG SOME_PLUGIN_SHA256=${'b'.repeat(64)}\n`
    expect(problems(RECORD, another).join('\n')).toMatch(
      /pins SOME_PLUGIN_SHA256, a downloaded plugin plugins\/vendor\/binary-refs\.json does not record/,
    )

    const revendored = clone(VENDORED)
    revendored.plugins.find((p: { directory: string }) => p.directory === 'cs2-retakes').commit =
      'c'.repeat(40)
    expect(problems(RECORD, DOCKERFILE, revendored).join('\n')).toMatch(
      /records cs2-retakes at 157d2bbd but plugins\/vendor\/vendored\.json vendors cccccccc/,
    )

    const newSource = clone(VENDORED)
    newSource.plugins.push({ directory: 'cs2-new', commit: 'd'.repeat(40) })
    expect(problems(RECORD, DOCKERFILE, newSource).join('\n')).toMatch(
      /plugins\/vendor\/cs2-new is built outside EZPug\.sln .* does not record it/,
    )

    const empty = clone(RECORD)
    empty.plugins[0].assemblies = []
    expect(problems(empty).join('\n')).toMatch(/records no assembly that references the API/)
  })

  it('writes one reference per line, and reads back as itself', () => {
    const record = {
      api: 'X',
      plugins: [
        {
          id: 'p',
          source: { kind: 'release', arg: 'P' },
          assemblies: [{ file: 'a.dll', types: [{ type: 'T', uses: 1 }], methods: ['m|x', 'n|y'] }],
        },
      ],
    }
    const text = compat.stringifyRecord(record)
    expect(JSON.parse(text)).toEqual(record)
    expect(text).toContain('\n            {"type":"T","uses":1}\n')
    expect(text).toContain('"source": {"kind":"release","arg":"P"}')
    expect(text.endsWith('}\n')).toBe(true)
    // The committed record is the writer's output, byte for byte.
    expect(compat.stringifyRecord(RECORD)).toBe(read(compat.RECORD))
  })

  it('reads the flags', () => {
    expect(compat.parseArgs([])).toMatchObject({ mode: 'pinned' })
    expect(compat.parseArgs(['--image', '--json'])).toMatchObject({
      mode: 'image',
      image: null,
      json: true,
    })
    expect(compat.parseArgs(['--image', 'x:y'])).toMatchObject({ mode: 'image', image: 'x:y' })
    expect(compat.parseArgs(['--api', 'a.dll', 'p.dll'])).toMatchObject({
      mode: 'files',
      api: 'a.dll',
      paths: ['p.dll'],
    })
    expect(() => compat.parseArgs(['--api', 'a.dll'])).toThrow(
      /needs an API assembly and at least one path/,
    )
    expect(() => compat.parseArgs(['--nope'])).toThrow(/unknown flag/)
  })
})

describe('the tool’s report, as a follow reads it', () => {
  const report = (over: Record<string, unknown>) =>
    JSON.stringify({
      state: 'green',
      api: 'CounterStrikeSharp.API',
      apiVersion: '1.0.381.0',
      unresolved: 0,
      obsoleteReferences: 0,
      obsoleteUses: 0,
      assemblies: [],
      ...over,
    })

  it('green, with the obsolete references counted per assembly', () => {
    const verdict = compat.compatVerdict({
      code: 0,
      stdout: report({
        obsoleteReferences: 2,
        obsoleteUses: 36,
        assemblies: [
          {
            file: 'plugins/disabled/MatchZy/MatchZy.dll',
            unresolved: [],
            obsolete: [
              { reference: 'ConVar::Find', message: 'Use ConVar<T>', uses: 35 },
              { reference: 'ConVar', message: 'Use ConVar<T>', uses: 1 },
            ],
          },
          {
            file: 'plugins/disabled/RetakesPlugin/RetakesPlugin.dll',
            unresolved: [],
            obsolete: [],
          },
        ],
      }),
    })
    expect(verdict.state).toBe('green')
    expect(verdict.line).toBe(
      'css:compat green on CounterStrikeSharp.API 1.0.381.0: 2 assemblies, 0 unresolved, 2 obsolete references (36 uses: MatchZy.dll 36)',
    )
    expect(verdict.obsolete).toEqual([
      expect.objectContaining({
        file: 'plugins/disabled/MatchZy/MatchZy.dll',
        references: 2,
        uses: 36,
        top: ['ConVar::Find ×35', 'ConVar ×1'],
      }),
    ])
  })

  it('red names every reference that no longer resolves', () => {
    const verdict = compat.compatVerdict({
      code: 1,
      stdout: report({
        state: 'red',
        unresolved: 1,
        assemblies: [
          {
            file: 'plugins/disabled/MatchZy/MatchZy.dll',
            unresolved: [{ kind: 'method', reference: 'ConVar::Find', why: 'has no method Find' }],
            obsolete: [],
          },
        ],
      }),
    })
    expect(verdict.state).toBe('red')
    expect(verdict.unresolved).toEqual([
      'plugins/disabled/MatchZy/MatchZy.dll: method ConVar::Find — has no method Find',
    ])
  })

  it('anything else is "could not check", with the reason when there is one', () => {
    expect(
      compat.compatVerdict({ code: 3, stdout: '{"state":"unable","why":"no image"}\n' }),
    ).toMatchObject({
      state: 'unable',
      why: 'no image',
    })
    expect(compat.compatVerdict({ code: 2, stdout: '' })).toMatchObject({
      state: 'unable',
      why: 'css:compat exited 2',
    })
    expect(compat.compatVerdict({ code: 0, stdout: 'not json' })).toMatchObject({
      state: 'unable',
      why: 'not json',
    })
  })
})

describe('the CS0618 downgrade, and only the follow’s', () => {
  const PROPS = read(downgrades.PROPS)
  const down = (props = PROPS, issue = 57) =>
    downgrades.withDowngrade(props, { issue, repo: 'ezpug/ezpug-iron', version: '1.0.382' })

  it('writes one scoped group naming its issue, and reads it back', () => {
    const props = down()
    expect(props.endsWith('  </PropertyGroup>\n</Project>\n')).toBe(true)
    expect(downgrades.readDowngrade(props)).toEqual({
      issue: 57,
      repo: 'ezpug/ezpug-iron',
      problems: [],
    })
    expect(downgrades.readDowngrade(PROPS)).toBeNull()
    // Written again (a later follow), it replaces itself; never two groups.
    const again = down(props, 58)
    expect(again.match(/game:follow CS0618 downgrade/g)).toHaveLength(2) // the comment's and the label's
    expect(downgrades.readDowngrade(again)?.issue).toBe(58)
    // XML forbids "--" inside a comment, and MSBuild refuses the file over it.
    for (const comment of props.match(/<!--[\s\S]*?-->/g) ?? [])
      expect(comment.slice(4, -3)).not.toContain('--')
    expect(downgrades.downgradeProblems({ [downgrades.PROPS]: props })).toEqual([])
  })

  it('refuses a group that names no issue, names two, or holds more than CS0618', () => {
    const props = down()
    expect(
      downgrades.readDowngrade(props.replace('Tracking: #57', 'Tracking: #12'))?.problems,
    ).toEqual(["the game:follow CS0618 downgrade group's comment names #12 and links issue 57"])
    expect(
      downgrades.readDowngrade(props.replace(/Tracking: #57 \([^)]+\),/, 'see the issue,'))
        ?.problems[0],
    ).toMatch(/names no tracking issue/)
    expect(
      downgrades.readDowngrade(props.replace(';CS0618<', ';CS0618;CS0168<'))?.problems[0],
    ).toMatch(
      /must hold exactly <WarningsNotAsErrors>\$\(WarningsNotAsErrors\);CS0618<\/WarningsNotAsErrors> and nothing else/,
    )
  })

  it('refuses every other way to make CS0618 (or any warning) not an error', () => {
    const csproj = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup>X</PropertyGroup></Project>'
    const with_ = (x: string) => ({ 'plugins/A/A.csproj': csproj.replace('X', x) })
    expect(downgrades.downgradeProblems(with_('<NoWarn>$(NoWarn);CS0618</NoWarn>'))[0]).toMatch(
      /<NoWarn> silences CS0618/,
    )
    expect(downgrades.downgradeProblems(with_('<NoWarn>CS1591</NoWarn>'))).toEqual([])
    expect(
      downgrades.downgradeProblems(with_('<WarningsNotAsErrors>CS0618</WarningsNotAsErrors>'))[0],
    ).toMatch(/a WarningsNotAsErrors outside the follow's group/)
    expect(
      downgrades.downgradeProblems(
        with_('<MSBuildWarningsNotAsErrors>CS0618</MSBuildWarningsNotAsErrors>'),
      )[0],
    ).toMatch(/WarningsNotAsErrors outside/)
    expect(
      downgrades.downgradeProblems(
        with_('<TreatWarningsAsErrors>false</TreatWarningsAsErrors>'),
      )[0],
    ).toMatch(/TreatWarningsAsErrors is false/)
    expect(downgrades.downgradeProblems({ 'plugins/A/A.csproj': down() })[0]).toMatch(
      /belongs in plugins\/Directory\.Build\.props alone/,
    )
  })

  it('reads the projects the solution builds', () => {
    const projects = downgrades.solutionProjects(SOLUTION)
    expect(projects).toEqual(
      expect.arrayContaining([
        'plugins/EZPug.Core/EZPug.Core.csproj',
        'plugins/vendor/WeaponPaints/WeaponPaints.csproj',
        'plugins/EZPug.CssCompat/EZPug.CssCompat.csproj',
      ]),
    )
  })

  const answer = (state: string | number) => async () =>
    typeof state === 'number'
      ? { ok: false, status: state, json: async () => ({}) }
      : { ok: true, status: 200, json: async () => ({ state }) }
  const run = (props: string, over: Partial<Parameters<Downgrades['checkDowngrades']>[0]> = {}) =>
    downgrades.checkDowngrades({
      read: path => (path === downgrades.PROPS ? props : read(path)),
      token: () => 't',
      fetchImpl: answer('open'),
      ...over,
    })

  it('this tree carries no downgrade, and is checked without a token or the network', async () => {
    const result = await run(PROPS, {
      token: () => {
        throw new Error('asked for a token with nothing to check')
      },
      fetchImpl: async () => {
        throw new Error('went to the network with nothing to check')
      },
    })
    expect(result).toEqual({
      ok: true,
      lines: ['no warning downgrade; CS0618 is an error like every warning'],
      problems: [],
    })
  })

  it('green while the issue is open; red once it is closed or gone', async () => {
    const asked: string[] = []
    const open = await run(down(), {
      fetchImpl: async (url: string) => {
        asked.push(url)
        return { ok: true, status: 200, json: async () => ({ state: 'open' }) }
      },
    })
    expect(open).toMatchObject({
      ok: true,
      lines: ['CS0618 is a warning while ezpug/ezpug-iron#57 is open'],
    })
    expect(asked).toEqual(['https://api.github.com/repos/ezpug/ezpug-iron/issues/57'])

    const closed = await run(down(), { fetchImpl: answer('closed') })
    expect(closed.ok).toBe(false)
    expect(closed.problems[0]).toMatch(
      /^ezpug\/ezpug-iron#57 is closed and plugins\/Directory\.Build\.props still downgrades CS0618: move the call sites/,
    )
    expect((await run(down(), { fetchImpl: answer(404) })).problems[0]).toMatch(
      /#57, which does not exist/,
    )
  })

  it('without a token or the network it says "cannot check" and stays green', async () => {
    const tokenless = await run(down(), { token: () => null })
    expect(tokenless.ok).toBe(true)
    expect(tokenless.lines[0]).toMatch(/cannot check whether it is still open: no GitHub token/)

    const offline = await run(down(), {
      fetchImpl: async () => {
        throw new Error('getaddrinfo EAI_AGAIN api.github.com')
      },
    })
    expect(offline.ok).toBe(true)
    expect(offline.lines[0]).toMatch(/cannot check whether it is still open: getaddrinfo EAI_AGAIN/)
    expect((await run(down(), { fetchImpl: answer(503) })).lines[0]).toMatch(/GitHub answered 503/)
  })
})
