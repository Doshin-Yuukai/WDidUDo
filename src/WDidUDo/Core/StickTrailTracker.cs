namespace WDidUDo.Core;

public readonly record struct TrailSegment(int FromDir, int ToDir, long CreatedAtMs);

/// <summary>
/// Tracks authentic Guilty Gear -Strive- virtual stick vertex-to-vertex polyline history.
/// Each direction transition (e.g. 5 -> 2 -> 3 -> 6) appends a flat rounded segment that
/// ages from bright crimson-red through magenta to purple and thins out smoothly before expiring.
/// </summary>
public sealed class StickTrailTracker
{
    private readonly List<TrailSegment> _segments = [];
    private int _lastDir = 5;
    public const int MaxSegments = 24;

    public int CurrentDirection => _lastDir;

    public bool HasSegments => _segments.Count > 0;

    public bool RecordDirection(int newDir, long nowMs)
    {
        if (newDir == _lastDir) return false;
        if (newDir is < 1 or > 9) return false;

        _segments.Add(new TrailSegment(_lastDir, newDir, nowMs));
        if (_segments.Count > MaxSegments)
        {
            _segments.RemoveRange(0, _segments.Count - MaxSegments);
        }

        _lastDir = newDir;
        return true;
    }

    public void Prune(long nowMs, int trailDurationMs)
    {
        if (_segments.Count == 0) return;
        int duration = Math.Max(60, trailDurationMs);
        _segments.RemoveAll(s => nowMs - s.CreatedAtMs > duration);
    }

    public IReadOnlyList<TrailSegment> GetActiveSegments(long nowMs, int trailDurationMs)
    {
        Prune(nowMs, trailDurationMs);
        return _segments;
    }

    public void Clear()
    {
        _segments.Clear();
        _lastDir = 5;
    }
}
