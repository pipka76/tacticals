using System.Linq;
using Godot;

namespace tacticals.Code.Game;

/// <summary>
/// The units under a level's Entities node, listed anew only after one came or went: they are asked
/// for many times a frame. The array handed out is never changed, so units may be spawned or freed
/// while someone goes through it.
/// </summary>
public sealed class EntityList
{
    private readonly Node _root;
    private TeamEntity[] _all;
    private int _children;

    public EntityList(Node root)
    {
        _root = root;
        _root.ChildOrderChanged += () => _all = null;
    }

    public TeamEntity[] All
    {
        get
        {
            // The count too: the signal comes only once a new child is ready.
            int children = _root.GetChildCount();
            if (_all == null || children != _children)
            {
                _children = children;
                _all = _root.GetChildren().OfType<TeamEntity>().ToArray();
            }
            return _all;
        }
    }
}
