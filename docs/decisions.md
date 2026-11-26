# Decisions

The record of what the owner decided on 2026-09-05 when EZPug's gameserver side became
its own repo. This file wins every conflict inside this repo (the platform's
`specs-and-more/Project.md` still wins for the platform). A PRD task that finds a decision
wrong does not quietly work around it: it writes `> blocked:` and the next author revisits
it here.

## The shape

1. **Two repos, one contract.** `ezpug` (private) is the platform: people, queue, matches,
   stats, pages. `ezpug-iron` (this repo, public) is everything that touches a
   Counter-Strike server: the **orchestrator**, the **plugin SDK** and plugins, the
   **gamemodes**, the **node agent**, the **server image**, the **Dathost** adapter. The
   platform never speaks to a server, a provider or a plugin; it speaks the **Match API**
   the orchestrator serves, and nothing else. One contract crosses the repo boundary.
2. **The orchestrator is a separate service**, in this repo, in **TypeScript** (Hono +
   Postgres + Redis, the platform's idioms). The node agent is TypeScript too. The plugins
   and the SDK are **C#** on CounterStrikeSharp. The plugin↔orchestrator wire protocol is
   *internal* to this repo and may evolve freely; its C# types are generated from the Zod
   schemas so the two languages cannot drift.
3. **The contract is a published package.** `@ezpug/match-api` on public npm: the Zod
   schemas (the gameserver event vocabulary, the Match API resources and routes, the
   webhook envelope, the stream frames, the gamemode manifest), a typed client, the
   webhook verifier, the conformance fixtures, and an in-process **fake orchestrator**
   the platform's tests and seed run on. A contract change is a semver release both repos
   test against; the platform pins a version.
   *Amended by PRD-02 T38a, recorded here by T39: public npm is still the destination and
   `.github/workflows/release.yml` still publishes there off a `match-api@` tag, but no
   npm login exists on the box the loops run on — so a release goes to the box's own
   Verdaccio (`http://172.17.0.1:4873/`) the day it is cut, which is what the platform's
   pin resolves against, and to npmjs the day the owner logs in. The registry is a flag
   (`release.mjs publish --registry`), never a second package.*
4. **The gameserver vocabulary lives here now.** Match.md §5's normalized event union
   (`packages/contracts/src/gameserver.ts` in the platform at the time of the split) is
   copied verbatim as v1 of the vocabulary in `@ezpug/match-api`; the platform re-exports
   it from the package. Same JSON, one source. The orchestrator relays that union; the
   plugin speaks it natively; MatchZy is translated into it once, at the edge.
5. **Every server dials out.** The EZPug core plugin opens one persistent outbound
   WebSocket to the orchestrator on boot — Dathost servers, node-hosted servers and the
   dev container alike — and carries everything both ways: events, heartbeats, commands,
   assignments, player commands, profile pushes. No inbound port anywhere, NAT-proof, one
   protocol. RCON exists only as an operator fallback.
6. **Events reach the platform two ways.** Durable events (round end, map result, deaths,
   chat, bomb, demo uploaded, orchestration facts like allocated, ready, recovering,
   failed, ended) are **signed webhooks** with retries, a per-match sequence number and an
   idempotency key, replayable from `GET /v1/matches/:id/events?cursor=`. Ephemeral ticks
   (positions, bomb carrier) go over **one stream** per match the platform subscribes to
   and may miss without harm. Mirrors the platform's ephemeral switch.
7. **The orchestrator enforces money.** Every API key has a maximum of concurrent servers,
   a maximum server lifetime and a monthly euro ceiling the orchestrator refuses past,
   independent of Dathost's own account cap. Every allocation is a ledger row it closes; a
   reaper ends anything past its lifetime whether or not the client ever says stop.
8. **The orchestrator is the platform's only provider.** The platform's own provider layer
   (selection tiers, reaper, registry, in-process simulator provider) collapses; what stays
   platform-side is what is genuinely platform: match config decisions, the artifact
   producer, the translation of Match API facts into machine events. Nothing in the
   platform knows Dathost exists.
9. **The simulator ships here as the `sim` provider.** The platform's simulator engine
   (story, assignment, record, scenarios) ports into this repo. The real orchestrator runs
   in the platform's dev world in sim mode (a pinned image in its compose), so every
   platform loop exercises the real Match API. The in-process fake in `@ezpug/match-api`
   embeds the same engine on an injected clock for unit tests and the history seed.
10. **Demos land in the platform's storage.** A match request carries a presigned PUT into
    the platform's `demos` bucket; the core plugin uploads straight there (MatchZy's own
    uploader posts a form, so the plugin owns the upload) and the orchestrator relays a
    `demo.uploaded` fact with size and hash. The orchestrator never stores a demo byte.
    Backups are small and live in the orchestrator's own database.
11. **Deployed on the same box, its own compose project, its own Traefik file.**
    `gs.ezpug.com`, its own Postgres and Redis, its own `deploy.sh` with backup, migrate,
    smoke. Everything reaches it over public TLS, the platform included: dev and prod paths
    are identical and nothing couples through docker networks.
12. **API only; the platform's admin console is the face.** Fleet, ledger, budgets,
    nodes, live console: all read and driven through the Match API by the ezpug admin
    console. A CLI (`ezpug-iron`) serves operators at a terminal. No UI in this repo
    beyond gamemode widgets.
13. **Public repo, public npm, public ghcr.** Written as if strangers read it, which they
    can. Secrets live only in env, the token store and process memory.

37. **The game's build is a fact the orchestrator keeps, read by a client and never parsed as
    an envelope.** (PRD-10 T2, 2026-10-24; the owner's brief of the same day, "The game
    moves", after CS2 1.41.9.2 killed every Dathost server on 2026-10-23 and nobody here
    learned it before players did, [#13](https://github.com/ezpug/ezpug-iron/issues/13).)
    **The watcher is a loop in the orchestrator**, beside the probes, on the injected clock,
    and not a cron on the box: the orchestrator is the one process that is always up, holds
    the store, the clock, the provider registry and the health route the platform already
    polls every 30 s, and takes its `fetch` from outside the way the GSLT pool takes its
    Steam, so the fake and the test play it without Valve. A scheduled script would be a
    second writer with no door and no fake. Every fifteen minutes it reads Steam's public
    build (Valve's own keyless update check first, the steamcmd mirror second) and the
    upstream release of every pinned plugin, and writes **`game.build_moved` once per build**
    and **`game.upstream_released` once per release**, append-only, with the stack's pins at
    the moment; one GitHub issue per build is filed on the move and commented, never
    duplicated, on everything after. **The id is the game's own `PatchVersion`** (`1.41.9.2`),
    because it is the one name every side speaks — Valve's update check, every server's
    `steam.inf`, every upstream fix's title — while Steam's `buildid` and the engine's
    source revision ride the fact as labels and decide nothing (`docs/operations.md`, "The
    build, by its three names"). A provider that can be asked for its servers' build follows
    its own reading, not Steam's. **The issue's token** (open question 1, answered
    2026-10-24): `EZPUG_IRON_GITHUB_TOKEN`, a fine-grained token with `issues: write` on this
    repository alone once the owner mints one, and until then the box's own `gh auth token`,
    which the deploy's preflight writes into `.env.production` when the line is absent,
    announced and never printed, so detection files its issue from the first deploy. It is
    in no log, no fact and no health read; without it the fact and the health still move.

    **The second paragraph: a game fact is state, not an envelope.** `orchestrationFactSchema`
    is a discriminated union every strict client parses, and a new member there is **not
    additive**: 0.16.0's `team: "unrostered"` broke every ≤ 0.15.0 client, and the platform's
    highlights pipeline lost clips to the same skew in October. So the build and the verdicts
    live on the health route the platform already renders — `ProviderHealth.game { build:
    { id, since } | null, stack, canary, hud }`, each verdict `{ state: green | red |
    unproven, build, since, reason }` — and the history on `GET /v1/fleet/game`, with
    `gameFactSchema` its own small union a client reads and never has to parse to stay
    whole. A client learns a build, a state, a time, a reason sentence and one opaque
    revision; the vocabulary of Metamod, CounterStrikeSharp and MultiAddonManager stays in
    `docs/pins.md`. `unproven` is the honest state of a build nobody has played on: a server
    is still allocated on it (there is no safe alternative to a match; decision 38 says the
    rest), and the reading says so. Not chosen: a cron on the box (above); a fact in the
    webhook union (above); Steam's `buildid` as the id (a Dathost server cannot be asked for
    it); detection by a server dying (the 180 s deadline is the symptom this round exists
    to end); a per-provider build read on the request (the health route is a read of what
    a timer keeps fresh, like the probes').

38. **A build is played before a player plays it, and a red build is still served.**
    (PRD-10 T3, 2026-10-24; the owner's brief "The game moves".) **The canary** is the
    match the owner ran by hand on 2026-10-23, played by the orchestrator. It is `pug` on
    `de_dust2` with four of the engine's bots by rules, two rounds, pinned to one provider.
    It is played unattended when the build of a provider whose vendor updates its game
    (Dathost) moves, and on demand through `POST /v1/fleet/game/canary`. It runs on a key
    the orchestrator mints for itself: `matches` only, one server, ten minutes, a monthly
    ceiling. So the money has a wall that is not the code's good behaviour. **The verdict is
    a fact per build**. It is `green` once the server was ready, went live and played a
    round. It is `red` with one sentence when it crashed, never got ready, was lost or ended
    otherwise; the sentence names the crash pattern off the provider's console door and
    quotes its lines, never the whole log. Until then it is `unproven`. A red canary makes
    the provider `healthy: false`, so the platform's tile goes red without a new word.
    **A red or unproven build is still served.** There is no safe alternative to a match:
    refusing one would stop a match on a build that may well work, and a LAN with no
    internet has only the server it has. The orchestrator refuses **one thing on its own**:
    the HUD's addon loader. That loader killed every server twice, and a match without it
    loses nothing, so a Dathost clone gets it only when the provider's `hud` canary is
    green on the build the clone runs, or when the match is that canary. **A bots-only
    `matchzy` match is started by the iron in its own words**: `bot_kick; bot_quota 0`,
    `css_start`, the quota, `mp_warmup_end`, through the fleet's RCON door under the canary
    key. That is the escape hatch `iron-match.mjs --force-start` names, never a client's
    to type. The pause the plugin's game-restart restore leaves behind, which no bot lifts,
    is answered with the Match API's own `unpause`. Not chosen:
    - Puppets. A canary is bots and rules, so the `simulation` scope is not what guards it.
    - A refusal of red builds (above).
    - Waiting for both rounds. The verdict is in at the first round, and every minute after
      it is money.
    - A cron or a script on the box (decision 37).
    - A canary per match request. That spends cents on every match instead of once per
      build.

39. **A patch follows by itself; everything else waits for a human.** (PRD-10 T5, 2026-10-24;
    the owner's brief "The game moves" and the three questions answered the same day.) **A pin
    bump is one verb**, `pnpm game:follow css@1.0.378 metamod@1483 [mam@1.7]`
    (`scripts/game-follow.mjs`). It writes the homes together — the Dockerfile `ARG`s with
    shas fetched and held to the release page's digest, `Directory.Build.props`, the
    orchestrator's `GAME_PINS`, the `docs/pins.md` rows from a template with the release's
    title and date, the row's history kept — then runs `check-pins`, `pnpm verify`,
    `pnpm cs2:build`, the dev-node canary (`pnpm cs2:canary`, the image), the template
    (`pnpm dathost:image` and `--check`) and the orchestrator's own canary, waited for, and
    only then commits `chore(pins): …`, never pushes, and comments on the build's issue.
    Every phase is printed as it runs and every stop is by name, leaving the tree at the
    last green commit: a dirty tree, a lane held past the wait, a sha that is not the
    release page's, a red verify, a red canary, a template whose `--check` was red before
    the push (somebody's hand on it, like #13). **Metamod is never followed alone**:
    `metamod@NNNN` must be the build the named CounterStrikeSharp release's
    `libraries/metamod-source` submodule points at, and the drop's own binary says which
    commit and build it is, so the pair is checked against two sources neither of which is
    this repo. **"Patch" is decided exactly so.** For CounterStrikeSharp: the first two
    numbers unchanged and the third moved, and release notes that name the CS2 version
    fixed or say "fix", with no "breaking", no "migration" and no API removal in them —
    every CounterStrikeSharp release moves the third number, which is why the rule has a
    second clause. For MultiAddonManager: the third number alone (`1.6.1 → 1.6.2`;
    `1.6.2 → 1.7` is a minor and waits). Metamod only as the build CounterStrikeSharp
    names. MatchZy-Enhanced never: a fork rebase is PRD-09 T6's kind of work. **The policy
    is a switch**, `EZPUG_IRON_GAME_FOLLOW=off|patch` (open question 3): `off` until the
    rehearsal walked a fictional build end to end (`pnpm game:rehearse`, PRD-10 T9), and
    production's value is `patch` since that went green on 2026-10-25. Under `patch`, `pnpm game:follow --auto` under the box's timer (every 30 minutes,
    `docs/operations.md`) reads the watcher's picture off the orchestrator and follows what
    the rule allows; a minor, a major, a MatchZy release or any refusal above leaves the
    build's issue commented "waiting for a human: <why>", once, and the health unchanged.
    **Two gates, one per target** (open question 2): a follow is committed unattended only
    when both canaries are green, the dev node's and Dathost's; when the dev node cannot be
    brought to the build within the wait — the lane, "no delta", no dev orchestrator — the
    follow goes onto the **template** alone, because that is what players sit on tonight,
    says so in the row and the issue, and the image waits for the dev-node canary and a
    human. **Amended 2026-11-26** (1.0.381 waited three days on two mislabelled stops):
    unnamed, Metamod is the pinned build when the submodule is its commit, else the build
    counted off it by GitHub's `compare`, never "the drop's newest"; the template's
    `--check` names its kind, so "could not check" (exit 3) is never a hand, a
    `gameinfo.gi` a CS2 update moved or another commit's plugin bytes are pushed over
    (the push puts them right), and only a hand or another tree's pins stop the follow;
    every unattended stop is the build issue's "waiting for a human", once, and a
    canary's stop is not replayed by the timer for the same specs. **Amended again
    2026-11-26, the owner's two decisions** (1.0.381 marked the untyped `ConVar`
    obsolete, and `plugins/`'s `-warnaserror` stopped the crash fix of the night on a
    deprecation that cost nothing). *A deprecation must not block a follow; a removal
    must.* In a `game:follow` run only, a bump that moves CounterStrikeSharp builds the
    plugins before `verify` (phase `plugins`). When that build fails on CS0618 diagnostics
    and nothing else, the follow opens (or finds) a tracking issue. The issue lists every
    obsolete call site from the build log, the version and upstream's deprecation notes.
    The follow then writes one scoped downgrade into `plugins/Directory.Build.props` (a
    `game:follow CS0618 downgrade` group holding `WarningsNotAsErrors` CS0618, its comment
    naming the issue), goes on, and says so in the commit and on the build's issue. Any
    other error stops the follow as before. Outside a follow CS0618 stays an error, and
    `scripts/check-downgrades.mjs` (in `pnpm lint`) refuses any other downgrade and goes
    red when the named issue is closed while the group stands. Without a token or the
    network it says "cannot check" and stays green. *Prove vendored binaries link against
    the new CounterStrikeSharp before anything ships.* `plugins/EZPug.CssCompat` reads
    each prebuilt plugin's type and member references into `CounterStrikeSharp.API` with
    System.Reflection.Metadata and resolves them against an API assembly. A reference that
    no longer resolves is a hard failure; one to an `[Obsolete]` member is a counted
    warning. It runs in three places. Phase `compat` checks every assembly of the built
    image against the image's own API, after `cs2:build` and before a boot or a push; red
    stops with the references named and an issue comment. Phase `plugins` checks the
    recorded references against the new API before `verify`. `pnpm verify` checks
    `plugins/vendor/binary-refs.json` against the restored pin, offline, because a binary's
    references are a function of its sha-pinned bytes and `check-pins` holds each record
    to that sha. Not chosen, for these two:
    - `NoWarn` for CS0618. It silences the call sites; `WarningsNotAsErrors` keeps every one
      printed by every build until the group goes.
    - A downgrade outside a follow, or one without an issue. The follow's need is a crash
      fix tonight, and the issue is what makes the debt someone's.
    - Loading the plugins (`Assembly.LoadFrom` against the new API). That runs code, and a
      plugin's static constructor is not ours to run on the box; metadata answers the
      question without executing a line.
    - Downloading the vendored binaries in `pnpm verify`. A verify never needs the network;
      the recorded references are the same answer.
    Not chosen (2026-10-24):
    - Following a minor by rules. A minor changes an API, and a human reads what.
    - A bump that edits one home. `check-pins` already refuses it; the verb makes the
      question moot.
    - Pushing from the verb. The loop or a human pushes, after reading the commit.
    - A timer that edits the Dockerfile without a canary. That is the Saturday this round
      exists to end.
    - Trusting the download's sha alone. GitHub publishes the asset's digest; the two must
      agree, or the verb stops.

40. **The HUD's loader reaches a player only on a build a canary has seen with it.** (PRD-10
    T6, 2026-10-24; the owner's brief "The game moves".) `EZPUG_IRON_HUD_ADDON` is the
    operator's switch, and it is honoured only while the provider's **`hud` canary** is
    green on the build its servers run. The `hud` canary is decision 38's match with the
    loader on: the one match that carries it before anything has proven it, because it is
    the one that finds out. It is green when the plain verdict's three things came **and**
    the server's `hello` said `hud` (the id and the loader file reached it) **and**, where
    the provider has a console or RCON door, MultiAddonManager answered for itself and
    nothing fatal came after it: its boot line that it reached Steam (`Steam API Activated`
    on 1.6.2, `Logged on to Steam` from 1.7), or an addon id in its answer to
    `mm_client_extra_addons`, which the canary asks through its own RCON door because a
    Dathost console has rolled the boot out of its window within seconds. A round played without those is red, with the missing one
    named. On a build move it follows a green plain canary unattended, queued until the
    plain one has given the canary key's one server back. It never runs before the plain
    one, because a build that cannot boot plain says nothing about the HUD. It runs on
    demand through `POST /v1/fleet/game/canary {hud: true}`, and is refused when no id is
    configured, since there is no loader to prove. While the `hud` canary is unproven or
    red, every Dathost clone is configured without the loader and without the id, so its
    `hello` truthfully lacks `hud` and the match plays without the HUD. That is the fourth
    switch in `docs/hud.md`, the one nobody's hand is on. A node's `hud` verdict is the
    dev-node canary's `hud-on` row for the node's build and image, carried by the image's
    own proof (decision 41). Not chosen:
    - Trusting the `hello` alone. The plugin says `hud` when the id and the file are there,
      which is before MultiAddonManager has woken the Steam API, and waking it is what killed
      the servers.
    - Reading the boot line alone. On Dathost it is gone from the console before the
      canary's first poll more often than not.
    - Running the `hud` canary first, or alone. A red one would not say whether the loader
      or the build is to blame.
    - Refusing a match on a red `hud` canary. The match loses nothing it needs without the
      HUD (decision 38).

41. **A node compares its game with its image's proof and tells; it never refuses and never
    downloads.** (PRD-10 T8, 2026-10-24; the owner's brief "The game moves".) A LAN node's
    game moves only when a human runs `cs2:install` on it, and its image moves only when a
    new `cs2` tag is pulled, so the two can disagree for weeks at a venue with no internet.
    The agent reads the volume's `steam.inf` (`PatchVersion`, `SourceRevision`) and
    `appmanifest_730.acf` (`buildid`), and the image's commit, pins and **proof**, out of one
    throwaway container that never starts. It does that at boot, at every dial and before
    every `start`, logs the comparison by name and says all three in its `hello`
    (`hello.game`, `hello.image`; a volume that moves under a running agent rides the next
    `instances` frame). The proof is `docker/cs2/proven.json`: the build on which
    `pnpm cs2:canary` last went green with exactly these pins, and whether its `hud-on` row
    was among the green ones. A green run writes it, `pnpm game:follow` commits it with the
    pins it proves, and every image built from that tree carries it. The orchestrator holds
    each connected node against it in the same words the agent logs
    (`@ezpug/protocol`'s `judgeNodeGame`). The `nodes` provider's `game.canary` is green when
    every node's volume holds the build its image was proven on, and otherwise `unproven`
    with the node and both builds in the reason. A volume that fell behind reads "run
    `cs2:install` on <node>". It is never `red` and never `healthy: false`: a venue has only
    the server it has (decision 38). `game.hud` is the same verdict with the `hud-on` row
    required, and it is decision 40's gate made whole. A node's containers get
    `EZPUG_HUD_ADDON` only while their node's `hud` verdict is green. The one exception is
    `EZPUG_IRON_HUD_ADDON_NODES=always`, the operator's hand for the `hud-on` row that writes
    the proof in the first place. Not chosen:
    - A route in the Match API that carries the dev-node verdict into an orchestrator
      (`POST …/canary`'s sibling). This round's contract is one release, `0.35.0`, already
      cut. The image carries its own proof instead, which also reaches a venue orchestrator
      that never saw the dev node.
    - The orchestrator playing its own canary on a node. A bots match on a venue box at
      night spends nothing, but it would prove the box and not the image. The dev node's
      eight boots and lane rows are the image's proof.
    - Refusing to start on a mismatch, or running `cs2:install` from the agent. A 67 GB
      download at a LAN party is a decision for a human with the lane free.
    - Steam's public build as the node's build. A venue box's volume is whatever it was
      installed with, and the watcher's reading would make every LAN node look current.

## Gamemodes

14. **A gamemode is a manifest served by the orchestrator.** `gamemodes/<id>/manifest`
    declares: `game`, the tier, plugins to enable, cfg to exec, allowed maps (catalog ids
    or workshop ids), player slots and team shape, who owns match flow
    (`matchzy | plugin | none`), what it records (`demo | events | none`), its capabilities
    (positions, chat, player commands, widget), DE+EN title and description.
    `GET /v1/gamemodes` publishes the catalog; the platform caches it and shows it. The
    platform's reference data names only the queue's default gamemode (`pug`).
15. **Three tiers, each proved by a real mode this round.** *Config only* — `flying-scoutsman`
    (stock CS2 mode by cfg on the normal maps, no plugin at all). *Community plugin* —
    `retakes` (B3none/cs2-retakes under the SDK: its own flow, its own map pool, one group
    of ten rather than two teams since decision 27, events without a demo). *Custom SDK mode* — `powerup-dm` (an original deathmatch where a phone
    button grants one power-up per life), exercising player-scoped commands, per-player
    state and a widget end to end. `pug` (5v5, MatchZy-driven) is the default and the
    queue's only mode.
16. **One image, the manifest toggles plugins.** Every plugin is baked into the single
    server image and the single Dathost template; on assignment the core plugin enables
    exactly what the manifest names (CounterStrikeSharp hot-loads), execs its cfg and
    changes to its map. Gamemode bundles fetched at boot and per-mode images were both
    rejected.
17. **A custom gamemode ships a web component the platform embeds.** The gamemode bundle
    includes a built widget (Vue `defineCustomElement`, built by this repo's
    `gamemode-kit`); the orchestrator serves it; the platform mounts it in a sandboxed
    frame and injects the design tokens as CSS custom properties, the locale and a player
    token. The widget opens **its own socket to the orchestrator** with that token
    (scoped to one match and one SteamID); taps become player-scoped commands relayed to
    the plugin. Gameplay traffic never touches the platform; the platform still receives
    every durable fact by webhook.
18. **`game` is first-class, CS:GO is refused at runtime this round.** `cs2 | csgo` flows
    through the Match API, manifests and capability matching; no provider advertises
    `csgo` yet, so a request gets a clean no-capable-server refusal. CounterStrikeSharp is
    CS2-only; CS:GO would be SourceMod + Get5 and is a later round.
33. **Rush is a `config` mode, because the map's script owns the rounds.** (PRD-06,
    2026-09-27, for the platform's PRD-13 T19/T20.) Valve's Rush (2026-09-22) is a
    `cs_script` on `rush_001` (`maps/scripts/rush_001.vjs`): every live round it switches
    the engine's win conditions off, ends the round itself (the tower's owner wins), pays
    the winners, moves the spawns and the tower one room along a line of seven, and ends
    the match early by setting `mp_maxrounds` to the rounds played. MatchZy cannot run
    that, and nothing here re-implements it. So `rush` is tier `config`, flow `none`,
    `plugins: []`, and the SDK's generic flow tells the story from the engine's own events.
    `going_live` and the roster gate need nothing a plugin would add. Six rules under it.
    **The engine game is `game_type 0` / `game_mode 6`**, read off the node's
    `gamemodes.txt` (classic type, mode `rush`, `maxplayers 6`, exec `gamemode_rush.cfg`;
    CS2 1.41.8.2). The engine reads the pair only at level init, and the dev node loaded
    `rush_001` as `0`/`1` when `rush.cfg` set it after the map was up. The script still
    played, but `going_live` called the match competitive. So the core plugin's loader sets
    the pair in the frame that changes level to a tower map, and the engine then execs
    `gamemode_rush.cfg` itself. `rush.cfg` restates the pair and execs the engine's cfg
    rather than copying it, so the mode stays what the game's current build says it is.
    **The map's name on the wire is `rush_001`**, a `catalog` id. `mapIdentifierSchema`
    already admits an engine name, so the schema did not change. **A tower round has its
    own vocabulary** (0.28.0): `round_end.reason` is `tower_held` when the side that held
    the tower as the round began still owns it, `tower_captured` when the winner did not
    hold it, and `elimination` when the holders kept it and every attacker died.
    `round_end.tower` is `{ room, roomId?, heldBy }` (room 1 is the T castle, 4 the start
    room, 7 the CT castle), and `map_end.tower` is `{ room, roomId?, ending: castle |
    rounds }`. The rule is the winner against `heldBy`, because the engine calls every
    Rush round end `CTsWin` or `TerroristsWin`, a Convoy won on the clock included, so the
    engine's reason cannot tell the three apart. The SDK's `TowerLine` walks the line from
    the round winners and never reads the script's state, so a real server names `roomId`
    only where the rules fix it (`401`, `301`, `convoy`). **A mode that owns its rounds
    refuses `rules`** (0.29.0): the manifest's `rules: "mode"` makes the door answer
    `validation_failed` on `rules`, never strip them, because `regulationRounds` is even
    and the map plays 15. **The simulator is keyed on the map, not the mode**, the way the
    loader is: `rush_001` plays tower rounds on the fake (0.30.0), with the scenarios
    `rush-castle`, `rush-clinch` and `rush-convoy`. **A Rush match records events and
    nothing else**: no demo, no backups (`records: events`, `capabilities.backups:
    false`), no bomb, no halftime and no `side_swap`. Whether a `none` flow should record
    a demo is a later question. The engine's cfg asks for `bot_quota 2` under `fill`, so
    the manifest pins `bot_quota 0` and `rush.cfg` pins `bot_quota_mode normal`. Under
    `fill`, every person joining a mixed roster would send one puppet home. Not chosen: a
    thin `plugin` mode (it would own nothing the script does not); reading the script's
    state for the arena ids (the SDK only listens, and `ralph/OPEN-POINTS.md` §11 holds
    the id question); a `rush` format of `pug` (the rounds are not MatchZy's to play).
35. **The SDK seats the modes MatchZy does not run.** (PRD-09 T2, 2026-10-05, after the
    playtest of 2026-10-04: "it doesn't automatically assign teams properly".) **Could
    MatchZy run Rush, so that it seats Rush the way it seats a pug?** No. Rush's rules are
    the map's `cs_script` (decision 33): it switches the engine's win conditions off,
    decides every round itself and ends the match by moving `mp_maxrounds`. MatchZy plays a
    match by owning exactly those things (its knife round, its halves, its own count of the
    rounds to a win), so under MatchZy the two would fight over every round end. Upstream
    MatchZy 0.9.1 (2026-10-03) adds a ready-up time limit, a join-ready mode and technical
    pauses, and nothing that hands the rounds to a map. So Rush stays a `none` flow and the
    SDK does what MatchZy does for a pug: it puts people on their side. **The rule**, in
    `Seating`: for a `flow: none` mode with `slots.teams: 2` (Rush, `flying-scoutsman`),
    every rostered body, person or puppet, is put on its team's side by the rule the
    puppeteer adds a puppet by (`MatchContext.SideOf`, which follows every `side_swap`),
    checked every 250 ms, so somebody who connects is placed before the team menu matters
    and somebody who switches is put back. A person is told once in chat, in their language.
    Seating holds still from the gamerules' swap flag until the `side_swap` the round start
    brings, because at halftime the engine's sides and the roster's disagree on purpose. A
    plain bot, a one-team mode and a community plugin's flow are left alone (`retakes`
    splits its group every round, decision 27), and so is a mode that owns its flow. **The
    warmup hold counts a person only on their own side** (PRD-08 T1b counted any side, so
    a whole roster on CT started the countdown). **The door**: with `openJoin: false` and
    any flow but `matchzy`, whose plugin keeps its own, a SteamID off the roster is kicked
    with the reason in both languages, and a stranger turned away on arrival is never
    announced, so nothing reports them leaving either. `ezpug_status` says who stands where
    (`seating: 3 on CT, 3 on T; 6 of 6 rostered on their side`), which is what the lane's
    `rush` row asserts. Not chosen: blocking `jointeam` (a listener only refuses a choice
    and does not place somebody who never makes one); a `PlayerTeamChanged` hook on
    `IGameWorld` (the poll catches the same change one beat later without growing the
    seam); MatchZy for Rush, above.

## Inside the server

19. **Stock MatchZy, pinned; the core plugin beside it; fork the day a hook is missing.**
    *(Since PRD-03 T2 the pinned MatchZy is MatchZy-Enhanced, upstream's release, uncustomised.)*
    MatchZy owns match flow for `pug` (`going_live`, `round_end`, `map_end`, `series_end`);
    the core plugin owns what MatchZy cannot see (players, deaths, bomb, positions, chat,
    heartbeat, backups, the gamemode loader, the link). Neither double-speaks the other's
    events. MatchZy's events reach the orchestrator over its **HTTP remote log**, which
    points at the orchestrator and is translated into the vocabulary once, at the edge.
    *Amended by PRD-02 T9, recorded here by T39: the original sentence read "prefer
    MatchZy's in-process forwards over its HTTP remote log where they cover an event".
    Reading the pinned MatchZy (0.8.15) settled that there are no in-process forwards to
    prefer — `events_and_forwards.md` documents the remote log and nothing else, and
    `PublishEvents.cs` is one POST per event with one custom header, a 15 s timeout, no
    retry and no dedup. The fallback branch is the whole path: the plugin subscribes to
    nothing of MatchZy's, and the orchestrator owns the retries and the dedup MatchZy
    does not have.*
    *Amended by PRD-03 T2, 2026-09-19: **the day came, and the fork is somebody else's.**
    The image ships [MatchZy-Enhanced](https://github.com/sivert-io/MatchZy-Enhanced)
    (MIT, a fork of MatchZy; `docs/pins.md` holds the release and its sha256) where it
    shipped stock 0.8.15. Three reasons, each one a hook stock does not have: the
    2026-09-18 stall showed that ready-up had never run outside production, and only a
    **simulation mode** — bots as rostered players that ready up through MatchZy's own
    ready system — lets a test take the path a human takes; the **ready events**
    (`player_ready`, `team_ready`, …) are what a client needs to draw who is ready; and
    the **side-pick timer** ends a knife round nobody answers. Owner decision the same
    day: **we pin upstream's release binary and do not customise it** — one maintainer
    shipped five releases on 2026-09-16, so the checksum is the point and nothing
    unpinned reaches a server. A fork of our own stays the escape hatch for a task that
    cannot be done without a patch; that task records why and files the change upstream
    first. "One MatchZy, everywhere": the build a test proves is the build production
    runs, and simulation is a per-match switch, never a second binary.
    What reading it against 0.8.15 changed in the paragraph above: **the fork retries.**
    A remote-log POST that is not answered 2xx is queued in the plugin's own SQLite file
    and re-sent for up to twenty attempts over hours, byte-identical and out of order, to
    whatever URL and header are current *then* — so the orchestrator's dedup stays, and a
    refusal from the door is no longer the end of an event. **It also reaches out by
    itself**, which stock never did: a Steam update check that is on by default, a
    heartbeat, a bootstrap fetch that executes the console commands it is sent, an admin
    list, a match report. The end of the shipped `cfg/MatchZy/config.cfg` is ours
    (`docker/cs2/cfg/MatchZy/ezpug.cfg`) and keeps each one off;
    `docker/cs2/matchzy-cfg-check.sh` is the list, the image build fails over the file as
    it ships, and `cs2-image.test.ts` fails over ours. **And it waits for the roster**: a
    loaded match does not start until every rostered SteamID is connected and on its
    side, `.forceready` included, so the platform's join deadline is the only thing that
    gives up on a missing player. Map veto is gone from the fork; the platform runs the
    veto (`skip_veto`), so nothing of ours used it.*
    *Amended by PRD-03 T3, 2026-09-20: **the fork's twenty-six new events, classified
    once.** "Neither double-speaks" needed an answer per name, and the arbiter was what a
    real `pug` put on both wires at once — `real-pug-matchzy.json` beside
    `real-pug-link.json`. Three answers, all in
    `apps/orchestrator/src/matchzy/translate.ts`. **Vocabulary**, because nobody else says
    it: the ready gate (`player_ready`, `player_unready`, `team_ready`,
    `all_players_ready`) and the knife pair, added to `@ezpug/match-api` 0.12.0 as six
    types — the gate is the match plugin's own judgement and a client must draw it rather
    than recompute it, which is the lesson of the 2026-09-18 stall. **`round_started`
    too**, and finding out why was the task's one product bug: `MatchZyFlow` emits only
    what MatchZy cannot see (pauses, `side_swap`, backups) and `GenericFlow` — the plugin
    flows — was the only thing that ever emitted `round_start`, so a `pug` had no round
    start in its durable log at all. **Dropped because the core plugin already says it**:
    `player_connect`, `player_disconnect`, `side_swap`, the pause pair and the two
    `*_requested`. **Read for the log and never a fact**: `server_configured`,
    `server_health`, `test_event`, `cs2_update_required` — server-level, and the last two
    worth a warning, because T2's cfg check exists to make them impossible. And
    **`warmup_ended` is not vocabulary** though it looked like a candidate: the fork sends
    it from two places and both are immediately followed by the event that says the moment
    better (`knife_round_started`, `going_live`), and the durable log must not hold two
    facts a millisecond apart for one moment. A test reads the pinned clone's own
    serialisers, when it is on the box, and fails if the fork ever adds a name nobody
    classified.*
    *Amended by PRD-03 T3a, 2026-09-20 (owner decision, 2026-09-19): **what a real match
    turns on.** The fork has player features stock never had, and the question each one
    asks is who owns it — the box or the request. Two are the **box's**, because no match a
    client can build may hold a server until a human notices or end in a way its client
    cannot record: the **side-pick timer** (`matchzy_side_selection_enabled`, 60 s) ends a
    knife round whose winner never answers by picking a side at random, and **`.gg` and
    forfeit-on-disconnect stay off** (`matchzy_gg_enabled`, `matchzy_ffw_enabled`) until
    the Match API has a forfeit result to record them with. One is the **match's**:
    `rules.warmup.autoReady` (additive, `@ezpug/match-api` 0.13.0, default **on**) becomes
    `matchzy_autoready_enabled` in the match config, which MatchZy applies before warmup
    and puts back at series end — a LAN admin who wants the room to type `.ready` asks per
    match, and the server between matches readies nobody. `docker/cs2/matchzy-cfg-check.sh`
    grew the second half it needed for this: a switch that has to be **on** fails the same
    way as one that has to be off. And the reading that decided the default: **auto-ready
    decides who has said yes, never whether the match may start.**
    `CheckAndAutoReadyPlayers` only simulates the command a couple of seconds after a
    player picks a side; `IsLiveRequirementSatisfied` still wants every rostered SteamID
    connected and on its configured side and still wants `min_players_to_ready` — so the
    platform's join deadline remains the only thing that gives up on a missing player,
    `.unready` opts a player out until they type `.ready` again, and turning auto-ready on
    loosened no gate.*
    *Amended by PRD-03 T7a, 2026-09-20: **the fork's own console is a read channel, and
    the only one it has.** "Neither double-speaks" has a second half nobody had needed yet:
    neither may hold a *second opinion* about a fact the other owns. Simulation mode decides
    which bot plays which roster entry and keeps it in a private dictionary
    (`simulationPlayersByUserId`); its `player_connect` payloads carry the rostered SteamID
    but not the body, and its remote log leaves the process over HTTP. So the core plugin
    saw plain bots for a whole `pug`: nothing announced, an empty presence map, `kick` and a
    widget tap refused `player_not_in_match`, deaths crossing the link under synthetic ids
    while MatchZy's stats carried the rostered ones. **Inferring the mapping from arrival
    order was the tempting fix and is exactly the forbidden one** — two plugins holding two
    opinions about who is on the server, which is the 2026-09-18 stall's shape.
    CounterStrikeSharp runs both in one process and therefore one `Console.Out`, and the
    fork says every decision on it, so the plugin reads it there: `ConsoleTap` passes the
    console through untouched, `SimulationLog` transcribes the three lines that announce or
    free a mapping, and `MatchZyPuppets` casts the body each one names
    (`IGameWorld.Recast`, a cast that arrives after the body did). A test renders those
    format strings out of the pinned clone and parses them, so a release that rewords one is
    a red test rather than a silent room of anonymous bots, and `matchzy_debug_console` is an
    invariant of the image with a line in the cfg check. A SteamID the request never rostered
    is refused rather than invented.*
    *Amended by PRD-04 T2b, 2026-09-23 (owner decision the same day): **we carry our own
    fork after all.** Seating a person beside puppets in a `pug` (decision 28) cannot be done
    without a patch: upstream's simulation mode spawns a bot for every configured player,
    readies both teams on everybody's behalf and force-starts from its watchdog. So the
    escape hatch this decision kept open is taken, and taken narrowly.
    [`ezpug/MatchZy-Enhanced`](https://github.com/ezpug/MatchZy-Enhanced) is a fork of
    upstream (now `Auto-Tournament/cs2-plugin`): one upstream release tag and a short series
    of `ezpug:` commits on its `ezpug` branch, and nothing else. The series is the smallest
    patch that does the job. A roster entry may say `{ "name", "simulated": false }`, and
    such a seat gets no bot. With such a seat nothing marks a team ready on anybody's behalf,
    so the ordinary gate in `IsTeamReady` waits for the person's body. And the watchdog never
    force-starts such a match. The fork's own workflow releases a zip in upstream's layout
    from a `v<upstream>-ezpug.<n>` tag, and the image pins it by sha256 as it pinned
    upstream's binary. The rest still holds. It is the same binary for a test and for
    production, simulation is still a per-match switch, and nothing unpinned reaches a
    server. `docs/operations.md` ("MatchZy-Enhanced, our fork") says how the series is
    rebased onto a new upstream release. Not chosen: a PR upstream first and a wait for it
    (the maintainer's release pace is not ours, and the platform's PRD-11 T23 was waiting);
    a copy of the source vendored into this repo like WeaponPaints (the fork is a binary
    with its own tests and release, and a patch series on a tag is what makes a rebase
    cheap). The series sits on a public branch of a public fork, so upstream can take it
    whenever it likes. It has not been offered as a PR yet.*
    *Note, PRD-09 T6, 2026-10-05 (the owner asked for updates on the fork): **upstream
    MatchZy 0.9.0 and 0.9.1, weighed, and the pin stays at `1.4.32-ezpug.1`.** "Upstream"
    here is two different projects. Stock MatchZy (`shobhit-pathak/MatchZy`) shipped 0.9.0
    on 2026-10-01 and 0.9.1 on 2026-10-03. Our fork's base is MatchZy-Enhanced `v1.4.32`,
    which shares stock's history only up to 0.8.15 (`ef289d5`) and is 257 commits past it.
    MatchZy-Enhanced has taken none of 0.9.x: not in its releases (`v1.4.35` is the last
    1.x, 2026-09-24; `v2.0.0` was the Auto Tournament rename, which its `dev` branch reverted
    on 2026-09-30), and not on `dev` at `c403c7e` (2026-10-05). So there is no tag the series
    could be rebased onto. Taking 0.9.1 would mean porting eleven stock commits (79 files,
    +5514/−1061) across that divergence ourselves. A trial merge of `0.9.1` into
    `v1.4.32-ezpug.1` stops on 46 conflicted files, among them `ReadySystem.cs`,
    `Utility.cs` and `MatchZy.cs`, which the series patches too. That is not a clean apply,
    it would turn our four-commit series into a second MatchZy-Enhanced, and it would land
    in the week of the SaarLAN. **What each piece would give the platform**, for the day
    MatchZy-Enhanced takes them and the series rebases the ordinary way (`docs/operations.md`,
    "MatchZy-Enhanced, our fork"):
    the **ready-up time limit** (`matchzy_time_to_start`, `.addreadytime`) forfeits a
    team that is not ready in time, or ties the series. That is a result the Match API
    cannot record, the same reason `.gg` and forfeit-on-disconnect stay off, and it would
    take over from the platform's join deadline, which is the only thing that gives up on a
    missing player. It stays off until the API has a forfeit, and then it is the box's
    switch, not the request's.
    **Join-ready** (`matchzy_ready_mode 1`) counts a player as ready once they are on their
    side and starts the match on its own after `matchzy_join_start_delay`. Under `matchzy`
    the only `.ready` handling is the fork's own. The core plugin types nothing and
    translates the fork's ready events, and `autoReady: true` already readies a player who
    has picked a side. So join-ready would replace a fork feature with a stock one rather
    than retire anything of ours. It would be worth it only if it kept saying
    `player_ready` / `team_ready`, which a client draws (the 2026-09-18 lesson), and
    `autoReady: false`, which the platform's PRD-20 T5 sends for a cup, still has to mean
    "type `.ready`".
    **Technical pauses** add a per-team, per-map limit and let one team `.unpause` after
    `matchzy_tech_pause_time`. MatchZy-Enhanced's own limit
    (`matchzy_max_tech_pauses_allowed`) is commented out in `Pausing.cs`, and stock removes
    that cvar. The useful half is the new `game_paused` event, which names the team behind a
    technical pause. The core plugin reads a technical timeout off the gamerules with no
    team (`MatchZyFlow.Describe`), so `match_paused.pausedBy` stays empty for one. With the
    event, the orchestrator could fill `team_a` / `team_b` without changing the contract.
    **The Get5 live events** (`round_start`, `player_death`, `bomb_planted`,
    `bomb_defused`, `backup_loaded`, `player_disconnect`) all say things the core plugin
    already says. Each goes on the translator's drop list, and the classification test
    would demand that. `game_unpaused` gets the same treatment.
    **Same-map loading** moves players already on the server onto their match team and
    clears stale ready flags. A platform server is assigned before anybody joins, so this
    gives little, but it is harmless.
    And one change in 0.9.1 **breaks a reader**: `round_end.round_number` becomes the rounds
    played when the round started, one lower than before. The translator takes round
    numbers from the score, not from that field, so it would survive. 0.9.0's match-config
    hardening (a `cvars` entry that is a console command is ignored) has to be checked
    against PRD-09 T3's prefix, which rides in the file's cvars, before any port.*
20. **Skins travel over the link, no exposed MySQL.** The platform owns loadouts; a match
    request's roster entries carry them; a **data-layer fork of cs2-WeaponPaints** takes
    the in-memory loadout the core plugin hands it instead of querying MySQL. No public
    database, and a LAN with no internet still has skins. The platform's Skins.md is
    amended accordingly.
21. **EZ Rating shows on the scoreboard, Premier-style.** The core plugin sets
    `CompetitiveRanking` / `CompetitiveRankType` from the roster's rating so the scoreboard
    shows EZ Rating where Premier shows its number. Clan tags, chat lines and HUD cards were
    considered and not chosen.
22. **Branding this round is hostname and chat.** Branded hostname per gamemode and event,
    coloured chat prefix and team names, a connect card. In-world banners need a Steam
    Workshop addon players download and are a later round.
    *That round is PRD-07, and decision 34 is what it decided. The hostname, the prefix,
    the team names and the connect card stay as they are on every server without the
    addon.*
23. **Self-hosted capacity is a node agent with a warm pool.** `ezpug-node` on any docker
    host enrols with a one-time token, reports capacity, starts and stops server containers
    from the one image on demand and keeps N idle warm instances. The orchestrator treats a
    node exactly like Dathost: a provider with capacity and a price of zero. During a live
    event the platform asks for `lan` and nodes win.
25. **Puppets are a per-match switch behind a scope, and every fact of theirs says so.**
    (PRD-03 T4, 2026-09-20.) A match request may carry `simulation: { scenario?, timeScale? }`
    and the server plays it with simulated players in every roster entry's seat — bodies
    that carry the rostered SteamIDs, connect, ready up through the match plugin's own
    ready system, play and leave by the doors a human takes — so the path the owner's
    bugs sat on is the path a test takes. Five rules: **who may ask is a key scope**,
    `simulation`, that no route requires and `POST /v1/matches` checks against the body
    before anything else about it; a production platform key never holds it, so a real
    match cannot become a simulated one by accident, and asking without it is `forbidden`
    with the scope named. **Whether a mode can is a manifest capability**,
    `capabilities.simulation`, refused `validation_failed` at the door rather than a server
    waiting in warmup for people who are never coming; `pug` claims it because
    MatchZy-Enhanced reads the switch from the match file (decision 19: one binary, a
    per-match switch), the SDK modes claim it when the SDK seats a puppet (T7). **A
    simulated match is still money**: the same ledger row, budget check and reaper as a
    real one, on Dathost as on a node. **Every fact says so**: `Match.simulated` and
    `source.simulated: true` on every gameserver event, stamped by the orchestrator at its
    one ingest funnel whatever the server said, so a consumer reads one field and never
    the request; a `sim`-provider match that did not ask carries neither — its players are
    the simulator's inventions and its `provider` has always said so. **One scenario
    language**: `simulation.scenario` names a story from the same catalog the simulator
    plays, so a scenario is one thing with one name on the sim and on a real server, and a
    knob a real server cannot execute is listed as sim-only rather than ignored. What was
    not chosen: a list of the humans among the puppets — the fork fills every seat or none,
    and a contract field a server cannot honour is a lie; a separate scenario catalog for
    real servers — two names for one story is how the two drift; marking every
    `sim`-provider match `simulated` — the platform's dev world plays its boards on those,
    and a flag that changed what they count would be this repo deciding the platform's
    bookkeeping.
    **Amended by PRD-03 T7, 2026-09-20: outside MatchZy the SDK seats the puppets, and a
    team is the roster's word.** For every flow but `matchzy` the runtime's puppeteer asks
    the engine for one bot per roster entry and casts each *before* the SDK first names it
    (`IGameWorld.Casting`), because a player's identity is fixed at its first hook; the bot
    then is that roster entry on the wire — SteamID64, name, team, announced, kickable,
    tappable. A plain bot is never rostered and never announced, and the two are never
    converted into each other. The capability is therefore any flow's to claim
    (all four bundled modes do, `retakes` since decision 27). With it, `ServerSlot`
    gained `unrostered`: `team_a`/`team_b` are the roster's word, a body the request never
    named is `unrostered` on a side and `spec` on none. Not chosen: keeping the guess by side
    (it put a stranger on a team's sheet, and in a one-team mode called everybody `team_a`);
    a boolean beside `team` (two fields that can disagree); casting under MatchZy as well —
    the fork keeps a private map of which bot is who, and a second opinion about it would
    be two names for one body (T7a asks how to read theirs instead).
    **Amended by PRD-03 T7a, 2026-09-20: under MatchZy the fork seats them and the plugin
    reads its mapping.** The answer T7 left open is not a second opinion but the fork's own
    words off the shared `Console.Out` (decision 19's last amendment), applied with
    `IGameWorld.Recast` — a cast that arrives after the body did, because the fork decides
    seconds after the bot spawns. So a puppet is a rostered player on every flow now: the
    `drop` row of the CS2 matrix takes a `kick` for the rostered SteamID and no row of it
    types anything at a match.
    **Amended by PRD-04 T3, 2026-09-22 (owner decision, 2026-09-21): production's platform
    key does hold `simulation`.** The original sentence read "a production platform key
    never holds it". The owner pressed the admin console's "test match with puppets"
    against production — the whole point of its fleet door — and got `forbidden`, and the
    scope was appended to the live key by one `UPDATE`, because no route and no CLI verb
    could do it. Both now exist (`PATCH /v1/keys/:keyId/scopes`, `ezpug-iron keys scopes`)
    and the key table is never edited by hand again. The rule the sentence was protecting
    survives in the two places that actually carry it: the block is never implied, so a
    request is a rehearsal only by carrying `simulation` explicitly, and every fact of such
    a match says `source.simulated` — the scope says who may *ask*, and the platform's own
    `puppets` flag decides what counts.

26. **A mode with nothing to win declares a length, and the SDK ends the match.** (PRD-03
    T9, 2026-09-20; `OPEN-POINTS` §1.) Production's first seven `powerup-dm` rooms never
    finished: a free-for-all has no condition that ends it, so a rented box billed until a
    human released it and the mode read as "the match never started" while working
    perfectly. The manifest's `length` — `durationSeconds`, `fragLimit`,
    `idleTimeoutSeconds`, whichever first — is a vocabulary every such mode inherits, and
    the SDK enforces it (`MatchLength`) rather than each mode or an engine cvar, because
    only the SDK can say *why* it ended: `map_end` and `series_end` carry `reason`
    (`time_limit`, `frag_limit`, `idle`), `going_live.length` carries what is in force for
    a client to count, and the machine ends the match `completed` and releases the server
    as after any series — from `ready` too, when nobody ever came. Three rules under it:
    **no server timestamp travels** (the countdown is seconds from the fact's arrival, with
    a simulated match's time scale already divided out); **a plain bot is nobody** for the
    idle clock, a puppet is somebody; and **a one-team mode names no winner**, whoever
    ended it. It is never MatchZy's match to end (a `matchzy` manifest with a `length` does
    not parse), and `ttlMinutes` stays the backstop it always was, no longer the design.
    *Amended 2026-10-04, after production: **an empty server is nobody's game, MatchZy's
    included.** A custom 1v1 `pug` on Dathost lost both players at 14:36 and stayed `live`
    on a billed, empty box until an admin force-ended it at 14:48 — MatchZy has no end for
    a server everybody left, and the sentence above had made sure nothing else did either.
    So a `matchzy` manifest may name `length.idleTimeoutSeconds` **and nothing else**
    (`@ezpug/match-api` 0.33.0): a duration or a frag limit would still take MatchZy's
    rounds away from it, an empty server takes nothing. The SDK runs the same clock
    (`MatchLength` keeps the idle part for that flow) **from the first round outside
    MatchZy's warmup only** (`HostWentLive`): before that, nobody having come is a no-show,
    and the client's join window — fifteen minutes for a cup — judges it, never a shorter
    clock on the server. The core plugin says the end
    (`MatchZyFlow.EndIdle`, through the runtime's `EndHook`): a lone `series_end` with
    `reason: "idle"`, **no winner** — a map nobody finished has no result, and naming the
    leader would be the forfeit the platform's "a leaver is a clock" rule refuses — the
    finished maps as the series score, no `map_end`, and nothing sent to MatchZy, whose
    `endmatch` would POST a winner of its own. Decision 19's "neither double-speaks" holds:
    MatchZy never says this end. The recording is stopped and handed over as after a win
    panel (`DemoFlow` hears `LengthEnded`), and the orchestrator ends the match `completed`,
    `the mode’s length: idle`, on that demo. Where a mode's roster is its guest list
    (`openJoin: false`) only a rostered person stops the clock, because a stranger the
    server turns away is not on it — the abandoned match had one knock four times. The
    PUG's value is **600 s**: longer than the platform's per-player abandon clock (300 s), so
    every leaver is judged before the server gives up; long enough for a whole LAN to come
    back from a switch or an uplink falling over; and ten minutes of an empty box is the
    price of both. The end is a `series_end` the platform's machine already takes, and
    `match.ended` stays `completed` — no new reason kind.*

27. **`retakes` is one team of ten, and every bundled mode seats puppets.** (PRD-03 T10,
    owner decision 2026-09-19.) The manifest said `teams: 2, teamSize: 5`, which was a
    guess copied from `pug` and wrong about the mode: cs2-retakes builds an attacking and
    a defending side out of one pool every round by its own ratio, so no EZPug team
    survives a round, and the win panel's leading *side* was being reported as the winner
    of the map — `open-join`'s recorded golden named `team_a` the winner of a retake for
    as long as it existed. `slots.teams: 1, teamSize: 10` says what the mode is, keeps
    `openJoin`, and costs the plugin's own head count nothing (`MaxPlayers` is
    `teamSize × teams`, ten either way, `match-config/retakes.ts`). `GenericFlow.Winner`
    already named nobody for one team (decision 26), so the manifest was the whole change
    — a one-team mode is **not** a synonym for a free-for-all, it is "EZPug has one group
    here and the sides are somebody else's to arrange". With it the mode claims
    `capabilities.simulation`, the last of the four to do so: the doubt was cs2-retakes
    keeping bots out of its *queue* (`QueueManager.AddConnectingPlayer` returns at
    `IsBot`), and the answer is that nothing seats a puppet through that door — the SDK's
    puppeteer asks the engine, and the plugin's team hook, which has no bot filter, takes
    the body into its active players like anybody else. Measured, not reasoned: the CS2
    matrix's `retakes` row is three puppets playing a match out and ending it on
    `mp_maxrounds`. Not chosen: leaving the shape and special-casing the winner in the
    flow (two opinions about one mode); `teams: 1, teamSize: 5` (it would have halved the
    server's head count through `MaxPlayers`).

28. **A mixed roster names its puppets, and a mode claims the capability only when a real
    server seats it.** (PRD-04 T2, 2026-09-22; for the platform's PRD-11 T23, "the owner in
    the chair".) Decision 25 filled every seat or none, so the owner could rehearse the
    queue with ten puppets and could never be the tenth player. `simulation.puppets?:
    SteamID64[]` names the roster entries that are puppets, and the rest of the roster are
    people who come in through the mode's ordinary door. Unsaid means everybody, which is
    what every request written before the field meant. A second manifest capability,
    `capabilities.mixedRoster`, says which modes can seat such a room, and the door decides
    it once for the fake and the orchestrator (`matchSimulationProblem`): a name the roster
    does not hold, or a partial list to a mode without the capability, is
    `validation_failed` on `simulation.puppets`. The three modes the SDK seats claim it,
    because the puppeteer casts only the named entries and never casts a bot that turns up
    later as the person. On the simulator the person's chair stays empty. The match is
    simulated however many people play in it: `source.simulated` is on every fact, the
    human's included, because the scope and the request decided what the match is, not who
    turned up. **`pug` does not claim it.** MatchZy-Enhanced at the pin is a boolean switch.
    It spawns one bot per configured player, kicks a bot it did not map outside simulation
    mode, and force-starts from its own watchdog whether anybody came or not. Decision 19
    never patches it, so the half the platform wants most (the 5v5 queue) waits on an
    owner call (`OPEN-POINTS` §7, PRD-04 T2b). Not chosen: a `'all' | steamId[]` union (the
    C# codegen has no anonymous unions, and an absent field says "all" without a second
    spelling); seating our own puppets beside a plain MatchZy match (the fork kicks them as
    "not a player in this game"); claiming the capability for `pug` because the schema
    parses (a contract field a server cannot honour is a lie, as decision 25 said of the
    same list).
    *Amended by PRD-04 T2b, 2026-09-23: **`pug` claims it.** The owner chose a fork of our
    own (decision 19 as amended). With the fork's patch series a `pug` seats a bot only for
    the entries `simulation.puppets` names. The orchestrator writes the rest into MatchZy's
    match file as `{ "name", "simulated": false }`. The fork holds the warmup until the
    person's body is on their side and ready, and the watchdog never starts without them.
    The lane proves the half a box without a CS2 client can (`mixed-pug`). Nine puppets
    ready up, and the warmup holds through every watchdog pass, past the point where
    upstream would have force-started. Then the row cancels it, as a client does for a
    no-show. The other half, a person taking the tenth seat and the match going live, is
    upstream's ordinary path for a human (connect, team, auto-ready, `IsTeamReady`), which
    the series only stops skipping. Nothing on the lane can walk it: a plain bot is never
    counted at MatchZy's gate, by the engine (no `player_connect_full`) and by the fork
    (its team hook skips bots). So that half is the first thing a person proves, and the
    platform's PRD-11 T23, the owner in the chair, is that person (`ralph/OPEN-POINTS.md`).
    Not chosen: patching the fork to count a plain bot at the gate so that the lane could
    stand one in (any `bot_quota` bot could then take a person's seat). On the simulator
    the person's chair stays empty and a `matchzy` match is held at the gate, as before. Every catalog mode that seats puppets now seats a
    mixed roster, so the refusal of a partial list stands in the contract for a mode that
    cannot, and no mode we ship is one.*

29. **A command's answer is the match software's, not the relay's.** (PRD-04 T4 and T8,
    2026-09-22/23; `OPEN-POINTS` §6.) `css_forcepause` ran, MatchZy returned early at
    halftime and said so only in chat, and the core plugin answered `applied` because the
    command had run. The platform's admin console builds its receipts on that answer, so
    it showed a match as paused when it never was. Now `applied` means the match software
    did it. The plugin relays the verb, holds the answer (`CommandAnswer.Deferred`, well
    inside the orchestrator's fifteen-second deadline, so the client's HTTP call is still
    open) and watches the engine for a beat. It answers `applied` once the gamerules turned
    over, and `invalid_state` otherwise, with a reason word in front of the message (a
    closed, documented set: `halftime`, `post_game`, `timeout_active`, `round_over`, …).
    `restore` on a live match (T8) is the second verb with this answer. It is `applied` once
    a round has started again at the backup's rounds played, never when the rounds-played
    count moved, because on hardware the engine took the rounds back and then sat in
    RoundOver for good. Three rules under it. **The reason is a diagnosis, never the
    verdict**: an unknown engine phase reads `unknown`, not "not halftime". **A state
    observation cannot judge is refused up front** without sending the verb (a pause of a
    match that is already standing, a restore in the gap after a round), because watching
    cannot tell "it was already so" from "it became so", and a restore in that gap does
    harm. **The fact still follows**: the server emits it before it answers, and it
    reaches the stream moments after the answer, never before. Not chosen: new error codes
    (the error vocabulary is closed and a code is a schema change, while a word in
    `message` is not); answering `accepted` and settling it later on the stream (the beat fits inside the
    call, and a client with `applied` in hand needs no second read).

30. **An SDK timer keeps its grid, and a stall skips.** (PRD-04 T5, 2026-09-22;
    `OPEN-POINTS` §4.) `GameThreadClock.Every` re-armed at `now + interval` on the frame
    that fired it, so every beat carried a frame of overshoot, and the position stream's
    100 ms was 108 ms at 128 fps. A repeating timer now re-arms at the first point
    `due + interval·k` after the firing frame. A beat is up to a frame late, never early,
    and the lateness never adds up. A frame that arrives a whole period or more late fires
    the timer once and drops the beats it swallowed. It never fires a burst to catch up.
    The price
    is written down in `docs/sdk.md` ("Timers"): the beat after a late one can come less
    than a period after it, because the grid is kept, not the gap. `FakeClock` keeps
    visiting every due instant, so the harness has no stalls and a test's arithmetic stays
    exact. Measured on the dev node: 97.2 ms against a 7.8 ms frame. Not chosen: catching
    up beat by beat after a stall (a burst of beats owed to nobody).

32. **A workshop map is hosted by its id, and a client hears the name it sent.** (PRD-05
    T1 and T2, 2026-09-24/25; [#3](https://github.com/ezpug/ezpug-iron/issues/3).) The
    platform names a workshop map `workshop/<id>/<name>`, and that grammar stays. The
    orchestrator passed the string on as it was, and the engine hosts a workshop map only
    by its bare published-file id. The loader ran `changelevel workshop/…` and MatchZy
    fell back to `changelevel` behind `IsMapValid`, so a node never loaded AIM Map. The
    match sat silent until the platform's own five-minute cancel. Now the wire keeps the
    platform's string, and the server side translates it **once per language, at the edge
    that speaks to the engine**: `MapIdentifier` in the SDK for the loader
    (`host_workshop_map <id>`), and the orchestrator's MatchZy config builder for
    `maplist` (the bare id, which is what MatchZy's `long.TryParse` hosts). The engine
    then names the map itself (`aim_map`), never by the id, so before `matchzy_loadmatch`
    the loader writes that name into `maplist[0]` when the entry is the id it just hosted.
    A series' later maps keep their ids. What a client reads follows one rule: **a fact
    about the plan names the map the way the plan did**. `going_live.map` and `map_end.map`
    are `maps[mapNumber - 1].map` on every flow (the MatchZy translator and the SDK's
    generic flow alike). **A fact about the server names what the engine loaded**:
    `server_ready.map` says `aim_map`. For an official map the two are the same string.
    The hostname shows the plan's `<name>`. Three rules under it. **A test on each side
    feeds the wire's own spelling**, never a hand-shortened id, because the old tests fed
    `3070923343` and agreed with the bug. **A workshop map runs with the console filter
    off**: CS2 refuses most commands on a workshop map ("DISALLOWED WORKSHOP CONVAR"),
    which dropped MatchZy's `live.cfg` and `tv_enable`, so the image starts with
    `-disable_workshop_command_filtering` and the Dathost provider sets the same switch.
    **A server that never gets ready says why** (T2): `SERVER_READY_DEADLINE_MS`, three
    minutes from `configuring`, fails the match `provider_error` with the map and what
    the provider and the link last saw. The deadline is shorter than the platform's cancel
    and about 18 times AIM Map's cold download on the dev node (112 MB in about 9 s).
    Not chosen: the engine's name in `going_live.map` (the wire cannot know it before the
    download, and the platform would have to learn a second name for a map it picked); a
    workshop spelling of its own on the wire, such as a bare id (a contract change with no
    gain, since the platform's grammar was already right).

34. **The HUD is decoration a server may show, never something a match needs.** (PRD-07
    T3, 2026-10-02; supersedes the deferral in decision 22.) Valve gave servers a Panorama
    panel of their own on 2026-08-24, the `custom_hud_layout` entity. The layout is a
    file on the player's machine and the server sets only its state: a class on a panel
    and a string a label binds. So the HUD has a client half, a Workshop addon this repo
    builds and publishes (`docs/hud.md`), and MultiAddonManager hands it to a player while
    they connect. **What it is for**: telling somebody who joins where they are (the
    platform's name and mascots, tonight's event, the one thing to do next, in their
    language), and showing a drop or a perk as if it mattered. **What it may never do**
    is the larger part of the decision:
    - **Nothing depends on it.** A match plays, a player is greeted and a drop is
      announced with the HUD missing, broken or off. Everything it shows is also a chat
      line. No code path waits for it, reads anything back from a client or fails because
      of it, and the plugin swallows a failed HUD call with one line in the log.
    - **It never takes the mouse.** The entity can put a player in cursor mode and freeze
      their movement until it lets go, and it outlives the plugin that made it. `IGameWorld`
      has no verb for that, and a test fails if the call appears anywhere in the tree.
    - **It never covers a fight.** A card is shown only while nobody is playing, which the
      SDK's `Hud` answers as one question (`Quiet`: warmup, the freeze time with what is
      left of it, a decided round, a pause, halftime, the map over). The buy menu and the
      scoreboard win in the stylesheet.
    - **Off is the default at every layer, and off means untouched.** The HUD is on for a
      match only when the server booted with the addon's id *and* the match asks for it
      (`hud` on the link's `assign`). Without either, the `Hud` service returns before it
      reaches the world, the server's `hello` is byte for byte what it was, and no client
      is told to download anything. With the id, the `hello` lists `hud`, which is
      information for an operator and decides nothing.
    - **The platform says what happened, the server decides how it looks.** Nothing in
      the Match API names a layout, a panel or a class. The contract's whole knowledge of
      the HUD (T4, `@ezpug/match-api` 0.31.0) is a switch (`branding.hud`, which becomes
      the assignment's `hud`), two things a welcome shows (`tagline`, `banner`) and one
      command, `moment`: a kind, the person it is about, a tier, a picture key, the words
      in both languages, and how far off it is due (`inMs`, relative because the two
      clocks are not one). **Every server answers a `moment`, and one that cannot draw
      prints the line**, so a client never asks what a server can do. A picture key is
      open in the schema and closed in a list: the lists are generated from the addon's
      own folders for a picker, and a key the addon does not hold is the default
      picture, never a refusal, because a client a release ahead of a server should lose
      a picture and nothing else. `kind` is open for the same reason; `tier` is closed,
      because a tier is a tint the stylesheet has.

    The seam is six verbs on `IGameWorld` (create a layout, remove ours, a class and a
    string for everybody or for one player) and one hook (`FreezeEnded`). The lifetime
    rules that cost other people days are the `Hud` service's and each has a test: no
    entity before the first `round_start` of a map (CounterStrikeSharp caches a failed
    look at the entity list for the life of the process), our orphans removed by name
    before anything is created, a slot told everything again when a person takes it, at
    every spawn and two seconds after each (the engine keeps state by slot, and a client
    still loading drops it), nothing remembered as "already set", bots and puppets
    skipped, everything gone at release and at unload. Not chosen: a manifest capability
    (the HUD belongs to the server and the request, and a mode that draws nothing is not a
    lesser mode); the platform naming layouts in the contract (it would have to learn
    Panorama, and it is as blind to this as it is to MatchZy); loading MultiAddonManager
    on every server and leaving its list empty (it reloads the map at boot and breaks on
    CS2 updates, so a server that does not need it does not load it, T2); `<Button>` and
    click handling (there is nothing to click without a cursor).

    **What a `moment` becomes** (T6, 2026-10-02; the SDK's `Moments`). The line first:
    when the moment is due (`inMs` after the command arrived) everybody reads it in chat
    behind the match's prefix, each in their roster's language and the person in the words
    written for them. That is all of it on a server that draws nothing, and it is what a
    player without the addon gets on one that does. With the HUD on there is also a toast
    for everybody at the same instant, tinted by tier, three at a time and the next ones
    waiting for a row. The person gets a card that slides in face down and turns over a
    second later. **The card never covers a fight**: it needs a stretch of nobody playing
    long enough to finish (six seconds, asked of `Hud.Quiet`). Due inside one, it plays at
    once. Due outside one (a round is live, the freeze is nearly over, the mode's freeze
    is too short) the line and the toast still go out on time and the card waits for the
    next stretch: a round start, a round end, the map's end. It is dropped after three
    minutes of waiting (longer than a round can run) and at a map change, and it is put
    away the instant a freeze ends. A card put away before it turned over showed nothing,
    so it waits again. Two cards for one person queue, half a second apart. Somebody who
    is not on the server when the moment is due gets nothing and nothing waits for them.
    **The sound is the game's own.** At the turn the person hears
    `EndMatch.ItemRevealSingleLocalPlayer` (`sounds/ui/item_drop_personal.vsnd`), which
    is what CS2 plays at the end of a match when the item that dropped is yours. One
    sound for every tier, louder the more it matters (0.4, 0.6, 0.8, 1.0 of the event's
    own volume), played to that player alone through the seam's one new verb
    (`IGameWorld.PlaySound`). No sound file ships in the addon. The
    event was read out of `soundevents/game_sounds_ui.vsndevts` in the dev node's game
    files (CS2 1.41.8.2), where its neighbours are `EndMatch.ItemRevealSingle` and
    `EndMatch.ItemRevealRarity{Common,Uncommon,Rare,Mythical,Legendary,Ancient}`, and
    the inventory's `UIPanorama.ItemDrop{Common,Uncommon,Rare,Mythical,Legendary,Ancient}`.
    Not chosen: one of the rarity events per tier (Valve's six rarities are not our four,
    and each is a different sound, where the task was one sound that grows); a toast held
    back until the card can play (the news is the line and the toast, the card is the
    flourish); a card replayed after it was read; a poll for a stretch (every stretch
    begins with an event the world already raises). Nobody has heard the sound or seen
    the card: both are on the look list.

    **What the card and the toast look like** (T7, 2026-10-02; `hud/layout/ezpug_moment.xml`).
    The toasts are three slim rows at the right edge under the kill feed; the card is at
    the left edge between the radar and the chat, a picture and the person's line, 460 by
    180. Both places were read out of the game's own HUD stylesheets and not off a screen.
    **The card is placed clear of the win panel and does not hide for it**: a decided
    round is where most cards play, and hiding behind the win panel would hide most
    cards. It does hide for the buy menu, the scoreboard, the team intro and the end of
    the match. **A tier is a tint** (the edge of the card, the heading, a bar on the
    toast) in the colours the platform's drop card uses for its materials: muted bone,
    ivory, cobalt, magenta. **A picture is a class**, `art-<key>`, with one rule per file
    in `hud/art/` generated beside the contract's list, so a key the addon does not hold
    is the empty sleeve on the client and the server needs no list. The 26 pictures are
    the platform's at 1×, uncompressed as a custom HUD needs them, and they make the
    pack 8.4 MB. **The turn is a transition** between two faces that lie on each other
    (the back narrows to an edge, then the front widens from one), because keyframes on
    a transform do not play in a custom HUD. **The moment's layout is observable and the
    welcome's is not.** `observable` is the entity's own key ("show each player's own
    version of this UI to whoever is spectating them"): a moment happens to a player, so
    whoever watches them sees it as they do, and the welcome speaks to one person. On
    the dev node the key reads back as `m_bObservable` on the one entity and not the
    other; what a spectator sees is the look list's, and so is its cost: somebody dead
    and watching a team-mate when their own card plays is presumably shown the
    team-mate's screen (the toast) and not their card. Not chosen: a card in the middle
    of the screen (it is shown in warmup too, where people are shooting); a portrait
    card (nothing between the radar and the chat is that tall); a rotation in depth for
    the turn (one more thing no machine here can see; scaling is what the welcome
    already moves by); a glow per tier (the same); the pictures at half size (a 4K
    screen draws the box at twice its pixels).

    **What a mode may draw** (T8, 2026-10-02; `Gamemode.Toast`, `Gamemode.ToastAll`). A
    toast, and nothing else: `Say` and `SayAll` with the same line as a strip on the
    moment's three rows, plain where a moment is tinted. **The helper says the chat line
    itself**, so "everything the HUD shows is also a chat line" is not a rule a mode can
    forget, and a mode never asks whether the HUD is on. The rows are one strip of the
    screen with one owner (`Moments`), so a mode's toast and the platform's wait for each
    other and never write over each other. Not chosen: a layout per mode (a layout is a
    file in the addon, so a mode's panel would be a republish and a client restart for
    every mode that wanted one); a card for a mode (the card is the platform's moment,
    and the rule about when one may show is not a mode's to get wrong); a tier on a
    mode's toast (the four tints are the platform's rarities); rows per player, so a
    toast for one person took nothing from the others (the tint is the row's, for
    everybody, and a slot's own value cannot be taken back); `powerup-dm`'s peek
    countdown as a toast (it is rewritten every half second and a toast holds a row for six:
    the centre panel is the place for a line that is rewritten).

    **The whole server watches a drop** (PRD-08, 2026-10-04; amended here in PRD-09 T7).
    A card is the person's, and a toast is a strip at the edge. A drop with a `reel`
    (`@ezpug/match-api` 0.32.0: `moment.reel`, `isUnboxing`, `MOMENT_UNBOXING_REVEAL_MS`) is
    a case opening, and a case opening is something a room watches: so it is played for
    **everybody on the server**, at the top centre, call, reel and reveal, and the tier's
    reveal sound is played to everybody watching (louder for the winner). The rules above
    still bind it, and some bind it harder. **It never covers a fight**: it plays only in a
    stretch of nobody playing long enough for all of it (13.5 s: a PUG's freeze fits, Rush's
    and flying-scoutsman's never do, and there it is PRD-07's moment), and it is put away the
    instant somebody plays. **Everything it shows is a chat line too**, but **the line waits
    for the reveal** where the reel plays, because chat is on every screen and would open the
    box before the reel stops; the call is said at once. The reveal's instant is the
    contract's constant (8 s after the moment is due), so a client can time its own reveal
    against it without asking the server. `docs/hud.md` ("The unboxing, drawn", "The
    unboxing, played") holds the rest. Not chosen: the unboxing for the winner alone (the
    whole point is the room); the reel's slots chosen by the server (the platform knows what
    a case holds, the server knows nothing about items).

    **A band is a server state drawn** (PRD-09 T4, 2026-10-05). The half-time band ("Half
    time, everyone can talk") is put up when the server opens the voice between the sides
    and taken down when it closes it: the HUD shows a state the server holds and never
    decides one, and with the HUD off the two lines at its edges say the same.

36. **The reel is the server's motion, in steps the client is known to draw.** (PRD-09 T8,
    2026-10-05, after a second playtest the same evening.) The unboxing's reel was one 6 s `transform`
    transition on the client, started by a class, and on two playtests (2026-10-04, and
    2026-10-05 after T1 had changed its curve) it did not move: the strip jumped to the
    prize and stood while the ticks played. The server was blameless both times (it wrote
    nothing to the layout while the reel ran) and could not know: a transition the client
    declines to play leaves no trace anywhere a server can read. **The cause, as far as a
    server can tell it**: the only motion that never played was the one whose transition
    parameters lived in the state rule that started it (`.rolling …` said 6 s, the panel's
    own rule said 0 s); the same panel's settle, 0.3 s on its own rule, played both times,
    and so did every transition whose rule never changes. Valve's own case opening
    declares its 6 s on the reel panel's own rule and changes only the target, and so do
    the kit examples known to move (the probe's 0.8 s flip, the toasts' glitch); a state
    rule that carries its own parameters exists in both (Valve's lootlist's `.hidden`,
    the kit's `.toast.on .toast-white`) with no record of whether it plays in a
    `custom_hud_layout`. Whether Panorama reads the parameters from before the change or
    ignores a state rule's is written nowhere, and the design no longer asks.
    **Three rules.** First, a transition's four longhands sit on the panel's own rule and
    a state class changes only the target; `hud/test/unbox.test.ts` fails a sheet that
    does otherwise (one named exception, below). Second, **the reel's motion is the
    server's**: 29 steps on the plugin's schedule (`Moments.Steps`, a slot every 67 ms at
    first and slowing all the way, the last with a second to stand before the reveal),
    each a class for everybody (`at-<k>`, slot 4 + k under the marker) that the strip's
    own 0.15 s slide animates, with the tick played in the same frame. Sight and sound are
    one clock by construction; a client that animates nothing still sees the slot change
    under the marker at every tick, a flicker of tier-coloured decoys that settles, which
    is the degrade and is still a show; and a plugin at this decision driving an addon
    before it is told apart by the stamp. Third, **a look must be able to say what it saw
    of which revision**: a build stamp (`hud/src/stamp.ts`, seven characters of a hash
    over the sources with the stamp's own characters held at a placeholder, written into
    the layouts by `hud:build`, embedded in the SDK from `hud/dist/manifest.json`, drawn
    on the welcome card and in the reel's window, named by `ezpug_status`), a diagnostic
    (`ezpug_unbox_test [steps|slide]` on the server console: a reel now, for whoever is
    here, in any stretch or none, with the old slide kept under `.slide` as the one state
    rule allowed a transition so a client can show both and settle the cause), and a
    switch (`ezpug_unbox_reel 0`: a drop is PRD-07's toast and card, flipped without a
    deploy). What stays: the call, the decoys, the slowing ticks, the near-miss landing on
    its own panel, the reveal by tier, the place above the buy menu, the put-away at once
    (the step class follows 0.2 s later, unseen). Not chosen: a window of recycled slots
    (the 36-slot strip costs at most five textures, the decoys and the prize, while
    re-dressing a window every step is W × 2 writes a step for everybody against 2);
    per-player steps (the strip is everybody's, only `shown` is a person's, and a slot
    told 29 classes would be told them again at every spawn); a shorter reel (the game's
    own is 6 s and the reveal's instant is the contract's); removing the old slide now (it
    is the control for the one look that can settle the cause, and goes after it);
    `transition-high-framerate` (not on the client property list the tests hold, untried).
    `docs/hud.md` ("The unboxing, drawn", "What the playtests saw") holds the rest.

## How the rounds run

24. **Spine first, then two loops in parallel.** `ralph/PRD-01-spine.md` (this repo, ~10
    tasks, about half on Fable) settles the contracts, the fake, the fixtures and the first
    publish, alone. Then `ralph/PRD-02-iron.md` here (~40 tasks, ~30% Fable) and the
    platform's `ralph/PRD-09-iron-platform.md` (~32 tasks, ~15% Fable) run at the same
    time, one screen session each, in two repos. Contracts are frozen after the spine; a
    contract change during the parallel rounds is a **release from this repo** with a
    changelog line, and the platform loop picks it up by bumping the pin — never by
    editing a schema on its side.

31. **The CS2 lane is a queue: whoever asked first goes first.** (PRD-04 T1, 2026-09-22;
    [#1](https://github.com/ezpug/ezpug-iron/issues/1).) The two loops share one dev CS2
    install under one lock file, and the lock had no fairness. On 2026-09-21 the platform's
    lane waited 1,902 s across six handovers, because each row of our matrix is a new
    process born the moment its predecessor lets go, and it won the race every time. A
    waiter now drops a ticket `<sinceMs>-<token>.json` into `<lock>.queue/`, and nobody
    creates the lock while a living ticket older than theirs exists. The page both sides
    implement is `docs/operations.md`, "The lane lock". Four rules under it. **A ticket
    dies by the lock's own corpse rules** (a dead pid on this host, older than 90 minutes,
    or not this JSON), so there is one definition of "gone". **A wait stays below that
    TTL**, because a ticket ages from the moment it is dropped. **The directory is never
    removed**, so no ticket can lose a race with an `rmdir`. **There is no handover
    interval**: a released lane may idle for one 5 s poll, and nobody can take it in that
    gap. The lock file is unchanged, so a side that knows no queue still waits and is
    still waited for. It just gets no fairness. The platform's PRD-11 T21 implements the
    same page. Not chosen: a handover pause after every release (the PRD asked for one to be
    decided; the ticket already keeps a newcomer out of the gap, so a pause would only
    cost every row time).
