namespace Windlet.Synchroniser.Core;

/// <summary>
/// The store did not serve a call that may succeed in a moment (no answer, a 5xx, a timeout, a throttle): the fold that made
/// it is tried again rather than lost. A request the store refuses as it is fails with a plain InvalidOperationException.
/// </summary>
public sealed class StoreUnavailableException(string message) : InvalidOperationException(message);
