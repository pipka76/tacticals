using System;
using System.Collections.Generic;
using System.Linq;
using Godot;
using tacticals.Code.Game;

/// <summary>
/// Recruiting the villagers of the camp (Campsite), each one on his own: a soldier on foot within
/// RADIUS of a villager talks him round in RECRUIT_SECONDS, one at a time, and he joins that soldier's
/// team. Several soldiers of a team each take another villager. With two teams at the same one it
/// stands still; left alone, or taken over by the other team, it drains first.
///
/// A recruit doesn't recruit: otherwise the first one would bring the whole camp by himself.
///
/// Server / offline only (added by Main3d on both sides): players see it from the soldier's synced
/// state (Soldier.NetRecruited, NetTeam).
/// </summary>
public partial class VillagerRecruitment : Node
{
	private const float RADIUS = 4f;
	private const float RECRUIT_SECONDS = 5f;
	private const float DRAIN_SECONDS = 3f;
	private const double TICK = 0.1;

	/// <summary>Everyone recruited so far, by instance id.</summary>
	private readonly HashSet<ulong> _recruits = new();
	private double _tick;

	public override void _Process(double delta)
	{
		if (!Multiplayer.IsServer())
			return;
		_tick += delta;
		if (_tick < TICK)
			return;
		float passed = (float)_tick;
		_tick = 0;

		// Offline there is no referee's phase; in a network battle only while it runs.
		var map = Main3d.Current.Map;
		if (map == null || !BattleReferee.Current.AcceptsOrders)
			return;

		var villagers = new List<Soldier>();
		foreach (var entity in map.GetEntities(TeamMembership.NEUTRAL))
			if (entity is Soldier villager && !villager.IsInState(TeamEntityStates.TERMINATED))
				villagers.Add(villager);
		if (villagers.Count == 0)
			return;

		var recruiting = Assign(villagers, map);
		foreach (var villager in villagers)
			Advance(villager, recruiting.GetValueOrDefault(villager), passed);
	}

	/// <summary>The teams at each villager: every soldier goes for the nearest one in reach no teammate is at already.</summary>
	private Dictionary<Soldier, HashSet<TeamMembership>> Assign(List<Soldier> villagers, IGameMap map)
	{
		var result = new Dictionary<Soldier, HashSet<TeamMembership>>();
		foreach (var entity in map.GetEntities())
		{
			if (entity is not Soldier soldier || !CanRecruit(soldier))
				continue;

			Soldier nearest = null;
			float best = RADIUS;
			foreach (var villager in villagers)
			{
				float distance = soldier.GlobalPosition.DistanceTo(villager.GlobalPosition);
				if (distance > best || (result.TryGetValue(villager, out var there) && there.Contains(soldier.Team)))
					continue;
				best = distance;
				nearest = villager;
			}
			if (nearest == null)
				continue;
			if (!result.TryGetValue(nearest, out var teams))
				result[nearest] = teams = new HashSet<TeamMembership>();
			teams.Add(soldier.Team);
		}
		return result;
	}

	private bool CanRecruit(Soldier soldier)
	{
		if (soldier.IsVillager || _recruits.Contains(soldier.GetInstanceId())
			|| soldier.IsInState(TeamEntityStates.TERMINATED) || soldier.IsInState(TeamEntityStates.BOARDED)
			|| soldier.IsInState(TeamEntityStates.PARACHUTE))
			return false;
		// A team that is out of the battle takes nobody in any more.
		var referee = BattleReferee.Current;
		return referee.CurrentPhase == BattleReferee.Phase.None || referee.IsStanding(soldier.Team);
	}

	private void Advance(Soldier villager, HashSet<TeamMembership> teams, float passed)
	{
		float progress = villager.RecruitProgress;
		if (teams is { Count: > 1 })
			return;

		if (teams == null || (progress > 0f && !teams.Contains(villager.RecruitingTeam)))
		{
			if (progress > 0f)
				villager.SetRecruiting(villager.RecruitingTeam, Math.Max(0f, progress - passed / DRAIN_SECONDS));
			return;
		}

		var team = teams.First();
		progress += passed / RECRUIT_SECONDS;
		if (progress < 1f)
		{
			villager.SetRecruiting(team, progress);
			return;
		}

		villager.SetRecruiting(team, 0f);
		villager.SetMembership(team);
		_recruits.Add(villager.GetInstanceId());
		GD.Print($"VillagerRecruitment: {villager.Name} joins {team}");
	}
}
