using System.Windows;

namespace TuneBar.App;

internal sealed class TaskbarGlide
{
    private const double CloseHoldMilliseconds = 215;
    private const double CloseDurationMilliseconds = 215;
    private const double OpenDurationMilliseconds = 195;
    private const double MinimumInitialOpenDurationMilliseconds = 145;
    private const double MinimumSettleMilliseconds = 80;
    private const double MaximumSampleLeadMilliseconds = 48;
    private const double MinimumClosingSampleMovementPixels = 2;

    private Axis _left;
    private Axis _top;
    private Axis _width;
    private Axis _height;
    private double _startAt;
    private double _endAt;
    private double _sampleLead;

    public TaskbarGlide(Rect current, Rect target, double now, double? shellEventAt, bool closing)
    {
        ShellEventAt = shellEventAt;
        var shellClose = closing && shellEventAt.HasValue;
        // Explorer can expose the destination while the closing button is still exiting.
        // Start sooner if a later sample shows the neighboring icons already sliding.
        var plannedStart = (shellEventAt ?? now) + (shellClose ? CloseHoldMilliseconds : 0);
        _startAt = Math.Max(now, plannedStart);
        var minimum = closing ? MinimumSettleMilliseconds : MinimumInitialOpenDurationMilliseconds;
        _endAt = Math.Max(_startAt + minimum,
            plannedStart + (closing ? CloseDurationMilliseconds : OpenDurationMilliseconds));
        var initialSpeed = closing && !shellClose ? 3 / (_endAt - _startAt) : 0;
        SetAxes(current, target, (target.TopLeft - current.TopLeft) * initialSpeed,
            new Vector(target.Width - current.Width, target.Height - current.Height) * initialSpeed);
    }

    public double? ShellEventAt { get; }
    public Rect Target { get; private set; }

    public void Retarget(Rect target, double now)
    {
        var sampleAt = now + _sampleLead;
        var progress = Progress(sampleAt);
        var current = Frame(progress);
        var duration = _endAt - _startAt;
        var positionVelocity = new Vector(_left.Speed(progress, duration), _top.Speed(progress, duration));
        var sizeVelocity = new Vector(_width.Speed(progress, duration), _height.Speed(progress, duration));
        // Keep the same deadline through late Explorer layout updates. A target
        // learned near the end still gets a short, continuous settling segment.
        _startAt = Math.Max(_startAt, now);
        _endAt = Math.Max(_endAt - _sampleLead, _startAt + MinimumSettleMilliseconds);
        _sampleLead = 0;
        SetAxes(current, target, positionVelocity, sizeVelocity);
    }

    public void ObserveClosingPosition(double position, bool vertical, double now)
    {
        var axis = vertical ? _top : _left;
        if (position <= axis.To || position >= axis.From - MinimumClosingSampleMovementPixels) return;
        if (now < _startAt)
        {
            _endAt -= _startAt - now;
            _startAt = now;
        }

        // Explorer sometimes publishes intermediate coordinates after publishing
        // the final layout. Use them only to advance the phase toward the target.
        var expected = axis.At(Progress(now + _sampleLead));
        if (position >= expected) return;
        var ahead = Math.Min(_sampleLead + 16, MaximumSampleLeadMilliseconds);
        var earliest = _sampleLead;
        for (var step = 0; step < 5; step++)
        {
            var middle = (earliest + ahead) / 2;
            if (axis.At(Progress(now + middle)) > position) earliest = middle;
            else ahead = middle;
        }
        _sampleLead = earliest;
    }

    public Rect GetFrame(double now, out bool settled)
    {
        var progress = Progress(now + _sampleLead);
        settled = progress >= 1;
        return settled ? Target : Frame(progress);
    }

    private double Progress(double now) => Math.Clamp((now - _startAt) / (_endAt - _startAt), 0, 1);

    private Rect Frame(double progress) =>
        new(_left.At(progress), _top.At(progress), _width.At(progress), _height.At(progress));

    private void SetAxes(Rect current, Rect target, Vector positionVelocity, Vector sizeVelocity)
    {
        Target = target;
        var duration = _endAt - _startAt;
        _left = Axis.Create(current.Left, target.Left, positionVelocity.X, duration);
        _top = Axis.Create(current.Top, target.Top, positionVelocity.Y, duration);
        _width = Axis.Create(current.Width, target.Width, sizeVelocity.X, duration);
        _height = Axis.Create(current.Height, target.Height, sizeVelocity.Y, duration);
    }

    // Cubic Hermite interpolation starts with the incoming speed and finishes
    // at rest. Clamp the tangent so a changed destination cannot overshoot.
    private readonly record struct Axis(double From, double To, double Tangent)
    {
        public static Axis Create(double from, double to, double speed, double duration)
        {
            var limit = 3 * (to - from);
            return new(from, to, Math.Clamp(speed * duration, Math.Min(0, limit), Math.Max(0, limit)));
        }

        public double At(double t) =>
            t >= 1 ? To : From + (To - From) * t * t * (3 - 2 * t) + Tangent * t * (1 - t) * (1 - t);

        public double Speed(double t, double duration) =>
            (6 * (To - From) * t * (1 - t) + Tangent * (1 - t) * (1 - 3 * t)) / duration;
    }
}
