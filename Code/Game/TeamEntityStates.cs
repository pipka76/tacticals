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
    SPOT
}