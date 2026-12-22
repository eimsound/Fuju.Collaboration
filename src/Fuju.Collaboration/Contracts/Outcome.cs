namespace Fuju.Collaboration;

/// <summary>What became of an operation a participant asked for.</summary>
public enum Outcome
{
    /// <summary>
    /// It cannot be said whether the operation ran. Nothing asks again by itself: the participant looks at the current
    /// reading and decides.
    /// </summary>
    Unknown,

    /// <summary>The operation did not run.</summary>
    Rejected,

    /// <summary>The application did what was asked, even if that changed nothing or stopped at a limit.</summary>
    Applied,

    /// <summary>The operation ran and went wrong. Part of it may have taken effect.</summary>
    Failed,
}
