# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

Godot 4.7 / .NET 8 RTS-style tactical game ("tacticals"). C# only — no GDScript. Main scene is `Scenes/Core/Main3d.tscn`.

The `.csproj` has a `ProjectReference` to `../tacticals-api-server/tactical-api-common`, a **sibling repo outside this working directory**. It must be checked out next to this one or the build fails. Shared domain types (e.g. `tacticals_api_server.Domain.Battle`) come from there.

## Commands

```bash
# Build (Godot.NET.Sdk pulls in the engine SDK; plain dotnet build works)
dotnet build tacticals.csproj

# Run the client (--api= overrides BattleServer's hardcoded API address, e.g. for a local test API)
/Applications/Godot_mono.app/Contents/MacOS/Godot --path . -- --api=http://127.0.0.1:6000/

# Run the client without logging in (Battle skips the login check; use the lobby's local Demo / Campain Demo)
/Applications/Godot_mono.app/Contents/MacOS/Godot --path . -- --offline

# Run a dedicated server (headless auto-starts the ENet server; see Main3d._Ready)
/Applications/Godot_mono.app/Contents/MacOS/Godot --path . --headless -- --port=20000 --join-timeout=600
```

There is no test suite, linter, or CI. Verification is by running the game.

## Architecture

### Node ownership and singletons

`Main3d` (`Code/Core/Main3d.cs`) is the root and holds static `Current`. Several managers follow the same idiom: a `Node` in `Main3d.tscn` that assigns `static Current` in `_Ready()` — `BattleServer`, `BattleNetwork`, `AudioManager` (as `Main3d.Current.Audio`), `ProjectileManager` (as `Main3d.Current.Projectiles`), `GameDebug`, `PlayerInput`. Reach them through those statics, not by node path.

`Main3d.NavigateTo(NAVIGATE_TARGET, NavigateContext)` shows one of the menu nodes under `CanvasLayer` and hides the rest (`HideMenus()` hides them all) — they are all instanced siblings, never swapped scenes. State that has to survive from menu to menu (battle id, owner flag, army layout) lives in `Main3d.Current.Session` (`ClientSession`), not in `NavigateContext`. `Main3d.StartGame(scenePath, map = null)` swaps the level under the `Map` node and calls `IGameMap.LoadLevel(map)` when given a map, `GenerateLevel()` otherwise.

Battle flow through the menus: **StartMenu** (Battle requires login) → **LobbyMenu** (list/create/join on the API) → **BattleMenu** (polls `battle/get` every 1s; ready toggles; owner's Start once all are ready) → **PrepareForBattleMenu** (owner calls `battle/start`, others `battle/endpoint`; connects to the game server, shows the minimap of the map it sends; once it is in, the army grid shows and Deploy sends that army and locks the grid) → level built on `BattleNetwork.BeginBattle`. Any failure goes back to the lobby with a message. The lobby's Demo goes through PrepareForBattle too (`DEMO_COMMAND`): no server, the map is generated there, and Deploy builds the Plains level from it and spawns the picked army with `Plains.SpawnArmy` (`ClientSession.DemoArmyPicked` makes `Player` skip its test soldiers; the red test enemies still come). Campain Demo starts directly, as before. The army grid is the `ArmyGrid` scene in PrepareForBattle, drawn in code with the in-game icons (minimap units, `Assets/UI/Crates`); its catalog (`ArmyGrid.Catalog`) holds the units and crates that can be picked, and its layout is remembered for the next battle as a string in `ClientSession.ArmyLayout` (`GetLayout`/`SetLayout`; `UnitType` values are what saved layouts carry), and `ToArmySetup` is what Deploy sends.

### Maps

Any level implements `IGameMap` (`Plains` for procedural multiplayer, `CampainDemo` for the hand-built demo). Two generation paths in `MapGenerator`:

- `GenerateMap()` — procedural: forest heatmap → bases → structures → trees. Used by `Plains`.
- `MapExistingSurface()` — derives the grid by binning `MeshInstance3D` vertices of an authored terrain into cells. Used by `CampainDemo`.

Both produce `MapBlock[][]` and initialize the `FlowFieldManager` for pathing. `MapConstants.BLOCK_SIZE` (15) converts world XZ ↔ grid indices; `BIOMEHEATMAPSCALE` (2) is the sub-cell resolution of the biome/height data stored in each block's `BiomeInfo`.

In multiplayer the game server generates the map once, packs it (`MapGenerator.Pack`: gzipped JSON with `IncludeFields`, since `MapBlock` keeps its data in fields) and sends it to each player, who builds the identical level with `IGameMap.LoadLevel` (`MapGenerator.PrepareFlowField` fills the flow field for a received map). `Minimap.CreateImage(map)` (static) is the one minimap renderer (terrain type, forests, height shading/contours), used by PrepareForBattle and the in-battle `BattleHud` (`Scenes/Menus/BattleHud.tscn` under Main3d's `CanvasLayer`, `BattleHud.Current`), which a level opens with its map from `LoadLevel`/`GenerateLevel` (not when headless). The HUD draws the map twice through the reusable `MinimapView` scene (picture + pooled icons, `WorldToLocal`/`LocalToWorld`/`ScreenToLocal`; icons of a kind that overlap in that view are drawn as one `IconGroup` with a count, which keeps its member `MapIcon`s and their units — `DrawnIcons`, `IconAt`): small in the top-right corner, and big in the middle of the screen while the map key (`map_toggle`, M) has it open (`BattleHud.IsMapOpen`; the corner one hides, `PlayerInput` drops board/exit/build/fire, edge-yaw and zoom). On the open big map `Player` takes its hover point from the map (`MapViewToGround`), so Space/P + click move/patrol there through the usual handlers, and a click or drag box selects the units of the icons it hits (`SelectMapIcon`/`SelectInMapBox`); selected units are drawn in `SelectedColor`. The corner map is not interactive. With the debug overlay on, the routes it draws (`GameDebug.Paths()`, last frame's `RegisterPath`/`RegisterPatrolPath`) show on whichever map is visible too (MinimapView's `Routes` layer, `SetRoutes`). Each draws an icon (`MinimapUnitIcon.tscn`, textures exported on the HUD) per visible unit of the local player's team, set by `Player._Ready`, a fading skull where one of its soldiers died (dead soldiers stay in the tree, hidden, in `TERMINATED`), and the enemy marks from `Spotting` in `EnemyColor`. Minimap style follows the low-poly models: terraced flat height bands with shadow lips, rounded forest blobs terraced in their own greens, a sand/sea ring (`Minimap.MapInset`), and flat white side-view low-poly icons with a drop shadow (`Assets/UI/Minimap/*.svg`, generated by `Tools/minimap_icons.py` — edit the shapes there and rerun) tinted per icon from the HUD's `FriendlyColor` / `EnemyColor`.

### Entities

```
CharacterBody3D → TeamEntity → MovableTeamEntity → Soldier / Tank / Heli / Artillery
                   TeamEntity → Crate, SmallTower (static)
```

`TeamEntity` owns membership (`TeamMembership`), passengers (`IPassengers`), damage, and terrain raycasting. `MovableTeamEntity` adds movement, flocking separation, and patrol checkpoints.

**Ownership**: `TeamEntity.Owner` is the team that deployed a unit or last got into it (`BoardPassenger`; army vehicles spawn NEUTRAL with their player's team as owner, `SpawnNetworkUnit(..., owner)`). An emptied vehicle goes NEUTRAL - anyone may board it - but stays its owner's: `IsHostileTo(team)` is true for units manned by another team or empty and owned by one. Server/offline only, not replicated. Rifles never target `IsArmored` units (Tank); a soldier only goes for one with a grenade in `GRENADE_RANGE`, then lets it go.

**Hits** (`TeamEntity.TakeHit`): no hit points - every hit is judged alone by its punch (the projectile's `Damage`; an explosive's falls off linearly to 0 at `BlastRadius`, measured from the target's surface, `BlastSize`): rifle and tower 10 < turret 20 (`TeamEntity.PIERCE`) < grenade 100 r6, tank shell 140 r7, artillery shell 200 r10. A punch of at least `BreakAt` kills or wrecks (`Break`), else one of at least `PierceAt` kills one random passenger (`KillPassenger`). Soldier `BreakAt` 1 (anything kills him); tank, heli, artillery and built tower/turret `HEAVY_BREAK` 60 (only an explosive close by); crate `Crate.CRATE_BREAK` 85 (sturdy: it is removed, `QueueFree`). Heli and tower `PierceAt` 20 (turret fire goes through). A wreck stays where it is, `TERMINATED` and NEUTRAL, unusable (`BoardPassenger` refuses, each `_Process` returns, a wrecked heli falls); those hidden inside die with it (`Kill`), a gun's crew in the open steps off and the blast judges each alone. A blast skips anyone hidden (inside something). A heli left with nobody aboard in the air lands where it is. No wreck visuals yet.

**Parachute**: a soldier dropped by a heli's Deploy is in `PARACHUTE` (`Soldier.IsAirborne`): he comes down at `PARACHUTE_FALL_SPEED` onto his own spot around the point, can be hit (and dies) but never shoots, and can't board. Orders given meanwhile (`MoveAlong`, `OnBeginPatrol`, `SpotAt`, and Build/Arm through `MoveTo`) clear his queue and enqueue instead of starting, so only the last one waits and runs on landing. The canopy is the hidden `Parachute` node on `Soldier.tscn` (`Assets/Game/Parashute.glb`), shown from synced state and tinted on its `TeamColour` surface in `ApplyTeamColor`. The HUD gives him a parachute badge (`BattleHud.ParachuteIcon`, `Assets/UI/Minimap/Parachute.svg`): `MapIcon.Badge` on the maps (the icon template's `Badge` child; grouping keeps badges apart) and a second sprite beside his overhead icon (`OverheadIcons`). A heli also carries crates (`Heli.LoadCrate`, one seat each, never crew): a soldier dragging one who boards it takes it into the hold (`BattleCommands.DoBoard`; boarding anything else, he lets go). `Crate.Stow` hides it with its colliders off (they're on the terrain layer the heli raycasts to); a landed heli's Exit sets the crates down beside it (`Crate.Unload`), a Deploy drops them by parachute with the jumpers (`Crate.Parachute`; the canopy is the crate's `Parachute` node, shown and tinted from the synced `NetFallingFor`, and the dropping team's overhead icon gets the parachute badge).

A Board order (`BattleCommands.Board`) sends soldiers through `Soldier.GetInto`: in reach they get in at once (`TeamEntity.TryBoard`, which also takes a dragged crate into a heli's hold), otherwise they walk up in `BOARDING` (towards a structure's `BuildSite.WorkSpotFor`) and get in once in `BoardReach`; under a heli that is `LANDING` they wait, anything else that turns them away ends it. Non-soldiers board only from within reach. Anything soldiers get into implements `IPassengers` — vehicles, the tower, a crate (the soldier drags it), the artillery (crew stands at `CrewSpot` markers). `BoardReach` and `HidesPassengers` are its per-type knobs.

**Building**: a `Crate` carries a `CrateContent`; placing it creates a `BuildSite` (preview blueprint → planned → unpacked into the real structure as its child), and builders feed progress through `IBuildable.AddProgress`. A new buildable needs only a `CrateContent` value, a scene, and `IBuildable` on its root — no soldier/player changes. `Sight` holds the shared spotting / line-of-sight raycasts used by fixed shooters (tower occupant, turret gunner).

**Collision layers** (`project.godot`): 1 Environment, 2 People, 3 Equipment, 5 Picking. Spotting only looks at People/Equipment; layer 1 is also the ground every unit raycasts to, so an entity whose colliders sit on layer 1 (turret, artillery) must exclude them from its own ground ray. Picking is click-only — bullets and sight lines ignore it.

**State machine idiom** (follow it when adding entity behaviour): each entity holds a current `TeamEntityStates` plus a *queue* of pending states. `_Process` dispatches with a chain of `IsInState(...)` checks to `HandleXxx(delta)` methods, falling through to `HandleIdle`. A handler that finishes calls `TransitionToNextState()`, which dequeues via `GetNextState()` (returning IDLE when empty). Commands enqueue with `EnqueueState(state, arg, cleanFirst)` — the `arg` is the state's payload, e.g. a `Vector2` destination for `ONTHEWAY`.

Entities register themselves into `EntityGroup` string groups (`ground-units`, `soldiers`, `enemies`, …) in `_Ready`; selection, separation, and enemy lookup all query those groups via `GetTree().GetNodesInGroup`.

### Player and input

`PlayerInput` is a `MultiplayerSynchronizer` whose authority is set to the owning peer; it holds camera state and command flags as plain fields that get network-synced. `Player._Process` reads those flags and runs the command handlers (`HandleSelectCommand`, `HandleMoveToCommand`, `HandlePatrolCommand`, `HandleBoardCommand`, `HandleExitCommand`), which translate to `TeamEntity.Command(...)` / `EnqueueState(...)`. Input action names live in `project.godot` (`select_entity`, `move_army`, `board_entity`, …).

**Command palette** (`CommandPalette`, drawn by `BattleHud`, run by `Player.UpdatePalette`): bottom-centre icons (`Assets/UI/Commands/*.svg`, from `Tools/minimap_icons.py`), shown while anything is selected or any of the team's guns is manned: every command always in its fixed slot of `CommandPalette.ORDER` (slot i = key i+1, so a key never changes meaning), those not *every* selected unit can take faded out and their key ignored. Each unit says what it can take right now with `TeamEntity.AddCommands` (state too: e.g. artillery moves only fully crewed). Fire is team-wide instead: lit whenever any of the team's artillery is manned (`Artillery.IsManned`, synced as `NetManned` since only the server counts the crew), whatever is selected, and it orders every gun of the team; units offering nothing (crate) are left out of the intersection. A number key (`command_1`…`command_9`) or an icon click arms the command (`PlayerInput.ArmedMode`), which `UpdateCommandMode` uses after the held keys, so clicks give it through the usual handlers. Move/Patrol (`CommandPalette.IsRoute`, several clicks) are toggles: right click/Esc, the same key or another one ends them, sending the route like releasing Space/P. Board, Exit, Spot, Fire, Land and Deploy take one click: it acts at once and the button pops back up (the handler returns whether it gave an order, then `Player` calls `Disarm`). Build (soldiers, key 9 or held C) runs `HandleBuildCommand` like holding C: click a crate to place or open it, or a site to work on it; a finished order deselects, which disarms it. Land (Heli; `TeamEntity.OrderLand`): the heli flies to the clicked point (taking off first if down) and sets down there, nobody getting out. `CommandPalette.IsImplemented` greys out a command with no behaviour yet (none now). Deploy (Tank, Heli; `TeamEntity.OrderDeploy`, `DEPLOYING`): the vehicle goes to the clicked point and lets out everyone beyond its `CrewSize` (the first boarders - tank 3, heli 1; `ExitPassengersButCrew` keeps the vehicle's team), the tank beside it on the ground, the heli (taking off first if down) by parachute while it hovers on (`Soldier.Parachute`, below). Spot (soldiers): a click stops the selected soldiers in `SPOT`, facing the point and looking around as in idle (`Soldier.SpotAt`); `Spotting` extends their sight to `SPOT_RANGE` (150 m) in a `SPOT_FOV` (30°) cone that follows the eyes; they hold fire (no attacking), any other order ends it. `PlayerInput` polls the mouse with `Input`, so a press that starts over the palette (`BattleHud.IsPointerOverPalette`) is kept off the battlefield.

### Projectiles

Shooting does not spawn nodes. Entities call `Main3d.Current.Projectiles.Spawn(new Projectile{...})`; `ProjectileManager` steps all projectiles in a struct array in `_PhysicsProcess` and raycasts, calling `TeamEntity.TakeHit(damage, shooter, hitPos)` on impact. Add per-projectile behaviour there, not in the shooter.

An explosive flies as its model (`Projectile.Model`: grenade or shell, sent to clients with the spawn). Where it goes off, clients (never the headless server) get `ExplosionEffect` - low-poly GPU particles (fireball, sparks, debris, dust ring, smoke), a light flash and a fading scorch `Decal`, all sized by the blast radius - and a `CameraShake` (trauma added near where the camera looks, read by `Player` into the camera's rotation). `Player` prewarms the effect once, hidden behind the ground, so the first blast doesn't stall on shader compiles.

### Networking

Easy to confuse:

- **`BattleServer`** — player-side HTTP client against the REST API at `ServerApiUrl` (hardcoded IP in `Code/Game/BattleServer.cs`, overridable with `--api=`) for login, battle registration, join/leave, ready state, start. The login token is attached to every request; the API identifies players by **profile id** (`Battle.Owner`, `Peer.Id` are profile Guids), never by ENet peer id. Await it from `async void` UI handlers; don't block on `.Result`.
- **`ServerAuth`** — headless only. Clients connect with the one-time join ticket from `battle/start` / `battle/endpoint` (`Main3d.JoinServer(host, port, ticket)` sends it in Godot's auth handshake); the server redeems it with the API before completing the handshake, so `PeerConnected` only fires for verified players. Map ENet peer → profile with `ServerAuth.Current.GetIdentity(peerId)`. A server started by hand (no API env vars) accepts everyone (it still answers the handshake; clients always authenticate, with a non-empty ticket).
- **`ServerApi`** — the game server's own HTTP calls back to the API (ticket redeem, finish report), authenticated with the per-instance token from the environment.
- **`ServerLifecycle`** — headless only (added by `Main3d`). The API launches one server process per battle and treats the process exiting as the battle ending, so this node decides when to quit: `FinishBattle(statistics)` reports results to the API (`battle/server/finish`, token from env) then exits 0; all players leaving exits 2; nobody joining within `--join-timeout` (default 60s) exits 3. Exit codes live in `GameServerExit` (tactical-api-common).
- **`BattleNetwork`** — Godot ENet RPCs between game server and players; same node path on both sides. Server (`StartHosting`, called by `Main3d` before the ENet server starts): generates and packs the map, **builds the level itself** (it simulates everything; no grass when headless), sends the map to each player on `PeerConnected` (`ReceiveMap`), records armies from `SubmitDeploy`. Once every player in the battle (list read from `battle/get` via `ServerApi`; when started by hand, whoever is connected) has deployed, it gives each a slot (team BLUE/RED/GREEN + start corner), spawns the armies through `Plains.SpawnArmy` / `SpawnNetworkUnit` (spawn corners `Plains.SpawnPoint`; crates the army brought through `SpawnNetworkCrate`, neutral, behind the soldiers; their content rides in the spawn data) and sends `BeginBattle(team, spawn)`. The client builds the level and answers `LevelReady`; only then are units made visible to it (each unit's `ServerSynchronizer` has `PublicVisibility = false` and is opened per peer), so spawns never arrive before the level exists. ENet timeouts are raised while a level builds (~10s, blocks the main thread). Losing the server mid-battle sends the client back to the lobby.

### Gameplay replication (server-authoritative)

- Units are spawned only by the server, via the `MultiplayerSpawner` that `Plains._Ready` creates (custom spawn function, data = kind/team/position/name; unique names `UnitN`). Vehicles spawn NEUTRAL, as offline.
- Clients don't simulate: `TeamEntity.IsSimulated` (`Multiplayer.IsServer()`, true offline too) guards each unit's `_Process`. The unit's `ServerSynchronizer` syncs `position`, `rotation`, `NetState` (current state, drives animation), `NetTeam` and `visible`. A new synced field has to be added to the scene's `SceneReplicationConfig`.
- Orders go through **`BattleCommands`** (added by `Main3d` on both sides): run locally offline, otherwise RPC to the server, which only obeys for units of the sender's team (`BattleNetwork.TryGetTeam`). Units are addressed by path from the level root. `Player` keeps selection and picking local. Building/crate placement is still local only.
- Sounds: `AudioManager.Play3D` on the network server doesn't play. A one-shot is sent to every client (unreliable RPC), and loops are dropped. Clients play engine loops themselves from synced state (`MovableTeamEntity.UpdateClientLoop`, in the `!IsSimulated` branch of `Tank`/`Heli`). A new looping sound needs the same treatment.
- **`Spotting`** (added by `Main3d` on both sides) decides on the server/offline, every 0.25 s, what each team knows of its enemies for the minimap: an enemy in range (60 m, heli 150, artillery 50, a spotting soldier 150 in his binoculars' cone) and line of sight (`Sight.HasLineOfSight`) of any visible team unit is *Spotted* (follows it); out of sight it becomes *Lost*, frozen at the last seen spot for `LostSeconds` (60), even if it dies unseen; hostility is by ownership (`TeamEntity.IsHostileTo`), so an enemy's empty vehicle is spotted like a manned one (a decoy can't be told apart); the team's own empty vehicles are *Parked* marks (faded `FriendlyColor`, `ParkedAlpha`), and one taken by the enemy out of sight stays a Parked ghost until a team unit looks at that spot (`Sight.CanSeePoint`); it becomes *Dead* (skull for `DeadSeconds`, 6) if the team saw it die or landed the kill (`TeamEntity.LastHitBy`). The server sends each ready player (`BattleNetwork.ReadyPlayers`) only its team's marks (`ReceiveMarks` RPC); `BattleHud` reads `Spotting.MarksFor(team)`.
- Shots: the network server simulates every projectile and sends each ready player its spawn (`ProjectileManager.RemoteSpawn`, unreliable ordered) and where it ended (`RemoteEnd`; explosives `RemoteExplode`, reliable). Clients fly a `Cosmetic` copy - no raycast, no damage - for the trace/grenade visual and stop it there.
- Not replicated yet: win condition / `ServerLifecycle.FinishBattle`, building.

### Debug rendering

`GameDebug.Current` collects per-frame draw requests (`RegisterFov`, `RegisterPatrolPath`) into lists that are drawn as an `ImmediateMesh` and cleared every `_Process`. Register from the entity each frame; toggled by `PlayerInput.Current.DebugToggle`.

## Conventions

- Tabs in most `Code/Game` and `Code/UI` files, 4 spaces in `Code/Maps` — match the surrounding file.
- `.cs.uid` files next to scripts are Godot resource IDs; they are tracked and must not be deleted or regenerated by hand.
- Scene `.tscn` files reference scripts by `uid://`, so renaming/moving a `.cs` file requires updating the scene through the editor rather than by path edit.
