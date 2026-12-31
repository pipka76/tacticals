using Godot;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using tacticals.Code.Game;
using tacticals.Code.Maps;
using tacticals_api_server.Domain.Bots;

/// <summary>
/// Dedicated server only (added by Main3d in headless mode): plays the battle's bots by asking the
/// Bot server (BotProtocol). Each bot is one session there. It is told what the map is like and
/// answers with its army, then about once a second what its team knows - its own units, and of the
/// others only what Spotting has for the team, as a player gets - and answers with orders, which go
/// through BattleCommands like a player's.
///
/// The calls run in the background, one at a time per bot; the simulation never waits for them. A
/// call that fails is skipped and the units go on with the orders they have. A bot that never gives
/// an army gets a default one, so the players aren't kept waiting; one that stays silent in battle
/// counts as gone (IsResponding, BattleReferee).
///
/// Runs on the main thread: Godot's synchronization context brings every await back to it.
/// </summary>
public partial class BotClient : Node
{
	private const double TURN_SECONDS = 1;
	private const double START_RETRY_SECONDS = 2;
	/// <summary>Failed starts after which the bot gets the default army. It goes on trying for the battle.</summary>
	private const int START_ATTEMPTS = 3;
	private const ulong SILENT_MSEC = 5000;
	/// <summary>How often the log gets a summary of a bot's turns.</summary>
	private const double REPORT_SECONDS = 30;
	private static readonly System.Net.Http.HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

	public static BotClient Current { get; private set; }

	private class Bot
	{
		public Guid Id;
		public string Name;
		public readonly Guid Session = Guid.NewGuid();
		public bool Started;
		public bool HasArmy;
		public bool Busy;
		public bool Ended;
		public int FailedStarts;
		/// <summary>The last call failed; the log has it already.</summary>
		public bool Failing;
		public double Wait;
		public ulong? LastReply;

		// Turns since the last summary in the log (Report).
		public double ReportWait = REPORT_SECONDS;
		public int Turns;
		public int FailedTurns;
		public int Orders;
		public long TotalMsec;
		public long SlowestMsec;
	}

	private readonly List<Bot> _bots = new();
	private BotMap _map;
	private double _battleTime;

	private static string Url => OS.GetEnvironment(BotProtocol.UrlEnv);

	public override void _Ready()
	{
		Current = this;
	}

	public void AddBot(Guid id, string name)
	{
		_bots.Add(new Bot { Id = id, Name = name });
		GD.Print($"BotClient: {name} plays ({id}), Bot server {(string.IsNullOrEmpty(Url) ? "not set" : Url)}, "
			+ $"secret {(string.IsNullOrEmpty(OS.GetEnvironment(BotProtocol.SecretEnv)) ? "not set" : "set")}");
	}

	/// <summary>The Bot server has answered for this bot lately.</summary>
	public bool IsResponding(Guid id) =>
		_bots.Any(b => b.Id == id && b.LastReply is { } last && Time.GetTicksMsec() - last < SILENT_MSEC);

	public override void _Process(double delta)
	{
		if (_bots.Count == 0 || Main3d.Current.Map is not Plains level)
			return;

		var phase = BattleReferee.Current.CurrentPhase;
		if (phase == BattleReferee.Phase.Running)
			_battleTime += delta;

		foreach (var bot in _bots)
		{
			bot.Wait -= delta;
			if (phase == BattleReferee.Phase.Running && !bot.Ended && (bot.ReportWait -= delta) <= 0)
				Report(bot);
			if (bot.Busy || bot.Ended || bot.Wait > 0)
				continue;

			var team = TeamMembership.NEUTRAL;
			bool playing = BattleNetwork.Current.TryGetBotTeam(bot.Id, out team);
			if (phase == BattleReferee.Phase.Over || (playing && BattleReferee.Current.IsOut(team)))
			{
				bot.Ended = true;
				Report(bot);
				if (bot.Started)
					End(bot);
			}
			else if (!bot.Started)
			{
				bot.Wait = START_RETRY_SECONDS;
				Start(bot, level);
			}
			else if (playing && phase == BattleReferee.Phase.Running)
			{
				bot.Wait = TURN_SECONDS;
				Turn(bot, team, level);
			}
		}
	}

	#region Calls

	private async void Start(Bot bot, Plains level)
	{
		bot.Busy = true;
		var watch = Stopwatch.StartNew();
		try
		{
			var request = new BotStartRequest
			{
				Version = BotProtocol.Version,
				Session = bot.Session,
				Name = bot.Name,
				Map = _map ??= DescribeMap(level),
				Camp = level.Camp is { } camp ? ToPoint(camp) : null,
			};
			if (!bot.Failing)
				GD.Print($"BotClient: {bot.Name}: calling {BotProtocol.StartPath}, session {bot.Session}, map {request.Map.Width}x{request.Map.Height}");
			using var response = await PostAsync(BotProtocol.StartPath, request);
			await CheckAsync(response);
			var reply = await response.Content.ReadFromJsonAsync<BotStartReply>(ServerApi.JsonOptions);
			bot.Started = true;
			Answered(bot);
			GD.Print($"BotClient: {bot.Name}: {BotProtocol.StartPath} answered in {watch.ElapsedMilliseconds} ms");

			// Only the first start brings an army; a later one is the Bot server having lost the session.
			if (bot.HasArmy)
				return;
			var violation = ArmyLimits.Violation(reply?.Army);
			if (violation != null)
				GD.PrintErr($"BotClient: army of {bot.Name} not allowed: {violation}");
			Deploy(bot, violation == null ? reply.Army : DefaultArmy());
		}
		catch (Exception e)
		{
			Failed(bot, BotProtocol.StartPath, watch, e);
			if (++bot.FailedStarts >= START_ATTEMPTS && !bot.HasArmy)
			{
				GD.PrintErr($"BotClient: {bot.Name}: no army after {bot.FailedStarts} tries, last error: {Reason(e)}; it gets the default one");
				Deploy(bot, DefaultArmy());
			}
		}
		finally
		{
			bot.Busy = false;
		}
	}

	private static void Answered(Bot bot)
	{
		bot.LastReply = Time.GetTicksMsec();
		if (bot.Failing)
			GD.Print($"BotClient: the Bot server answers for {bot.Name} again");
		bot.Failing = false;
	}

	/// <summary>Logged once per outage: it is tried again every second or two. Report counts the rest.</summary>
	private static void Failed(Bot bot, string path, Stopwatch watch, Exception e)
	{
		if (!bot.Failing)
			GD.PrintErr($"BotClient: {bot.Name}: {path} failed after {watch.ElapsedMilliseconds} ms, trying on: {Reason(e)}");
		bot.Failing = true;
	}

	private static string Reason(Exception e) =>
		$"{e.GetType().Name}: {e.Message}{(e.InnerException is { } inner ? $" ({inner.Message})" : "")}";

	/// <summary>Throws for an error status, with what the Bot server says is wrong.</summary>
	private static async Task CheckAsync(HttpResponseMessage response)
	{
		if (response.IsSuccessStatusCode)
			return;
		var body = await response.Content.ReadAsStringAsync();
		throw new HttpRequestException($"{(int)response.StatusCode} {response.StatusCode} {body[..Math.Min(body.Length, 200)]}".TrimEnd());
	}

	/// <summary>One line for the turns since the last one.</summary>
	private static void Report(Bot bot)
	{
		int answered = bot.Turns - bot.FailedTurns;
		if (bot.Turns > 0)
			GD.Print($"BotClient: {bot.Name}: {bot.Turns} turns, {bot.FailedTurns} failed, {bot.Orders} orders, "
				+ $"answered in {(answered > 0 ? bot.TotalMsec / answered : 0)} ms on average, {bot.SlowestMsec} at most");
		bot.ReportWait = REPORT_SECONDS;
		bot.Turns = bot.FailedTurns = bot.Orders = 0;
		bot.TotalMsec = bot.SlowestMsec = 0;
	}

	private static void Deploy(Bot bot, ArmySetup army)
	{
		bot.HasArmy = true;
		BattleNetwork.Current.DeployBot(bot.Id, bot.Name, army);
	}

	private async void Turn(Bot bot, TeamMembership team, Plains level)
	{
		bot.Busy = true;
		bot.Turns++;
		var watch = Stopwatch.StartNew();
		try
		{
			using var response = await PostAsync(BotProtocol.TurnPath, Describe(bot, team, level));
			if (response.StatusCode == HttpStatusCode.NotFound)
			{
				GD.Print($"BotClient: the Bot server doesn't know {bot.Name} any more, starting again");
				bot.FailedTurns++;
				bot.Started = false;
				bot.Wait = 0;
				return;
			}
			await CheckAsync(response);
			var reply = await response.Content.ReadFromJsonAsync<BotTurnReply>(ServerApi.JsonOptions);
			Answered(bot);
			bot.Orders += reply?.Orders?.Count ?? 0;
			bot.TotalMsec += watch.ElapsedMilliseconds;
			bot.SlowestMsec = Math.Max(bot.SlowestMsec, watch.ElapsedMilliseconds);

			// The level may have gone while we waited.
			if (Main3d.Current.Map != level || reply?.Orders == null)
				return;
			foreach (var order in reply.Orders)
				if (BattleCommands.Current.CarryOut(team, order))
					Spectating.Current.ShowOrder(team, order);
				else
					GD.PrintErr($"BotClient: order of {bot.Name} ignored: {JsonSerializer.Serialize(order)}");
		}
		catch (Exception e)
		{
			bot.FailedTurns++;
			Failed(bot, BotProtocol.TurnPath, watch, e);
		}
		finally
		{
			bot.Busy = false;
		}
	}

	private static async void End(Bot bot)
	{
		try
		{
			using var response = await PostAsync(BotProtocol.EndPath, new BotEndRequest { Session = bot.Session });
			await CheckAsync(response);
			GD.Print($"BotClient: {bot.Name}: session ended");
		}
		catch (Exception e)
		{
			// It forgets the session by itself after a while.
			GD.Print($"BotClient: ending {bot.Name} failed: {Reason(e)}");
		}
	}

	private static Task<HttpResponseMessage> PostAsync(string path, object body)
	{
		if (string.IsNullOrEmpty(Url))
			throw new InvalidOperationException($"no Bot server, {BotProtocol.UrlEnv} is not set");

		var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(Url), path));
		request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", OS.GetEnvironment(BotProtocol.SecretEnv));
		request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType()), Encoding.UTF8, "application/json");
		return _http.SendAsync(request);
	}

	#endregion

	#region What a bot is told

	private static BotPoint ToPoint(Vector2 v) => new(v.X, v.Y);
	private static BotPoint PositionOf(TeamEntity e) => new(e.GlobalPosition.X, e.GlobalPosition.Z);

	/// <summary>One cell per map block.</summary>
	private static BotMap DescribeMap(Plains level)
	{
		const float size = MapConstants.BLOCK_SIZE;
		var blocks = BattleNetwork.Current.HostMap;
		int width = blocks.Length, height = blocks[0].Length;
		var heights = new short[width * height];
		var passable = new StringBuilder(width * height);
		var forest = new StringBuilder(width * height);
		for (int y = 0; y < height; y++)
		{
			for (int x = 0; x < width; x++)
			{
				var middle = new Vector2((x + 0.5f) * size, (y + 0.5f) * size);
				heights[y * width + x] = (short)Mathf.RoundToInt(level.GetTerrainHeight(middle));
				passable.Append(level.PathField.IsPassable(level.PathField.WorldToCell(middle), MovementDomain.Ground) ? '1' : '0');
				forest.Append(blocks[x][y].BiomeInfo?.Any(b => MapBlock.IsTree(b.Type)) == true ? '1' : '0');
			}
		}
		return new BotMap
		{
			Width = width,
			Height = height,
			CellSize = size,
			Heights = heights,
			Passable = passable.ToString(),
			Forest = forest.ToString(),
		};
	}

	/// <summary>Everything the bot may know: its own units, and of the rest what its team has seen.</summary>
	private BotTurnRequest Describe(Bot bot, TeamMembership team, Plains level)
	{
		var turn = new BotTurnRequest { Session = bot.Session, Time = _battleTime };

		var carriers = new Dictionary<TeamEntity, TeamEntity>();
		var entities = level.GetEntities().Where(e => !e.IsQueuedForDeletion() && !e.IsInState(TeamEntityStates.TERMINATED)).ToList();
		foreach (var garrison in GetTree().GetNodesInGroup(EntityGroup.GARRISONS).OfType<TeamEntity>().Concat(entities))
			foreach (var passenger in garrison.Passengers)
				carriers[passenger] = garrison;

		foreach (var site in GetTree().GetNodesInGroup(EntityGroup.BUILD_SITES).OfType<BuildSite>())
		{
			if (!site.IsCommitted || site.IsQueuedForDeletion() || site.Content != CrateContent.BROWNING_TURRET || !Spotting.Current.IsShown(team, site))
				continue;
			var turret = site.Structure as BrowningTurret;
			if (turret?.IsInState(TeamEntityStates.TERMINATED) == true)
				continue;
			turn.Turrets.Add(new BotTurret
			{
				Id = site.Name,
				Position = new BotPoint(site.GlobalPosition.X, site.GlobalPosition.Z),
				Progress = turret?.BuildProgress ?? 0f,
				IsManned = turret?.IsWatching == true,
			});
		}

		foreach (var entity in entities)
		{
			if (entity is Crate { Content: CrateContent.GRENADES or CrateContent.ROCKETS, IsStowed: false, FallingFor: null, Charges: > 0 } crate && Spotting.Current.IsShown(team, crate))
				(crate.Content == CrateContent.ROCKETS ? turn.RocketCrates : turn.GrenadeCrates).Add(new BotSupplyCrate { Id = crate.Name, Position = PositionOf(crate), Charges = crate.Charges });
			if (entity is Crate { Content: CrateContent.BROWNING_TURRET, IsStowed: false, FallingFor: null } packed && Spotting.Current.IsShown(team, packed))
				turn.TurretCrates.Add(new BotTurretCrate
				{
					Id = packed.Name,
					Position = PositionOf(packed),
					Dragger = packed.Dragger is { } dragger && Spotting.Current.IsShown(team, dragger) ? dragger.Name : null,
				});
			if (Spotting.KindOf(entity) is not { } kind)
				continue;
			if (entity.IsMemberOf(team))
				turn.Units.Add(new BotUnit
				{
					Id = entity.Name,
					Kind = ToKind(kind),
					Position = PositionOf(entity),
					State = StateOf(entity),
					Carrier = carriers.TryGetValue(entity, out var carrier) ? BattleCommands.BotIdOf(carrier) : null,
					Passengers = entity.Passengers.Count,
					HasGrenade = entity is Soldier { HasGrenade: true },
					HasRocket = entity is Soldier { NetRocket: true },
					IsFlying = entity is Heli { IsFlying: true },
				});
			else if (entity is Soldier { IsVillager: true } && Spotting.Current.IsShown(team, entity))
				turn.Villagers.Add(new BotVillager { Id = entity.Name, Position = PositionOf(entity) });
		}

		foreach (var mark in Spotting.Current.MarksFor(team))
		{
			var position = ToPoint(mark.Position);
			if (mark.State == Spotting.MarkState.Parked)
				turn.Vehicles.Add(new BotVehicle { Id = mark.Id, Kind = ToKind(mark.Kind), Position = position });
			else if (mark.State is Spotting.MarkState.Spotted or Spotting.MarkState.Lost)
				turn.Enemies.Add(new BotEnemy
				{
					Id = mark.Id,
					Kind = ToKind(mark.Kind),
					Position = position,
					InSight = mark.State == Spotting.MarkState.Spotted,
					Age = mark.Age,
					IsFlying = mark.IsFlying,
					IsGunner = mark.Kind == Spotting.MarkKind.Turret,
					HasRocket = IsRocketMan(team, mark),
				});
		}

		var bases = BattleNetwork.Current.HostBases;
		for (int i = 0; i < bases.Count; i++)
		{
			var (state, progress) = BaseCapture.Current.KnownTo(team, i);
			turn.Bases.Add(new BotBase
			{
				Position = ToPoint(bases[i].Position),
				IsMine = bases[i].Team == team,
				HasFallen = state == BaseCapture.State.Captured,
				CaptureProgress = progress,
			});
		}
		return turn;
	}

	/// <summary>
	/// What a player would know: the tube on the shoulder of someone in view, or a launch - seen, or
	/// heard, which marks him for a moment.
	/// </summary>
	private static bool IsRocketMan(TeamMembership team, Spotting.EnemyMark mark)
	{
		if (mark.Kind != Spotting.MarkKind.Soldier || BattleCommands.FindForBot(mark.Id) is not Soldier man)
			return false;
		return mark.State == Spotting.MarkState.Spotted && man.NetRocket && !man.NetBinoculars && Spotting.Current.IsShown(team, man)
			|| man.HasJustLaunched && (mark.State == Spotting.MarkState.Spotted || mark.Age < Soldier.LAUNCH_SECONDS);
	}

	private static BotUnitKind ToKind(Spotting.MarkKind kind) => kind switch
	{
		Spotting.MarkKind.Tank => BotUnitKind.Tank,
		Spotting.MarkKind.Heli => BotUnitKind.Heli,
		Spotting.MarkKind.Artillery => BotUnitKind.Artillery,
		_ => BotUnitKind.Soldier,
	};

	private static BotUnitState StateOf(TeamEntity entity)
	{
		foreach (var (state, told) in States)
			if (entity.IsInState(state))
				return told;
		return BotUnitState.Busy;
	}

	private static readonly (TeamEntityStates, BotUnitState)[] States =
	{
		(TeamEntityStates.IDLE, BotUnitState.Idle),
		(TeamEntityStates.HOVER, BotUnitState.Idle),
		(TeamEntityStates.SPOT, BotUnitState.Idle),
		(TeamEntityStates.ONTHEWAY, BotUnitState.Moving),
		(TeamEntityStates.PATROL, BotUnitState.Patrolling),
		(TeamEntityStates.ATTACK, BotUnitState.Fighting),
		(TeamEntityStates.BOARDING, BotUnitState.Boarding),
		(TeamEntityStates.BOARDED, BotUnitState.Inside),
	};

	/// <summary>For a bot whose server didn't answer in time.</summary>
	private static ArmySetup DefaultArmy() => new() { SoldierCount = 16, TankCount = 2, ArtiCount = 1, GrenadeCrateCount = 2 };

	#endregion
}
