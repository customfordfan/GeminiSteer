// AgOpenWeb
// Copyright (C) 2024-2026 AgOpenWeb Contributors
// SPDX-License-Identifier: Apache-2.0

using System;
using AgOpenWeb.Models.GPS;
using AgOpenWeb.Models.Base;
using AgOpenWeb.Models.Configuration;
using AgOpenWeb.Models.Tool;

namespace AgOpenWeb.Services.Implement;

/// <summary>
/// How far a trailed implement's sections and painted area are turned about the pin from the model's, as
/// <see cref="ImplementGpsService"/> last set it (fork only; Network IO › Implement GPS › <i>Sections and painting where
/// it really is</i>, always on with Implement GPS on): the heading its own GPS measures against the model's
/// (<see cref="ImplementSectionFollower"/>). <c>ControlTick</c> turns the model's working centre and heading by it before
/// the sections are switched and the coverage is painted, and the GPS cycle's fence and obstacle guards look at the
/// implement turned by it too (<see cref="PlacedRad"/>; 17 Dec 2026); the guidance, the U-turns and the saved points
/// stay the model's.
///
/// <para><b>Thread.</b> Written on the host loop (<see cref="ImplementGpsService"/>, once per tractor fix and when the
/// implement is forgotten), read on the control loop's tick at 100 Hz. One object replaced whole (volatile): a read
/// takes the turn, the time it was set, its generation and the count of <see cref="Forget"/>s before it was set
/// together, and the tick allocates nothing. The tick measures no way across a Forget, and as the count is in the turn
/// it reads, it never pairs a turn with another Forget's count (Sourcery on fork #654: read from a field of its own, a
/// tick could take the next field's turn with the last field's count, and the pin's step across the change as metres
/// driven). The turn the tick places by (<see cref="Place"/>) is the tick's own: only the control tick calls it.</para>
///
/// <para><b>No easing on the tick either</b> (17 Dec 2026): the tick places the sections by the turn the host loop asks
/// for, at once. A turn not set again for <see cref="StaleMs"/> (the host loop held up, the tractor's GPS silent) is the
/// model's. Another implement, or one that is not trailed (<see cref="Forget"/>), is the model's at once too.</para>
///
/// <para><b>One tool profile's turn.</b> Each turn is set with the tool profile in use then
/// (<see cref="ConfigurationStore.ActiveToolProfileName"/>), and the tick places by it only while that profile is still
/// the one in use: from the moment another is loaded, renamed or saved under another name, the sections are on the model's
/// place, before the host loop has seen it (the next tractor fix, or its 5 Hz look, up to a fifth of a second; Sourcery on
/// fork #654). The name is one reference read whole; the tick compares it and allocates nothing.</para>
/// </summary>
public sealed class ImplementSectionHeading
{
    /// <summary>A turn set longer ago than this is not followed (ms, <see cref="System.Environment.TickCount64"/>): the
    /// sections are eased back to the model's place as the pin goes on.</summary>
    public const long StaleMs = 2000;

    // Tool: the tool profile in use when it was set; null for none, which is the model's place for any profile.
    // Forgotten: how many Forgets came before it was set (the tick measures no way from a pin taken before one).
    // Followed: the implement's own receiver is measuring it, so the turn is a measure (even one of 0), not the model.
    private sealed record Turn(double DiffRad, long SetMs, int Generation, string? Tool, int Forgotten, bool Followed = false);

    private const int OtherToolGeneration = int.MinValue;

    private readonly ConfigurationStore? _store;
    private volatile Turn? _turn;
    private int _generation;      // the host loop's
    private Turn _none = new(0, 0, 0, null, 0);
    private Turn _zero = new(0, 0, 0, null, 0);   // the host loop's: the last 0 set, for its tool profile, generation and Forget
    private bool _turnedSinceForget;   // the host loop's: a turn not 0 set since the last Forget
    private int _forgotten;            // the host loop's: how many Forgets; the tick reads it in the turn only

    // the control tick's own
    private double _placedRad;
    // _placedRad as the tick last placed, NaN where no receiver was followed (written whole, read on any thread)
    private long _placedBits = BitConverter.DoubleToInt64Bits(double.NaN);
    private int _placedGeneration = -1;

    /// <param name="store">The configuration, for the tool profile in use (none: a turn is placed whatever the profile,
    /// a test's own).</param>
    public ImplementSectionHeading(ConfigurationStore? store = null)
    {
        _store = store;
    }

    /// <summary>The turn from the model's heading (radians, + clockwise), at <paramref name="nowMs"/>; 0 = the model's.
    /// For the tool profile in use now. On the host loop; 0 allocates only for another tool profile, generation or
    /// <see cref="Forget"/> than the last 0's.</summary>
    /// <remarks>0 is for the tool profile in use too: the tick may still be easing back from the last turn, and with
    /// another profile in use by then it puts the sections on the model's place at once, as for a turn. A 0 for no
    /// profile let the last implement's turn be eased out on the next one until the host loop had looked (Sourcery on
    /// fork #654).</remarks>
    public void Set(double diffRad, long nowMs, bool? followed = null)
    {
        string tool = _store?.ActiveToolProfileName ?? "";
        if (!double.IsFinite(diffRad)) diffRad = 0;
        if (followed ?? diffRad != 0)
        {
            _turn = new Turn(diffRad, nowMs, _generation, tool, _forgotten, Followed: true);
            _turnedSinceForget = true;
            return;
        }
        var zero = _zero;
        if (zero.Generation != _generation || !ReferenceEquals(zero.Tool, tool) || zero.Forgotten != _forgotten)
            _zero = zero = new Turn(0, 0, _generation, tool, _forgotten);
        _turn = zero;
    }

    /// <summary>Another implement, another field, or one that is not trailed: the sections back on the model's place at
    /// once, not eased. On the host loop. The generation is kept when no turn has been set since the last (the tick is on
    /// the model's place then); the count of Forgets goes on whatever, so the next turn is never measured with a pin taken
    /// before this one.</summary>
    public void Forget()
    {
        // the pin's last place is the last implement's or the last field's: the tick measures no way from it. Every turn
        // set from now on carries the new count, and so does the model's place put in now (a new object: allocates at a
        // Forget only, on the host loop)
        _forgotten++;
        if (_turnedSinceForget || _turn == null)
        {
            _turnedSinceForget = false;
            _generation++;
        }
        _none = new Turn(0, 0, _generation, null, _forgotten);
        _turn = _none;
    }

    /// <summary>The turn the control tick placed the sections by at its last tick (radians, + clockwise; 0 the model's):
    /// what the screens show once the host loop's view is stale. Any thread; no allocation.</summary>
    public double PlacedRad => ReceiverTurnRad ?? 0;

    /// <summary>The turn the control tick placed the sections by at its last tick while the implement's own receiver was
    /// followed (0 for one measured in line with the model); null with none followed: the model's place. Any thread; no
    /// allocation.</summary>
    public double? ReceiverTurnRad
    {
        get
        {
            double placed = BitConverter.Int64BitsToDouble(System.Threading.Volatile.Read(ref _placedBits));
            return double.IsNaN(placed) ? null : placed;
        }
    }

    /// <summary>Implement GPS is on for a trailed tool, so the implement's receiver is what says where it is, and the
    /// tick is not following it (not heard, not RTK fixed, or never come up). Nothing is recorded then: the recording
    /// never changes source by itself (T). The operator switches Implement GPS off to record from the tractor. Any
    /// thread; no allocation.</summary>
    public bool ReceiverMissing => _store is { } store && store.Connections.ImplementGpsEnabled
        && RigGeometry.Mount(store.Tool) == ToolMount.Trailing && ReceiverTurnRad == null;

    /// <summary>The turn the host loop asks for at <paramref name="nowMs"/> (radians, + clockwise); 0 with none, or with
    /// one older than <see cref="StaleMs"/>. Any thread; no allocation.</summary>
    public double DiffRadAt(long nowMs) => Asked(_turn, nowMs);

    private static double Asked(Turn? t, long nowMs)
    {
        if (t == null) return 0;
        long age = nowMs - t.SetMs;
        return age >= 0 && age <= StaleMs ? t.DiffRad : 0;
    }

    /// <summary>The model's working centre and heading turned about the pin by the turn the host loop asks for
    /// (<see cref="DiffRadAt"/>), or the model's once that is stale: where the sections are placed. Unchanged at no turn.
    /// <paramref name="speedMps"/> is not used since the turn is no longer eased (17 Dec 2026). The control tick's
    /// only.</summary>
    public (Vec3 Position, double Heading) Place(Vec3 pin, Vec3 toolPosition, double toolHeading, double speedMps,
        long nowMs)
    {
        var t = _turn;   // one read: the turn and the Forget it was set after, together
        double target;
        bool followed = false;
        int generation;
        // a turn set for another tool profile than the one in use, or a tool in use that is not trailed (the profile's own
        // type changed in place, before the host loop has seen it: Sourcery on fork #654): the model's place at once
        // (string.Equals looks at the reference first, so the usual case is one compare)
        if (_store != null && (RigGeometry.Mount(_store.Tool) != ToolMount.Trailing
            || t?.Tool is { } tool && !string.Equals(tool, _store.ActiveToolProfileName ?? "", StringComparison.Ordinal)))
        {
            target = 0;
            generation = OtherToolGeneration;
        }
        else
        {
            target = Asked(t, nowMs);
            followed = t is { Followed: true } && nowMs - t.SetMs >= 0 && nowMs - t.SetMs <= StaleMs;
            generation = t?.Generation ?? -1;
        }
        if (generation != _placedGeneration)
        {
            _placedGeneration = generation;
            _placedRad = 0;
        }
        _placedRad = target;
        if (Math.Abs(_placedRad) < 1e-12) _placedRad = 0;
        System.Threading.Volatile.Write(ref _placedBits, BitConverter.DoubleToInt64Bits(followed ? _placedRad : double.NaN));
        if (_placedRad == 0) return (toolPosition, toolHeading);
        var (e, n, h) = ImplementSectionPlacement.TurnAboutPin(pin.Easting, pin.Northing,
            toolPosition.Easting, toolPosition.Northing, toolHeading, _placedRad);
        return (new Vec3(e, n, h), h);
    }
}

/// <summary>Where a trailed implement's sections and painted area are placed, for Network IO (fork only; read off the
/// host loop: one object replaced whole).</summary>
/// <param name="On"><i>Sections and painting where it really is</i> is on (and Implement GPS).</param>
/// <param name="Following">Its GPS is followed: a fix of both receivers RTK fixed at the same instant in the last second.</param>
/// <param name="DiffDeg">The heading the sections are given against the model's, degrees, + clockwise; 0 the model's:
/// as the host loop publishes it, the turn it hands the control tick; read through
/// <c>ImplementGpsService.SectionsViewAt</c>, the one the tick places them by.</param>
/// <param name="AcrossM">Where that puts the working centre against the model's, metres, + right.</param>
/// <param name="AtMs">When the host loop published it (<see cref="System.Environment.TickCount64"/>).</param>
/// <param name="Why">With the option on and its GPS not followed, why (<see cref="ImplementSectionsWhy"/>); otherwise
/// <see cref="ImplementSectionsWhy.None"/>.</param>
/// <param name="Tool">The tool profile in use when the host loop published it (<see cref="ConfigurationStore.ActiveToolProfileName"/>),
/// whose turn it handed the control tick; null: none named. Read through <c>ImplementGpsService.SectionsViewAt</c>, a view
/// of another profile than the one in use is not following: the tick places the sections on the model's place for it
/// (Sourcery on fork #654).</param>
public sealed record ImplementSectionsView(bool On, bool Following, double DiffDeg, double AcrossM, long AtMs,
    ImplementSectionsWhy Why = ImplementSectionsWhy.None, string? Tool = null)
{
    /// <summary>It was published for the tool profile <paramref name="toolInUse"/> (null and "" are the same: none named),
    /// as the control tick compares a turn's (ordinal).</summary>
    public bool IsFor(string? toolInUse) =>
        string.Equals(Tool ?? "", toolInUse ?? "", StringComparison.Ordinal);

    public static readonly ImplementSectionsView Off = new(false, false, 0, 0, 0);

    /// <summary>The host loop has not published it again for <see cref="ImplementSectionHeading.StaleMs"/> (held up): the
    /// control tick eases the sections back to the model's place then, and the view is told as the tick places them
    /// (<see cref="AsPlaced"/>; Sourcery on fork #654: Network IO still said they followed the implement's GPS).</summary>
    public bool IsStaleAt(long nowMs) => nowMs - AtMs > ImplementSectionHeading.StaleMs;

    /// <summary>As published, at the turn the control tick places the sections by (<paramref name="placedDeg"/>) and the
    /// working centre's place across that gives (<paramref name="placedAcrossM"/>): what the sections are switched and
    /// painted by, not the host loop's turn the tick eases towards (Sourcery on fork #654). Allocates only when that
    /// changes it.</summary>
    public ImplementSectionsView AtPlace(double placedDeg, double placedAcrossM) =>
        DiffDeg.Equals(placedDeg) && AcrossM.Equals(placedAcrossM)
            ? this
            : this with { DiffDeg = placedDeg, AcrossM = placedAcrossM };

    /// <summary>Not following, at the turn the control tick places the sections by (<paramref name="placedDeg"/>) and the
    /// working centre's place across that gives (<paramref name="placedAcrossM"/>), with the option <paramref name="on"/>
    /// as the settings are then (Sourcery on fork #654: kept from the last view, it said On with the option switched off).
    /// Allocates only when that changes it.</summary>
    /// <remarks>Its <see cref="Why"/> is the last one published, or, when that was none (it followed then, or was off),
    /// <see cref="ImplementSectionsWhy.NotRecent"/>: the host loop held up takes no fix of the implement's.</remarks>
    public ImplementSectionsView AsPlaced(bool on, double placedDeg, double placedAcrossM)
    {
        var why = !on ? ImplementSectionsWhy.None : Why == ImplementSectionsWhy.None ? ImplementSectionsWhy.NotRecent : Why;
        return On == on && !Following && DiffDeg.Equals(placedDeg) && AcrossM.Equals(placedAcrossM) && Why == why
            ? this
            : this with { On = on, Following = false, DiffDeg = placedDeg, AcrossM = placedAcrossM, Why = why };
    }
}

/// <summary>Why a trailed implement's sections are placed by the model with <i>Sections and painting where it really
/// is</i> on (fork only): what Network IO says and the log writes, from the newest fix of the implement's the service
/// looked at (Sourcery on fork #654: one sentence was given for every cause). Sent to the page in three bits.</summary>
public enum ImplementSectionsWhy : byte
{
    /// <summary>Followed, or the option is not on.</summary>
    None = 0,
    /// <summary>No position from the implement's board for 2 s of the tractor receiver's time.</summary>
    NotHeard = 1,
    /// <summary>Heard, with no pose made (Network IO's own line says why: no tractor fix beside it, not trailing...).</summary>
    NoPose = 2,
    /// <summary>The implement's receiver or the tractor's is not RTK fixed.</summary>
    NotRtkFixed = 3,
    /// <summary>The tractor's fix is kept for its corrections' age alone, or held off its receiver since RTK was lost
    /// (Hold the line when RTK is lost).</summary>
    TractorFixNotUsed = 4,
    // 5 was "more than 15° off the model": no limit any more (17 Dec 2026); the number is not used again.
    /// <summary>No fix of both receivers at the same instant in the last second (each with its own tractor fix): what is
    /// left when none of the others is the cause.</summary>
    NotRecent = 6,
}
