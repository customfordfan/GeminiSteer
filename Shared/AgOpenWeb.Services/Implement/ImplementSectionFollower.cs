// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// The heading a trailed implement's sections and painted area are given, against the model's, as the implement's own GPS
/// is followed (fork only; Network IO › Implement GPS › <i>Sections and painting where it really is</i>, off by
/// default). The rule's numbers and its geometry are <see cref="ImplementSectionPlacement"/> (Models, pure); this keeps
/// the measures taken between two tractor fixes, how fresh the last one is and the heading used
/// (Sourcery on fork #654: the state is the service's, not the model's).
///
/// <para><b>Thread.</b> Owned by <see cref="ImplementGpsService"/> on the host loop: it takes the measures each drain
/// trusted (<see cref="Take"/>), steps it once per tractor fix (<see cref="Step"/>) and forgets it for another implement
/// (<see cref="Reset"/>) or forgets its measures for another session of it (<see cref="ForgetMeasures"/>), all there;
/// nothing else reads it. The control tick is handed the result through
/// <see cref="ImplementSectionHeading"/>, one object replaced whole.</para>
///
/// <para><b>When its GPS is followed.</b> Only a measure the caller trusts is taken (both receivers RTK fixed, the same
/// instant), whatever its size (no limit against the model since 17 Dec 2026). With no measure taken for
/// <see cref="ImplementSectionPlacement.FreshMs"/> of the tractor receiver's time (its receiver not RTK fixed, not
/// heard) the model is used again. The times are the tractor receiver's own, the time of day on its fixes (the
/// implement's fixes are paired with them by it): the age of a measure is how far the tractor's fixes went on since,
/// whenever the host loop got to them, and the day's end is taken across.</para>
///
/// <para><b>No easing.</b> The heading used is the one measured, or the model's, at once (T, 17 Dec 2026: the gentle
/// move is gone). Plain numbers: no clock, no allocation after it is made.</para>
///
/// <para><b>Each instant once.</b> A trusted measure is of the implement's fix and the tractor's of the same instant, so its
/// time is that fix's own: a second measure at a time already taken is the same fix again (a copy by a second network
/// link, within the second the receiver's check of the fix before it does not reach) and is not added to the mean a
/// second time, whether its first is still to be stepped or was stepped already (Sourcery on fork #654: counted again,
/// the copy weighed twice in the mean).</para>
/// </summary>
public sealed class ImplementSectionFollower
{
    /// <summary>How many instants taken are remembered to know a copy by: more than the most fixes a receiver can give in
    /// <see cref="ImplementSectionPlacement.FreshMs"/> (the receiver keeps 50 a second), and a measure older than the
    /// newest by more than that is not taken anyway.</summary>
    public const int InstantsKept = 64;

    private double _sumDeg;
    private int _count;
    private double _measuredDeg;
    private bool _hasMeasure;
    private long _measuredMs;
    private bool _hasTime;
    private readonly long[] _instantsMs = new long[InstantsKept];
    private int _instants, _nextInstant;

    /// <summary>The implement's heading against the model's as the sections and the coverage use it, degrees, + clockwise
    /// (to the right of the model's); 0 = the model's.</summary>
    public double DiffDeg { get; private set; }

    /// <summary>The option is on and a measure is fresh: <see cref="DiffDeg"/> is going to, or is at, the one measured.</summary>
    public bool Following { get; private set; }

    /// <summary>The last measure (the mean of those taken between two steps), degrees; NaN with none.</summary>
    public double MeasuredDeg => _hasMeasure ? _measuredDeg : double.NaN;

    /// <summary>A measure is taken and not stepped yet.</summary>
    public bool HasTaken => _count > 0;

    /// <summary>A trusted measure of the implement's heading against the model's (degrees, + clockwise), paired with the
    /// tractor's fix of <paramref name="timeMs"/> (the receiver's time of day, ms). Not a number, larger than
    /// no time or no number is not taken.</summary>
    /// <returns>It is in the measure: taken now, or the same instant was taken before (a copy of that fix, not counted
    /// again: see the class's <i>Each instant once</i>).</returns>
    /// <remarks>The measure's time is the newest taken: a fix that came late (heard by a second link, its tractor fix
    /// waited for) is in the mean but does not make the measure older than one taken before it (Sourcery on fork #654).
    /// One more than <see cref="ImplementSectionPlacement.FreshMs"/> older than the newest is not taken: it could never
    /// be followed, and taken as a receiver's clock set back it made the measure that old, and the implement's GPS was let
    /// go with a measure of the last tenth of a second there (Sourcery on fork #654: a copy by a second link comes up to
    /// 1.7 s late). A receiver's clock set back is told by the tractor's own fix (<see cref="Step"/>).</remarks>
    public bool Take(double diffDeg, long timeMs)
    {
        if (!double.IsFinite(diffDeg) || timeMs < 0)
            return false;
        if (TakenBefore(timeMs)) return true;
        long since = ImplementSectionPlacement.DayClockSince(timeMs, _measuredMs);
        if (_hasTime && since < -ImplementSectionPlacement.FreshMs) return false;
        _sumDeg += diffDeg;
        _count++;
        _instantsMs[_nextInstant] = timeMs;
        _nextInstant = (_nextInstant + 1) % InstantsKept;
        if (_instants < InstantsKept) _instants++;
        if (!_hasTime || since >= 0)
        {
            _measuredMs = timeMs;
            _hasTime = true;
        }
        return true;
    }

    private bool TakenBefore(long timeMs)
    {
        for (int i = 0; i < _instants; i++)
            if (_instantsMs[i] == timeMs) return true;
        return false;
    }

    /// <summary>Once per tractor fix: the measures taken since the last step become the one followed, and the heading used
    /// moves towards it (the option on and the measure fresh) or towards the model's (otherwise), by what the way driven
    /// since the last fix allows.</summary>
    /// <param name="stepM">How far the tractor drove since the last fix (metres). Not used since the heading is no longer
    /// eased (17 Dec 2026); kept so the callers need not change.</param>
    /// <param name="enabled">The option is on (and the implement's GPS).</param>
    /// <param name="timeMs">This tractor fix's time (the receiver's time of day, ms); negative: none, and no measure is
    /// fresh.</param>
    /// <remarks>A tractor fix more than <see cref="ImplementSectionPlacement.FreshMs"/> before the measure's time is its
    /// receiver's clock set back: the measure's time is forgotten, so the next measure taken sets it (one fix is not
    /// followed), and so are the instants taken (a fix of the clock as it is now is never a copy of one of those). A copy
    /// come late is never this: <see cref="Take"/> leaves it out.</remarks>
    public void Step(double stepM, bool enabled, long timeMs)
    {
        if (_count > 0)
        {
            _measuredDeg = _sumDeg / _count;
            _hasMeasure = true;
            _sumDeg = 0;
            _count = 0;
        }
        // the day's end between the measure and this fix taken across
        long age = ImplementSectionPlacement.DayClockSince(timeMs, _measuredMs);
        if (_hasTime && timeMs >= 0 && age < -ImplementSectionPlacement.FreshMs)
        {
            _hasTime = false;
            _measuredMs = 0;
            ForgetInstants();
        }
        Following = enabled && _hasMeasure && _hasTime && timeMs >= 0 && age >= 0
            && age <= ImplementSectionPlacement.FreshMs;
        double target = Following ? _measuredDeg : 0;
        DiffDeg = target;
        if (Math.Abs(DiffDeg) < 1e-9) DiffDeg = 0;
    }

    /// <summary>Back to the model at once, every measure forgotten: another implement, another field, or one that is not
    /// trailed (its sections are not turned about a pin), whose measures were not this one's.</summary>
    public void Reset()
    {
        ForgetMeasures();
        DiffDeg = 0;
    }

    /// <summary>Every measure forgotten, the heading used kept: from there it eases back to the model's as the tractor
    /// drives, and to a measure taken from now on. The implement's GPS switched off or on again: a measure of the last
    /// session is not followed in this one, however fresh its time (Sourcery on fork #654).</summary>
    public void ForgetMeasures()
    {
        _sumDeg = 0;
        _count = 0;
        _measuredDeg = 0;
        _hasMeasure = false;
        _measuredMs = 0;
        _hasTime = false;
        Following = false;
        ForgetInstants();
    }

    private void ForgetInstants()
    {
        _instants = 0;
        _nextInstant = 0;
    }
}
