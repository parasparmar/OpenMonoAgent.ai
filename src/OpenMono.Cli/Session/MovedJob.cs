namespace OpenMono.Session;

/// <summary>First message of a session that <c>openmono receive</c> starts on a new machine.</summary>
public static class MovedJob
{
    /// <summary>
    /// The message that carries the work on, or null when the session is waiting for its
    /// user: a plan awaiting a decision must not be answered on their behalf.
    /// </summary>
    public static string? Continuation(SessionState session, string sourceDir, string workingDirectory)
    {
        if (session.Meta.PlanMode && session.Meta.Plans.Any(p => p.Status == PlanStatus.Pending))
            return null;
        if (!session.Messages.Any(m => m.Role == MessageRole.User))
            return null;

        return $"This job was moved here from another computer. The project folder was {sourceDir} there and is " +
               $"{workingDirectory} here, so translate earlier paths. Files ignored by git, such as installed " +
               "dependencies, build output and local secrets, were not copied, and nothing that was running there " +
               "is running here. Check the current state of the files, then continue the unfinished work from where " +
               "it stopped. If nothing was left to do, say so and stop.";
    }
}
