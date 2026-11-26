# Operations

The operator's reference for the orchestrator: what runs, what it reads, what it stores,
how it starts and stops. Written for someone standing at a terminal on the box at eleven
on a Saturday. The deploy itself has a runbook of its own beside this one —
**`ralph/DEPLOY.md`**, the first deploy, the backups, the rollback and what to do when
`gs.ezpug.com` is down; "Deploying" below is the reference around it. Budgets, the Dathost
template and the GSLT pool have their own sections; T38 adds the test that checks every
route, command and version this file names.

## The pieces

One process, `apps/orchestrator` (Hono on Node 22), over its own **Postgres** (the
ledger, the keys, the durable log — every table in "The schema" below) and its own
**Redis** (the stream hub's fan-out; a `PING` for `/healthz`). Nothing listens but the
orchestrator: every server and every node dials *it* (`docs/decisions.md` 5, 23), and the
platform speaks only the Match API (`docs/match-api.md`). Inside the process: the
**providers** (`sim` today; `dathost` and `nodes` with T16 and T12), the **match machine**
with its provisioning walk and deadlines, the **reaper**, the **webhook worker** and the
**stream hub** — "The match machine" below. Beside it, `apps/node` is **`ezpug-node`**, the
agent a venue box runs to become capacity: it enrols once, dials the orchestrator on the
node link and starts server containers from the CS2 image on request — `docs/nodes.md` is
its runbook, and the orchestrator's `nodes` provider that drives it is T12's. And
`apps/cli` is **`ezpug-iron`** (`pnpm iron`), the operator's terminal over the same Match
API the platform speaks — the section "`ezpug-iron`, the command" below.

Ports and every setting are decided in `.env.example` and nowhere else. Every name is
`EZPUG_IRON_*`, because the platform runs on the same box with `EZPUG_*` names of its own:

| Variable | Default | What |
| -------- | ------- | ---- |
| `EZPUG_IRON_BASE_URL` | `http://localhost:3430` | the orchestrator's own public origin — a client's `baseUrl`, what tokens and webhooks are minted against |
| `EZPUG_IRON_PUBLIC_URL` | — | the same value under the name the dev contract below uses; it wins over `EZPUG_IRON_BASE_URL` when both are set |
| `EZPUG_IRON_HOST` / `EZPUG_IRON_PORT` | `127.0.0.1` / `3430` | where the process binds; the container sets `0.0.0.0` and compose publishes |
| `EZPUG_IRON_PROVIDERS` | `sim` | the providers to register, comma-separated (`sim`, `dathost`, `nodes`; T3/T4/T12/T16) |
| `EZPUG_IRON_HUD_ADDON` | — | the HUD's Workshop id, handed to every server started afterwards (`docs/hud.md`, "The four switches"). A Dathost clone gets it, and MultiAddonManager's loader, only while the provider's `hud` canary is green on the build it runs (decision 40); a node gets it always, until PRD-10 T8. Anything but digits stops the boot |
| `EZPUG_IRON_DEPLOYMENT` | `ezpug` | which deployment this process is: the stamp on every ledger row and the Dathost `user_data` tag (below) |
| `EZPUG_IRON_DATABASE_URL` | — | `postgres://…`; `EZPUG_IRON_TEST_DATABASE_URL` is the Vitest database beside it |
| `EZPUG_IRON_DATABASE_POOL_MAX`, `…_IDLE_TIMEOUT`, `…_CONNECT_TIMEOUT`, `…_STATEMENT_TIMEOUT`, `…_LOG` | `10`, `30`, `10`, `15000`, `false` | pool tuning; the statement timeout is what keeps a runaway query from wedging the pool. Against the **test** database the pool and connect defaults are `5` and `5` instead — a dozen Vitest workers share one `max_connections` (T37c, T39a) — and either target takes an explicit setting |
| `EZPUG_IRON_REDIS_URL` | — | `redis://…` |
| `EZPUG_IRON_RATE_LIMIT_BURST` / `…_PER_SECOND` | `120` / `10` | the per-key token bucket (below) |
| `EZPUG_IRON_MIGRATE_ON_BOOT` | `false` | apply pending migrations before the port opens; the image sets it |
| `EZPUG_IRON_MIGRATIONS_DIR` | beside the code | where the migration SQL is, when it is not (`/app/drizzle` in the image) |
| `EZPUG_IRON_BOOTSTRAP_API_KEY` | — | **dev only**: adopt an API key with this exact secret at boot (below); refused under `NODE_ENV=production` |
| `EZPUG_IRON_API_KEY` | — | read by the **CLI**, not by the orchestrator: the key `ezpug-iron` authenticates with, environment only (below) |
| `EZPUG_IRON_CLI_URL` | `EZPUG_IRON_BASE_URL` | read by the **CLI**: which orchestrator to talk to; `--url` beats it |
| `NODE_ENV` | — | `production` refuses every dev-only door; **the image sets it**, so a dev world that pulls the image overrides it with `NODE_ENV=development` |

A missing or malformed variable fails the boot with its name in the message; the process
pings Postgres and Redis once before it listens, so a wrong URL is a boot failure, never a
first-request surprise. Connection strings are printed with the password masked.

## The dev world

```sh
pnpm dev:up      # Postgres and Redis from compose.yaml, waited healthy, both databases migrated
pnpm dev         # the orchestrator on the host, tsx watch, restarting on change
pnpm dev:status  # `docker compose ps`, a real query per service, and whether /healthz answers
pnpm dev:logs    # follow the stack
pnpm dev:down    # stop, keep the volumes
pnpm dev:reset   # drop the volumes and boot clean — asks first; a volume is a human's to destroy
```

`dev:up` copies `.env.example` to `.env` on a fresh clone and warns when
`EZPUG_IRON_DATABASE_URL` disagrees with the `EZPUG_IRON_POSTGRES_*` parts the container
reads. The compose project is `ezpug-iron-dev`, its containers `ezpug-iron-postgres` and
`ezpug-iron-redis`, published on loopback only, on the ports `.env.example` decides (5443,
6383 — the platform's world holds 5442 and 6382 on the same box).

Running the orchestrator *inside* another project's dev world is the next section; the
dev CS2 server is its own opt-in lane (`pnpm cs2:*`, "The CS2 server image" below) and
not part of `dev:up` — every clone needs Postgres and Redis, only the boxes that run
matches need 67 GB of game.

## The image, and running it inside another project's dev world

```sh
pnpm image:build   # ghcr.io/ezpug/ezpug-iron/orchestrator:dev, from docker/orchestrator/Dockerfile
```

`docker/orchestrator/Dockerfile` builds from the repo root: the workspace is installed
once, `@ezpug/orchestrator` and everything it depends on are built, the internal packages
are bundled into `dist/main.mjs`, and `pnpm deploy --prod` resolves the npm packages that
are left. The result runs as **`node` (uid 1000), never root**, exposes **3430**, carries
its `HEALTHCHECK` (`/healthz` through Node's own `fetch` — the image has no curl) and is
labelled with the commit it was built from. `pnpm image:build` gives it the local `:dev`
tag; CI publishes `ghcr.io/ezpug/ezpug-iron/orchestrator:<tag>` (T34), and a tag is
recorded in `docs/pins.md`.

**The dev contract.** Another project's `pnpm dev:up` — the platform's, today — brings this
service up beside its own. What it may rely on, and what this repo will not break without
a release note:

| What | Value |
| ---- | ----- |
| image | `ghcr.io/ezpug/ezpug-iron/orchestrator:<tag>` (`:dev` when built locally) |
| port | `3430` inside the container; publish it where you like |
| `NODE_ENV` | set it to `development` — the image defaults to `production`, and the bootstrap key is refused there |
| `EZPUG_IRON_PROVIDERS` | `sim` — the simulator needs nothing else in the world |
| `EZPUG_IRON_PUBLIC_URL` | the origin *the other project's containers* reach it on (`http://ezpug-iron:3430`), because it is what webhooks, player tokens and a server's link URL are minted against |
| `EZPUG_IRON_BOOTSTRAP_API_KEY` | an API key of this service's grammar — `ezik_` and 43 base64url characters — that the consumer decides |
| `EZPUG_IRON_DATABASE_URL` / `EZPUG_IRON_REDIS_URL` | its own Postgres and Redis; the image migrates on boot |
| `/healthz` | no key, `200` when the rails and the providers answer |

The bootstrap key is the whole reason a compose file can drive this service unattended: a
minted key is shown **once**, and a compose file has nobody to show it to — so the
consumer decides the secret, puts it in its environment and the orchestrator *adopts* it
at boot. It carries `matches`, `fleet` and `admin`, four concurrent servers and a
four-hour lifetime ceiling — and **no webhook secret**, because the consumer's
secret is the consumer's: register one with the `admin` scope it already holds
(`PUT /v1/keys/:keyId/webhook-secrets`) before the first match request names it
in `callbacks.webhookSecretId`. It is idempotent (a restart adopts the same key), and changing
the value **revokes** the previous one, so the environment is always the one truth about
which key the dev world holds. In production the variable fails the boot with its own name
in the message: mint a key instead.

```yaml
# the consumer's compose.yaml, in outline
ezpug-iron:
  image: ghcr.io/ezpug/ezpug-iron/orchestrator:dev
  environment:
    NODE_ENV: development
    EZPUG_IRON_PUBLIC_URL: http://ezpug-iron:3430
    EZPUG_IRON_PROVIDERS: sim
    EZPUG_IRON_BOOTSTRAP_API_KEY: ${EZPUG_IRON_BOOTSTRAP_API_KEY}
    EZPUG_IRON_DATABASE_URL: postgres://…
    EZPUG_IRON_REDIS_URL: redis://…
  ports: ['127.0.0.1:3430:3430']
```

A key of the right shape is one line: `printf 'ezik_%s\n' "$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"`.

## The CS2 server image

The other image this repo builds (`ghcr.io/ezpug/ezpug-iron/cs2`,
`docker/cs2/Dockerfile`): one Counter-Strike 2 dedicated server with everything EZPug needs
baked in. It is what `pnpm cs2:up` runs on this box, what `ezpug-node` starts on a venue
box (T11/T12), and where the Dathost template script takes its plugin set from (T18) — one
build, three destinations, because a server that runs a different plugin set than the one
that was tested is not a tested server.

```sh
pnpm cs2:build     # build it (the plugins are compiled inside the build), refusing below the disk floor, then tidy
pnpm cs2:install   # install/update app 730 into the cs2-data volume — ~67 GB, once
pnpm cs2:up        # run it on this box, host network, ports 27415 + 27420
pnpm cs2:status    # image built? game installed? container running, and what it said
pnpm cs2:logs      # follow it
pnpm cs2:console   # attach to the server console — detach with Ctrl-P Ctrl-Q
pnpm cs2:down      # stop it; the game install stays in the volume
pnpm cs2:canary    # the dev-node canary: the volume at Steam's build, N boots, lane rows, one verdict
```

**What is in the image, and what is not.** In: Metamod, CounterStrikeSharp (the release
that ships its own .NET runtime — the steamrt base has none), MatchZy, cs2-retakes with its
allocator, the WeaponPaints fork, `EZPug.Sdk` and `EZPug.Core`, and the `gamemodes/*/cfg` set. Every one of them is a pinned version with a
SHA-256 beside it in the Dockerfile and a row in `docs/pins.md`, and `pnpm lint` refuses a
disagreement between the two — including the one pin that lives twice, the
CounterStrikeSharp version the plugins compile against and the release that loads them.
Every plugin folder a manifest can name is there (the retakes pair since T23, the
WeaponPaints fork since T28); the core plugin's loader still warns and skips a plugin that
is not, and the orchestrator refuses an assignment naming one before it is ever sent.

Not in: **the game**. App 730 is ~67 GB installed from a ~71 GB download — measured on this
box in T10, not a guess — so it lives in the `cs2-data` docker volume and is installed once
by `docker/cs2/install-game.sh`, which is a separate entrypoint on purpose: a server that
installs its own game at boot is a server that downloads 67 GB on a Saturday because a
volume was pruned. The entrypoint refuses to start and names the command instead. Nothing
else in this repo downloads anything at runtime (decision 16).

**The dev build and production's** (PRD-04 T11a). Dathost updates its servers' CS2 itself
when Valve ships one. The `cs2-data` volume moves only when `pnpm cs2:install` runs, so the
dev node falls behind without anybody noticing, and the lane stops seeing what production
plays. T11's demo bug lived in exactly that gap: on 2026-09-23 the volume was on 1.41.7.8
and production on a build that writes demos somewhere else (below, "Where the file
lands"); after T11a brought it to 1.41.8.2, the dev node wrote them where Dathost does.
Nobody has to notice any more: the orchestrator's watcher sees Valve ship within fifteen
minutes and files the build's issue, and **`pnpm cs2:canary`** is the verb that brings the
volume to Steam's public build (it runs `cs2:install` itself when the volume trails, with
the lane held and no container running, because steamcmd writes into the files a running
server has open) and proves the image on it. `pnpm game:follow` runs it as one of its
phases. What happens on the day, and what still takes a hand, is "CS2 update day" (under
Health); `pnpm cs2:status` names the installed build (`steam.inf`'s `PatchVersion`).

**The build, by its three names** (PRD-10 T2; read off the Dathost template's `steam.inf`
and Valve's two feeds on 2026-10-24, the dev node's volume being gone that day). A CS2
build goes by four numbers, and nothing had written down which is which:

| Where | What it says (2026-10-24) | What it is |
| ----- | ------------------------- | ---------- |
| `steam.inf`, `PatchVersion` | `1.41.9.2` | **the build's id everywhere in this repo**: the version Valve's update check demands, the one every upstream fix names in its title, the one `pnpm cs2:status` prints |
| `ISteamApps/UpToDateCheck/v1?appid=730&version=0` | `required_version: 14192`, `message: "Server version required: 1.41.9.2"` | the PatchVersion with its dots removed, and the PatchVersion itself; Valve's, keyless; what MatchZy's `cs2_update_required` is about |
| `steam.inf`, `SourceRevision` | `11162119` | the engine's source revision — the number a server console prints, the owner's "server build" |
| `appmanifest_730.acf`, `buildid` = the steamcmd mirror's `public.buildid` (`api.steamcmd.net`, `info/730`) | `26144732` | Steam's name for the same build, the one a volume's `cs2:install` lands on, the owner's "client build" |
| `steam.inf`, `ServerVersion` / `ClientVersion` | `2000935` | the network protocol version, which a build may leave alone |

A server can be asked for the PatchVersion wherever it runs — a file on Dathost through
the files API, a file on a node's volume — so the watcher stores that as the build and
carries the other two on the fact as labels. The volume's `appmanifest_730.acf` reading
is T8's, when the node states its build in its hello.

**The dev-node canary, for the image (`pnpm cs2:canary`, PRD-10 T4).** "Boot a bump
several times before you trust it" (`docs/pins.md`, the git1468 lesson) is a verb:

```sh
pnpm cs2:canary                               # 8 boots, then the retakes and pug-2v1 rows
pnpm cs2:canary --boots 3 --rows retakes      # fewer of each; --rows none plays no row
pnpm cs2:canary --lock-token "$(cat token)"   # inside a hold of the lane somebody else has
```

In order: it takes the lane lock like any row (or checks the hold it was handed, and then
takes, refreshes and releases nothing); refuses while any CS2 container runs; refuses an
image whose `build.json` names another CounterStrikeSharp than the tree pins (`pnpm
cs2:build` first); reads Steam's public build (Valve's `UpToDateCheck`) and the volume's
`steam.inf`, and runs `cs2:install` when the volume trails or is empty. "No delta" (below)
fails with its cause named and is not retried, since `install-game.sh` already revalidated
once. Then it boots the image N times through the dev orchestrator's `nodes` provider. A
boot is one match with nobody on it, cancelled the moment it is `ready`. Each boot is
timed from the request to CounterStrikeSharp's first console line (`CSSharp:
Initializing`) and to `server_ready`. Its console is kept in
`.cache/cs2-canary/<run>/boot-<n>.log`. Then it plays the named rows through the lane's
own test (`EZPUG_CS2_CASES=<row>`, `EZPUG_CS2_LANE_TOKEN` = its hold), one at a time.

It is **red** on a boot with no `server_ready` 60 s after its request (a hang), on a
`Failed to find signature`, a breakpad, `SERVER EXITED` or a segfault in the console, on a
boot that fails, or on a red row. A red boot skips the rows. The verdict is one file,
`.verify/cs2-canary-<build>.json`:

```json
{ "build": "1.41.9.2", "sourceRevision": "11162119", "steamBuildId": "26144732",
  "image": "<build.json's commit>", "imageRef": "ghcr.io/ezpug/ezpug-iron/cs2:dev",
  "pins": { "metamod": "…", "counterstrikesharp": "…", "matchzy": "…", "multiaddonmanager": "…" },
  "boots": [{ "cssMs": 4100, "readyMs": 7300 }], "rows": { "retakes": "green", "pug-2v1": "green" },
  "state": "green", "reason": null, "at": "…" }
```

Alongside the file it prints one line on stdout. It exits 0 when green and 1 when red. A
**refusal** (the lane, a running container, a stale image, a volume it could not bring to
the build, no dev orchestrator or no healthy `nodes` provider) judges nothing. It writes
no file, exits 2 and names what stopped it. It needs the dev world: `pnpm dev` with
`EZPUG_IRON_PROVIDERS` naming `nodes`, and `pnpm dev:node up`. `pnpm game:follow` (T5)
calls it, and `docs/hud.md`'s drill after an update starts with it.

**When Steam will not serve a delta.** To update a depot, steamcmd first fetches the
manifest of the build that is installed. An anonymous login only gets a manifest's request
code while some branch still carries that build, and Valve prunes its versioned branches.
So a volume that fell a few releases behind fails with `App '730' state is 0x6 after update
job`, even with `--validate`. The content log shows the cause as `Failed to get manifest
request code, 'Access Denied'` for the *installed* manifests. The new ones download fine.
That is what happened in September 2026, when 1.41.7.8 left the branch list. It is not
a login Valve now wants. `install-game.sh` handles it by itself. It reads the refused
depots from the content log, removes them from the app manifest's `InstalledDepots`, and
runs the update again with `validate`. That makes steamcmd check the files on disk against
the new manifest and download only what differs. The app manifest from before the edit
stays as `appmanifest_730.acf.before-revalidate` until the second pass has succeeded.

Two things the first real boot taught, both now handled by the image and worth knowing
when one of them resurfaces:

- **`steamclient.so`.** A dedicated server dlopens it from `~/.steam/sdk64` and, without
  it, exits **0** moments after its plugins load — a clean shutdown to every eye, and a
  silent boot loop under a restart policy. steamcmd only writes it on its first run, so
  the image does that run at build time (as the `steam` user; as root steamcmd dies with
  "Failed to load steamconsole.so").
- **The RCON password is never on the command line.** The engine strips `+rcon_password`
  from the line it prints, but CounterStrikeSharp echoes the raw command line at boot, so
  it would land in `docker logs` in clear. It is written to a `0600 cfg/ezpug/rcon.cfg`
  and `+exec`'d instead, which also keeps it out of `/proc/*/cmdline`.

**Every boot** (`docker/cs2/entrypoint.sh`): the image's `addons/` is copied over the
volume's, the Metamod line is put back into `gameinfo.gi` if a game update removed it, the
cfg set is copied into `game/csgo/cfg/` (each gamemode's `cfg/` by name — a bind mount of
the checkout's `gamemodes/` wins, so editing a cfg here is a restart and not a rebuild),
Steam's client libraries are put where the server looks for them, and `cs2` is `exec`'d so
it is PID 1: signals reach the game and `docker attach` is a real console.

**Workshop maps** (PRD-05 T1). A `workshop/<id>/<name>` plan is hosted by its id: the core
plugin's loader says `host_workshop_map <id>`, and MatchZy's `maplist` carries the bare id
for a series' later maps. The server downloads the map from Steam anonymously the first
time any server on the volume hosts it; no GSLT is needed. The download lands in the
`cs2-data` volume under `game/bin/linuxsteamrt64/steamapps/workshop/content/730/<id>/`, so
every later server on this box starts from the cache. Measured on the dev node on
2026-09-24: AIM Map (3084291314, 112 MB) took about **9 s** cold, from
`host_workshop_map` to the level change. The engine then names the map by its own name
(`aim_map`), never by the id. CS2 also filters console commands on a workshop map: it
refuses every command and convar outside a short list, whoever sends it, and says
`DISALLOWED WORKSHOP CONVAR: …` in the console. On AIM Map that took MatchZy's `live.cfg`
(overtime, halftime, timeouts, `mp_backup_round_auto`) and `tv_enable`. So the image
starts CS2 with `-disable_workshop_command_filtering`, and the Dathost provider sets the
same switch on every server it allocates
(`cs2_settings.disable_workshop_command_filtering`). If the `DISALLOWED` lines are back,
one of those two has gone.

**Where home is.** The container passes `EZPUG_IRON_URL` and `EZPUG_SERVER_TOKEN` through
to the plugin, which also accepts `game/csgo/ezpug.json` (what the Dathost provider uploads,
T16). With neither, the plugin loads **unlinked**: it works, every event is dropped, and
both the boot log and `ezpug_status` say so. The boot log names the orchestrator's host and
never the token; `-usercon` gets a password that is minted per boot and not logged unless
`EZPUG_IRON_CS2_RCON_PASSWORD` chose one.

**`FollowCS2ServerGuidelines: false`.** CounterStrikeSharp ships a flag that refuses to
read or write a handful of controller fields, `m_iCompetitiveRanking` and
`m_iCompetitiveRankType` among them — the two EZ Rating is drawn with (decision 21). The
image writes a `core.json` from the pinned release's own `core.example.json` with that one
key flipped, so every other key stays whatever upstream ships and a rename upstream fails
the build rather than passing quietly. **The risk is Valve's to take:** the guideline asks a
server not to alter what a client shows about a player's *Valve* rank, and a server that
flouts the guidelines can be refused a GSLT — which would cost the Dathost half of the fleet
its public listing. What EZPug draws is its own number, on a private league's servers, on a
scoreboard nobody mistakes for matchmaking, and nothing is ever written back to Steam.
**The skins layer needs the same flag** (PRD-02 T28): the WeaponPaints fork writes the
inventory and attribute fields the guidelines cover, which is what upstream's README asks
for too, so decision 20 buys no new risk — the one already taken for the rating covers both.
Turning the flag back on is one line here and costs the rating and the skins: the plugin
warns once and draws nothing (T27), and every player keeps default items.

**No GSLT.** A Steam Game Server Login Token is leased per running server and the pool
exists for Dathost (T17); without one CS2 accepts LAN connections, which is all this box and
a venue node ever need. Bots are allowed — `bot_quota` is a cfg and a request's cvar, not an
image decision.

### MatchZy-Enhanced, our fork

The image's MatchZy is **our fork of MatchZy-Enhanced**,
[`ezpug/MatchZy-Enhanced`](https://github.com/ezpug/MatchZy-Enhanced) (PRD-04 T2b,
decision 19 as amended). It is a GitHub fork of upstream (`Auto-Tournament/cs2-plugin`,
formerly `sivert-io/MatchZy-Enhanced`, MIT). Its default branch, `ezpug`, is one upstream
release tag plus a short series of commits titled `ezpug: …`, and nothing else. `EZPUG.md`
in the fork says what each commit changes. In short, a simulated match can leave a seat to
a person (`"players": { "<steamid>": { "name": "tk", "simulated": false } }`). No bot is
spawned for that seat, the ordinary ready gate waits for the person, and the warmup
watchdog never starts the match without them. The last commit of the series sets
`ModuleVersion` to `<upstream>-ezpug.<n>` and carries the release workflow.

**Releasing it.** Push a tag `v<upstream>-ezpug.<n>` on the `ezpug` branch. The fork's
`.github/workflows/ezpug-release.yml` runs its xUnit suite, checks that `ModuleVersion`
says the tag's version, builds the zip in upstream's layout (`MatchZy-<version>/addons/…`,
`MatchZy-<version>/cfg/MatchZy/…`) and publishes a GitHub release with the zip and its
`.sha256`. Then pin it here: `MATCHZY_VERSION` and `MATCHZY_SHA256` in
`docker/cs2/Dockerfile`, the MatchZy-Enhanced row of `docs/pins.md` (version, tag, commit),
`pnpm cs2:build`, the lane (`EZPUG_CS2_TESTS=required`, at least the `mixed-pug` and
`pause` rows), `pnpm dathost:image` and `./scripts/deploy.sh`. Upstream's own `Release`
and stale-issue workflows are disabled on the fork.

**A release between rebases** (`ezpug.2`, …) is a fast-forward of `ezpug`, not a rewrite:
the change as its own `ezpug: …` commit, then `ezpug: release <version>` moving
`ModuleVersion`, pushed without force, then the tag. A rebase folds the release commits back
into the last one. The fork builds against the CounterStrikeSharp.API the image ships
(1.0.381, `net10.0`, since `ezpug.2`) with obsolete APIs as build errors (`CS0612`, `CS0618`,
`CS0619`), so an API CounterStrikeSharp is about to delete fails the fork's build, not a
server's load. When a CounterStrikeSharp bump obsoletes something the fork uses, the next
fork release moves its reference to that version and migrates. Until then the release
binary keeps working on the newer runtime.

**Rebasing onto a new upstream release.** Work in the reference clone, whose `ezpug`
remote is the fork:

```sh
cd references/MatchZy-Enhanced
git fetch origin --tags                  # upstream
git fetch ezpug
git checkout ezpug && git reset --hard ezpug/ezpug
git rebase --onto v<new> v<old> ezpug    # replays only the ezpug: commits
# conflicts: SimulationMode.cs, ReadySystem.cs and ReadyEventHelpers.cs are where
# upstream moves; keep upstream's change and re-apply the guard it now lacks
sed -i 's/ModuleVersion => ".*"/ModuleVersion => "<new>-ezpug.1"/' src/MatchZy.cs
git commit --amend -a --no-edit          # the version lives in the release commit
dotnet test tests/MatchZy.Tests -c Release
dotnet build -c Release                  # the plugin itself compiles
git push --force-with-lease ezpug ezpug
git tag -a v<new>-ezpug.1 -m "MatchZy-Enhanced <new> + the ezpug patch series"
git push ezpug v<new>-ezpug.1
```

Then pin it as above. Before the lane, read upstream's changes to `SimulationMode.cs`
for the three lines `SimulationLog` transcribes (decision 19, PRD-03 T7a). A test renders
their format strings out of this clone, so a reworded line fails `pnpm verify`. Re-read
the upstream diff for new code that sets `teamReadyOverride` or calls `HandleMatchStart`
from simulation mode, too: each one needs the same `SimulationHasHumans()` guard.

## Releasing: CI and the tags

Every push and every pull request runs `pnpm verify` in GitHub Actions
(`.github/workflows/verify.yml`): strict typecheck, Biome with the lint guards, Vitest,
`turbo boundaries`, `dotnet build -warnaserror` and `dotnet test`. No CS2, no Dathost, no
database — those tiers are local and opt-in, and CI is the tier every clone can reproduce.
That workflow is also *reusable*: the release workflows call it with `uses:`, so there is
one definition of green and a tag runs exactly what a pull request ran.

Nothing is released by pushing to a branch. Five tag prefixes, one artifact each:

| Tag | What it publishes | Workflow |
| --- | ----------------- | -------- |
| `match-api@x.y.z` | `@ezpug/match-api` to npm, with provenance, after `pnpm verify:extended` | `release.yml` |
| `orchestrator@x.y.z` | `ghcr.io/ezpug/ezpug-iron/orchestrator`, `linux/amd64` + `linux/arm64` | `images.yml` |
| `node@x.y.z` | `ghcr.io/ezpug/ezpug-iron/node`, `linux/amd64` + `linux/arm64` | `images.yml` |
| `cs2@x.y.z` | `ghcr.io/ezpug/ezpug-iron/cs2`, `linux/amd64` (the only platform Valve ships a server for) | `images.yml` |
| `plugins@x.y.z` | `ezpug-plugins-x.y.z.zip` on the tag's GitHub release | `plugins.yml` |

```sh
node scripts/release.mjs version 0.11.2        # the package: bump + CHANGELOG, then commit
git tag match-api@0.11.2     && git push origin match-api@0.11.2
node scripts/release-image.mjs plan cs2@0.1.1  # an image: what that tag would publish
git tag cs2@0.1.1            && git push origin cs2@0.1.1
git tag plugins@0.1.1        && git push origin plugins@0.1.1   # after the csproj's <Version>
```

The numbers above are the *next* ones on purpose: the first release went out on
2026-09-08 as `orchestrator@0.1.0`, `node@0.1.0`, `cs2@0.1.0`, `plugins@0.1.0` and
`@ezpug/match-api` `0.10.0`, and a version the registry already serves is refused rather
than overwritten. `docs/pins.md` is where what-is-live is written down.

**Another registry.** `publish` and `smoke` take `--registry <url>` (or read
`npm_config_registry`), because npmjs has no login on this box: the platform's dev world
reads `@ezpug/match-api` from the box's Verdaccio at `http://172.17.0.1:4873/`, so a
release goes there the day it is cut and to npmjs the day the owner logs in.

```sh
npm whoami --registry http://172.17.0.1:4873          # ezpug-box
node scripts/release.mjs publish --registry http://172.17.0.1:4873
```

**The images.** `scripts/release-image.mjs` is the table — which Dockerfile, which
platforms, which registry tags — and the workflow parses no tag itself. A release publishes
`x.y.z`, the moving `x.y` and `latest` (a prerelease only its exact version), refuses a
version the registry already serves rather than overwriting a released artifact, builds
each platform on its *own native runner* rather than under qemu, writes the human-readable
tag once as a manifest list over the per-platform digests, and attests build provenance
against it. Each image carries the commit it was built from as
`org.opencontainers.image.revision`, which is what a rollback asks an image about. A
`workflow_dispatch` run is the dry run: the same build, no push.

**The plugin zip** is `plugins/publish.sh`'s tree — `EZPug.Core`, one copy of `EZPug.Sdk`
in `shared/`, the SDK gamemodes under `plugins/disabled/` — zipped as an `addons/` tree
that unpacks into a server's `game/csgo/`. It is for a server this repo does not build the
image for; ours have it baked in. The tag has to name the version
`plugins/EZPug.Core/EZPug.Core.csproj` carries, and the check reads it out of the
`build.json` in the tree that was just built, so the artifact itself is the witness.

**What pins what** is `docs/pins.md`: the image names, their platforms, and which tag a
deployment is on. The platform pins the orchestrator image in its own compose
(`EZPUG_IRON_IMAGE`); production here pins it with the same variable in
`.env.production`, which `compose.prod.yaml` reads; a node pulls the node image and the CS2
image it starts servers from (`docs/nodes.md`). A bump is a commit in the consumer, never a
moving tag.

## Deploying

`gs.ezpug.com` runs on this box, in its own compose project, behind the Traefik that
already fronts everything else on it (decision 11). **`./scripts/deploy.sh` is the whole
deploy**, and its smoke step is what "deployed" means. `ralph/DEPLOY.md` is the runbook —
the first deploy on a fresh box, the backups, the rollback, the Saturday. What follows is
the shape of it.

```sh
pnpm verify && pnpm verify:extended   # the gate; the deploy does not run it for you
./scripts/deploy.sh                   # preflight → build → migrate → up → routes → smoke → tidy
./scripts/deploy.sh smoke             # …or any one step, alone
pnpm prod:ps                          # what is running
pnpm prod:logs                        # follow
pnpm prod:down                        # stop; the volumes stay
```

Every step is idempotent — running the whole thing twice in a row is a no-op the second
time, which is what makes re-running a failed deploy the normal way to finish it.

**The disk is part of the deploy** (PRD-03 T15a). This box's root disk filled three times in
September 2026, from build cache nobody used, dangling images and container logs nobody
capped. So both scripts that build an image, `deploy.sh` (in `preflight`) and `pnpm cs2:build`,
refuse to start with less than `EZPUG_BUILD_MIN_FREE_GB` (default 20) free where Docker keeps
its data. When they refuse, they print `df` and `docker system df`. After a deploy whose smoke
is green, or a build that worked, they remove dangling images and prune build cache older than
`EZPUG_BUILD_CACHE_MAX_AGE` (default `168h`). They also cap what is left at
`EZPUG_BUILD_CACHE_MAX_SIZE` (default `20GB`, least recently used first), because the age cap
alone reclaimed nothing on the day it was measured. `./scripts/deploy.sh tidy` does the same by
itself. `scripts/docker-hygiene.sh` holds both rules.

Every compose service, and the CS2 container `ezpug-node` creates, caps its json log at
3 × 10 MB. The lane keeps its newest 30 runs in `.cache/iron-match`. `pnpm dathost:image` keeps
only the extraction of the image that is on the box now.

Some things are **never** done, by these scripts or by hand. `docker volume prune` and
`docker system prune --volumes` are out, because the CS2 install is a 68 GB volume whose
container is usually stopped, so Docker lists it as reclaimable, and other projects' data
sits beside it. `/etc/docker/daemon.json` is never edited and dockerd is never restarted,
because every project on the box would restart with it.

**What these rules never remove: a tagged image.** `docker image prune` without `-a`
leaves `ghcr.io/ezpug/ezpug-iron/cs2:dev` alone, and so does the box's nightly
`docker builder prune` (`/etc/cron.d/docker-cache-trim`). An `image prune -a` or a
`system prune -a` by hand does not: the dev CS2 container is usually gone, so nothing
uses the image and it goes (it was, before 2026-11-24). Nothing that matters waits on it
any more — `pnpm game:follow` builds this tree's image when the box has none to check the
template with ("`pnpm game:follow`", below) — but `pnpm dathost:image` by hand still
needs `pnpm cs2:build` first.

**The three files.** `compose.prod.yaml` is the stack (its own Postgres and Redis on named
volumes, the orchestrator published on `172.17.0.1:3431` and nowhere else, no CS2 — nodes
are elsewhere). `docker/traefik/ezpug-iron.yml` is the front door, installed by the
`routes` step at `/opt/traefik/routes/ezpug-iron.yml`, the one path outside this repo a
deploy writes. `.env.production` (gitignored, `.env.production.example` is its template) is
every production value, read twice: compose interpolates from it and the orchestrator
container takes it verbatim, so a value is written once and the hostnames in it are compose
service names.

**Where the image comes from.** By default the deploy builds this checkout into
`ezpug-iron/orchestrator:latest` and keeps the one it replaced as `:previous`, which is
what `deploy.sh rollback` puts back. Set `EZPUG_IRON_IMAGE` in `.env.production` to a
published tag (`ghcr.io/ezpug/ezpug-iron/orchestrator:x.y.z`) and the `build` step *pulls*
it instead — a released tag can never be quietly overwritten by a local build, and rolling
back becomes bumping that line.

**Migrations run with a dump in front of them.** `deploy.sh migrate` brings up Postgres and
Redis, takes a `pg_dump` into `EZPUG_IRON_BACKUP_DIR` on the host, then applies what is
pending — as its own step, with its own exit code, before any serving container is
replaced. A failed migration therefore leaves the previous release serving. Migrations are
additive-safe by rule, so the dump is not a plan for undoing one; it is the answer to the
failure additivity does not cover, and it is a credential in its own right (see "What this
database holds in clear, and why").

**The first API key of a deployment** is the one thing production cannot get over the Match
API: `EZPUG_IRON_BOOTSTRAP_API_KEY` is refused under `NODE_ENV=production`, and
`ezpug-iron keys create` needs an `admin` key to already exist. So the image carries
`dist/mint-key.mjs` and `./scripts/deploy.sh key --name operator --scopes admin,matches,fleet`
runs it: the secret is printed once, goes into `.env.production` as `EZPUG_IRON_API_KEY`,
and every key after it — the platform's, with its own budget — is minted by the CLI.

**The smoke** is what the deploy calls done: `/healthz` on the bridge (the container,
past Traefik and past DNS) and over public TLS, `http` redirecting to `https`, and
`GET /v1/capacity` answering `200` with the operator key and `401` without one. The key
reaches curl on stdin (`--config -`), never in argv — the same rule the CLI holds itself to.

### Rolling back a plugin

A plugin is not a thing a server has a version of. Every plugin EZPug runs — `EZPug.Core`,
the SDK beside it, MatchZy, retakes and its allocator, the WeaponPaints fork — is baked
into `ghcr.io/ezpug/ezpug-iron/cs2` and a server takes that image whole (decision 16).
**So rolling one back is rolling the image tag back**, and the only question is where the
tag is written for the half of the fleet you mean.

First, know what actually ran. Two witnesses, and they cost nothing:

- the orchestrator's own log, which prints the plugin's version out of every `hello` the
  moment a server dials in — `link <server>: hello from plugin 0.1.0 on de_mirage, idle`;
- `addons/counterstrikesharp/plugins/EZPug.Core/build.json` inside the image or on the
  Dathost template — the SDK version, the core's, the CounterStrikeSharp it was compiled
  against, and the commit `plugins/publish.sh` built them from. `pnpm dathost:image
  --check` reads it for you and goes red when the template drifted from this checkout.

Then move the tag where the servers come from:

```sh
# a venue node: the agent's environment names the image it starts servers from
ezpug-iron nodes drain saarlan-1                     # finish what is playing, take no more
# on the venue box: EZPUG_NODE_IMAGE=ghcr.io/ezpug/ezpug-iron/cs2:0.1.0 in the agent's env,
# then restart the agent — it pulls the tag at boot
ezpug-iron nodes drain saarlan-1 --undrain

# Dathost: the template is the image, so rebuild it from the older one
docker pull ghcr.io/ezpug/ezpug-iron/cs2:0.1.0
pnpm dathost:image --image ghcr.io/ezpug/ezpug-iron/cs2:0.1.0 --dry-run   # what moves
pnpm dathost:image --image ghcr.io/ezpug/ezpug-iron/cs2:0.1.0             # …and move it

# a server whose image this repo does not build: the zip on the `plugins@x.y.z` release,
# unpacked over game/csgo/, then restart it
```

**A running server keeps the plugin it booted with.** Neither path touches a container that
is already playing, which is the point of draining first: a node restarted under a live
match would take the match with it, and a Dathost clone was copied from the template at
allocate and never looks at it again. `matches command <id> rcon --command 'css_plugins
reload EZPug.Core'` exists and is not the rollback — it reloads what is *on that box's
disk*, which is the version you are trying to leave.

**The orchestrator needs no rollback of its own for this.** A gamemode manifest names the
plugin folders a match wants; the orchestrator refuses an assignment naming one the server
did not report in its `hello`, and the core plugin's loader warns and skips one that is not
there. An older image with a folder the newest manifest expects is therefore a refusal at
the door with the folder's name in it, not a match that starts and then behaves strangely.

**The Match API is the thing that must not move backwards.** Rolling a plugin back rolls
back what it can *emit*; the vocabulary it emits into is `@ezpug/match-api`, which only
grows (decision 24). So an old plugin against a new orchestrator is a plugin that says less
than it could, never one that says something unparseable — and that asymmetry is why this
whole section is four commands and not a migration plan.

## Health

`GET /healthz` needs no key. It answers `200 { ok: true, service: "orchestrator", checks }`
when every rail answers, `503` otherwise, and `503 { state: "draining" }` from the first
moment of a shutdown. `checks` has one entry per rail — `database`, `redis`, and
`providers` by id — each `{ ok, latencyMs, error? }`; a rail that does not answer within
two seconds is `ok: false` with `no answer within 2000ms`. Compose's healthcheck, the
deploy smoke and `pnpm dev:status` all read this one route.

### Provider health and the fleet facts

`GET /v1/fleet/providers` answers `{ id, healthy, drained, lastCheckedAt, lastError,
servers }` per provider, and it is a **read of something a timer keeps fresh**, not a call
that might hang. Every 30 seconds the probe loop
(`apps/orchestrator/src/providers/probes.ts`) asks each provider the cheapest question it
has — Dathost `GET /account`, the node provider how long ago its nodes were heard from,
the sim in-process and therefore always up — bounded to five seconds, and writes the
answer into the registry. A provider with no probe of its own is asked for its
`offerings()`. `/healthz` asks the same question live, so an orchestrator whose Dathost
credentials stopped working is not healthy even while its offering cache is warm.

The first pass that finds a provider unreachable says **`fleet.provider_unreachable`
once** — into every open match with a ledger row on it, carrying when the incident began
and the error that proved it. A pass that finds it still unreachable says nothing more; a
successful probe closes the incident, and the next outage is a new one worth a new fact.
The adapters already swallow a blip (Dathost retries a 5xx and a dropped socket three
times inside one call), so a probe that fails here has failed for long enough to matter.

The node provider is unhealthy only when **every** enrolled node is off the wire: one
venue box being off on a Tuesday is capacity news (`available: 0`, and
`fleet.node_disconnected` for a match that was on it), not a provider outage. A deployment
with no node enrolled is healthy and empty.

The other three fleet facts come from where they happen: `fleet.node_disconnected` from
the node provider once a node has been silent for its grace window,
`fleet.orphan_found` from the reaper, `fleet.budget_threshold` from the budget sweep.

**Where they are POSTed.** A key that registered a fleet webhook hears all four there,
signed with the secret that registration named — one endpoint for the console tile that
watches the fleet, instead of a subscription to every open match:

```sh
curl -sS -X PUT https://gs.ezpug.com/v1/keys/$KEY_ID/fleet-webhook \
  -H "authorization: Bearer $ADMIN_KEY" -H 'content-type: application/json' \
  -d '{"fleetWebhook": {"url": "https://ezpug.com/hooks/fleet", "secretId": "whsec-2026-09"}}'
```

The envelope is unchanged — same `matchId`, same `seq`, same signature scheme — and
`GET /v1/matches/:id/events` still replays it on the match. `{"fleetWebhook": null}`
clears it and the facts go back to each match's own callback. A `secretId` the key never
registered is refused: an endpoint whose envelopes carry a `kid` nothing can verify fails
silently at three in the morning.

### The build watcher (PRD-10 T2)

Beside the probes, on the same clock, **the build watcher**
(`apps/orchestrator/src/game/watcher.ts`) reads the world every
`EZPUG_IRON_GAME_WATCH_INTERVAL_MS` (fifteen minutes; a build is hours apart and Valve's
endpoints are not ours to hammer) and turns what moved into **facts with a time** — never
an edit, never an alert that names a dead server. Why the orchestrator and not a cron: it
is the one process that is always up, holds the store, the clock, the registry and the
health route the platform polls every 30 s; a scheduled script on the box would be a second
writer with no door and no fake (decision 37).

What it reads, each bounded to twenty seconds and each on its own, so one silent feed never
hides the other: **Steam's public CS2 build** from Valve's own
`ISteamApps/UpToDateCheck/v1?appid=730&version=0` (no key) first and the steamcmd mirror
(`api.steamcmd.net`, its `info/730` document) as the second reading; **a provider's own servers** where
the provider can be asked (`provider.gameBuild()` — Dathost reads the template's
`steam.inf` through the files API); and **the upstream releases** of every pinned plugin
(GitHub's releases API for CounterStrikeSharp, MultiAddonManager and our MatchZy fork,
Metamod's drop for Metamod; anonymous at 60/h with the refusal's own reset honoured, or
`EZPUG_IRON_GITHUB_TOKEN` when set). The id of a build is the game's own `PatchVersion`;
"The build, by its three names" under the CS2 image section says which number is which.

What it writes, append-only into `game_facts`: **`game.build_moved {from, to, observedAt,
steamBuildId, sourceRevision, pins}` once per build**, the moment Steam's build is not the
one this deployment last saw — and every provider's picture then reads the new build with
both canaries `unproven` (T3 and T6 write the verdicts) — and **`game.upstream_released
{repo, version, publishedAt, pinned}` once per release** that is not the version the stack
pins. A provider with its own reading follows it, not Steam: a template still on
yesterday's build is on yesterday's build, whatever Valve shipped an hour ago. The first
tick of a fresh deployment is a move from nothing, so production's own build gets its row
and its issue too.

**One GitHub issue per build**, titled `CS2 build <PatchVersion>` (with the source
revision when a server was asked), filed through the REST API on `game.build_moved` and
*commented* — never a second issue — on every verdict and every upstream release it is
waiting for. Without `EZPUG_IRON_GITHUB_TOKEN` the fact and the health still move and the
log says `no issue filed: no EZPUG_IRON_GITHUB_TOKEN`: a dev box files nothing. The deploy's
preflight writes the box's `gh auth token` into `.env.production` when the line is absent
(announced, never printed), so detection files its issue from the first deploy; the owner's
fine-grained PAT (`issues: write` on `ezpug/ezpug-iron` only) replaces it when minted. The
token is in no log, no fact and no health read.

What a client reads: `GET /v1/fleet/providers` carries `game: { build: { id, since } |
null, stack, canary, hud }` per provider — a build, one opaque stack revision, two
verdicts, and no plugin's name — and `GET /v1/fleet/game` the world's build, the upstreams
with the newest release seen, every provider's picture and the recent facts
(`docs/match-api.md`, "Fleet"). The dev world reads a scripted world instead when
`EZPUG_IRON_GAME_FEEDS_URL` names one (`game/fake-feeds.ts` serves all four feeds under one
origin; refused in production), which is how a fictional build is rehearsed end to end
without a rental.

```sh
curl -sS https://gs.ezpug.com/v1/fleet/game -H "authorization: Bearer $FLEET_KEY" | jq .build
```

**The node pool states its own picture** (PRD-10 T8, decision 41). The watcher's stored
picture is not what `nodes` reads while a node is connected: every node's `hello` says its
volume's build and its image's proof, and the `nodes` provider's `game` is those, held
against each other live (`docs/nodes.md`, "When the game updates"). It is green when every
node's volume holds the build its image was proven on, and `unproven` otherwise with the
node and both builds in the reason. It is never red and never unhealthy.

### The canary (PRD-10 T3)

A build move is a question, and **the canary** (`apps/orchestrator/src/game/canary.ts`)
is how it gets answered before a player asks it: the match the owner ran by hand on
2026-10-23, played by the orchestrator itself. `pug` on `de_dust2`, nobody rostered, four
of the engine's own bots by rules (`bot_quota` and friends in `rules.cvars`, a warmup
nobody readies for), two rounds, `requirements.provider` pinned. **No puppets**: a canary
is bots and rules, so `simulation` and its scope are not part of it.

**When.** Unattended when the watcher sees the build of a provider whose game its vendor
updates move (`provider.updatesItself`; Dathost, because Dathost moves its servers' CS2
the hour Valve ships). On demand for any provider through `POST /v1/fleet/game/canary
{ provider, hud? }`:

```sh
curl -sS -X POST https://gs.ezpug.com/v1/fleet/game/canary \
  -H "authorization: Bearer $FLEET_KEY" -H 'content-type: application/json' \
  -d '{"provider":"dathost"}' | jq .
```

**The money has a wall of its own.** The match runs on the `canary` key, which the
orchestrator mints at its first boot and adopts at every boot after. The key has the
`matches` scope only, one server at a time, ten minutes a server, and a monthly ceiling
from `EZPUG_IRON_CANARY_MONTHLY_CENTS` (default 200; a boot moves the key's ceiling to
it). A canary that hangs is cut by the key's lifetime, not by this module's good
behaviour. Its secret is drawn at the mint and shown nowhere: the orchestrator acts as the
key in process. Its webhooks go to `webhooks.invalid`, because the orchestrator reads its
own canary off the match's log.

**How a bots-only pug starts.** MatchZy waits for its roster to ready up, and an anonymous
bot never types `.ready`. So the canary does what `iron-match.mjs --force-start` does, one
step a poll, through the fleet's RCON door (recorded in the row's RCON audit under the
canary key):

1. `bot_kick; bot_quota 0` when the match is `ready`.
2. `css_start`.
3. `bot_quota 4` once the match is `live`.
4. `mp_warmup_end`.
5. The Match API's own `unpause` (the front door, the key's `matches` scope), when the
   match then reads a `match_paused` nobody lifts. Bots joining a live map that had
   emptied make the engine restart the game. The core plugin restores round 1 from
   MatchZy's backup, and that restore is paused until the sides type `.unpause`, which a
   bot never does. Production's first canary stood paused for its whole ten minutes
   (2026-10-24). The canary asks at most three times, 30 s apart.

Steps 1 to 4 are the iron's own stack's words, never a client's.

**The verdict, per build and per `hud`.** Every five seconds the canary reads the match's
log, and the server's console through the provider's console door:

- **`green`** once `server_ready` came, the match went live and a `round_end` was heard.
  The match is force-ended there: two rounds are the ceiling, not the goal.
- **`red`** at the first fatal console line. These are `Engine2PreBreakpadDumpFunction`,
  `SERVER EXITED`, `Failed to find signature` and `cs2_update_required`. A run is also red
  when the match ends any other way: the 180 s boot deadline, a lost server or the ttl.
  The reason is one sentence. It names the pattern and quotes the lines that showed it,
  with `SIGNONSTATE_SPAWN` and MultiAddonManager's `Steam API Activated` quoted for
  context. It is redacted, at most 512 characters, and never the whole log. A crash
  cancels the match at once, so the server is not billed until the boot deadline.
- **`unproven`** until one of those. While a run plays, the reason reads "a canary is
  playing (attempt n, since t)".

Each verdict is a `game.canary_verdict` fact, a comment on the build's issue, and the
provider's `game.canary` (or `game.hud`). **A red canary makes the provider `healthy:
false`**, with `lastError` reading `canary red on build <id>: <reason>`, so the platform's
tile goes red without learning a word of this. One run per (provider, build, hud) plays at
a time: a second trigger is answered with the running one. A finished run may be played
again on demand, and `attempt` counts. A restart picks up every run that was started and
never decided, from the facts, and decides it off the match's log.

**What it refuses: the HUD's addon loader, and nothing else** (decision 38). A red or
unproven build keeps being served, because there is no safe alternative to a match.
Dathost's `configure` asks the canary's gate for every match while `EZPUG_IRON_HUD_ADDON`
is set. The loader and the id go onto a clone only when the provider's `hud` canary is
green on the build the clone runs, or when the match is itself the `hud` canary
(`{ "hud": true }`). That is the one match allowed to find out. Every other server is
configured without it, and the log says so per server. Its `hello` then truthfully lacks
`hud`. The `hud` canary (PRD-10 T6, decision 40) follows a green plain one unattended. A
node's containers are under the same gate through the image's own proof instead
(`docker/cs2/proven.json`, decision 41; "The build watcher" above).

### `pnpm game:follow`, and the policy of a patch (PRD-10 T5)

A pin bump used to be a Dockerfile edited by hand, a row in `docs/pins.md` remembered or
not, a rebuild and a hope (#13). It is one verb now (`scripts/game-follow.mjs`, decision 39):

```sh
pnpm game:follow css@1.0.378 metamod@1483 mam@1.7     # bump, prove, commit
pnpm game:follow mam@1.7.1 --dry-run                   # the plan and the diff; touches nothing
pnpm game:follow --auto --env-file .env.production     # the timer's line (below)
```

**The phases, in order**, each printed as it runs: `preflight` (a clean tree), `resolve`
(the release JSON, the artifact downloaded and its sha held to the release page's digest,
the Metamod pair), `template-check` (`pnpm dathost:image --check --json` **before**
anything moves, read by kind: below), `homes` (the Dockerfile `ARG`s with their shas, `Directory.Build.props`,
`GAME_PINS`, the `docs/pins.md` rows rewritten from a template with the release's title
and date, the row's history kept), `check-pins`, `plugins` (only when CounterStrikeSharp
moves: the plugin build read by diagnostic, and the vendored binaries' recorded
references against the new API; below), `verify`, `lane` (the lock, like every
row; `--lock-token` inside somebody's hold), `cs2:build`, `compat` (every plugin in that
image against the image's own CounterStrikeSharp; below), `cs2:canary` (the image on the
dev node, inside the same hold; `--rows`, `--boots`), `dathost:image` and `--check` (the
template), `canary` (`POST /v1/fleet/game/canary` on the orchestrator it is pointed at,
the verdict waited for; `--hud` plays the hud canary too), `commit` (`chore(pins): …`, the
four homes alone, never pushed; `--trailer` adds a line) and `issue` (a comment on the
build's issue, `CS2 build <id>`). `--target template|image|both` picks what is proven;
the image is always built, because the template is read out of it.

**Which Metamod.** Metamod is never followed alone and never "the drop's newest": it is
the build the CounterStrikeSharp release builds against, its `libraries/metamod-source`
submodule read off the tag. With `metamod@NNNN` named, that drop's binary (it names its
commit and build) must carry the submodule's commit. Unnamed — every `--auto` run — the
verb reads the **pinned** build's drop first: when its commit is the submodule's, Metamod
stays and the plan says so. Otherwise it counts the commit's build off the pinned one
(AlliedModders numbers a drop by `git rev-list --count`, so the build is the pinned
build's plus GitHub's `compare` of the two commits, `ahead_by − behind_by`; git1483 is
`170058a`, and `c5cad5a` eight ahead is git1491), downloads that drop and holds its binary
to the commit. The drop listing has gaps (git1484–1486 were never published), so a paired
build that is not there is a stop that names the commit, the build and the command to run
once it exists, e.g. `pnpm game:follow css@1.0.382 metamod@1485 mam@1.7.6`. This is what
kept 1.0.381 waiting for three days (2026-11-24..26): it still built against git1483, the
tree's own pin, while the drop's newest was git1491, and every unattended run stopped on
the difference.

**The template, read by kind.** `pnpm dathost:image --check` exits 0 green, 1 when the
template disagrees, and **3 when it could not check at all** (`unable` in `--json`: no
image on the box, an image of other pins, no account, no template id, the vendor down).
Each problem it finds carries a kind: `hand` (a file whose size is not what our manifest
recorded, a file gone, no manifest, a setting moved, MultiAddonManager's loader file on
it — #13), `pins` (the manifest's pins are not the Dockerfile's), `stale` (as last pushed,
from another commit's bytes), `game` (`gameinfo.gi` is not today's game's file with the
loader line, which a CS2 update does underneath on most update days) and `aside`. The
follow stops on a `hand`, and on `pins` unless they are exactly the pins this follow is
about to push (an earlier run of it pushed them and stopped later; the run proves them
again). It pushes over `stale` and `game`, because the push is what puts them right, and
says so in the notes, the commit and the issue. "Could not check" is said as that, never
as a hand: when the box has no image of this tree (pruned, or another worktree's), the
follow builds this tree's — before the homes move — under its own tag
(`ghcr.io/ezpug/ezpug-iron/cs2:follow-check`, so nobody's `cs2:dev` changes under a lane),
checks with `--image`, removes the tag, and stops only if it still cannot look.

**What stops it, by name**, leaving the tree at the last green commit: a dirty tree, a
lane held past `--lock-wait`, a sha that is not the release page's, a Metamod pair it
cannot find or that the drop's binary refutes (above), a template with a hand on it or
another tree's pins, a template it cannot check, a red `check-pins`, a plugin build red on
anything but CS0618 (or on CS0618 with no GitHub token to open the issue a downgrade must
name), a vendored plugin that no longer links (its record or the image), a red `verify`, a
red dev-node canary, a red Dathost canary. When the template was refreshed and a later phase
stopped, the verb says so: the template then carries pins the tree does not, and
`pnpm cs2:build && pnpm dathost:image` from the tree puts the committed ones back. The
verb never pushes: the loop or a human does, after reading the commit.

**The policy.** `EZPUG_IRON_GAME_FOLLOW=off|patch`, default `off`. `.env.production` is
where production's value lives, and it is `patch` since 2026-10-25, after the rehearsal
("CS2 update day", below) went green. Under `patch`,
`--auto` reads `GET /v1/fleet/game` off the orchestrator the env file names
(`EZPUG_IRON_PUBLIC_URL`, with `EZPUG_IRON_API_KEY`) and follows every upstream whose
newest release is a **patch exactly as decision 39 says**: CounterStrikeSharp with the
first two numbers unchanged, the third moved, and notes that name the CS2 version fixed
or say "fix" with no "breaking", "migration" or API removal; MultiAddonManager by the
third number alone; Metamod as the build CounterStrikeSharp names, never alone;
MatchZy-Enhanced never. A move is judged from the **tree's** pin, not the deployed
orchestrator's `pinned` (which lags until a deploy), so a tree bumped by hand is not
followed again every tick and a tree ahead of the deployment is never bumped backwards.
Anything else is a comment on the build's issue — **Waiting for a
human:** the upstream, the version, the why — written once (a marker in the comment keeps
a second run quiet). **A stop is too:** an unattended run that stops at any phase leaves
one "waiting for a human" comment per follow and phase, with the stop's sentence (and the
command, when it is the Metamod pair), and says nothing more about it on later ticks. A
**canary's** stop (`cs2:canary` or `canary` red, or no verdict in time) is also not
played again by the timer for the same specs: every replay is a rental on the canary key's
monthly ceiling and eight boots on the dev node, so a later tick reads the marker on the
issue and says "not replayed unattended" instead. Once it is settled, run the follow by
hand; a newer release is new specs and is followed as usual. (This reads the build's
issue, so it needs the GitHub token the box has.) An unattended follow is committed only when both canaries are green;
when the dev node cannot be brought to the build (the lane, "no delta", no dev
orchestrator), the follow goes onto the **template alone**, the row and the issue say
"Dathost-proven, unproven for LAN nodes", and the image waits for a human (open question
2). The env file is read for those names only; nothing of it reaches the subprocesses,
which read the checkout's `.env` themselves, so a production database URL never meets
`pnpm verify`.

**The timer.** A root cron line on this box, idempotent: a run that finds nothing to do
says so, a second run while one is in flight exits on `.cache/game-follow.pid` (a pid
counts only while `/proc` says it is a `game-follow`, so a file a SIGKILL left behind does
not stop every later tick once the kernel hands the pid out again), and a dirty tree is a
named stop the next tick tries again after.

```cron
*/30 * * * * cd /root/ezpug-iron && DOTNET_ROOT=/root/.dotnet PATH=/root/.local/bin:/root/.nvm/versions/node/v22.23.4/bin:/root/.dotnet:/usr/local/bin:/usr/bin:/bin pnpm game:follow --auto --env-file .env.production >> /var/log/ezpug-iron/game-follow.log 2>&1
```

`/root/.local/bin` first, for the box's `docker` shim. The dev-node canary inside an
unattended run needs the dev world up (`pnpm dev`, `pnpm dev:node up`); on a box where it
is down the run names that and proves the template alone.

**The real run of 2026-10-24.** `pnpm game:follow css@1.0.378 metamod@1483 mam@1.7
--dry-run` on the T1 tree said "nothing to do" for every home and printed the plan it
would have run. MultiAddonManager 1.7.1 had shipped the night before, a patch by the
rule, and one assisted run followed it (`docs/pins.md`'s row and PRD-10's progress line
name the proof and the cents).

**The proof must survive the bump (`pnpm pins:drill`).** The verb rewrites the homes and
*then* runs `pnpm verify`, so a test that reads a live pin and compares it with something
recorded for one version (a release fixture, a sha, a literal row) is a follow that can
never pass its own proof. On 2026-11-26 the hand bump to CounterStrikeSharp 1.0.381 found
two: `game-follow.test.ts` built its tree from the live Dockerfile against 1.0.378's
fixtures, and the watcher's fake Metamod drop was the literal of the day's pin. The rules
since:

- `game-follow.test.ts` runs on **frozen homes** (`scripts/__fixtures__/game-follow/homes/`,
  the four texts byte for byte at 33ebc74: CSS 1.0.378, git1483, MAM 1.7), consistent with
  the release fixtures beside them. A new release fixture is recorded against that tree, or
  the tree is re-frozen with all of them at once; never read the live homes there.
- A test that does read a live home (or `GAME_PINS`) reads whatever is pinned and asserts
  shape or agreement, never a number: `cs2-image.test.ts`, `image-script.test.ts` and
  `smoke-script.test.ts` derive the pin from the Dockerfile, the watcher's tests from
  `GAME_PINS`, and a fake's default is the pin (`fake-feeds.ts`). `check-pins` compares homes
  with homes, and `SdkInfoTests` holds the restored assembly to the props.
- `pnpm pins:drill` (`scripts/pins-drill.mjs`, run on every verify by
  `apps/orchestrator/src/pins-drill.test.ts`, about 6 s) copies the working tree, rewrites
  its homes with the follow's own `planHomes` to a fictional next patch of CSS, Metamod and
  MultiAddonManager, and runs `check-pins` and every test file that names a home, imports
  `GAME_PINS` or names a script that reads a home, inside the copy. Red names the file and
  the assertion. `--keep` leaves the copy for a look. It does not run `dotnet`: a fictional
  CounterStrikeSharp cannot be restored from NuGet, which is that check doing its job, and
  `*.extended.test.ts` stays out (`pnpm game:rehearse` derives everything from `GAME_PINS`).

**A deprecation waits; a removal stops (2026-11-26, the owner's).** `plugins/` builds with
`-warnaserror`, so when CounterStrikeSharp 1.0.381 marked the untyped `ConVar` obsolete the
crash fix of that night stopped at `verify` on CS0618 alone, a warning that cost a server
nothing. Since then a bump that moves CounterStrikeSharp runs phase `plugins` before
`verify`: `dotnet build plugins/EZPug.sln -warnaserror`, read diagnostic by diagnostic
(`buildVerdict` in `scripts/game-follow.mjs`, each one once, though MSBuild prints it twice).

- **Green**: on to the next step.
- **Red on CS0618 and nothing else**: the follow finds or opens the tracking issue
  `CS0618 under CounterStrikeSharp <version>: obsolete call sites to move`. The issue lists
  every call site from the log, the version and upstream's own words: the `[Obsolete]`
  messages, and the lines of the release notes that say obsolete or deprecated. The
  follow then writes the one scoped downgrade into `plugins/Directory.Build.props`: a
  `game:follow CS0618 downgrade` group holding
  `<WarningsNotAsErrors>$(WarningsNotAsErrors);CS0618</WarningsNotAsErrors>`, whose
  comment names the issue. It builds again (it must be green now), goes on, commits the
  group with the pins and says so in the commit and on the build's issue. A run that stops
  later puts the props back with the other homes, and says so on the tracking issue. The
  next run of that version finds the issue by its title and opens no second one. No token
  means no issue to name, so the follow stops instead of writing an anonymous downgrade.
- **Red on anything else** (a CS0618 beside a CS1061 included): a stop that names the first
  errors, exactly as `verify` would have stopped before.
- **A downgrade already standing**: the build is green with CS0618 as warnings, and the
  follow notes the count and comments the new sites on the downgrade's issue, once per
  version.

Outside a follow nothing changes: `pnpm verify` keeps CS0618 an error, because the
group exists only once a follow has written it. While the group stands,
`scripts/check-downgrades.mjs` (in `pnpm lint`) holds it to its issue. The group must
be the follow's exact form, and nothing else in the solution's projects may downgrade a
warning (`WarningsNotAsErrors`, a `NoWarn` of CS0618, `TreatWarningsAsErrors` false). The
issue it names must be **open**: closing it with the group still there is red, so moving
the call sites and deleting the group is the way to close it. That last question needs
GitHub and a token (`EZPUG_IRON_GITHUB_TOKEN`, `GITHUB_TOKEN`, the checkout's `.env` or the
box's `gh` login). Without one, or without the network, it prints "cannot check" and stays
green.

**The plugins we never compiled (`pnpm css:compat`, `plugins/EZPug.CssCompat`).**
MatchZy-Enhanced, the retakes allocator and its PanoramaManager are release binaries the
image downloads. cs2-retakes is source that builds against its own CounterStrikeSharp.API
1.0.369. None of them is ever compiled against our pin, so an API a release removes or
changes was found by a server failing to load the plugin. The tool reads an assembly's
references into `CounterStrikeSharp.API` with System.Reflection.Metadata: every type, every
member with its exact signature and its number of IL uses, and every type of the plugin
that derives from or implements an API type. It resolves them against an API assembly the
way the runtime binds. A reference that does not resolve is **red**: a type or member that
is gone, a changed signature (the report says what the API has instead), a member no longer
public, or an abstract member the plugin does not override. A reference to something
`[Obsolete]` (its own, its property's or its type's) is a **warning**, counted per use.

```sh
pnpm css:compat                       # the recorded references against the pinned API (offline)
pnpm css:compat --image               # every assembly in the built CS2 image against its own api/
pnpm css:compat --api <dll> <path>…   # anything against anything
pnpm css:compat --refresh             # re-record plugins/vendor/binary-refs.json (the network)
```

It runs in three places:

- **`pnpm verify`, offline.** A binary's references are a pure function of its bytes, and
  the bytes are pinned by the Dockerfile's sha (or `vendored.json`'s commit for
  cs2-retakes). So `plugins/vendor/binary-refs.json` records them, and
  `EZPug.CssCompat.Tests` judges the record against the `CounterStrikeSharp.API.dll` that
  restore put beside the tests. That file is the props pin, byte for byte the release zip's
  `api/` copy. `check-pins` holds every entry to its pin, and refuses a downloaded plugin
  or a source tree outside `EZPug.sln` with no entry. So a bump of a vendored plugin is red
  until `pnpm css:compat --refresh` runs in the same commit (`--refresh` is byte-stable:
  the same pins give the same file).
- **The follow's `plugins` phase.** The same record against the API the new build just
  restored, before `verify`, so a removal stops by name rather than as "verify is red".
- **The follow's `compat` phase**, after `cs2:build` and before any boot or template push:
  every assembly under the image's `plugins/` and `shared/` against that image's own
  `api/CounterStrikeSharp.API.dll` (the extraction `pnpm dathost:image` caches). The
  binaries judged are the shipped ones, ours included. Red stops the follow with the
  references named, and comments on the build's issue (an unattended run's is `runAuto`'s
  one comment). "Could not check" is its own stop and is never called a removal. Obsolete
  references go into the notes, and so into the commit and the issue comment.

On 2026-11-26, against CounterStrikeSharp 1.0.381, MatchZy-Enhanced `1.4.32-ezpug.1`
(built against 1.0.342) has 354 references, **0 unresolved** and 6 obsolete, 90 uses in all:
`ConVar.Find` ×35, `GetPrimitiveValue<T>` ×33, `SetValue<T>` ×16, `StringValue` ×4 and
`Type` ×2, all "Use ConVar<T> instead". The allocator has 3 obsolete uses. PanoramaManager,
cs2-retakes and WeaponPaints have none. The allocator's zip carries its own
`CounterStrikeSharp.API.dll` (1.0.373) beside the plugin; the tool skips it as a copy of
the API, because the host's is the one that loads.

### When a provider dies on a Saturday

Dathost is down, or the venue's uplink is, and there are people waiting. In order, and none
of it needs a deploy.

**1. Ask what the orchestrator already knows.** The probe loop has been asking every 30
seconds since boot, so this is a read of a fact and not a call that can hang:

```sh
pnpm iron providers list       # health, the last probe, the error that proved it, open rows
pnpm iron capacity             # what could be allocated right now, per provider and region
```

`lastError` on an unhealthy provider is the error that proved it and `lastCheckedAt` is
when — which is usually enough to tell "their API is 502ing" from "our credentials expired"
without opening anyone's status page. `/healthz` asks the same question live, so an
orchestrator whose Dathost credentials stopped working is `503` even while its offering
cache is still warm.

**2. Take it out of selection, rather than letting every request find out.**

```sh
pnpm iron providers drain dathost              # …and `--undrain` when it is back
```

A drained provider keeps everything it is already running and is offered nothing new. What
that buys is *where the failure happens*: a request that cannot be placed is refused
`no_capable_server` at the door, in a second, with the reason — instead of walking a
candidate list into an allocation timeout while a lobby waits. If nodes are enrolled, every
`requirements.lan` request keeps landing on them exactly as before; if the venue has a box
and the rented half is what died, this is the whole outage. `providers drain dathost
--undrain` puts it back, and the next probe decides whether that was optimistic — nothing
undrains a provider on its own, because a provider that healed on its own once is not a
reason to stop asking.

**3. The matches that were already on it.** A server that stops answering is a lost server,
and the machine's own path handles it without help: `match.recovering`, the backup that
crossed the link as it was written replayed onto the next candidate, `match.recovered` with
the round it resumed from — or, when no candidate can take it, `failed: server_lost` with
everything that was recorded up to the last round. That path is what the fault-injection
suite runs on every extended verify, and what T37a proved on hardware. **Do not delete
ledger rows to tidy up.** The reaper reconciles rows against the provider's `list()`, and a
provider that cannot be listed is a provider whose orphans cannot be found yet; a row
deleted by hand is a server nobody will ever go back for, still billing.

```sh
ezpug-iron matches list --state live          # who is still playing, and where
ezpug-iron servers list                        # the open rows, with cost/h and accrued
ezpug-iron servers kill <serverId> --reason 'provider outage'   # close one row now
```

`servers kill` deallocates and closes the row; the match ends `provider_error`, because a
person did that and the record should say so.

**4. What it costs while you decide.** Rows keep accruing for as long as they are open:
`ezpug-iron servers list --all --since <iso>` is the night's bill and
`ezpug-iron budget` is this month against the key's ceiling. An outage that ends in a
`402` for the key that was going to rebook everyone is a bad ending to an evening —
"Raising a ceiling in the middle of a Saturday", below, is that lever.

**5. The simulator is not a fallback.** It is chosen only when a request asks for it, or
when no real provider is registered at all — a deployment that answered a real lobby with a
match nobody can connect to would be worse than an honest `503`. If the answer to the
evening is "play somewhere else", the move is a node at the venue (`docs/nodes.md` installs
one in five commands) and not a provider list edit.

The first two steps were `curl` until T38b, which is the wrong shape for the first move of
an outage: `providers` and `capacity` are verbs now, `--json` like every other, and the
routes behind them are the ones the platform's console pulls. `--url https://gs.ezpug.com`
is how one terminal does this to production while pointing at the dev world by default.

**A third thing to read when servers boot and nobody can join them**:
`pnpm iron providers gslt`. `0 of 0 leased` is no Steam key, a wrong one or a ceiling of
zero; `n of n leased` is a saturated pool. "The GSLT pool" below is what to do about
either.

## CS2 update day

Valve ships a CS2 update without warning, usually overnight, and Dathost moves every
server it rents onto it within the hour. On 2026-10-23 that killed every match we started
for a whole day, and players found out before anyone here did (#13). Since PRD-10 a
build move is a fact with two possible outcomes: a loud, named refusal before a player
sees it, or a verified pass.

**What is automatic now.**

1. **Detection, within fifteen minutes.** The build watcher ("The build watcher", under
   Health) reads Valve's update check and writes `game.build_moved`. Every provider's
   `game.canary` and `game.hud` read `unproven` on `GET /v1/fleet/providers`, which the
   platform already renders. One GitHub issue is filed, `CS2 build <PatchVersion>`.
   Every later verdict and upstream release is a comment on that issue.
2. **The Dathost canary** ("The canary"): a bots-only pug on a clone of the template,
   on the orchestrator's own `canary` key, about a cent. Green, or red with the crash
   named, and a red one makes the provider `healthy: false`.
3. **The `hud` canary**, after a green plain one. Until it is green, no clone gets
   MultiAddonManager's loader (decision 40, the fourth switch in `docs/hud.md`). That is
   the only thing the orchestrator refuses on its own. Matches keep being served on any
   build (decision 38).
4. **The upstream releases.** The same watcher reads CounterStrikeSharp's,
   MultiAddonManager's, Metamod's and our MatchZy fork's releases, and comments each new
   one on the build's issue.
5. **The patch follow**, when `EZPUG_IRON_GAME_FOLLOW=patch` (production's value). The
   box's timer runs `pnpm game:follow --auto` every 30 minutes ("`pnpm game:follow`").
   A CounterStrikeSharp patch whose notes fix the game, or a MultiAddonManager third-number
   release, is bumped, built, proven by the dev-node canary (`pnpm cs2:canary`: the volume
   brought to the build, eight boots, the lane's rows) and by the Dathost canary, pushed
   onto the template and committed as `chore(pins): …`. If the dev node cannot reach the
   build, the follow goes onto the template alone and says so. Nothing is pushed to git;
   the commit waits for the loop or a human. Two things no longer stop it and one now does
   ("A deprecation waits; a removal stops", under `pnpm game:follow`). An API the release
   marks obsolete is a CS0618 downgrade with its own tracking issue, not a red verify. A
   vendored plugin that no longer links against the release (`compat`) stops before a
   single boot, by name.

What to read first: the build's issue on GitHub, or

```sh
curl -sS https://gs.ezpug.com/v1/fleet/game -H "authorization: Bearer $FLEET_KEY" \
  | jq '{build, providers: [.providers[] | {id, canary: .game.canary.state, hud: .game.hud.state}]}'
```

**What still takes a hand.**

1. **A minor or major bump.** A CounterStrikeSharp `1.1.0`, a MultiAddonManager `1.8`,
   or a release whose notes say "breaking" or "migration". The issue is commented
   "Waiting for a human" with the reason. Read the release, then run
   `pnpm game:follow css@<version> metamod@<build>` (or `mam@<version>`) yourself. The
   verb's phases and stops are the same as an unattended run's.
2. **A MatchZy-Enhanced rebase.** Our fork follows upstream MatchZy by hand ("MatchZy-Enhanced,
   our fork", under the CS2 image). No timer touches it.
3. **The tracking issue of a CS0618 downgrade.** The follow went on, so tonight is fine.
   Move the call sites the issue lists (for `ConVar`, `ConVar<T>`, as `EngineCvars` did on
   2026-11-26), delete the `game:follow CS0618 downgrade` group, then close the issue.
   Closing it first turns `pnpm verify` red.
4. **A plugin that no longer links.** `compat` (or `plugins`) red means a vendored binary
   calls something the new CounterStrikeSharp removed or changed, and a server would fail
   to load it. Nothing shipped. The cure is a plugin built against the new API: our
   MatchZy fork rebuilt from its tag, an upstream release of the allocator, a re-vendored
   cs2-retakes. Then `pnpm css:compat --refresh`, and the follow by hand.
5. **A look at a client.** No canary has a human in it. Before an evening that uses the
   HUD, somebody joins one server and looks: the drill's step 3 and the look list in
   `docs/hud.md`. What a canary cannot see is written down in `ralph/OPEN-POINTS.md` §14.

**Rehearsed.** `pnpm game:rehearse` (`apps/orchestrator/src/game.extended.test.ts`, part of
`pnpm verify:extended`) runs the whole day against the dev world on a fake clock, with no
rental. A scripted Steam ships a fictional build. Within one watcher tick the fact is
written, one issue is filed and every provider reads `unproven`. The Dathost canary plays
on the fake vendor and goes green, the `hud` canary follows, and the issue gets two
comments. A scripted release feed then offers a fictional CounterStrikeSharp patch titled
"Game Update", and `game:follow --auto --dry-run` prints the plan it would run and names
the policy that allowed it. A minor of CounterStrikeSharp and of MultiAddonManager print
"waiting for a human".

## How it starts and stops

Boot: read the environment → open the pool and the Redis client → register the providers
`EZPUG_IRON_PROVIDERS` names → build the machine, the hub, the worker and the reaper over
them → build the app over the route table → create the server and attach the upgrade
router (the stream, the server link, the node link) → arm the drain → ping both rails → **start**
(the hub joins the Redis fan-out, every open match re-arms its deadlines from its row, the
worker and the reaper arm their sweeps) → listen. The port opens **last**, so a probe
during a slow boot gets a refused connection (a starting process) and never a
half-composed API.

Shutdown is an **order**, not a set of `close()` calls (`apps/orchestrator/src/shutdown-steps.ts`):

1. `health` — `/healthz` turns 503, so whatever is in front stops sending work here.
2. `listener` — the port closes; idle keep-alive sockets are hung up; in-flight requests keep running.
3. `links` — every server link is closed `4012`; the plugins reconnect by themselves with backoff.
4. `node-links` — then every node link, so a container's last `state` frame still lands on a
   link this process is listening to. The agents reconnect with backoff too, and the
   containers they run never stop.
5. `streams` — every stream socket is closed `1001`; a subscriber replays from the events route when it returns.
6. `requests` — in-flight requests get five seconds to answer, then every socket is destroyed.
7. `reaper`, `probes`, `budgets`, `gslt`, `webhooks`, `matches`, `hub` — the sweeps disarm, attempts in flight finish, every
   match's deadlines disarm and its chain drains, then the hub leaves the fan-out. A match
   mid-flight is *not* ended: its row says where it was, and the next boot re-arms it.
8. `redis`, then 9. `database` — last, because everything above may still have been writing.

The whole drain is bounded to eight seconds on the clock (compose waits ten and then
SIGKILLs). A step that throws is logged and the drain continues; a second SIGTERM exits at
once. `SIGINT` does the same, so `Ctrl-C` on `pnpm dev` is a real drain.

## The match machine

A match is a row in `matches` and a **chain** in memory: everything about one match — a
server's event, a command, a cancel, a deadline firing — runs on that match's chain one
step at a time, in the order it was asked, so the durable log's order never depends on
which socket answered first or how the clock was advanced. The states are the Match API's
(`pending → allocating → configuring → ready → live → ended | failed | cancelled`,
`recovering` from `live`); the durable log (`match_events`) is written by `emit`, which
also publishes the `event` frame to the stream hub and writes the `webhook_deliveries`
row the worker picks up.

**The door** (`POST /v1/matches`) refuses, in this order: a replay or a `conflict` on
`clientMatchId`; `validation_failed` for a `webhookSecretId` not registered on the key or
an unknown `sim.scenario`; `unknown_gamemode`; `no_capable_server` when no provider can
host the request (every `csgo` request this round, `lan` with no node, a named
`provider` or `region` nobody offers, every provider drained or full) and
`provider_unavailable` when every asked provider failed to answer; `game_unsupported`;
`map_not_allowed`; `budget_exceeded` when the key is at its concurrent-server ceiling,
asks for a `ttlMinutes` above its lifetime ceiling, or the match's projected cost would
cross its month (see *Budgets* below). Then the row is written `pending` and the walk is
kicked.

**The walk** (`provision`): selection filters every eligible provider's offerings on
`game`, `region`, `lan` and `workshopMaps`, then orders them — a node first when the
request asks for `lan`, cheapest first otherwise. The `sim` provider is eligible only
when asked for (`requirements.simulated` or `provider: sim`) or when no other provider
is registered, which is what makes the dev world work and production never simulate by
accident. For each candidate: a ledger row (`servers`, state `allocated`, `server_id`
null) **before** `allocate`; on success the row and the match are filled in and
`match.allocated` is said; then a join password and a server token are minted, the token's
hash stored, `configure` and `start` are called; any failure closes the row `failed`,
deallocates what the candidate left behind and moves to the next one. An exhausted list
fails the match `allocation_failed` with `no_capable_server` in the detail.

**Deadlines**, every one on the injected clock, armed from `state_changed_at` so a
restart re-arms each at the same absolute instant (`DEFAULT_MATCH_DEADLINES`):

| Deadline | From | Default | On expiry |
| -------- | ---- | ------- | --------- |
| allocate | `allocating` | 2 min | `failed: allocation_failed` |
| boot | `configuring` until `server_ready` | 5 min | `failed: provider_error` |
| join | `ready` until `going_live` | 20 min | `ended: ttl_expired` |
| recovery | `recovering` until the replacement's `server_ready` | 5 min | `failed: server_lost` |
| join, again | the replacement's `server_ready` until it shows a sign of play | 20 min | `failed: server_lost` |
| ttl | the request's `ttlMinutes` | — | `ended: ttl_expired` |
| the loss detector | no event from the server for three heartbeat intervals | 30 s | the provider is probed; `gone` or `stopped` opens `recovering` from `live`, fails `provider_error` before it, and fails `server_lost` when it is the replacement that died |

**Recovery** (T14) is the walk a second time. A live match whose server the probe finds
`gone` says `match.recovering` with the newest backup's round (`backups`, written by
`matches.backup` from a plugin's `backup` frame — see *The link* — or from the sim after
its `backup_written`), closes the dead row `failed` (stopped and deallocated on the spot;
the reaper backs that up), clears presence, and, when there is a backup, queues the
replacement walk behind the step that noticed: the same candidates and rules as a fresh
match, a new ledger row and `match.allocated`, and the backup handed over — through the
provider's `restore` verb where that is its way (the sim loads the story point), and in
`assign.restore` down the link for every server whose plugin does the loading (a node
today, Dathost when T16 exists). The match stays `recovering` throughout: the recovery
window is the deadline for the replacement's `server_ready`, which re-announces the
connect facts as `match.server_ready` with `restored: true` and the round, and re-arms
the join deadline; **the first sign the replacement is playing** says `match.recovered`
(`resumedFromRound`) and the match is `live` again, on its second server. No backup, an
exhausted candidate list, the window or the join deadline running out, or the
replacement dying too: `failed: server_lost`, with everything recorded kept. Events the
dead server sends late are rejected by handle; a restart with the window open re-arms
what fits (`resume`: a running replacement waits for players, a booting one has the
window, none at all re-runs the walk). The conformance flows `crash-restore` and
`crash-lost` run against the orchestrator through the sim provider's `setFaults`, the
same knobs the published fake takes.

**Three signs close that window, and hardware is why** (T37, T37a). Everything up to
`match.server_ready` was real and fast on a node against production — 38 seconds from a
`docker kill` to a replacement whose plugin had loaded the round backup, 30 seconds to
`failed: server_lost` when the walk had no candidate left — and then the recovery did not
finish, because **a `matchzy` flow never says `going_live` a second time**: MatchZy
resumes from the checkpoint it loaded (its own log says so) without repeating the event
that belongs to the start of a series. The window used to close on that event alone, so a
match whose server was up and playing ended `failed: server_lost` twenty minutes later.
It now closes on the first of three, whichever the flow gives:

1. **`going_live`** — a flow that restarts its series, and every simulated one.
2. **the plugin's `backup_restored`** (`plugin_event`, `@ezpug/protocol`'s
   `BACKUP_RESTORED_EVENT`) — said the moment `matchzy_loadbackup` has been given the file
   the assignment carried. A plugin loads the backup on its way up, so this usually
   arrives *before* the replacement's `server_ready`; it is then held until the connect
   facts have gone out, and `match.recovered` never precedes the `match.server_ready` it
   belongs to.
3. **the first `round_end` on the replacement** — the sign no flow can withhold, for the
   case where the plugin is older than this or its frame was lost.

The deadlines are unchanged, so a replacement that truly never came still fails
`server_lost` — "no sign of play within 1200000 ms of the replacement being ready". And
because the match is `live` again from the restore rather than twenty minutes after it,
`unpause` is legal where a venue needs it: MatchZy pauses after a restore
(`matchzy_pause_after_restore`), and lifting that pause used to need `rcon` because
`unpause` is refused outside `live`.

**Commands** are idempotent on `correlationId` across a restart (`match_commands`):
`force_end`, `restore` while `recovering` (`no_backup` with nothing to restore from,
`invalid_state` while the orchestrator's own restore is under way — it always is, unless a
restart left the window open with no walk running, which is the gap this door exists for),
`profile` and the state checks are the machine's; everything else is relayed down the
server's channel (`link/channels.ts`: the sim's in-process channel, or the `/link` socket a
real plugin holds) and answered with what the server said.

**`restore` on a `live` match is relayed, as a round** (PRD-04 T8): the machine resolves
the point from the `backups` table — `roundNumber` on the newest backup's map, or that
backup when unsaid, `no_backup` otherwise — and sends the plugin a `restore` that always
names the round, so a server never guesses what "the latest" means. The core plugin's
`MatchZyFlow` loads MatchZy's own file for it (`matchzy_loadbackup`) and answers from the
engine, the way it answers a pause: `applied` once a round has started again at the
rounds played the file was written at (`RestoreAnswerMs`, eight seconds of watching; a
restore asked mid-round took 139–268 ms on the dev node), `invalid_state` with the reason
word when MatchZy refused (halftime, the scoreboard, a tactical timeout), `not_live` up
front in warmup — and **`round_over` up front between two rounds**, the one window the
engine cannot be rewound in: asked there, MatchZy accepts, the engine prints "Loaded server
checkpoint … starting match with score 1:0 after round 1", and then sits in its round-over
state for good (the dev node's second and fourth runs, seven minutes and an `unpause`
without a round). The plugin tracks the gap off the world's own round hooks. An `applied` restore makes both sides
forget the rounds after the point — the plugin deletes MatchZy's later files for that
match and map, the machine drops the matching `backups` rows (`dropBackupsAfter`) — so a
box lost afterwards resumes the match being played. The MatchZy door rewinds too: the
translator's memory of the map's last start and score is cleared on MatchZy's
`backup_loaded`, or the replayed round's start would be dropped as a go-live repeat and
its end's winner read off the wrong delta (`translate.ts`). MatchZy then holds the
restored round (`matchzy_pause_after_restore`) until an `unpause`. The dev lane's
`restore` row plays this on the node, through the Match API only, and the same run was
made once on Dathost against `gs.ezpug.com` (2026-09-22: `round_over`, then `applied`
three seconds later, round 2 back at 0–1, the match completed 5–3 on its own; one clone,
seven server-minutes, 4 c) with the production recipe below plus
`--simulate --bots 2 --timescale 2 --restore --rounds 8 --no-demo`. `rcon` needs `admin`. The **`sim.*` family** reaches a simulated server and
nothing else: on any other provider it is `command_unsupported` with the provider named,
before a channel is ever asked.

**A live match the engine reset by itself is rewound to its newest backup** (2026-10-04).
CS2 restarts the game when somebody joins a side of a server whose two sides were both
empty: the round ends drawn for `Game_Commencing` (MatchZy's `round_end` says
`"reason":16` and `winner.side "1"`), the score, the rounds played and the round number
start over, and the engine opens a warmup of its own that MatchZy's
`mp_warmup_pausetimer 1` never ends. MatchZy still holds the match as live, so the stream
says `round_start` at 0–0, round 1, with no `going_live`, and kills in the warmup cross as
deaths with no round ever ending. That is what a production 1v1 on Dathost did that day:
both players dropped at 2–0, the first one back found 0–0. **Hibernation was not it.** The
pug cfg sets `sv_hibernate_when_empty 0` on every provider, and the dev node, which never
hibernates (its launch line says so too), does the same thing: emptied with `bot_kick` at
2–1 and refilled 45 s later, it said `round_start` 0–0 round 1 and stayed in warmup.
The link going quiet in between was an empty server with nothing to say. It came back
because the orchestrator was redeployed at 14:29:55.

So `MatchZyFlow` watches for that round end. On a map that has been live on this server
(a live round started there since the assignment or the last map change) it picks the
newest MatchZy backup of the map *before* MatchZy writes the reset's own 0–0 `round00`.
At the round start that follows, a second later (`CommencedSettleMs`), it sends the same
`matchzy_loadbackup` an admin's restore sends. In warmup MatchZy only holds a loaded file
for a match start. A match it already holds as live never gets one, so the flow asks a
second time on its next poll, and that second load is how MatchZy itself sets a held
match live and loads the file. The engine plays the round again within about three seconds
(2.9 s on the dev node). The flow says `backup_restored` (the same `plugin_event`, no new
vocabulary) and MatchZy pauses the match after the restore, which is what holds it until
the people who left are back and both sides type `.unpause`. An admin can lift it too, with
`unpause`. On the dev node, a puppet 1v1 at 0–3 was emptied with `bot_kick` and refilled
with `bot_add_ct` / `bot_add_t` 45 s later, through the fleet's `rcon` route. That is an
operator's experiment and not a lane row, because a puppet cannot come back through the
front door once a match is live. The reset said 0–0, round 1. The flow asked twice, and
2.3 s later the match was paused at round 4, 0–3. Unpaused, it played round 4 to 0–4 and
wrote round 5's backup. Nobody asked for this restore, so no command is answered. One that does not
take within `CommencedRestoreAnswerMs` (15 s) is a `warn` on the server console naming the
round an admin's `restore` should ask for. The same `Game_Commencing` before a map was
live (the first people into warmup, a replacement server's players coming back to a
restore MatchZy is already holding) or after its scoreboard is up rewinds nothing. A map
with no backup on disk is a `warn` and nothing more. The rewind and the PUG's idle end
(`EndIdle`, `MatchLength`) sit side by side. The person whose return causes the restart has
already stopped the idle clock. The restart's drawn round end is not a result, so the map
score an idle end reports is left alone by it. A restore, this one or an admin's, sets
that score to the restored round's, read from the backup's `team1_score` / `team2_score`
(MatchZy's team1 is team A). An idle end drops a rewind that is armed or being watched,
and a restart after the match ended is never rewound. What the stream shows meanwhile: the
0–0 `round_start` the reset caused, `match_paused`, the restored round's `round_start` at
the old score, and `backup_restored`. Two cases are not covered. A knife round emptied
before the match goes live has no backup to rewind to, and stays at the engine's 0–0 in
warmup until an admin ends it. Every other flow (`none` and `plugin`: Rush, retakes,
flying-scoutsman, powerup-dm) keeps no backup (`capabilities.backups: false`), so its
engine restart is not rewound either.

**The `sim` provider** (`providers/sim/`, decision 9) is the engine of `packages/sim`
behind the provider interface: a handle, an address nobody can connect to
(`sim-1.sim.invalid`), a GOTV relay that does not exist, and — once started — the server
side of the link, whose events reach the machine through the same sink a real plugin's
do. Its knobs are Match API commands, answered with the simulator's state after each:

| Command | What it does |
| ------- | ------------ |
| `sim.step` | deal the next story beat; `invalid_state` unless the match is in `step` mode. The answer names the beat it dealt (`stepped`), or `null` when the story is dry |
| `sim.mode` | `auto` plays the story on the clock, `step` arms no timers at all |
| `sim.speed` | 1 is real time, 60 is a minute of match per second (0.25–600) |
| `sim.chaos` | delay and duplicate *this* server's deliveries; `null` makes it honest again |
| `sim.kill` | pull the plug. Status answers `gone`, heartbeats stop, and the machine's loss detector opens the recovery window on its own — nothing announces it, exactly like a box that lost power. With a backup written by then the match comes back on `sim-N+1` |

A request's own `sim` block (`scenario`, `seed`, `mode`, `timeScale`, `chaos`, `knifePerk`) decides
where a match starts. The story is seeded **per match** (`sim#<matchId>` unless the
request names a seed), not per server, so a replacement server for a match that lost its
box tells the same story the dead one did — which is what makes the provider's `restore`
verb (load a round backup, boot, play on from it) mean anything. A simulated server has
no backup file, so the provider reports a small stand-in through the machine's `backup`
verb after every `backup_written` — the same door a plugin's `backup` frame takes.
`setFaults({ crash: { afterRound, backup } })` is the conformance suite's crash door:
the `server-crash` scenario after that round, and with `backup: false` a box that keeps
its files, so the loss is a real one. Registered when
`EZPUG_IRON_PROVIDERS` names `sim`, which is the dev default; selection never picks it
unasked while another provider is registered.

**The reaper** runs every minute: open rows past `expires_at` end their match
`ttl_expired` (or are deallocated outright when no match holds them); every provider's
`list()` is held against the open rows — an unaccounted-for server is deallocated after a
two-minute grace and `fleet.orphan_found` is said to the match it was obtained for, and an
open row the provider no longer lists is *surfaced* to the machine, which probes and
opens the recovery window itself. A provider that cannot answer is reported and retried
next pass; nothing is reaped on a failed listing.

**What the reaper cannot see, the `nodes` provider sweeps** (T32a). A provider's `list()`
is what the process holds in memory, so a container the orchestrator forgot is invisible
to the reconciliation above: an agent that goes away mid-match comes back to a match that
failed and a row that was closed while it was gone, and the `stop` that closing sent had
no socket to be written on. So every snapshot a node sends is held against the ledger —
an open row of this deployment is adopted, a closed one is stopped and stopped again
until the container is gone, and a container no row of this deployment accounts for is
logged once and never touched, because `nodes` is not deployment-scoped and a venue box
can have served another world before this one (`docs/nodes.md`).

**Everything a process does on its own initiative is one deployment's**
(`EZPUG_IRON_DEPLOYMENT`, T21c). Provider truth is per-deployment — the Dathost
`user_data` tag says which clones on a shared account are ours, a `sim` server lives in
the process that made it, a node dials exactly one orchestrator — so a row another
deployment opened is one this process cannot judge. Three reads used to ignore that and
each of them acts on what it finds:

- **the reaper**, which would find no server behind a neighbour's ledger row, call it
  lost and end that match `provider_error: server lost before going live`;
- **the boot's `resume()`**, which would re-arm a neighbour's open matches and restart
  the walks it believed had died — two machines on one row, and a second server allocated
  for a match that already has one;
- **the webhook worker**, which would POST a neighbour's due deliveries and race it for
  the row.

Every match and every ledger row now carries the deployment that wrote it, and those
three (and `GET /v1/fleet/servers`) ask only for their own. Read-only history —
`GET /v1/fleet/ledger`, a key's matches, a month's spend — is not narrowed: money and the
past belong to the key, not to the process. One world per database needs no setting; two
that share one — dev beside production, two Vitest suites on the test database — each need
their own name, and `src/deployments.extended.test.ts` is what holds that true.

**The webhook worker** POSTs every `webhook_deliveries` row that is due: signed with the
secret the request named (`X-EZPug-Signature`), `X-EZPug-Delivery`, `X-EZPug-Attempt`; any
`2xx` within ten seconds is `delivered`; anything else is retried on the published
schedule (`WEBHOOK_RETRY_DELAYS_MS`, ten attempts in all, then `given_up`); a `410` marks
the delivery `stopped`, sets `matches.webhooks_stopped_at` and no later envelope of that
match is even queued — the events route still has every fact. A row is attempted the
moment it is written (`kick`) and by a sweep every five seconds that picks up what a
restart or a retry left due; one match's deliveries go out in `seq` order, different
matches side by side.

**The stream hub** is one per process; every frame crosses the Redis fan-out
(`ezpug-iron:stream`) on its way to subscribers, so two replicas would both stream every
match — nothing runs two this round, the seam is where it would go. `event` frames
mirror the durable log, `presence` is re-sent whole on every join and leave,
`command_result` follows every command, `tick` batches position ticks per clock tick and
never stores them. The upgrade (`GET /v1/matches/:id/stream`) is matched on the raw
server before Hono: an API key with `matches` owning the match, or a player token in
`?token=` (minted by `POST /v1/matches/:id/player-tokens`, checked against `player_tokens`
and the request's `streamAllowedOrigins` here). The first frame is `hello`, and a frame published while
the greeting was being read waits behind it — dropped rather than written when it is an
event at or below the hello's `seq`, because replaying from that cursor already covers
it; a match that is over gets `4000` right after the hello; a subscriber a megabyte
behind is closed `4008`.

**What is running** is `GET /v1/fleet/servers` (open rows), **what did tonight cost** is
`GET /v1/fleet/ledger` with `cost.accruedCents` (hourly cents × the row's open time), and
`POST /v1/fleet/servers/:id/release` (by row id or by the provider's handle) deallocates
now and fails the match `provider_error` — the row itself is `released`, because a person
did it. `GET /v1/capacity` asks every provider's offerings; `POST
/v1/fleet/providers/:id/drain` keeps what it runs and allocates nothing more.

## The link

Every server's plugin opens **one outbound WebSocket** to the orchestrator at `/link`
(decision 5) and everything crosses it: the assignment down, events and heartbeats up,
commands down and their results up, backups up, profiles and player commands down. A
Dathost server, a node-hosted server and the dev container are indistinguishable once
connected; providers only differ in how a server gets started and stopped. The frames are
`@ezpug/protocol`'s (`packages/protocol/README.md`), the C# twins are generated from them,
and the upgrade is matched on the raw server before Hono, attached before the port opens.

**Hello, welcome, assign.** The first frame is `hello` with the server token the provider
planted (`ezpug.json` on Dathost, the container env on a node — minted by the walk, hashed
in `server_tokens`). The token's ledger row must be open; what `hello` reports (plugin,
SDK and CounterStrikeSharp versions, the plugin folders in the image, hostname, map,
state) lands on the row (`versions`, `hostname`, `current_map`, `link_state`) and the
token's `last_used_at` is written. The answer is `welcome` (the provider and server id
the plugin stamps into every event's `source`, the heartbeat interval, and `ackedSeq`);
then, unless the `hello` says the server already holds the row's match, `assign` — the
request, the manifest and every profile pushed since, composed once in
`link/assign.ts`: the manifest minus its map list and widget, the plugins to enable (the
manifest's, plus `WeaponPaints` when a roster entry carries a loadout and the image has
the plugin), the cfg files, the cvars merged flat (a request's `rules.cvars` under the
mode's under what the rules derive: `mp_maxrounds`, the overtime cvars), the map plan,
the rules, the roster, the warmup lines (printed one every eight seconds while the
server waits, cycling — `docs/sdk.md`, "Warmup lines"), the branding and the demo upload
URL.
For a `matchzy` flow `matchzyConfig` is the match file MatchZy loads, built from the same
request (`match-config/matchzy.ts`, "The MatchZy door" below); `restore` is the backup the
match resumes from when this server is the replacement (*The match machine*, "Recovery").
A manifest naming a plugin the image lacks fails the match `provider_error` before anything
is sent.

**Refusals are close codes** (`LINK_CLOSE_CODES`): `4001` for an unknown, revoked or
foreign token or a row that is closed; `4002` for a protocol version this build does not
speak; `4003` for a frame that does not parse or a first frame that is not `hello`;
`4005` when a newer socket presented the same token (the older one is told); `4008` for
no `hello` within ten seconds; `4012` when the orchestrator shuts down (every session,
between the listener and the streams in the drain order — the plugins reconnect with
backoff). A draining orchestrator answers the upgrade itself with a 503.

**Events are acked one by one.** Each carries the plugin's own per-server `seq`; the link
keeps the highest *contiguous* acknowledged seq per session and persists it on the row
(`link_acked_seq`) after every batch, so `welcome.ackedSeq` survives a restart on either
side. A seq at or below it, or already taken above it, is `duplicate`; the rest go to the
machine **in order** and its answer is the ack — `accepted`, `ephemeral` for a position
tick, `rejected` (with a reason) for an event naming a match this server does not hold or
one the machine will not take. A plugin whose counter is behind ours started afresh, and
ours follows its `lastSeq` rather than calling every event it sends a duplicate.

**Commands are relayed by `correlationId` with a deadline** (fifteen seconds on the
clock); a server that does not answer is `provider_unavailable` to the client. The
answers — `command_result`, a `console` tail, a `player_command_result` — are resolved
the moment they arrive, off the session's inbound chain, because the machine sends a
command while holding the match's chain and a real plugin reports the event (a pause)
before it answers the command that caused it. The `sim.*` family never reaches a real
server. `release` is sent when the match ends, before the provider stops the server, so
the plugin unloads its mode and says `state: idle` while it still can.

**Silence is a probe.** Every frame re-arms a timer at two heartbeat intervals; past that
the match's server is *suspected* (the provider is probed — `gone` opens the recovery
window from `live`, fails the match before it) and the socket is terminated so the plugin
reconnects. `last_seen_at` is written at most every five seconds. `backup` frames are
persisted (`backups`, the newest eight per match, the same round replaced); a `console`
tail — asked for by the fleet console route (T20) or sent unsolicited on a failure — is
cached on the session.

**The fake server** (`@ezpug/protocol/fake-server`) is what every link test connects: it
sequences, buffers and resends like the C# client must, and the exchanges it had with
the real `/link` are recorded under `packages/protocol/fixtures/link/` — the files the C#
side round-trips. `link/server-link.test.ts` runs the whole thing over a real socket on a
fake clock; `EZPUG_IRON_RECORD=1` rewrites the goldens.

## The widget socket

Decision 17, T24: a gamemode's widget opens **its own socket** to the orchestrator, `GET
/v1/widget` (`widget/upgrade.ts`), with a player token — a `POST
/v1/matches/:id/player-tokens` mints one for a rostered player, a player the server has
seen join, or anyone on an open-join mode (`matches.mintPlayerToken`), fifteen minutes by
default and an hour at most, stored as a hash in `player_tokens` and shown once. The token
travels in the widget's first frame, `hello`, never in the URL: the request log would have
it otherwise. Everything after the greeting is `widget/service.ts`, which the conformance
target drives in-process the way the socket does: the answer is a `hello` with the mode's
declared verbs and what this process last learned about their charges and cooldown for
this player (a hint for the buttons; the SDK is the truth), then every durable fact of the
match as an `event` frame — the widget subscribes to the hub like a stream socket, so it
sees its own tap land — and a `command_result` per tap.

**A tap is a `player_command` frame over the link.** The service checks the token's
expiry and a bucket per token (`WIDGET_COMMAND_RATE_LIMIT`: ten taps, two more a second —
`rate_limited`, with how long to wait), then `matches.playerCommand` refuses what needs no
server (`not_live` before the match is live or after it ended; `unknown_command` for a
verb the manifest lacks) and relays the rest to the match's channel with the widget's own
`correlationId`; the SDK's `player_command_result` comes back as it was said, in the
player's language, and a server that does not answer inside the relay deadline is
`unavailable`. The relay never holds the match's chain — a real plugin reports the tap's
`plugin_event` before it answers the tap. On a simulated server the engine's stand-in
mode (`@ezpug/sim`'s command table) enforces the manifest and deals a `player_command`
`plugin_event`, so the platform proves the round trip without CS2. What the orchestrator
refuses itself it says in DE or EN from the roster profile, German by default.

**A push goes the other way** (T26): a plugin's `widget_push` frame on the link names a
match and one SteamID64, and `server-link.ts` hands it to `widgets.push` — which delivers
it to that player's open widget sockets and to nobody else's, then forgets it. Nothing is
stored, logged or replayed; a push for a match the server does not hold is warned about
and dropped, one over `WIDGET_PUSH_DATA_MAX` (16 KiB of JSON) is dropped, and one nobody
is listening for is simply gone — the normal case for a player with no phone open.
`powerup-dm`'s `radar_peek` is ten of them over five seconds and is why no position is
ever written down.

**Refusals are close codes** (`WIDGET_CLOSE_CODES`): `4001` for no token, one that does
not verify, one that expired (also on the next tap of an open session), or a match that
does not exist; `4005` for a browser origin not in `streamAllowedOrigins`; `4002` for a
`hello` on another protocol; `4003` for a frame that does not parse or a first frame that
is not `hello`; `4009` for no `hello` within ten seconds on the clock; `4008` for a widget
a megabyte behind. **A token dies with the match**: the hub's close for the match ends
every session on it with `4000` after the `match.ended` frame, a `hello` after the end gets
the terminal state and the `4000` at once, and nothing new is minted for a match that is
over (`invalid_state`). The drain closes the widget sockets in the stream's step.
`widget/upgrade.test.ts` runs the whole thing over a real socket against a real link with
the protocol's fake server as the plugin.

**And on real hardware, by a puppet** (PRD-03 T8): the CS2 lane's `widget` row plays a
`powerup-dm` of puppets, mints a player token for one of them, opens this socket and taps
the mode's verb — the grant applied with the SDK's own `chargesLeft`, the `plugin_event` in
the durable log, the peek's pushes on that phone alone, a tap at a corpse refused
`not_alive` and one from an unrostered SteamID refused `not_in_match`. `--widget` on
`iron-match` is the flag; the path was previously proved only by the owner's finger.

## The widget bundles

Decision 17, T25: a gamemode's widget is a file the orchestrator serves, not code it
bundles. `gamemode-kit` builds `gamemodes/<id>/dist/widget.js` for every `sdk` mode with a
widget (`@ezpug/gamemodes`'s own `build`; `pnpm build`, and `pnpm dev` builds its
dependencies first), `widget/bundles.ts` reads each at boot from `EZPUG_IRON_GAMEMODES_DIR`
— the workspace's `gamemodes/` through `@ezpug/gamemodes` on a dev box, `/app/gamemodes` in
the image, where the Dockerfile collects every `gamemodes/*/dist` — hashes it, logs one
line per bundle, and `app.ts` serves three paths without a key:

| Path | Answer | Cache |
| ---- | ------ | ----- |
| `GET /gamemodes/:id/widget/:hash/index.html` | the document the platform mounts: one module script, `./widget.js`, a CSP that allows scripts and a socket to this orchestrator alone (`widgetCsp`: the host the request came to — `x-forwarded-host` behind Traefik — and `EZPUG_IRON_BASE_URL`'s, `ws://` and `wss://` of each) | a year, immutable; a hash that is not this boot's is `404` |
| `GET /gamemodes/:id/widget/:hash/widget.js` | the bundle, `Access-Control-Allow-Origin: *` because a sandboxed frame's module script is a CORS request from the origin `null` | a year, immutable |
| `GET /gamemodes/:id/widget.js` | the current bundle under its stable name | `no-cache`, the hash as `ETag`, `304` on `If-None-Match` |

The catalog advertises the document's URL as `widget.url` on the served manifest
(`@ezpug/match-api` 0.6.0); the platform mounts by that address and never builds one. A mode
whose bundle is missing is a `warn` line at boot naming the file and a manifest without a
`url` — the platform then mounts nothing for it, which is honest; `pnpm build` makes the
bundle. The widget door greets a socket whose `Origin` is the literal `null` (the sandbox's
opaque origin) instead of holding it against `streamAllowedOrigins`; the player token is the
credential there.

Nothing here touches the ledger, the machine or a key: the bundles are public source from
this repo, read once, served from memory.

## The console and RCON

Two operator doors, both behind the `fleet` scope, both on `GET`/`POST
/v1/fleet/servers/:id/…`. `:id` is the ledger row's uuid **or** the provider's own handle.

**`GET …/console`** answers the tail of what the server has been printing, oldest first,
at most 500 lines. Where it comes from, in order:

1. **The plugin's own tail**, relayed over the link and cached on the session (*The link*,
   above). This is the good answer — it is the game's console whoever rents the box. A
   server that has never sent one is asked for one now; the round trip is a single frame.
2. **The provider's backlog**, for the minutes before the link is up: Dathost keeps a
   console log and the provider reads it. A node keeps none (the container *is* the
   server), and the sim has no console at all.
3. **Nothing**, as `{"lines": []}` — an empty tail, not an error. A server that has said
   nothing has said nothing.

**`POST …/rcon`** runs one line and answers what the server printed. The order is not the
obvious one, and the reason is worth knowing: the **provider's** RCON door goes first,
because it is the only one that hands back *output*. Dathost reads its console around the
command; a node opens a Source RCON socket on the game port (`apps/orchestrator/src/rcon/`
— our own framing, ~150 lines, every deadline on the injected clock) with the password it
put in the container's environment. CS2 answers every command with **one** packet (never
split at 4 KiB: `cvarlist` is one 647 KB packet) carrying the id of the newest packet it
had read when its frame ran the line, so the client sends its end marker only once that
answer is in and reads the answer by order, never by id. A marker written straight behind
the command shared its frame and turned every answer into `""` until PRD-07 T9a. One
habit of the engine's own: a `status` asked again within ~200 ms of the last one answers
nothing. Only when a provider has no door at all does the line
go down the **link** instead: a plugin can run a command but cannot capture the engine's
answer, so it applies the line and answers with nothing. A simulated server refuses with
`command_unsupported`, which is what the route's contract promises. An unreachable door is
`provider_unavailable`; a row the ledger has closed is `invalid_state`.

One preset an operator should know: on a server with the HUD's addon,
`mm_client_extra_addons ""` stops handing the addon to anybody who connects from then on,
which is how a player stuck in a loading screen gets in. It answers nothing; read
`mm_client_extra_addons` after it (`docs/hud.md`, "The four switches").

The whole point of RCON here is that it is the *fallback* (decision 5). A server's real
relationship with this process is its link; RCON is for a human and for the moment before
the link is up.

**Nothing from either route carries a credential.** Every line served and every line
written to the audit passes through `rcon/redact.ts`, which masks the value after a
password-ish cvar — `rcon_password`, `sv_password`, `sv_setsteamaccount`, MatchZy's
remote-log header value, a presigned upload URL — and shortens any token of ours that
somehow reached a line. What was run, by which key, and what came back is appended to the
ledger row's `rcon_audit` column, atomically and bounded to the last 200 lines, so two
operators typing at once both leave a trace.

## Nodes

A **node** is a docker host running the `ezpug-node` agent (decision 23; `docs/nodes.md`
is the venue runbook and covers the operator's side of everything below). To the
orchestrator every enrolled node together is one provider, `nodes`, whose servers cost
nothing and are `lan: true` — which is why a `requirements.lan` request lands on venue
hardware first (`providers/selection.ts`, `lanFirst`).

**`/node`** (`link/node-link.ts`) is the server link's smaller twin: the same raw `ws`
upgrade on the router in front of Hono, the same "every listener before anything is
awaited" rule, the same `hello`-first handshake and the same `LINK_CLOSE_CODES`. What
travels is different — this link carries *containers*, never a match. Nothing is acked:
an `instances` frame is a whole snapshot, so a lost one is superseded by the next and a
reconnecting node resends its state in `hello`.

**Enrolment is two steps, and only the second one produces a lasting secret.**
`POST /v1/fleet/nodes` writes the `nodes` row and mints a one-time **enrolment** token
(`ezie_`, 24 hours, hashed into `node_enrolments`), shown once in the response. The node
presents it in its first `hello`; the link spends the enrolment, mints the **node** token
(`ezin_`, hashed onto the row) and hands it over in the `welcome` — the only time it is
ever readable. `DELETE` revokes the token and closes the socket `4009`. Re-`POST`ing an id
that already exists is a rebuild: a fresh one-time token *and* the node token in force
revoked, because two agents answering for one node would have the pool counting its
capacity twice. What the `hello` says (region, labels, capacity, version, image digest)
lands on the row, so a node that re-labels itself needs no re-enrolment.

**Capacity.** One offering per enrolled node. Connected and undrained: what it can still
run, `hourlyCents: 0`, `lan` and `region` as the node reports them, `tickrate` from its
`tickrate` label. Every other node: `available: 0`, and it stays in the list — "the venue
exists and is not answering" is a different fact from "there is no venue". Instances take
the lowest free game/GOTV port pair from `27415` up, per node, avoiding whatever the node
already reports. The address players are told is the node's `address` label, else the peer
address its own socket came from.

**The warm pool is the orchestrator's to fill.** `EZPUG_NODE_WARM` is what the node
*advertises*; a warm instance is a server with a server token, and only this process mints
those. So each warm container gets a ledger row of its own — provider `nodes`, no match,
cost 0, charged to the key that enrolled the node (`nodes.enrolled_by_key_id`) — and a
server token minted against it, and it dials `/link` and sits `idle`. A node with no
enrolling key warms nothing and says so once.

**A claim is the one place two rows meet.** `allocate` prefers a free warm instance;
`configure` then moves the container from its warm row to the walk's row — the token is
**re-pointed** (`reassignServerToken`) rather than replaced, because there is no way to
hand a running CS2 server a new credential, and the warm row is closed `released`,
"claimed by match …". The walk's own freshly minted token stays on the row unused and dies
with it. `start` rebinds the live link session to the new row and match and sends the
assignment down the socket the container is already holding — **after** returning, because
composing an assignment runs on the match's chain and the walk that called `start` is
still holding it. Cold instances are the ordinary path: `start` sends the node a container
spec carrying the walk's token, and the boot deadline covers the CS2 boot.

The upshot in the ledger is one open row per container, always, charged to the key that is
using it: a warm row from the moment the container booted to the moment a match claimed
it, then the match's row — which is what makes a node match count against that key's
concurrency ceiling even though it costs nothing.

**A node that drops off the wire does not end its matches.** Its containers keep running
and the agent adopts them from their labels when it dials back (`apps/node`); the provider
keeps listing them, so the reaper does not call a live match lost, and says
`fleet.node_disconnected` into every match the node was holding. Only after
`NODE_LOST_MS` (a minute) does `status` report those servers `gone` — from there the
machine's recovery window takes over (T14). After a restart of *this* process the provider
rebuilds its instance map from the open ledger rows on the node's first `hello`, for the
same reason.

`nodes/nodes.test.ts` runs all of it over real sockets on a fake clock: the fake node from
`@ezpug/protocol/fake-node` as the agent, the fake server as the containers it starts.

## Dathost

The rented half of the fleet (`providers/dathost/provider.ts`, PRD-02 T16). EZPug uses
Dathost's **raw server API**, never their match API: we orchestrate MatchZy ourselves, so
a box in Frankfurt and a node at the venue are the same thing to everything above the
provider, and the same plugin runs on both. `references/dathost.md` is the digest of the
vendor's pages the adapter was written from.

**It is registered iff the account is configured** — `EZPUG_IRON_DATHOST_EMAIL`,
`EZPUG_IRON_DATHOST_PASSWORD` and `EZPUG_IRON_DATHOST_TEMPLATE_SERVER_ID`, with
`EZPUG_IRON_DATHOST_LOCATION` defaulting to `dusseldorf` (which is how Dathost spells
Frankfurt). The PRD's unprefixed `EZPUG_DATHOST_*` names work as aliases. All three or
none: half a credential set fails at boot with the missing names, and *no* credentials
with `dathost` in `EZPUG_IRON_PROVIDERS` is a warning at startup and a fleet that runs on
`sim` and `nodes` — which is exactly the deploy that goes out while the owner is finding
the password. Neither the password nor the Basic-auth header is ever logged, put in an
error or written into the ledger's `provider_meta`.

**The location and its region label.** `EZPUG_IRON_DATHOST_LOCATION` is Dathost's own
location id. It is sent as `location` on every `duplicate`, so a clone lands there
whatever the template's location is. The id is not what a client asks for. The offering
wears a **region label**, and `requirements.region` has to name that label:
`DATHOST_LOCATION_REGIONS` (`providers/dathost/provider.ts`) maps `dusseldorf` to
`frankfurt`, which is also what a ledger row's `region` and `match.allocated` say. Any
other location id becomes its own label, so moving the fleet to another Dathost location
also renames the region clients must ask for, unless a line is added to that map.
Production sets `EZPUG_IRON_DATHOST_LOCATION=dusseldorf` explicitly and names `dathost` in
`EZPUG_IRON_PROVIDERS` (`dathost,nodes`), confirmed for PRD-04 T7.

**Allocation is a clone of one template.** `scripts/dathost-image.mjs` (T18) builds the
template server once — Metamod, CounterStrikeSharp, MatchZy, retakes, our plugins, our
cfgs — and its id is the environment variable above. Then, per match:

| verb | what it does at Dathost |
| --- | --- |
| `offerings` | one `GET` of the template per minute: `cs2`, region `frankfurt`, workshop maps, `hourlyCents` from its `cost_per_hour`. Capacity is unbounded — the wall is the API key's budget, not a number Dathost publishes. |
| `allocate` | `sync-files` on the template (at most once per ten minutes), `duplicate`, then one `PUT`: a readable name, the ledger tag in `user_data`, `autostop` and `reboot_on_crash` **off**, a freshly minted RCON password, the GSLT lease (T17). |
| `configure` | the join password (`cs2_settings.password`) and `ezpug.json` — the link URL and this server's token — uploaded through the files API. Nothing else: the assignment travels over the link. |
| `start` | `POST …/start`; the walk's boot deadline covers the boot. |
| `status` | one `GET` (the *list* does not refresh `booting`). Off means **stopped**, which during a live match is the loss the probe is looking for. |
| `deallocate` | `stop` + `delete`, idempotent on a 404, and the GSLT lease goes back. |
| `list` | every server on the account carrying our tag, **or** untagged and cloned from our template (the window between `duplicate` and the `PUT`). A server wearing another deployment's tag is never claimed — two orchestrators may share an account. |
| `rcon` / `console` | the vendor's console endpoint — a log, not a request/response channel — for the moment before the link is up (the fleet console and RCON routes, above). |

**What it deliberately does not touch.** `cs2_settings.slots` and GOTV are the template's:
slots are part of a pay-as-you-go price and the ledger snapshots `cost_per_hour` at
allocate, so a clone that re-priced itself would make the budget a fiction. The template
carries `deletion_protection` and is refused by every verb — it is the image, never a
match's server.

**Money rules.** A `duplicate` is never retried (a repeated clone is a second server on the
bill); a 429 is backed off and retried on the injected clock; a 5xx or a dropped socket is
retried only where repeating the call is safe. An allocation that fails after the clone
exists deletes the clone before the walk moves on, and a clone it could not delete is
still claimed by `list()` — cloned-from-our-template is a tag the vendor writes itself —
so the reaper takes it within a grace window instead of billing quietly for it.
`providers/dathost/provider.test.ts` proves each of those against the fake Dathost (T15);
the one live lane is T19's smoke behind `EZPUG_DATHOST_TESTS=required`.

### The template server (`pnpm dathost:image`)

Dathost has no image registry. A server there is a box with files on it, and the only way
to get a second one carrying our plugins is `duplicate`, which copies the source's files
along with its settings. So the "image" for the rented half of the fleet is **one server
that never runs a match** — Metamod, CounterStrikeSharp, MatchZy, `EZPug.Core`, the SDK and
the cfg set on disk, `deletion_protection` on — and `EZPUG_IRON_DATHOST_TEMPLATE_SERVER_ID`
names it. `scripts/dathost-image.mjs` (PRD-02 T18) is what builds and refreshes it.

```bash
pnpm cs2:build                  # the artifacts, once — this script never downloads a plugin
pnpm dathost:image --dry-run    # what would change
pnpm dathost:image              # create or refresh; prints the id to paste into .env
pnpm dathost:image --check      # is the template what this checkout says it is? (0 yes, 1 no, 3 could not check)
```

**One build, two destinations.** The files it uploads are read out of
`ghcr.io/ezpug/ezpug-iron/cs2` — the same image `pnpm cs2:up` runs here and a node runs at
a venue — from `/opt/ezpug`, the directory the image's entrypoint overlays onto
`game/csgo`. `docker create` + `docker cp`, so nothing boots; the extraction is cached
per image id under `.cache/`. The mapping is the entrypoint's: `addons/**` and `cfg/**`
land where they are, `gamemodes/<id>/cfg/**` lands in `cfg/`, and the gamemode *manifests*
are not uploaded at all — they travel over the link inside the assignment. Roughly 510
files and 165 MB on a first build; every version comes from `docker/cs2/Dockerfile`, whose
numbers `docs/pins.md` copies and `pnpm lint` keeps honest. If the image is older than a
pin bump, the plugins' own `build.json` says so and the script stops before touching the
account.

**A second run is nearly free.** The last file written is `ezpug-image.json` at the game
root: the pins, the git revision the plugins were built from, and a sha-256 per file. A
refresh uploads only what the hash (or the file listing, for something edited in the
control panel) says has moved, then `sync-files` — **always last**, because `duplicate`
copies the API's *cache*, and an upload without a sync is a template that clones
yesterday's plugin, which looks exactly like a plugin bug. The one edit neither a hash
nor a listing can see is one that kept the byte count exactly; `--force` re-uploads
everything and is the answer to "I do not trust what is on it".

**What it enforces on the template**, each with a consequence: `deletion_protection` on
(it is the image, and it is also what stands between a misconfigured deployment's reaper
and a rebuild from scratch); `autostop` and `reboot_on_crash` off (the reaper is ours, a
crash is a `server_lost` we want to see); Dathost's *managed* Metamod off (ours is in the
image, pinned and checksummed — two loaders are one too many); GOTV on (the provider reads
the relay off a clone and never turns one on); and **no GSLT**, ever, because a token is
one per running server and every clone would inherit the template's. `cs2_settings.slots`
is set on create (`--slots`, default 12) and left alone afterwards: on a pay-as-you-go
account the slot count is part of `cost_per_hour`, and the ledger snapshots that at
allocate.

**It refuses what is not the template.** Every write is preceded by a `GET` and a check of
the `user_data` marker — a server carrying a match's tag, a clone of the template, or
anything unmarked is refused by name (`--adopt` claims one deliberately), and a template
that is currently *on* is refused unless `--force`. The account's password is read from
the environment only, never from a flag.

**`gameinfo.gi`.** Metamod loads because that file says so, and a game update rewrites it.
In the container the entrypoint re-checks it every boot. On Dathost nothing does, and it is
worse than that: the file this script uploads stands in front of the game's own from then
on, so an update changes the file underneath and every clone still boots with ours. The
CS2 update of 2026-09-30 took `csgo_imported` out of the game. The template carried the
file from before it, with the loader line in place and `--check` green, and every clone
died in its first second (`FATAL ERROR: Application unable to load gameinfo.gi file`,
`Can't read 'csgo_imported/gameinfo.gi'`): the rented half of the fleet could not boot
(production's ledger: three `failed` rows of three minutes each) until PRD-07 T10 rented a
server two days later and read its console.

So the template's file is held to **the game's own, as Dathost serves it today, plus the
loader line**. The game's own cannot be read off the template (ours hides it, and deleting
ours deletes the game's with it: a `GET` is a 404 afterwards). It is read off a **scratch
server**: `EZPug scratch (gameinfo.gi)`, created, never started, read and deleted within
seconds, untagged so no deployment's reaper claims it. A server at Dathost costs money
only while it is on. A refresh and a `--check` both do this; a `--dry-run` creates nothing
and says the file was not compared. `--check` is red when the file has moved and when the
loader line is gone, and `pnpm dathost:image` puts either right. **After a CS2 update,
run `pnpm dathost:image --check` before the evening**: if a whole fleet's clones fail with
"the server never said hello over the link", this is the first thing to look at, and the
clone's console at Dathost says it in its last ten lines. The same update can move a
signature a plugin scans for without failing a boot: WeaponPaints' did on 2026-09-22 and
skins went on drawing the wrong pattern for twelve days (`plugins/vendor/WeaponPaints/PATCHES.md`,
"The signature"). `pnpm cs2:install` then `pnpm verify` reads the new `libserver.so` and
goes red on it; on a server, the console's `skins:` line at load says the same.

**The tests.** `providers/dathost/image-script.test.ts` runs the script against the fake
Dathost (T15) with a hand-written artifact tree: the dry run, the create, idempotence, the
refusals, `--check` red on a drifted file, pin, setting or `gameinfo.gi`, a game update
under the template (the fake keeps the game's own files apart from a user's, as the vendor
does), and — the one that matters — a `duplicate` after the build whose clone carries the
plugin.

### The live smoke (`pnpm dathost:smoke`)

The one command in this repo that spends money. Everything else about Dathost — the
provider's every verb, the template script, the fault suite — runs against the fake vendor
(`providers/dathost/fake.ts`), which is a *reading* of the vendor's OpenAPI, and a reading
can be wrong. This is what finds out:

```bash
pnpm dathost:smoke            # against $EZPUG_IRON_BASE_URL, with the account in .env
pnpm dathost:smoke --json     # the summary and nothing else, for a script
pnpm dathost:smoke --help
```

Nine steps, in this order, and the order is the point:

1. `GET /account` — the credentials are the credentials.
2. `dathost-image --check` — the template is what this tree builds (`--no-image-check`
   skips it; it needs docker or a `--tree`).
3. The orchestrator answers and its fleet lists a `dathost` provider that is not drained.
4. The account is counted **before**, so a stray afterwards is attributable.
5. One match is created with `requirements.provider: dathost` — not `lan`, not `simulated`,
   this provider and no other, so a box that also has nodes cannot answer it.
6. It reaches `ready`, which happens only when the clone booted, the plugin dialled the
   link out of Düsseldorf and said `server_ready`. This is the step the round is aimed at.
7. `ezpug_status` goes down that link as an `rcon` command and its answer comes back, so
   the link is proven in both directions.
8. The connect facts and the GOTV relay are read off the match.
9. The server is released — and **then** the ledger row is checked closed and the account
   is counted again.

**With puppets** (`--puppets <n>`, PRD-03 T14; `--timescale`, default 2). The match
rosters `n` SteamIDs on alternating sides (4 is a 2v2, the same tk/maex roster the CS2 lane
uses), asks for `simulation`, and the run key holds the `simulation` scope. MatchZy-Enhanced
seats one bot per entry on the rented box and readies each one through its own ready system.
Between steps 8 and 9 the run waits for the match to play out, reads the durable log back,
and treats each of these as a problem if it is missing:

- a puppet that did not ready;
- no `going_live`, `round_end`, `map_end` or `series_end`;
- a fact without `source.simulated`;
- a match still running three minutes before the wall.

A match still running then is force-ended by the release. Nothing is typed at the match
along the way. This is what the `EZPUG_DATHOST_TESTS` lane runs: `--puppets 4` inside a
45-minute wall. It proves the refreshed template, the fork and simulation under a GSLT on
the same one server.

**With the HUD** (`--hud [id]`, PRD-07 T10). The request asks for the HUD (`branding.hud`),
and after step 7 the run holds the server to what `ezpug_status` says about it: the addon
is named (the one the flag names, when it names one), the HUD is on for this match, and a
client who connects now is handed the id. Only a loaded MultiAddonManager can answer that
last one. `meta list` is asked through the fleet's RCON and read off the vendor's console
a beat later, as evidence in the summary. With puppets the status is asked again while the
match is live, until the layouts are in the world. It needs an orchestrator started with
`EZPUG_IRON_HUD_ADDON`. Production is not, so against `gs.ezpug.com` this flag is a red
run that says so, and the lane never passes it. `docs/hud.md`, "On Dathost", is how it
was run.

**The money.** Exactly one server is ever allocated; the release is a `finally`; the run is
bounded by `--budget-minutes` (default 60, the PRD's one server-hour) and the run's own key
by `--budget-cents` (default 500) and one concurrent server; the match carries
`ttlMinutes: 60` so the reaper takes the box back even if this process is killed. If a
clone is still on the account when the run ends, the script deletes it itself, says so, and
exits non-zero — a live test that leaves a server running is a P1.

Nothing it prints is a secret: the summary carries the connect host and port and
`passwordSet: true`, never the password, never the API key, never the server token. The run
mints its own key and revokes it as its last act.

**The lane.** `apps/orchestrator/src/dathost.extended.test.ts` runs the script and asserts
the summary; it is skipped with a printed reason unless `EZPUG_DATHOST_TESTS` is set, and
`EZPUG_DATHOST_TESTS=required` turns a missing account or a missing orchestrator into a red
run instead of a skip. It is never set by `pnpm verify:extended` by default — it costs real
euros. **The plugin dials the orchestrator from a datacentre**, so the lane needs an
orchestrator the internet can reach: `EZPUG_IRON_BASE_URL=https://gs.ezpug.com` after T35,
or a tunnel to a dev one before it. Against a remote orchestrator, pass `--key` (or set
`EZPUG_IRON_ADMIN_KEY`); on this box the script mints one from the database itself.

**Rehearsed offline.** `providers/dathost/smoke-script.test.ts` runs all nine steps in
`pnpm verify` against the fake vendor, a real provider, a real orchestrator, the real link
on a real port and the fake server dialling in — including the release after a failure, the
stray clone the provider could not delete, and a grep of the summary for every secret the
run knows.

**How it is run from here** (PRD-04 T7, 2026-09-22). First, `pnpm cs2:build` and
`pnpm dathost:image` so that step 2 is green. Then the lane, from `apps/orchestrator`,
with the operator key read out of `.env.production` into the environment so it never
appears in argv:
`EZPUG_IRON_ADMIN_KEY=… EZPUG_IRON_BASE_URL=https://gs.ezpug.com EZPUG_DATHOST_TESTS=required vitest run src/dathost.extended.test.ts`.
Refreshing the template changes what production's next clone runs, so the plugin tree it
carries has to speak the protocol of the orchestrator deployed at `gs.ezpug.com`.
The account is shared with servers that are not ours. On that run it held ten, untagged
and not cloned from the template. While our clone was up, `list()` under production's
tag claimed exactly that clone and nothing else, and under another deployment's tag it
claimed nothing.

## The GSLT pool

A CS2 server started without a **Steam Game Server Login Token** logs in anonymously and
prints, in its own console, that *connections will be restricted to LAN only*. So every
**rented** server needs one and a **node** at a venue needs none — which is why only the
Dathost provider holds the pool's seam, and why a dev box that only ever runs `sim` and
`nodes` never notices the pool is empty.

`gslt_tokens` is the pool: one row per Steam game server account this deployment owns,
holding the account's SteamID, its login token, and the ledger row currently using it.

**Configure it** with `STEAM_WEB_API_KEY` (`EZPUG_IRON_STEAM_WEB_API_KEY` is the prefixed
alias) — a Steam Web API key from <https://steamcommunity.com/dev/apikey> belonging to an
account that may manage game servers. `EZPUG_IRON_GSLT_POOL_MAX` (default 16) is the
ceiling. On a developer's box, `EZPUG_IRON_STEAM_FAKE_TOKENS=true` mints against the
in-process fake Steam instead, so the leasing is exercised without a partner key; it is
refused under `NODE_ENV=production`, and so is setting it beside a real key.

**How a token moves.** `allocate` asks the pool for a lease keyed by the **ledger row**;
the pool hands back a free account's token, or mints one from `IGameServersService`
`CreateAccount` when it is short of the ceiling, and the Dathost provider writes it into
`cs2_settings.steam_game_server_login_token` on the clone. `deallocate` gives the lease
back. The row's `gslt_token_id` says which account it holds, so "which server has which
token" is one query.

The rules, each with a test in `gslt/pool.test.ts`:

- **One token, one running server.** Valve evicts the first login when a token appears
  twice, so a lease is a single atomic claim and the pool hands out the *longest-idle*
  free account — the one whose last holder has had the most time to disappear.
- **The ceiling is a wall, not a target.** Nothing is minted until a lease asks for a
  token there is none of; the pool grows to peak concurrency and stops. `CreateAccount`
  is never retried — a repeated create is a Steam account nobody tracks.
- **A dry pool is a warning, never a refusal.** The lease answers nothing, the provider
  says "LAN connections only" once in the log, and the match still runs. Read
  `GET /v1/fleet/gslt` (`fleet` scope: `{ total, inUse }`, never a token) and raise the
  ceiling, or find out why nothing is releasing.
- **A lost server's token is reset.** A box that vanished before it could be stopped may
  still be logged in with its token, so the release runs `ResetLoginToken` before the
  account goes back into the pool. A reset that fails is logged and the account is kept:
  the old token still works.
- **A crash cannot leak a lease.** Every five minutes the sweep frees each lease whose
  ledger row has closed or gone, then reconciles with `GetAccountList`: an account Steam
  no longer knows is dropped, one Steam let expire is reset, one carrying this
  deployment's memo (`ezpug-iron <public host>`) that this database does not know is
  adopted. Two deployments may share a Steam key; neither ever touches the other's memo.

**When a Saturday goes wrong**: servers boot but nobody outside the datacentre can join →
check the pool first, with `pnpm iron providers gslt` (T38b) or `GET /v1/fleet/gslt` under
it. `0 of 0 leased` means no key, a wrong key (the log says `STEAM_WEB_API_KEY is wrong`)
or a ceiling of zero; `n of n leased` means the pool is saturated — raise
`EZPUG_IRON_GSLT_POOL_MAX` and restart, and the next allocation mints. The verb prints
which of the two it is looking at, because a dry pool is a warning and never a refusal:
nothing else in the system will tell you.

## The MatchZy door

The one HTTP path a server speaks to besides its link: `POST /matchzy/log`
(`MATCHZY_LOG_PATH` in `@ezpug/protocol`). MatchZy has no in-process forwards — its
match-flow events leave it only as one POST per event to `matchzy_remote_log_url`, with
one custom header and a fifteen-second timeout — so the core plugin points that URL here
and puts the server's own link token in the `x-ezpug-server-token` header, both from its
sidecar (decision 19; `docs/gamemodes.md`, "The `matchzy` flow"). No API key, no scope:
the token is the server's identity exactly as on the link. It travels in a header, never
the path, so neither the request log nor a proxy's access log holds it. Stock 0.8.15 never
retried a POST; MatchZy-Enhanced queues an unanswered one in its own SQLite and re-sends
it for up to twenty attempts over hours, which is why the sink's dedup is load-bearing and
why the door answers `200` even for what it throws away.

The door hashes the token, finds the `server_tokens` row, the open ledger row it was
minted for and the match that row holds, translates the payload
(`matchzy/translate.ts`) and hands the events to the same sink the link feeds, attributed
to the same `provider/serverId` — the machine cannot tell which door a fact came through.
`going_live` still moves the match to `live` and `series_end` still ends it. A payload
naming another `matchid` than the serial the config gave this match (`matchzySerial`) is a
stale plugin and is dropped.

**Which name becomes what** (PRD-03 T3; decision 19's "neither double-speaks" is the whole
rule, and `MATCHZY_DROPPED_EVENTS` in `translate.ts` carries a reason per name):

| MatchZy says | The door says |
| ------------ | ------------- |
| `going_live`, `round_started`, `round_end`, `map_result`, `series_end` | `going_live`, `round_start`, `round_end`, `map_end`, `series_end` |
| `player_ready`, `player_unready`, `team_ready`, `all_players_ready` | `player_ready`, `player_unready`, `team_ready`, `all_ready` |
| `knife_round_started`, `knife_round_ended` | `knife_start`, `knife_end` |
| `player_connect`, `player_disconnect`, `side_swap`, `halftime_started`, `match_paused`, `match_unpaused`, `pause_requested`, `unpause_requested` | nothing — the core plugin speaks all of these from the engine (`halftime_started` since PRD-09 T4, with the sides after the break and whether it opened the voice) |
| `server_configured`, `server_health`, `test_event`, `cs2_update_required` | nothing — server-level, read for the log; a database that is not the local SQLite and a CS2 update notice each get a `warn` |
| `warmup_ended`, `overtime_started`, the demo pair, the four `demo_upload_*`, the veto trio, `series_start` | nothing — said better by the next event, by `side_swap`, by the round numbers, or owned by the core plugin (decision 10) |
| `backup_loaded` | nothing on the stream — the core plugin says the restore — but the door forgets the map's last start and score, so a rewound round's start and end are not dropped as repeats (PRD-04 T8) |

Two of those are worth knowing about as an operator. **A `pug` had no `round_start` at
all** until T3: `MatchZyFlow` emits only what MatchZy cannot see, and the fork is the first
MatchZy to send a round's beginning. And **the ready events are the server's own
arithmetic** — a client draws them rather than recomputing the gate, which is what made
the 2026-09-18 stall invisible.

**A `team_ready` is held against the floor that match's config set** (PRD-03 T5a):
`min_players_to_ready`, which the door reads back out of the same builder that wrote it
(`matchZyReadyGate`) so the two halves of this repo cannot hold two numbers for one
threshold. The fork re-checks the gate after every single ready and announces a side from
none ready upwards while its bots are still being mapped, so everything under the floor is
dropped with the count in the reason; at the floor and above it travels once. A request
that asked for no gate (`minPlayersToReady: 0`) leaves the roster as the only expectation.
This matters the moment a gate sits below a roster: a 5v5 asking eight goes through at
**four of five a side**, and the run that proved it on the dev node sent 46 `team_ready`
of which the log kept two.

**What a real match turns on** (PRD-03 T3a). Two of the fork's player features are on
where stock had neither, and one switch of the four is the request's:

| Switch | Whose | Why |
| ------ | ----- | --- |
| `matchzy_side_selection_enabled` / `_time` (60 s) | the server's, `docker/cs2/cfg/MatchZy/ezpug.cfg` | a knife winner who never types `.stay` held the box for ever; the timer picks a side at random and goes live |
| `matchzy_autoready_enabled` | the **match's**, from `rules.warmup.autoReady` (default on) | nobody types `.ready`; the builder writes it into every match config and MatchZy puts it back at series end, so a LAN admin asks for manual ready per match |
| `matchzy_gg_enabled`, `matchzy_ffw_enabled` | the server's, off | a surrender vote and a walkover; the Match API has no result for either, so a server using one would end a match the platform cannot record |
| `matchzy_chat_prefix`, `matchzy_admin_chat_prefix` | the server's `[EZPug]` / `[EZPug Admin]`, and the **match's** prefix from `branding.eventName` | MatchZy said `[MatchZy]` in front of every line (PRD-09 T3). The loader says the match's before `matchzy_loadmatch` and in the file, and EZPug's again on release: MatchZy persists the last value in its database and loads it over `config.cfg`, and `matchzy_reset_cvars_on_series_end` never restores it (a console command, not a ConVar) |

Auto-ready readies bodies, it does not start matches: the roster must still be connected
and on its sides and the gate must still pass, so the platform's join deadline stays the
only thing that gives up on a missing player. `docker/cs2/matchzy-cfg-check.sh` holds all
of them — with the timer as the one line that has to be *on* — and the image build fails over
the cfg as it ships.

Answers: `200` with `{ accepted, statuses }` for anything the door could read, dropped
events included (`{ accepted: 0, dropped: <why> }` — MatchZy only logs the status);
`401` for no or an unknown token, `409` when the row holds no open match, `400` for a body
that is not JSON, `413` past `MATCHZY_PAYLOAD_MAX`, `429` from the same token bucket the
Match API uses, keyed by the token's hash. The last score seen per match (how the round
winner is found: MatchZy's `winner.team` names the map leader) lives in the process; a
restart between rounds falls back to the map plan's side schedule and logs it.

## Demos

The orchestrator never stores a demo byte (decision 10). What it does is wait for one and
relay a fact about it.

**On the server.** For a `records: demo` gamemode MatchZy records its own flow's demo into
a `MatchZy/` folder and stops a `tv_delay` after the last round (GOTV records the
*delayed* broadcast, so stopping on the win panel would cut the last rounds off the file);
for any other flow the core plugin runs `tv_record` and `tv_stoprecord` itself.

**Where the file lands depends on the CS2 build** (PRD-04 T11, issue #2). `tv_record`
takes a relative path, and CS2 1.41.7.8 resolves it under `game/csgo`. Newer builds, such
as the one Dathost ran on 2026-09-23 (network version 10924) and 1.41.8.2 on the dev node
(PRD-04 T11a), resolve it under the engine's `DEFAULT_WRITE_PATH`, the first `Game` search path in
`gameinfo.gi`. With Metamod installed, that is `csgo/addons/metamod`, because its loader
line goes first. The engine never creates a folder. MatchZy makes `MatchZy/` under
`game/csgo` only, so on Dathost's newer build `tv_record MatchZy/…` answered `couldn't
open file … for writing` and recorded nothing. That is why every puppeted `pug` there
ended `no_demo`. The same was true of human matches; there just had not been any since
the build changed. The core plugin now makes the folder under both roots when a match
that records is assigned (`ServerPaths.EngineWriteDirectory`, read from `gameinfo.gi`
the way the engine reads it), and it looks for the finished file under both. The fix was
first seen working on Dathost on 2026-09-23: a puppeted 5v5 `pug` from the platform's
`pnpm rehearse --prod` played 24 rounds on `de_train`, and its 103.8 MB demo was uploaded
with the CS2 magic. If a
server records nothing, `tv_status` says so: a server that is recording prints `Now
recording to "…"`, and one that is not prints no such line. **The
upload is always the core plugin's**, because MatchZy's own uploader POSTs a multipart form
and a presigned PUT will not take one. Nothing in CS2 says when a `.dem` is finished, so
from the win panel on the plugin watches the newest one until its length has stopped moving
for fifteen seconds, then hashes it, streams it at the request's `demoUploadUrl` (retried
four times on a backoff) and emits `demo_available` with its size and hash. The plugin
gives up four minutes after the win panel.

**In the orchestrator.** A `demo_available` carrying a hash becomes `demo.uploaded` with
the object key read out of the presigned URL's path. And because `series_end` would
otherwise end the match — releasing the very server the demo is still being written on —
**a match that records a demo stays `live` past `series_end`** until the demo is announced
or the demo window (`deadlines.demoMs`, six minutes) runs out. Either way `match.ended`
carries `demo: { uploaded, skipped? }`, so "there is no demo" is always a reason and never
a silence.

When a demo does not arrive, `match.ended.demo.skipped` says which of these it was:

| `skipped` | What happened |
| --------- | ------------- |
| `no_upload_url` | the request carried no `callbacks.demoUploadUrl` |
| `not_recorded` | the gamemode's `records` is not `demo` |
| `no_demo` | recording was on and nothing was ever announced — the match never went live, the server was lost with the file on it, GOTV was evicted before it wrote one (see `bot_quota_mode` above), or the engine could not open the file at all (the two roots above) |
| `upload_failed` | the server found its demo and the storage refused it; the bytes are still on the server, and the orchestrator's log says what the plugin was told |

A presigned URL that has expired by the time the demo is finished is an `upload_failed`:
the demo lands a couple of minutes after the last round, so mint the PUT with hours of
validity, not minutes.

## One real match, recorded (`pnpm iron:match`)

`scripts/iron-match.mjs` plays a whole match on real hardware through nothing but the
Match API, and writes down everything it said. It is how the fixtures under
`packages/protocol/fixtures/recorded/`,
`packages/match-api/fixtures/recorded/{real,dathost}-*.json`
and `apps/orchestrator/src/matchzy/fixtures/` came to hold what a real MatchZy sends
rather than what its schema documentation claims (PRD-02 T13), and it is the client the
`EZPUG_CS2_TESTS` lane runs.

```
pnpm dev:up                                     # Postgres, Redis, migrations
# .env: EZPUG_IRON_PROVIDERS=sim,nodes
EZPUG_IRON_TRACE_FILE=.cache/trace/dev.ndjson pnpm dev
pnpm dev:node up                                # this box becomes a node
pnpm iron:match --write-fixtures                # 15-25 minutes, one CS2 container
```

What it does, in order: mints an admin key from the box (`keys:mint`), mints the run's own
key with a webhook secret nobody else holds, opens a webhook endpoint on loopback that
**verifies every delivery with the published verifier** before writing it down, mints a
presigned PUT into the platform's dev MinIO for `callbacks.demoUploadUrl`, `POST`s a `pug`
with `requirements.lan` and a roster of puppets, subscribes to the match's stream, watches
the ten of them ready up, waits for a terminal state, replays the events route page by
page, reads the ledger, and writes the run to `.cache/iron-match/<run>/`. Its key is
revoked and its server released in a `finally` **and on a signal** — a Ctrl-C does not
leave a container running.

### Puppets, and the escape hatch (PRD-03 T5)

**`--simulate` is how a `matchzy` match starts itself.** Every roster entry becomes a
SteamID a MatchZy-Enhanced bot answers for: the request carries `simulation`, the
orchestrator writes `simulation: true` into the match file, the fork spawns one bot per
entry, maps it to that SteamID, and readies each of them through `OnPlayerReady` — the
handler `.ready` calls. `--bots <n>` is how many bodies, split a side (an odd number is an
uneven match: `--bots 3` is a 2v1), and `--timescale <n>` is the engine clock they play at.
The run's own key is minted with the `simulation` scope, which production's platform key
does not hold.

**A puppet in a pug is a person on the wire** (PRD-03 T7a). The fork seats the bodies and
keeps which bot plays which roster entry to itself — `simulationPlayersByUserId`, a private
dictionary; its `player_connect` payloads carry the rostered SteamID but not the body, and
its remote log leaves the process over HTTP to the orchestrator rather than to a plugin
beside it. Left at that the core plugin sees ten plain bots: nothing announced, an empty
presence map, `kick` and a widget tap refused `player_not_in_match`, and deaths over the
link under synthetic ids (`BotIdentity`) while MatchZy's own stats carry the rostered ones —
one match, two opinions about who is on the server.

So the core plugin reads the fork's mapping **in the fork's own words**. CounterStrikeSharp
runs both plugins in one process and therefore one `Console.Out`; `ConsoleTap` sits in front
of it and passes everything through, `SimulationLog` reads the three lines simulation mode
writes when it decides ("Assigned bot … to simulated player …", the reconcile pass's remap,
and a freed roster slot), and `MatchZyPuppets` casts the body each one names
(`IGameWorld.Recast`). From then on that bot *is* the roster entry to everything
downstream, and the `player_connected` the world raises is the first word anything said
about it. A SteamID the request never rostered is refused rather than invented.

Two consequences an operator should know. **`matchzy_debug_console` is load-bearing** — it
is upstream's default, the image writes it anyway, and `matchzy-cfg-check.sh` fails a cfg
that turns it off, because a quiet console is a room of anonymous bots. And **the cast
arrives late**: the fork maps its bots some seconds after they spawn, so a puppet is a plain
bot for that moment and is announced when the mapping lands, not when the body does.

**`--ready-gate <n>`** is `rules.warmup.minPlayersToReady` across both teams, `0` by
default. The builder halves it per side, so `--bots 10 --ready-gate 8` is a five whose
gate is four and is how the floor above is played on hardware. It never starts a match
short-handed — the fork still wants every rostered body connected and on its side.

**`--sides <ct|t|knife>`** is `maps[0].sides`, `ct` by default. `knife` is the one that
needs saying: a room of puppets never types `.stay` or `.switch`, so stock MatchZy would
hold the box for ever waiting for the knife winner to answer. MatchZy-Enhanced's
side-selection timer is what decides it instead, and the image's own cfg turns that on
(PRD-03 T3a) — so `--sides knife` is how the timer is proved on hardware rather than read
about.

**`--pause`** pauses the live match through the Match API and unpauses it two polls later;
the facts are the **core plugin's** `match_paused` / `match_unpaused` (MatchZy's own pause
events are dropped at the door because the plugin already says it).

**`--moment`** asks for a HUD the way the platform will (PRD-07 T4): the request carries
`branding.hud: true`, a tagline and a banner key, and five seconds after the match goes
live it is told two `moment`s through the Match API. The first is about the first rostered
player (a `drop`, `rare`, a picture key, both languages, due two seconds on); the second is
every open end of the shape (a kind and a picture no server has heard of, nobody it is
about). Any server owes both `applied`, whether it can draw or not, and the summary's
`moment` holds the two answers. A puppet reads no chat, so on a room of puppets the answer
is the whole proof: the plugin read the frame and holds the moment.

**`--drop-puppet`** takes one puppet off the server while it is still in warmup and waits
for a body to be put back — the only thing that ever holds a loaded match at the gate,
because the fork wants every rostered SteamID connected and on its side before it goes
live. **It takes the front door, whatever the flow** (PRD-03 T7 and T7a): one `kick` for
the SteamID the request rostered, which is the only id a client ever holds, `applied`, and
nothing typed at the server. Both flows reach it the same way now — the SDK's puppeteer
announces the puppets it seats itself, and under MatchZy the core plugin announces the ones
the fork seats (below) — so the orchestrator's presence map holds them and a player command
has somebody to find.

It used to be the one thing in the matrix that typed at a match. Under a `matchzy` flow the
fork seats the bodies and keeps which bot plays which roster entry in a private dictionary,
so the core plugin saw plain bots, nothing was announced, the presence map was empty and
**both** knocks on `kick` — the rostered id and the synthetic one a position tick hands back
— came back `player_not_in_match`. `bot_kick ct` over RCON was what was left. T7a took that
away.

**When it fires matters, and it waits on the stream for it.** The window is the warmup: once
a match is live the fork's reconcile pass no longer runs (`isMatchSetup && readyAvailable &&
!matchStarted`) and nothing puts the body back. Under simulation that window is seconds
wide, because the fork maps its bots — which is what puts them in the presence map at all —
readies each about two seconds later and counts down five. So the flag waits on the
`presence` frames for the whole room rather than on the script's own five-second poll; a
first cut that polled dropped a puppet at `state: live` and the room stayed one short.

The room is then read off the same `presence` frames — the player gone, then back — and
**both halves are watched**, because a room that filled up without ever emptying is a room
nothing happened to. The go-live is the second proof: the fork will not start a loaded match
while a rostered SteamID is absent. Measured on the dev node, a 1v1 of puppets: the kick
`applied` at `state: ready`, the room 2 → 1 → 2, three `player_connected` and three
`player_disconnected` in the durable log, each puppet `player_ready` exactly once, six
minutes end to end.

**What this row deliberately does not pin is the gate.** The kick lands the moment the room
is announced, before either side has crossed it; the fork refills with `bot_join_team
<side>; bot_quota n+1` and the engine is free to put that body on the *other* side while
the fork maps it onto the empty roster slot regardless. Its `IsTeamReady` counts bodies per
CT/T side, so when that happens the emptied team never passes the gate, no
`all_players_ready` is sent, and the fork force-readies both sides to get live. Measured:
ten `team_ready` on the wire, every one of them `team2`, and `player_ready` for team1's
player carrying team2's label. Which side the replacement lands on is the engine's lottery,
so this row asserts one `player_ready` per puppet and leaves the whole gate to the other
nine rows. A vendor property recorded rather than filed.

**`--humans <n>`** is a mixed roster (PRD-04 T2): the last `n` rostered entries are people
rather than puppets, so the request's `simulation.puppets` names the rest. The lane has no
CS2 client and a simulated server has nobody at the keyboard, so the person's chair stays
empty. What the row proves is the contract: the puppets are seated exactly as named, the
person's SteamID is never announced, and nothing is cast as them. Only a mode whose
manifest claims `capabilities.mixedRoster` takes the request. What the row does with the
empty chair depends on the flow:

- **An SDK flow** (`mixed`, on `retakes`) holds its warmup for the person since PRD-08 T1b
  (`docs/gamemodes.md`, "The generic flow"): it used to go live on its own clock with the
  chair empty. **`--hold`** waits for every puppet's `player_connected`, holds the room for
  a minute (`SDK_HOLD_MS`, three times the 20 s the flow used to go live on) and cancels,
  with the same `simulation.held` record as below. **`--stand-in`** adds one `bot_add` per
  person over RCON as the hold starts (without `--hold`, fifteen seconds into the live
  match), as furniture: it is the one command the row types, declared as `rcon: 1`, the
  summary's `simulation.people[].announced` must stay `false` after it, and the room must
  still not go live.
- **`matchzy`** (`mixed-pug`, PRD-04 T2b) waits for the person at its ready gate, on our fork
  of MatchZy-Enhanced ("MatchZy-Enhanced, our fork" above). **`--hold`** waits for every
  puppet's `player_ready`, holds the room for two and a half minutes (`GATE_HOLD_MS`), past
  the point where upstream's watchdog would have force-started it, and then cancels the
  match, as a client does for a no-show. The run ends `cancelled`, and that is its success.
  The summary's `simulation.held` records `puppetsReady`, `heldMs`, `stateBefore` (`ready`)
  and `liveBefore` (the `going_live` count when the run gave up, which must be `0`). The row
  types nothing. **Nothing on this box can take the seat.** A plain bot fires no
  `player_connect_full`, and MatchZy's team hook skips bots, so only the simulation's own
  mapping ever puts a bot among the players the gate counts. Measured on the dev node on
  2026-09-23: a `bot_add_t` stand-in connected, and the T side stayed at 4 of 5 through
  every watchdog pass. So `--stand-in` is refused under `matchzy`, and a person going live
  in the tenth seat is proven by a person (`ralph/OPEN-POINTS.md`).

**`--widget`** is a puppet with a phone (PRD-03 T8), and it is the one flag that does not
speak to the match over `/v1/matches/:id/commands` at all. It mints a player token for the
first rostered SteamID (`POST /v1/matches/:id/player-tokens`), opens `GET /v1/widget` with
that token **in the first frame**, and taps the mode's own verb over the socket — the whole
path from a phone to `Gamemode.OnPlayerCommand` and back, which until this flag only the
owner's finger had ever taken. It needs `--simulate` and a mode whose served manifest
declares a widget, player commands and the `powerup` verb, which today means `powerup-dm`.

Three taps, and each is a different assertion:

| Tap | What it proves |
| --- | -------------- |
| **the grant** — `powerup` with `kind: radar_peek` | the SDK checked the verb, the args, the cooldown and the charge against the manifest, the mode applied it, `chargesLeft` came back `0`, a `powerup_claimed` `plugin_event` is in the durable log, and the peek's `push` frames arrived on that one phone and nowhere else |
| **the corpse** — the same verb, fired from the `player_death` frame | `not_alive`, the mode's own verdict, in the player's language |
| **the stranger** — a SteamID the request never rostered | an open-join mode mints a token for anybody, and the SDK still refuses the tap `not_in_match` |

**The corpse is a race, and it is won from the frame.** A body in this mode is dead only as
long as the engine takes to respawn it, so the tap is sent from the death's own `event`
frame on the widget socket rather than from the script's five-second poll — a phone sees
the match it is a phone for. Measured twice on the dev node: the answer comes back **15–17
ms** after the death, comfortably inside. What the sequence looks like is the charge rule
showing through — `charges: 1 per life`, refilled on spawn — so the first corpse tap is
`no_charges` (the grant spent that life's charge), a tap that lands a hair late is
`applied` on the respawned body, and the one after it is the `not_alive` the row asserts.
The run records every attempt with its delay, so a race that started losing would read as
a measurement rather than as a flake.

**`--force-start` is the escape hatch**, and it is the only thing that sends RCON at a
match: `bot_kick; bot_quota 0`, `css_start`, the quota back, `mp_warmup_end`. It exists
because an anonymous bot never types `.ready`, and it is four assertions skipped — the
ready gate, the ready events, the countdown, the go-live. Use it to prove a cfg, a map or
a cvar; never to prove a flow. **A `matchzy` match with neither flag is refused before it
allocates anything**, because it would sit in warmup until the timeout gave up.

A `plugin` or `none` flow needs neither: the SDK's generic emitter reads the flow off the
engine and the mode's own cfg decides when warmup ends.

Three things it learned on this box that are not in anybody's documentation, and that the
script and the plugin now encode:

- **`//` is a console comment.** `matchzy_remote_log_url http://host/path` reaches MatchZy
  as the single argument `http`; it answers "Invalid URL: http", the door is never wired,
  and every MatchZy event of that match is lost silently. `MatchZyRemoteLog` quotes all
  three values.
- **`bot_quota_mode` decides whether the match records a demo, and whether the bots play
  at all.** The engine counts the GOTV client as one of the bots it may evict, and the
  mode in force decides what happens to it: measured on this box against CS2 1.41.7.8, a
  `bot_quota` that *drops* while bots are standing kicks SourceTV along with them under
  `normal` and under `fill`, and CS2 will not bring SourceTV back without a level change —
  so the map records no demo at all. Under `competitive`, the mode
  `gamemode_competitive.cfg` sets at every map load, the purge spares GOTV — but those
  bots never fire a shot: ten of them played seven rounds with no kills and no damage
  between them, every round to the CT side on the clock, so the map cannot be decided and
  no `series_end` ever comes. `gamemodes/pug/cfg/ezpug/pug.cfg` therefore puts the server
  in `normal` while the quota is zero (behind a `bot_kick`, because a cfg is one frame and
  the eviction pass runs at the end of it), and the match's own `bot_quota` only ever goes
  up. The measurement is in that file; PRD-02 T21a is where it was made. The request's own
  `bot_quota` arrives a beat after that cfg and not inside its frame, which is what makes
  it a change at all (`GamemodeLoader.CvarSettleMs`, PRD-02 T22a) — so for every flow but
  `matchzy` the bots are simply standing when the map is up, and the script asks for
  nothing.
- **The bots have to be standing when warmup ends, and MatchZy's `live.cfg` opens with a
  `bot_quota 0`.** Those two are in tension — the drop is exactly the one that takes GOTV
  — so the script empties the server *before* `css_start`, which makes that drop a
  no-change and a no-op, and asks for its bots once the match is live and the only way
  left is up. The cost is that `live.cfg`'s own `mp_warmup_end` runs on an empty server
  and ends nothing, so the script sends `mp_warmup_end` itself a poll later; outside
  warmup it does nothing, which is what makes it safe to send.
- **Bots draw.** Ten of them split a four-round map 2–2 more often than they win it, and
  the overtime that follows is most of the difference between a twelve-minute run and a
  twenty-five-minute one. The script's force-end wall is thirty-five minutes for that
  reason and not because a match should take that long: a match ended in the middle cuts
  GOTV off mid-file and the run records no demo, which is the one thing it exists to
  produce.
- **A drawn map in a Bo1 does not end the series.** With an even `mp_maxrounds` and no
  overtime a map can finish 2–2; MatchZy's `HandleMatchEnd` then reports `remainingMaps: 1`
  and replays the same map instead of sending `series_end`. The script asks for overtime by
  default; `--no-overtime` is there for whoever wants to watch that happen.

**The trace path is relative to whoever resolves it.** The orchestrator resolves
`EZPUG_IRON_TRACE_FILE` against the directory it was started in, and every way of starting
it here (`pnpm dev`, `pnpm --filter @ezpug/orchestrator start`) runs in
`apps/orchestrator/`; `pnpm iron:match` runs in the repo root. The script therefore looks in
both, repo root first, and **stops** when it finds a trace in neither — a run that played a
whole match and then wrote an empty conversation over a good fixture is worse than no run.
An absolute path in `.env` avoids the question entirely.

**The script reads only what its own run appended**, from the byte the file ended at when
the run began. The dev trace is appended to for weeks and nothing rotates it: on
2026-10-02 it was 1.5 GB, more than one string holds, and a script that read the whole
file and cut it afterwards got an error it swallowed and recorded an empty conversation
for every run, saying nothing (PRD-07 T9 found it when a `hello` was missing). A trace
that cannot be read is now a line in the run's own output. Deleting the file between
runs is safe: the orchestrator opens it again for its next line.

**The trace** (`EZPUG_IRON_TRACE_FILE`) is the only part of this the orchestrator itself
does: with the variable set it appends one scrubbed NDJSON line per `/link` frame, per
`/node` frame and per MatchZy payload, so the script can record the two conversations no
client can see. It is off unless the variable names a file and is **refused outright under
`NODE_ENV=production`** — a production orchestrator does not write the servers'
conversations to disk. Tokens, passwords and presigned queries are replaced as the line is
written, not when it is read.

**No `position_tick` reaches a file.** Decision 6 makes ticks stream-only — never stored,
never replayed — so the recorder drops them and the `ack` frames they earned before
anything is written; a five-minute match's ticks are nine tenths of the bytes and none of
the meaning. Both fixture tests assert no file names one.

A recording costs ten minutes of real hardware, so changing how a fixture is *shaped* must
not cost another match: every run writes `raw.json` beside its output, and
`pnpm iron:match --rebuild .cache/iron-match/<run>` writes every file again from it.

### Against a deployment, on a rented box (PRD-02 T36)

The same recorder, pointed at `gs.ezpug.com` and at a server Dathost rents in Düsseldorf.
Nothing about the match changes; five things about the *client* do, and each of them is a
flag because each is a fact about where the run is standing rather than about the match:

```
set -a && . ./.env.production && set +a
EZPUG_IRON_ADMIN_KEY="$EZPUG_IRON_API_KEY" node scripts/iron-match.mjs \
  --base-url https://gs.ezpug.com \
  --provider dathost --lan false \
  --budget-cents 500 \
  --webhook-host 172.17.0.1 \
  --demo-relay gs.ezpug.com \
  --no-trace \
  --fixture-prefix dathost --write-fixtures
```

- **`--admin-key`** (`$EZPUG_IRON_ADMIN_KEY`), because the mint the dev lane uses opens
  the database this checkout is configured for and production's is published to nothing.
  The operator's key from `.env.production` is the door; the run still mints its own key
  underneath it and revokes it at the end.
- **`--budget-cents`**, because the default ceiling is **zero** and zero is a ceiling, not
  the absence of one: without a number the first paid box is refused `402
  budget_exceeded`. €5 is a wall well above a €0.40/hour server that lives ten minutes.
- **`--webhook-host 172.17.0.1`**, the docker bridge gateway. The orchestrator is a
  container; `127.0.0.1` is its own loopback and not this box's, and binding the endpoint
  to the gateway keeps it off the internet.
- **`--demo-relay <host>`**, because the demo is uploaded **by the plugin on the game
  server** — so from a datacentre — and the platform's dev MinIO listens on loopback,
  which is where it belongs. The flag presigns the PUT against `http://<host>:<port>` and
  runs that port for the length of the run, forwarding to MinIO with the `Host` header
  the client sent: that name is inside the SigV4 signature and MinIO recomputes it. The
  relay authenticates nobody and does not need to — what it forwards carries a signature
  drawn for one object key, one verb and a few hours, and a request without one is a 403
  from MinIO. It also says what arrived, which is the half `match.ended` cannot: that
  event reports what the *plugin* believed about its own upload.
- **`--no-trace`**, because a production orchestrator refuses to write one (above) and
  `.env` on this box names the dev one — a run that recorded *that* would be writing this
  box's other conversations into a fixture. With no trace there is no `link.json` and no
  `matchzy.json`, and the recorder writes neither rather than writing an empty one.

`--fixture-prefix dathost` is what keeps the two lanes' recordings apart:
`real-*` is a match on the dev node, `dathost-*` is one on rented iron, and
`packages/match-api/src/fixtures/recorded.test.ts` treats both as hardware recordings —
never regenerated, every payload in them must still parse.

Five exist, which is one per gamemode plus the rented one: `real-pug-bo1`,
`real-flying-scoutsman-bo1`, `real-retakes-bo1`, `real-powerup-dm-bo1` (the sweep, T40 —
the one mode that had been proved on hardware without being written down) and
`dathost-pug-bo1`. Adding one is a `@ezpug/match-api` minor with a changelog line, because
a file that was not in the package is something a consumer can now import
(`docs/match-api.md`, "Versioning and releases").

**The money is the same money as the smoke's.** One server, released in a `finally` and on
a signal, `ttlMinutes` on the request so the reaper takes it back even if the process is
killed, and the ledger row read after the release: the run's summary carries `ledger.open`
and the count of servers still standing, and both being zero is what "it is over" means.

### The `EZPUG_CS2_TESTS` lane

`apps/orchestrator/src/cs2.extended.test.ts` runs that script — always with `--simulate` —
and asserts the summary of each match it plays. **Every case** is held to the same
invariants: the match reached `ended`, MatchZy went live, rounds were played, `series_end`
and `match.ended` reached the client, the link and the door both carried it, the resource
said `simulated`, **the ledger row is closed with no server left running**, and
`commands.rcon` is zero — nothing was typed at the match, so it went live because players
readied. Each case then asserts the facts only it can produce.

**The matrix** (PRD-03 T6, plus T8's phone) is every shape of match the owner's two weeks
of bugs came out of. Ten of the eleven rows are a `matchzy` match; `widget` is the one that
is not — `powerup-dm`, whose flow and whose puppets are both the SDK's:

| case | what it plays | what only it proves |
| --- | --- | --- |
| `pug-1v1` … `pug-5v5` | a pug at each size, one to five a side | `players_per_team` off the roster — the 2026-09-18 stall was a 1v1 carrying a 5v5's five |
| `pug-2v1` | uneven | one number has to let both teams through, and it is the smaller team's |
| `wingman` | `rules.format: wingman` | `game_mode 2`, `live_wingman.cfg` and the map reload — **two `server_ready`**, because the reload re-announces the server |
| `knife` | `maps[0].sides: knife` | the side-selection timer, because puppets never type `.stay` |
| `pause` | a pause and an unpause through the Match API | `match_paused` / `match_unpaused` are the **core plugin's**, not MatchZy's |
| `drop` | one puppet leaves in warmup to a `kick` for its rostered id, and comes back | the gate that holds a loaded match while a rostered SteamID is absent — and the front door reaching a puppet at all |
| `widget` | a `powerup-dm` of puppets, one of whom taps the phone (T8) | the widget socket end to end: a player token, the mode's verb, the `plugin_event` it leaves, the push that comes back, and the two refusals — `not_alive` and `not_in_match` — and, since PRD-03 T9, **a match that ends because its manifest says how long it is**: `going_live.length.durationSeconds` is the manifest's 600 over the lane's time scale, both terminal facts say `time_limit`, nobody wins a free-for-all, and the row is declared `roundless` (one `round_start`, no `round_end`: the mode's one round outlasts the match on purpose) |
| `hud-off` | a 1v1 pug that asks for a HUD (`branding.hud`) and is told two `moment`s, on a server with no addon id (PRD-07 T9) | **off is untouched**, in the server's own words: the hello names no `hud`, Metamod loaded one plugin, the whole console holds no `hud:` and no MultiAddonManager line, `ezpug_status` says nothing about a HUD, and both moments are still `applied` (`docs/hud.md`, "The lane, both ways") |
| `rush` | a Rush 3v3 of six puppets on `rush_001`, no `rules` (PRD-06 T3) | a mode whose rounds are the **map's `cs_script`**: the map loaded under its own engine game (`0`/`6`, set by the loader before the level change, since `rush.cfg` runs one load too late), every `round_end` carrying its room on the line and who held the tower, `tower_captured` exactly when the winner did not hold it, the walk one room per round, and `map_end` saying whether a castle or the rounds ended it |

`pug-5v5` is the one that also asserts the demo, because it is the match the owner
actually plays. It checks that the demo was announced and landed, and since PRD-04 T11 it
also reads the stored object's first eight bytes back and asserts the Source 2 demo magic,
`PBDEMS2\0`. A length only says something arrived. **Every case is held to `match.server_ready` exactly once** — the durable
fact a client reads — while the raw `server_ready` off the link is only `>= 1`, because a
map reload re-announces the server and wingman needs one to switch `game_mode`. That
second announcement is pinned as the wingman row's own fact rather than smoothed away.
**No row types anything at the match**: each asserts its own `commands.rcon`, so a match
that went live went live because players readied, and each takes its stimulus through the
Match API. `drop` was the last row that could not — it had to reach for `bot_kick ct`
because no `kick` could find a puppet the core plugin had never announced — and PRD-03 T7a
gave it the front door. `widget` sends nothing down that route at all: a tap is the widget
socket's own frame.

**Overtime is counted, not asserted.** The matrix's own note prints the rounds each case
played: a four-round regulation ends 2–2 often enough to be seen — five of the ten rows did
— and never reliably, because two even teams of bots cannot be made to draw on demand. So
the PRD's overtime case stays **sim-only**, where a seeded PRNG can force one, and this
lane records what it happened to get.

**And one row that is not a match but a question.** `radar` (PRD-03 T12) is a **spike**:
it plays a `powerup-dm` of four puppets and, once the match is live, has the server walk
every one of them around a circle by teleporting it once per engine frame
(`ezpug_walk`, the core plugin's console command, refused unless the match asked for
simulation), then measures the `position_tick`s the stream carried — against the same
bodies moved by the engine's own bot AI ten seconds earlier. It is the one row that types
at a match and it declares its single RCON, because there is no front door for "walk here"
and the spike did not invent one. Since PRD-04 T5 it also holds the position ticker to its
period: the median step over the commanded speed (`radar.intervalMs`) must be within one
engine frame (`radar.frameMs`, 1000 / (64 × the time scale)) of 100 ms. It is **not part
of the matrix**: a demanded lane skips it, and `EZPUG_CS2_CASES=radar` is how it is
repeated. What it measured, and why puppets
keep the engine's own movement, is `docs/sdk.md`, "Movement".

**And one row that needs a world the lane does not have.** `hud-on` (PRD-07 T9) is
`hud-off`'s match on a server that has the HUD's addon id: MultiAddonManager loaded, the
id on the list clients are handed, both layouts in the world as entities with what two
moments left on them, read back by `ezpug_status`. The id is one value on the dev
orchestrator and every server it starts gets it, so the row is **not part of the
matrix**: it runs when `EZPUG_CS2_CASES=hud-on` names it, inside a hold of the lane, with
the orchestrator restarted for it and back again (`docs/hud.md` has the four steps). Its
first fact is that the server could draw at all, so a run against an orchestrator
without the value fails saying which value. PRD-08 T6's `unbox` and `unbox-short` (a drop
with a reel at a round start, in a PUG's freeze and in Rush's) are by name for the same
reason and run in the same hold; `unbox-off` is in the matrix beside `hud-off`. `unbox`
and `unbox-off` pass `--timescale 1`: the SDK reads a freeze in wall time, and at the
lane's 2 a PUG's 18 s are 9, which no unboxing fits (`docs/hud.md`, "The lane, both
ways").

**The console, kept.** Both rows read the container's own console, which the node
removes with the container. `iron-match --console` (implied by `--moment`) follows
`docker logs` of `ezpug-node-<server>` into the run's folder as `console.log` until the
container is gone; it works on the node's own box and says so anywhere else. The summary
quotes only Metamod's count, the `hud:` lines and MultiAddonManager's; the file itself
is a raw console and stays in `.cache/`.

It is opt-in twice over — nothing happens unless `EZPUG_CS2_TESTS` is set, and
`EZPUG_CS2_TESTS=required` turns "there is no dev node" from a printed skip into a
failure. It is never part of `pnpm verify`. `EZPUG_CS2_CASES=knife,pause` runs one row of
it while something is being fixed, and `EZPUG_CS2_TIMESCALE` is the engine clock the whole
matrix plays at — **the lane's choice, never a production request's**. The matrix prints
its own runtimes when it finishes.

#### The budget each row gets (PRD-03 T13)

One flat thirty-five minutes for every row used to be the wall, which meant a
three-minute `retakes` row could hang for half an hour before anybody was told. A row's
budget now comes off a **ladder** — 18 minutes for a room of four puppets or fewer, 24 up
to eight, 32 for a full 5v5, which is the row with a demo to upload and a GOTV window to
wait for — and that ladder is **scaled by what the box is doing**: the one-minute load
average per core, in rungs (×1 below half a core busy, ×1.25, ×1.5, ×2 above one and a
half), because the platform's Ralph loop runs beside this one and every flake this lane
has had was a deadline rather than a behaviour. The script's own force-end
(`--max-live-minutes`) is set six minutes inside that budget, so a match that wanders into
a long overtime is **ended by the script** — which closes the ledger row and says
`force_ended` — rather than by the budget, which would leave a cancelled match and a stack
trace. The note the matrix prints carries each row's minutes against its budget, the load
it was measured at, and the total.

#### The lane lock

There is **one** CS2 install on this box (68 GB, one container, one game port) and **two**
loops that play matches on it: this lane, and the platform's real-server lane in
`/root/ezpug` (its PRD-10 T9). Neither can see the other's process tree, so the agreement
between them is a file:

```sh
node scripts/cs2-lane-lock.mjs status   # who holds the lane and who is queued (exit 1 when held)
node scripts/cs2-lane-lock.mjs break    # take it from a run that was killed
```

`scripts/iron-match.mjs` takes it before it creates the match and releases it in the same
`finally` that releases the server, so every row of the matrix holds it for exactly one
match. A run that **pins** a provider which is not `nodes` takes nothing — `--provider sim`
is the simulator and the Dathost smoke rents its own box — and `--no-lock` is the operator's
way out. `--lock-wait <minutes>` (default 45) is how long a run queues before it gives up
and names the holder.

**A row inside somebody's hold** (PRD-07 T9). Some rows need the box prepared while nobody
else may start a match on it: the image rebuilt, or the dev orchestrator restarted with a
value only that row wants (`hud-on`). Whoever does that takes the lane by hand
(`takeLaneLock`, in a process that stays alive) and hands the lock's token down:
`--lock-token <token>`, or `EZPUG_CS2_LANE_TOKEN` for a row started through the lane's
own test. The run checks that the lock on the box still carries that token, takes nothing
and releases nothing, and its summary says `lock.inherited`. A run given a token the lock
does not carry stops before it creates a match. The lock file and the queue are
unchanged, so the platform's side needs to know nothing about it.

**The protocol, which is the part the platform implements for itself** (it is a different
checkout and never imports this repo — forty lines on either side):

- The file is `/tmp/ezpug-cs2-lane.lock`, or `EZPUG_CS2_LANE_LOCK` when both sides set it.
  It belongs to the box rather than to either repo, and a reboot frees it.
- Taking it is one exclusive create (`O_EXCL`; `writeFileSync(path, …, { flag: 'wx' })`),
  which two processes cannot both win. The contents are JSON: `token` (a UUID, the only
  thing a release checks), `holder` (`ezpug-iron` / `ezpug-platform`), `what` (the run and
  what it is playing, for the line the other side prints), `pid`, `host`, `since` (ISO)
  and `sinceMs`.
- A waiter looks again every 5 s and prints who it is waiting for, once a minute.
- **Whoever asked first goes first** (PRD-04 T1, issue #1). Beside the lock is a queue,
  the directory `<lock path>.queue/` (`/tmp/ezpug-cs2-lane.lock.queue/`). A run that finds
  the lock held, or finds a living ticket in the queue, drops a **ticket** there: one
  exclusive create of `<sinceMs>-<token>.json`, holding the same JSON as the lock. Before
  every attempt to create the lock, a run reads the queue and may create it only if no
  **living** ticket is older than its own — by `sinceMs`, then by file name. A run with no
  ticket counts as the newest, so a run that arrives at a free lane with an empty queue
  takes it at once, as it always has. A run removes its own ticket once it holds the lock,
  and in its `finally` when it gives up.
- **A ticket is judged by the lock's own corpse rules**: its `pid` on this `host` answering
  no signal, an age above 90 minutes, or contents that are not this JSON. Anyone may
  remove a dead ticket, with a plain unlink — a ticket's name carries its token, so nobody
  ever creates a successor under it. Because a ticket ages from the moment it is dropped,
  **a wait must stay below the 90 minutes**; `takeLaneLock` refuses a longer one. The
  directory is created on demand and **never removed**, so no ticket can lose a race with
  an `rmdir`.
- **There is no handover interval.** A released lane can sit free for up to one poll (5 s)
  while the oldest waiter wakes up. Nobody else may take it in that gap, because whoever
  arrives finds the older ticket. That is the fix for 2026-09-21: the matrix's next row
  is a new process born the instant its predecessor lets go, and it now queues behind a
  waiter that was already there instead of winning the race six times in a row.
- **Backward compatible, in one direction.** The lock file is unchanged, so a side that
  knows no queue still waits for a held lock and is still waited for. It just gets no
  fairness: it can take a free lane over somebody's ticket. Both sides implement the queue.
- **A long hold refreshes its stamp** (PRD-10 T4). A hold that knows it will outlast the
  90 minutes (`pnpm cs2:canary` with a 67 GB install in it) rewrites its own `since` and
  `sinceMs` every 20 minutes, with the same token and JSON, written aside and renamed over
  the file (`refreshLaneLock`). A living holder is then never judged by an age it did not
  have. The other side needs no change: it reads the stamp as it always has.
- A lock may be **broken** only when its holder is provably gone: `pid` on this `host`
  answering no signal, an age above **90 minutes** (longer than any budget on the ladder
  and longer than the platform's golden path), or contents that are not this JSON. The
  breaker renames the file aside before removing it, so that two waiters who judge the
  same lock dead do not both go on to take it.
- Releasing removes the file **only if the token is still its own**: a run whose lock was
  broken while it was still going must never remove the lock of whoever took it next.
- **Release only after the server is gone.** That means `GET /v1/fleet/servers` no longer
  lists a server for your match, not just that the match has ended. A match's end and its
  server's release are separate moments, and the orchestrator can take minutes to get from
  one to the other. The next holder's first look at the fleet must not find you still
  there. `iron-match.mjs` releases the lock as the last step of its cleanup, after the
  server. After it takes the lock, it waits up to ten minutes for the fleet to empty before
  it creates its match. That wait is not counted against the row's budget. On 2026-09-21 the platform's lane released at 12:34:49 and its server stayed up
  until 12:40:36. Our 1v1 row took the lane in between and found that server still
  running.

It is cooperative, and the orchestrator's own capacity refusal is still the floor
underneath it — a node with one free slot refuses the second allocation, which is a red
test rather than two matches on one server. The lock is there so the two loops queue
instead of colliding, and so the one that waits can say who it is waiting for.

## `ezpug-iron`, the command (`pnpm iron`)

Every lever the orchestrator has, from a terminal (PRD-02 T33). `apps/cli` is one call on
the typed client generated from `@ezpug/match-api`'s route table per verb — so a lever
here is a route the platform can also pull, and a capability that is not a route does not
exist here either. There is no admin surface that skips the API.

```sh
pnpm iron --help                       # the map
pnpm iron keys create --name platform --scopes matches,fleet --webhook-secret whsec-2026-09
pnpm iron keys scopes <keyId> --add simulation   # what a live key may do
pnpm iron gamemodes list               # what this orchestrator will play
pnpm iron matches create --file req.json
pnpm iron matches watch <matchId>      # the live stream until it closes
pnpm iron servers list --all --since 2026-09-07T18:00:00Z   # what tonight cost
pnpm iron nodes enrol-token --id saarlan-1 --region eu-central
pnpm iron nodes remove saarlan-1        # un-enrol at the end of the venue night
pnpm iron providers list               # who can rent a box, and what the last probe said
pnpm iron providers drain dathost      # the first move of an outage
pnpm iron capacity                     # what could be allocated right now
pnpm iron budget
pnpm iron dathost image --check
```

| Group | Verbs |
| ----- | ----- |
| `keys` | `create`, `list`, `scopes`, `revoke` — the `admin` scope's own. The mint's flags and defaults are `keys:mint`'s, so the two doors agree. `--webhook-secret <id>` (repeatable, up to 8) registers a webhook secret on the new key: the flag takes the **id**, the secret is drawn here and shown once. `scopes <keyId> --add/--remove` moves what a live key may do (PRD-04 T3). |
| `gamemodes` | `list` — the catalog, titles in DE and EN (`--locale` narrows to one). |
| `matches` | `create` (`--simulate [--scenario] [--timescale]` for puppets; see below), `list`, `get`, `watch`, `cancel`, `command` |
| `servers` | `list` (`--all` reads the ledger, closed rows included), `kill`, `console` |
| `nodes` | `enrol-token`, `list`, `drain` (`--undrain`), `remove` (un-enrol) |
| `providers` | `list` (health, `lastError`, `lastCheckedAt`, open rows), `drain` (`--undrain`), `gslt` (the Steam login token pool) — the outage group (T38b) |
| `capacity` | what could be allocated right now, per provider and region; the one `matches`-scope read of the fleet, because a client picks a region out of it |
| `budget` | the calling key's three ceilings and this month against them |
| `dathost` | `image --check` and `image --build` — a thin wrapper over `scripts/dathost-image.mjs` |

**Configuration is two variables**, both in `.env.example`. `EZPUG_IRON_API_KEY` is the
key, read from the environment and **never** from a flag: a flag lands in the shell's
history file and in `/proc/<pid>/cmdline` while the command runs.
`EZPUG_IRON_CLI_URL` points it at an orchestrator (falling back to `EZPUG_IRON_BASE_URL`,
then to `http://127.0.0.1:3430`); `--url` beats both, which is how one terminal talks to
the dev world and to `gs.ezpug.com` in the same minute.

**`--json` on everything.** The human channel is a table or a paragraph; the machine
channel is one JSON document — one per *line* for `matches watch`, which is a stream, and
under `--json` that pipe carries stream frames and nothing else, so `| jq` never meets a
line that is not a frame. Note `pnpm --silent iron … --json` when piping: without
`--silent`, pnpm's own banner is on stdout too.

```sh
pnpm --silent iron servers list --json | jq '.servers[] | .provider'
pnpm --silent iron matches watch <id> --json | jq -c 'select(.type == "event") | .envelope.payload.type'
```

**Secrets leave by one door, once.** `keys create` and `nodes enrol-token` mint; both
print the secret at the mint and nowhere else, and every other line the command writes is
run through a redactor first, so an `ezi*_` token that reaches a line by accident comes
out as its prefix and an ellipsis. No route serves a secret again — lose one and rotate.

**Exit codes** an operator can branch on: `0` it worked, `1` the orchestrator said no (an
error code from the Match API's closed set, or a command the server *rejected* — the call
was a 200 and the command still did not happen), `64` the line was wrong, `69` nothing
answered. A refusal is never a `69`: "budget exceeded" is an answer, and a script that
retried it would only waste the ceiling that just refused it.

`dathost image` is the one verb that is not an HTTP call: it wraps the T18 script, which
reads `docker/cs2/Dockerfile` for its pins and extracts artifacts out of the CS2 image, so
it only means anything inside a checkout. Run from anywhere else it says so and exits
`69`; every other verb works from anywhere.

**Three edges T37's rehearsal hit, and what T37b did about them.** All three were the
terminal's rather than the API's, and all three cost a venue operator time.

- **A relative `--file` is resolved where you typed it.** `pnpm iron` is `pnpm --filter
  @ezpug/cli start`, so the command runs with `apps/cli` as its working directory and
  `--file request.json` used to look for `apps/cli/request.json`. pnpm sets `INIT_CWD` to
  the directory the command was typed in, and that is what the CLI resolves a relative path
  against; an installed `ezpug-iron` has no `INIT_CWD` and its `process.cwd()` already is
  that directory. A path that is not there is refused with the **absolute** path it looked
  for, so "which file did it want" is in the line itself.
- **`keys create --webhook-secret <id>`** registers a webhook secret on the key being
  minted — repeat it for up to eight. Every match request must name one
  (`callbacks.webhookSecretId`), so before this the one key a venue actually needs could
  not be minted from a terminal at all. The flag takes the **id**; the secret behind it is
  drawn from the CSPRNG here (`eziw_` and 43 characters, the same grammar as every other
  secret in this system) and shown once beside the key's own. A client that already owns
  its secret still registers it through `PUT /v1/keys/:keyId/webhook-secrets`, which is
  the door for rotating one without a gap. `--monthly-cents` is where the money goes: its
  default of `0` is a ceiling of zero, so a key minted without it can create matches only
  on free providers (T37d).
- **`keys scopes <keyId> --add/--remove`** moves what a live key may do (PRD-04 T3).
  Before it existed, a key that needed a capability it was not minted with had two
  answers: mint a second key — new webhook secrets, orphaned in-flight matches — or an
  `UPDATE` against the key table, which is what actually happened to production's platform
  key on 2026-09-21. Both flags take comma-separated scopes, both are optional and at
  least one is given. It is additive: the scopes you do not name stay where they are, so
  granting one on a Saturday cannot take another away, and `--add` of a scope the key
  already holds answers the key unchanged. The **last** scope cannot be removed — a key
  with none is a revoke under another name, and `keys revoke` is the verb for that — and a
  revoked key is not re-scoped. A scope granted is in force on that key's very next
  request; nothing caches a key.
- **`nodes remove <nodeId>`** un-enrols a node (`DELETE /v1/fleet/nodes/:id`): the token is
  revoked, the agent's socket is closed in force and the row is gone. What it does *not*
  do is stop anything that is playing — those containers belong to the ledger, not to the
  agent — so `drain` first, and `docker stop` the agent on the venue box afterwards or its
  restart policy dials it straight back into a refusal (`docs/nodes.md`).

**The group a Saturday needed and the terminal did not have** (T38b). Writing "When a
provider dies on a Saturday" found `ezpug-iron` covering every part of the fleet except the
providers themselves, so the first move of an outage was `curl` with a bearer token on the
command line. `providers list` is a read of what the probe loop already knows — health,
`lastCheckedAt`, the `lastError` that proved it, and how many ledger rows are open there;
`providers drain <id>` (and `--undrain`) is the lever that turns a lobby's twenty-second
allocation timeout into an immediate `no_capable_server`; `providers gslt` is the pool
question above. Beside them, `capacity` is `GET /v1/capacity`: it is the one fleet read on
the `matches` scope rather than `fleet`, because a client picks a region out of it, and a
drained provider stays in the table with `available` at zero — capacity that is not being
offered is a different fact from capacity that is gone, and a dash is a third thing again
(a provider that cannot say, which Dathost does not).

### A puppet match, to show somebody or to rehearse a LAN (PRD-03 T15)

`matches create --simulate` plays the request document with **puppets**. Every roster
entry gets a bot that carries its SteamID and name, connects, readies up through the
match plugin's own ready system and plays the match out, and nobody types anything at it.
It is a real match on a real server. The ledger, the budget, the webhooks, the demo and
the GOTV relay are all the ones a human match gets. The only differences are the
`simulated: true` on the match and `source.simulated` on every fact, so no consumer counts
it as real. The CLI replaces `iron-match.mjs --simulate --bots <n>` as the operator's
lever. The script stays as the CS2 lane's harness.

```sh
# 1. A key that may ask for puppets. Production's platform key holds `simulation`
#    for the admin console's own button (owner call, 2026-09-21); a demo still
#    gets a short-lived key of its own, minted with an admin key:
export EZPUG_IRON_API_KEY=<an admin key>          # never a flag
pnpm iron --url https://gs.ezpug.com keys create --name demo-2026-09-26 \
  --scopes matches,simulation --monthly-cents 500 --webhook-secret whsec-demo
export EZPUG_IRON_API_KEY=<the secret it printed once>

# 2. The request: the roster the puppets play, and where the server comes from.
pnpm iron --url https://gs.ezpug.com matches create --file demo.json --simulate
pnpm iron --url https://gs.ezpug.com matches get <matchId>      # connect + GOTV
pnpm iron --url https://gs.ezpug.com matches watch <matchId>    # the facts as they land

# 3. Done early? End it and give the key back.
pnpm iron --url https://gs.ezpug.com matches command <matchId> force_end --reason "demo over"
pnpm iron --url https://gs.ezpug.com keys revoke <keyId>
```

`demo.json` is an ordinary request (`packages/match-api` `matchRequestSchema`). A few
fields need care:

- **The roster is the match.** Four entries play a 2v2 and ten play a 5v5. The puppets
  wear exactly the SteamIDs and names written there, so use made-up ones, or the fixtures'
  (`76561198279375306` onwards), rather than a stranger's.
- **`callbacks.webhookSecretId`** names the secret `keys create` registered.
  `callbacks.webhookUrl` can point anywhere you can read, or nowhere reachable when
  `watch` is all you need.
- **`requirements`** decides who pays:
  - `{ "provider": "dathost" }` is a rented box at the hourly rate;
  - `{ "provider": "nodes" }` or `preferLan` is the venue's own iron;
  - `sim` has no server to watch at all, only the stream.

  The key's `--monthly-cents` is the wall, and `ttlMinutes` is the row's own lifetime.

To **show the platform to somebody**, give them the GOTV relay from `matches get` (and the
join password, from `matches get --json`, if they want to be on the server). They are then
watching a match that tells the same story, fact for fact, as the one they are about to
play. A match created here belongs to the key that created it: the platform's own screens
show matches the *platform* asked for. Its half of this lever is in its own PRD-10.

To **rehearse before a LAN**:

1. Enrol the venue's node and aim the request at `nodes`.
2. Roster the night's shape: ten for a 5v5 `pug`, or the size the evening actually plays.
3. Play one match through at timescale 1, so a round lasts as long as it will on the
   night.

That proves the node, the image on it, the ready gate at that roster size, the demo
upload and the platform's webhook, before anybody has sat down.

**The flags.**

- `--timescale <n>` is the engine clock, 0.1–10. The fork applies it as `host_timescale`
  under `sv_cheats 1`, so leave it unsaid, which means 1, whenever a person is watching.
  2 is the CS2 lane's.
- `--scenario <name>` is from `GET /v1/sim/scenarios`, the same catalog the simulator
  plays. A real server honours only the knobs a puppet can do, and under a `matchzy` mode
  that is none: `happy-path` or unsaid. `docs/sdk.md` has the table. Anything else is
  refused `validation_failed` with the knob named.
- Both are refused without `--simulate`. A flag that changes who plays a match is typed
  out.
- The gamemode must claim `capabilities.simulation`. All four bundled modes do.

**Which orchestrator.** `simulation` arrived in match-api 0.15.0 (PRD-03 T4).
`gs.ezpug.com` serves it from PRD-03 T16's deploy on. Until then, run this against the dev
world on this box (`--url http://127.0.0.1:3430`, `nodes` for the dev CS2 server).

## Keys, scopes, rate limits, logs

An **API key** is `ezik_` and 43 characters, shown once at mint; only its SHA-256 is
stored, and a request is authenticated by looking that hash up. Every route declares the
scope it needs (`matches`, `fleet`, `admin` — `admin` implies the other two) in the
Match API's own route table, and the orchestrator decides from that declaration; there
is no second permission mechanism. A revoked key is `unauthorized` from the moment of
the revoke. `lastUsedAt` is written at most once a minute per key — a liveness signal
for the list, not an access log.

The first key on a fresh database comes from the box:

```sh
pnpm --filter @ezpug/orchestrator keys:mint -- --name root --scopes admin
pnpm --filter @ezpug/orchestrator keys:mint -- --name platform --scopes matches,fleet \
  --max-concurrent 4 --max-lifetime-minutes 240 --monthly-cents 50000
```

The secret is the one line on stdout. **Name the month's money.** `--monthly-cents`
defaults to `0` and zero is a ceiling of zero, not the absence of one (below): a key
minted with the default runs on free providers forever and is refused the first paid
server. Both doors — this script and `ezpug-iron keys create` — keep that default,
because it is the only one that cannot spend the owner's money by accident, and both say
what it means on the line they print at the mint. From there `POST /v1/keys` (an `admin` key) mints
the rest; `DELETE /v1/keys/:id` revokes; `POST /v1/keys/:id/rotate` draws a new secret
and kills the old one on the spot (same key, same id, same budget — what you do when a
secret leaked, instead of minting a second key and leaving the first alive);
`PATCH /v1/keys/:id/budget` moves a ceiling; `PUT /v1/keys/:id/webhook-secrets` rotates
the secrets a key's match requests sign with. `EZPUG_IRON_BOOTSTRAP_API_KEY` is the dev
world's known key (see the image section).

**A key the contract cannot carry is refused at the mint** (PRD-03 T9b). `name` caps at
64 characters in `ApiKey`, so a longer one written to the database makes `GET /v1/keys`
answer **`internal` for every caller of that database** — the row is fine, the response
simply stops parsing, and the symptom names nobody. That happened on 2026-09-20: six rows
of up to 71 characters left by a `verify:extended` run, minted in-process where the route's
parse never runs. The key service now reads the create request against the contract's own
schema at the write — the mint script, the dev bootstrap and a test rig alike — and
answers `validation_failed` with `details.issues`. Node enrolment does the same with its
id, region and labels. **If you meet an `internal` on a listing route**, the row is
usually the answer: find it with the resource's own bounds (`select name from api_keys
where length(name) > 64`) before reaching for the logs.

## Budgets: the wall in front of the money

Every key carries three ceilings (decision 7) and the orchestrator enforces them against
the **ledger**, never against what the caller says:

| Ceiling | What it counts | Refused when |
| ------- | -------------- | ------------ |
| `maxConcurrentServers` | open ledger rows this key is paying for right now | one more would cross it |
| `maxServerLifetimeMinutes` | the request's own `ttlMinutes` | the request asks for longer |
| `monthlyCents` | this UTC month's spend: each row's `cost_hourly_cents` × its open time, **live rows accruing to now** | the new match's projected cost would cross it |

The refusal is `402 budget_exceeded` with `details.limit` naming which ceiling, and it is
final — a client must not retry it. It happens at the door, before a ledger row exists,
so a refused request costs nothing and leaves nothing.

**`monthlyCents: 0` means no money, not "no ceiling".** A key with a zero ceiling can use
free providers (the sim, a node) forever and is refused the first paid allocation. That
is the safe default and it is why the dev bootstrap key carries it: a dev world pointed
at Dathost by accident stops at the first request instead of at the invoice.

It is also the default of both mints, which is a trap if a mint calls it something else —
so neither does (T37d). `keys:mint` prints the ceiling it minted and spells out what a
zero one buys; `ezpug-iron keys create` prints `€0.00 a month — free providers only` and,
when the key may create matches, warns on stderr with the flag that lifts it;
`ezpug-iron keys list` shows `€0.00` in the `monthly` column rather than a dash, and
`ezpug-iron budget` reads `spent of €0.00 — free providers only, a paid server is
refused`. The default itself stays zero: a mint that could rent a box by omission is the
worse trap, and the money is one flag away.

**The month** is the UTC calendar month. `GET /v1/fleet/budget` answers the calling key's
`{ limits, usage: { concurrentServers, monthCents, monthStartedAt } }` — the query a
health tile draws; `GET /v1/fleet/ledger?since=` is the same money row by row. `since` is
the window a bill is asked over, not the window a row was born in: every row still open,
plus every row released at or after it. "What did tonight cost" is one query —

```sh
curl -sS -H "authorization: Bearer $FLEET_KEY" \
  "https://gs.ezpug.com/v1/fleet/ledger?since=2026-09-06T18:00:00Z&limit=100" \
  | jq '[.items[].cost.accruedCents] | add'
```

— and a server that started before the window and is still running is in it, because it
is still being paid for.

**Warnings.** When a key crosses 80 % or 95 % of a ceiling that has a ratio (the
concurrent and monthly ones), `fleet.budget_threshold` is appended to each of that key's
open matches — so it reaches the client on the webhook it already listens to, or on the
key's fleet webhook where one is registered. A crossing
is announced **once per ceiling, fraction and month**: the mark is a row in
`api_key_budget_notices`, not a set in this process, so a deploy does not re-announce.
Moving a ceiling clears that key's marks, because a new number is a new crossing. The
check runs when a ledger row opens and on a sweep every minute, which is how accrual on
a live server crosses a line without anybody asking.

Raising a ceiling in the middle of a Saturday:

```sh
curl -sS -X PATCH https://gs.ezpug.com/v1/keys/$KEY_ID/budget \
  -H "authorization: Bearer $ADMIN_KEY" -H 'content-type: application/json' \
  -d '{"monthlyCents": 50000}'
```

**Rate limits** are a token bucket per key — `EZPUG_IRON_RATE_LIMIT_BURST` deep,
refilled at `EZPUG_IRON_RATE_LIMIT_PER_SECOND` — answering `429 rate_limited` with a
`Retry-After`. The bucket is keyed by the *presented* key's hash before any lookup, and
requests with no key share one bucket, so a stranger hammering the door is refused from
memory. Per process, in memory: the ceiling stops a runaway client, it does not meter one.

**The request log** is one line per request: method, path *without the query string*
(the stream route carries a player token there; the widget socket never does), status,
duration, the key's public
prefix (`key=ezik_abc…`, twelve characters, never more), and a request id. The id is
echoed as `x-request-id` — yours when you sent a plausible one, minted otherwise — and
travels in every error envelope's `details.requestId`, so a client's log and this one
name the same request. Every line goes through a redactor that turns any token of ours
into its prefix and an ellipsis; nothing should put one there, and if something does,
the log still holds nothing usable.

## The schema

Designed once for the round (PRD-02 T2); later tasks add tables only where this list
names none, and every change is an additive migration. Postgres, Drizzle, snake_case;
ids come from the application (no `gen_random_uuid()`), timestamps are `timestamptz`
from the injected clock.

| Table | What | Written by |
| ----- | ---- | ---------- |
| `api_keys` | a key: name, public prefix, secret hash, scopes, the three budget ceilings, the per-key fleet webhook (T31), created / last used / revoked | keys (T2), budgets (T5) |
| `api_key_budget_notices` | which `fleet.budget_threshold` was already said, per key, ceiling, fraction and month — so a restart never repeats a crossing | budgets (T5) |
| `api_key_webhook_secrets` | the HMAC secrets a key registered, by id, **in clear** — they sign | keys |
| `matches` | the Match API resource as a row, plus the deployment running it (T21c), the request whole, its hash (the `clientMatchId` conflict check), when the state was entered (deadlines re-arm from it), and `webhooks_stopped_at` (a `410`) | the match machine (T3) |
| `match_events` | the per-match durable log: `(match, seq)` unique, the payload, the `delivery_id`; what the events route replays and the webhooks carry | the machine, the link (T6) |
| `webhook_deliveries` | one row per envelope: attempts, next try on the clock, status | the webhook worker (T3) |
| `match_commands` | commands by `correlationId`, with their result — a retry answers the first result across a restart | commands (T3) |
| `servers` | **the ledger**: one row per server ever asked for — the deployment that opened it (T21c), provider, handle, node, match, key, state, address (never a password), hourly cost, the GSLT lease, the link's facts (`last_seen_at`, versions, acked seq), the RCON audit (T20), allocated / released / expires | the provisioning walk and the reaper (T3), the link (T6) |
| `server_tokens` | the per-server link credential, hashed; one live token per row | providers (T3, T12, T16) |
| `nodes` | every `ezpug-node` enrolled: region, labels, capacity, connection facts, the node token's hash, and the key that enrolled it (whose warm containers are charged to it) | enrolment and the node link (T12) |
| `node_enrolments` | the one-time enrolment tokens, hashed, spent on first hello | enrolment (T12) |
| `gslt_tokens` | the Steam game server accounts this deployment minted, the login token **in clear**, the lease | the GSLT pool (T17) |
| `backups` | round backups, small text, the latest few per match | the link (T6), recovery (T14) |
| `player_tokens` | a widget's key to one match and one SteamID64, hashed, with its expiry | player tokens (T24) |

### What this database holds in clear, and why

Everything the orchestrator *verifies* is hashed: API keys, server tokens, node tokens,
enrolment tokens, player tokens. Two things it has to *present* cannot be: the webhook
secrets it signs deliveries with, and the GSLT login tokens it hands a provider. Both
live in this database in clear. What that means for the box: the production Postgres is
on a named volume, published to nobody (T35's compose gives it no host port), and a dump
of it is a dump of those two secrets — treat a backup like a credential. A client that
wants to limit the blast radius registers a webhook secret per environment and rotates
it (`PUT /v1/keys/:id/webhook-secrets`; the signature carries `kid`, so a rotation has
no gap). Encrypting these two columns at rest with a key from the environment is a
possible hardening this round did not need.

A join password is on the match (`matches.connect`) because the client is handed it by
contract. An RCON password is *not* stored: the provider knows it — Dathost answers it
from the server's settings, and the `nodes` provider mints one per container, delivers it
in the container's environment and keeps it in memory for the life of the process (T20).
A restart therefore loses the password of every container it adopts, and RCON on such a
server honestly says there is no door rather than guessing.

## Migrations

Drizzle generates them, this repo applies them, and `main` stays deployable throughout:

```sh
# 1. edit apps/orchestrator/src/db/schema/*.ts
pnpm --filter @ezpug/orchestrator db:generate --name <what-changed>
#    → apps/orchestrator/drizzle/NNNN_<what-changed>.sql and its snapshot
# 2. read the generated SQL. It is a code artifact; review it like one.
pnpm db:migrate                                        # apply to EZPUG_IRON_DATABASE_URL
pnpm --filter @ezpug/orchestrator db:migrate --target=test   # …or to the test database (dev:up does both)
```

- `runMigrations()` holds a Postgres advisory lock, so two deploys (or two Vitest
  workers) cannot apply a file twice, and is idempotent — re-running is a no-op. A
  failed migration rolls back whole.
- Migration files are **immutable once committed**. Fixing a mistake is a new migration,
  because someone's database already ran the old one. Never `drizzle-kit push`.
- **Additive-safe, guarded.** A migration runs while the previous release is still
  serving, so it may not remove or reshape anything that release reads. A test
  (`apps/orchestrator/src/db/additive-safe.test.ts`, in `pnpm verify`) refuses `DROP
  TABLE`, `DROP COLUMN`, `DROP SCHEMA`, `DROP TYPE`, any `RENAME`, `ALTER COLUMN … TYPE`,
  `SET NOT NULL` and `TRUNCATE` in any committed file. Do it in three releases instead —
  **expand → migrate → contract** — and acknowledge the contract phase on the line above
  the statement, which covers that one statement and nothing else:

  ```sql
  -- ezpug:contract-phase hostname unread since the 2026-10 release
  ALTER TABLE "servers" DROP COLUMN "hostname";
  ```

## Tests and the tiers

`pnpm verify` needs no database: the machine, the walk, the reaper, the webhook worker
and the stream are proven over the in-memory match store on a fake clock
(`match/machine.test.ts`), and the **conformance suite runs in process** against the whole
composition over memory (`conformance.test.ts`). The orchestrator's database suites — the
key store, the match store contract that both implementations pass, the standing
orchestrator over a real socket, and **the conformance suite against the real service**
(`conformance.extended.test.ts`: system clock, Postgres, Redis, a real port, the stream over
a real `ws` upgrade, every webhook POSTed to a real endpoint that verifies it) — skip with a
printed reason (and the command that fixes it) when the dev world is down. They run against
`EZPUG_IRON_TEST_DATABASE_URL`, a second database on the same server, each test inside a
transaction that is always rolled back; the suites that must commit stamp their rows and
delete them. `pnpm verify:extended` runs `pnpm dev:up` first and sets
`EZPUG_IRON_DATABASE_TESTS=required`, so a missing world is red there, and the conformance
run against the real service is the round's first extended-tier gate.

**The suite has a connection budget, and the test database enforces it.** A Postgres is a
fixed number of backends — the dev one is `max_connections = 100` — and it is shared with
whatever orchestrator is up on the box. Vitest's default is one worker per core, a worker
may hold several pools at once (`deployments.extended.test.ts` stands two orchestrators and
sweeps beside them), and nothing bounded the product: the first `verify:extended` of the round's release
asked for more connections than the server had and collected `53300 sorry, too many clients
already` and a `CONNECT_TIMEOUT` through every redial. `withTransientRetry` is a shock
absorber, not an answer. So `apps/orchestrator/src/db/connections.ts` declares the
arithmetic and every place it binds:

```
  TEST_MAX_WORKERS × (TEST_POOL_MAX × TEST_HANDLES_PER_FILE) ≤ TEST_DATABASE_CONNECTION_LIMIT
         6         × (      5      ×          2           ) = 60 ≤ 60
```

`maxWorkers` in `vitest.config.ts` is the first number, the `test` target's pool default is
the second, and the third is enforced where pools are made — a worker that opens one handle
too many on the test database fails immediately, naming the budget, instead of quietly
taking someone else's share. The pool is the factor that does *not* give: the extended
suites stand a real service on this database, and a first cut that shrank it to three
starved `conformance.extended.test.ts` until a flow ran out its ninety seconds. The limit itself is the test **database's** own `CONNECTION LIMIT`,
applied by `pnpm db:migrate --target=test` (so `pnpm dev:up` sets it) and by the initdb
script on a fresh volume: whatever the suite does, the remaining backends stay there for the
dev orchestrator, a `pnpm dev` and a `psql`. `db/connections.test.ts` proves the inequality,
reads the three bindings back out of the files that hold them, and asks the live server
whether it really left the headroom.

**A red tier leaves a report behind.** The orchestrator's suite and every `test:extended`
write a Vitest JSON report under `.verify/` (gitignored) — `.verify/test/` from the
`pnpm verify` the tier starts with, `.verify/extended/` from the tier's own suites — and
`scripts/verify-extended.sh` prints `scripts/verify-report.mjs` over all of them on the way
out whether the tier ends green or red: counts, then every failed test with its file and the
first line of its message. The directory is cleared before anything runs, so yesterday's
report can never be read as today's, and the files stay on disk afterwards for whoever asks
next. It exists because the connection failure above was diagnosed from a scrollback that no
longer named the file.

**Waiting is a barrier, never a sleep.** In process the world only moves when the fake
clock is turned, and `createTestApp`'s `settle()` may return only once nothing is left
moving: every match chain drained, every webhook attempt finished, no zero-delay timer
armed, and no event a simulated server spoke still on its way into the machine — the sim
provider counts those (`pending()`), because a server speaks from a timer callback and the
promise that becomes is nobody's to await. Against the real service there is no fake clock:
the story plays on real timers while the client talks over a real socket, so the extended
suite asks the orchestrator itself when it has caught up (its `matches.settle()`,
its `webhooks.settle()`, nothing due) instead of sleeping, and runs the story slowly enough
(twenty times real time, not sixty) that a two-round map still has a dozen seconds of live
match in it when a loaded box makes a client's own round trips slow. Both rules were paid
for in red suites — a `settle()` that hoped returned while the last envelopes were queued,
and a story that outran its client saw a `pause` refused `invalid_state` on a match that had
already ended.

**Fifty matches with fault injection** (`faults.extended.test.ts`) is the tier that asks
what a bad night leaves behind. One world — the orchestrator over memory on a fake clock,
`/link` and `/node` on a real port, the simulator, the fake Dathost and a fake node behind
it — plays fifty matches from a deck one seed shuffles: an allocation refused, a boot that
never ends, a crash with a restorable backup and one without, duplicate and out-of-order
link frames, an agent that disconnects mid-match, the vendor's API down for a minute, a
webhook endpoint that fails ten times, a key at its budget. Then it asserts the wreckage:
every ledger row closed, every provider listing nothing of ours, every match terminal with
a reason, the events route replaying every webhook the endpoint accepted, no GSLT still
leased, and each key's month equal to the sum of its closed rows. It needs no world of its
own, so it runs in `pnpm verify` too; `pnpm faults --seed <seed>` replays a different night
and is how a red run is reproduced — the summary names the seed either way.

The **`EZPUG_CS2_TESTS` lane** is the third tier and is nobody's default: ten minutes, a
CS2 container and a node on this box (see "One real match, recorded"). `pnpm verify` never
runs it, `pnpm verify:extended` runs it only when the variable is set, and
`EZPUG_CS2_TESTS=required` makes a missing dev node red instead of a printed skip.
