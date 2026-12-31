namespace JsonApiDotNetCore.Diagnostics;

/// <summary>
/// Provides access to the "current" measurement, which removes the need to pass along a <see cref="CascadingCodeTimer" /> instance through the entire
/// call chain.
/// </summary>
public static class CodeTimingSessionManager
{
    public static readonly bool IsEnabled = GetDefaultIsEnabled();
    private static ICodeTimerSession? _session;

    public static ICodeTimer Current
    {
        get
        {
            if (!IsEnabled)
            {
                return DisabledCodeTimer.Instance;
            }

            AssertHasActiveSession();

            return _session!.CodeTimer;
        }
    }

    private static bool GetDefaultIsEnabled()
    {
        return false;
    }

    private static void AssertHasActiveSession()
    {
        if (_session == null)
        {
            throw new InvalidOperationException($"Call {nameof(Capture)} before accessing the current session.");
        }
    }

    public static void Capture(ICodeTimerSession session)
    {
        ArgumentNullException.ThrowIfNull(session);

        AssertNoActiveSession();

        if (IsEnabled)
        {
            session.Disposed += SessionOnDisposed;
            _session = session;
        }
    }

    private static void AssertNoActiveSession()
    {
        if (_session != null)
        {
            throw new InvalidOperationException("Sessions cannot be nested. Dispose the current session first.");
        }
    }

    private static void SessionOnDisposed(object? sender, EventArgs args)
    {
        _session?.Disposed -= SessionOnDisposed;
        _session = null;
    }
}
