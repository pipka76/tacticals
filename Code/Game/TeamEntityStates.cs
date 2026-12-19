namespace tacticals.Code.Game;

public enum TeamEntityStates
{
    IDLE,
    PATROL,
    ONTHEWAY,
    TAKEOFF,
    LANDING,
    HOVER,
    EXITING,
    ATTACK,
    BOARDED,
    BUILDING,
    ARMING,
    TERMINATED,
    /// <summary>Soldier watching a direction through binoculars (the Spot order); payload is the Vector2 he looks at.</summary>
    SPOT,
    /// <summary>Vehicle at the Deploy point letting out everyone beyond its crew; payload is the Vector2 point.</summary>
    DEPLOYING,
    /// <summary>Soldier coming down under a parachute after a heli's Deploy. Can be hit, never shoots.</summary>
    PARACHUTE,
    /// <summary>Soldier walking up to something to get into (or hook up a crate); payload is the TeamEntity. Gets in once in its reach.</summary>
    BOARDING,
    /// <summary>Heli going down out of control (engine shot, or nobody left to fly it): falls, spinning, and is wrecked on the ground with everyone aboard.</summary>
    CRASHING
}