namespace Fuju.Collaboration;

/// <summary>How far a window has got with following someone. In every state but <see cref="Following"/> it stays where it is.</summary>
public enum FollowStatus : byte
{
    /// <summary>The window follows nobody.</summary>
    None,

    /// <summary>The window is on their page, and the areas on it have a <see cref="SharedArea.Goal"/>.</summary>
    Following,

    /// <summary>On the way: their view is not here yet, their page is loading, or it waits for local input to end.</summary>
    Opening,

    /// <summary>They are where this window cannot go, or show nothing. The reason is not known here.</summary>
    Unavailable,

    /// <summary>They follow somebody themselves.</summary>
    FollowingOthers,

    /// <summary>The connection to them is down. Following goes on when they are back.</summary>
    Disconnected,
}
