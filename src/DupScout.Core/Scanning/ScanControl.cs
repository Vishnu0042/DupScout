namespace DupScout.Core.Scanning;

/// <summary>Pause/resume gate shared by all scan workers (cancel goes through the CancellationToken).</summary>
public sealed class ScanControl
{
    private readonly ManualResetEventSlim _gate = new(true);
    public bool IsPaused => !_gate.IsSet;
    public void Pause() => _gate.Reset();
    public void Resume() => _gate.Set();
    public void WaitIfPaused(CancellationToken ct = default) { if (!_gate.IsSet) _gate.Wait(ct); }
}
