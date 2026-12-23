namespace StarOverlay.Ingame.Protocol;

/// <summary>
/// Runs the parts of the agent's frame one by one, so that a part that throws does not take the others with it. After an update of the game a name the agent uses may be gone: the exception then comes
/// where the method that uses it is CALLED (before its first line, so outside its own catch), which is why the call is made here. Such a part can never work until the agent is built anew: it is not
/// called again in this run (an exception at every frame costs time itself). Every other exception is a trouble of the moment: the part is called again the next time.
/// </summary>
public sealed class PartGuard(int parts, Action<int, Exception, bool> failed)
{
    readonly bool[] _off = new bool[parts];

    public bool IsOff(int part) => _off[part];

    /// <summary>Calls the part. <paramref name="action"/> should be a static lambda (made once, nothing is allocated at a call).</summary>
    public void Run<T>(int part, T state, Action<T> action)
    {
        if (_off[part]) return;
        try
        {
            action(state);
        }
        catch (Exception e)
        {
            var gone = IsGone(e);
            if (gone) _off[part] = true;
            failed(part, e, gone);
        }
    }

    /// <summary>Whether the exception says that a name (a method, a field, a type) does not exist: trying again gives the same.</summary>
    public static bool IsGone(Exception e) =>
        e is MissingMemberException or TypeLoadException || (e is TypeInitializationException { InnerException: { } inner } && IsGone(inner));
}
