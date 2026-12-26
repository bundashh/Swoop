namespace Swoop.Ui;

/// <summary>
/// Claude processes are started ahead of time with the model on their command line, so a model change
/// needs a new IModel; a Reset alone could hand out a process still running the old one.
/// </summary>
public sealed class SwappableModel : IModel
{
    readonly Func<IModel> _create;
    volatile IModel _inner;

    public SwappableModel(Func<IModel> create) => (_create, _inner) = (create, create());

    /// <summary>Call only while no turn is running.</summary>
    public async Task RecreateAsync()
    {
        var old = _inner;
        _inner = _create();
        await old.DisposeAsync();
        await _inner.WarmAsync();
    }

    public Task WarmAsync(CancellationToken ct = default) => _inner.WarmAsync(ct);
    public Task<TurnResult> SendAsync(UserTurn turn, Action<string> onLine, CancellationToken ct) => _inner.SendAsync(turn, onLine, ct);
    public void Reset() => _inner.Reset();
    public int Turns => _inner.Turns;
    public ValueTask DisposeAsync() => _inner.DisposeAsync();
}
